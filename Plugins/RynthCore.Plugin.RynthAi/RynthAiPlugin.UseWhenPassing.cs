using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

// Use When Passing (2026-12-09), the host side. NavUseWhenPassing.cs has the rules; this file feeds
// it the game.
//
// Setting: Settings > Navigation > Use When Passing (NavUseNames, empty = off; NavUseReachYards).
//
// Where it sits: the nav step of OnTick, only when the arbiter gave nav the tick, after the door
// opener and before NavigationEngine.Tick. While it holds (a use waiting to go out, or the route
// waiting for the server's answer) nav doesn't tick, as for a door.
//
// In a dungeon only an object in sight is used (UseWhenPassingInSight): one through a wall within the reach
// would have the server walk the character into the wall until the wait ran out, on every lap.
public sealed partial class RynthAiPlugin
{
    private readonly NavUseWhenPassing _useWhenPassing = new();
    private long _useWhenPassingScanAt;
    private int _useWhenPassingSeqAtSend;
    /// <summary>Objects already logged as behind a wall (once each, so a lap doesn't repeat the line).</summary>
    private readonly HashSet<int> _useWhenPassingWallLogged = new();

    /// <summary>Clock (ms) for Use When Passing; tests replace it.</summary>
    internal static Func<long> UseWhenPassingClock = static () => Environment.TickCount64;

    /// <summary>A route (not a follow) is being walked: the only time anything is used in passing.</summary>
    private static bool UseWhenPassingRouteRuns(LegacyUiSettings s)
    {
        var route = s.CurrentRoute;
        return s.IsMacroRunning && s.EnableNavigation && !s.FollowMode
            && route != null && route.Points.Count > 0 && route.RouteType != NavRouteType.Follow
            && !s.NavRouteFinished();
    }

    /// <summary>Nav owns the tick: true while a use in passing holds the route.</summary>
    private bool TickUseWhenPassing(LegacyUiSettings settings)
    {
        long now = UseWhenPassingClock();
        var use = _useWhenPassing;

        if (use.UsingId != 0)
        {
            int id = use.UsingId;
            bool gone = _objectCache?[id] == null;
            bool answered = UseWhenPassingAnswered();
            switch (use.Step(now, gone, answered))
            {
                case PassingUseStep.Send:
                    if (!ActionPacer.MayStart(Host, "UseWhenPassing", HealNeed.None, out _)) return true;
                    int seq = ActionPacer.UseDoneSeqNow(Host);
                    if (!Host.UseFor(unchecked((uint)id), "UseWhenPassing", $"Use When Passing: '{use.UsingName}' on the route")) return true;
                    _useWhenPassingSeqAtSend = seq;
                    use.Sent(now);
                    return true;
                case PassingUseStep.Wait:
                    return true;
                case PassingUseStep.Done:
                    if (use.DoneWhy == NavUseWhenPassing.NotSentWhy)
                        Host.Log($"[RynthAi] Use When Passing: '{use.UsingName}' 0x{(uint)id:X8} not used ({use.DoneWhy}), going on");
                    return false;
                default:
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(settings.NavUseNames) || !UseWhenPassingRouteRuns(settings)) return false;
        if (now < _useWhenPassingScanAt) return false;
        _useWhenPassingScanAt = now + NavUseWhenPassing.ScanEveryMs;
        if (_objectCache == null || !Host.HasGetObjectPosition || ActionPacer.IsPortaling(Host)) return false;
        if (!Host.TryGetPlayerPose(out uint cell, out float px, out float py, out float pz, out _, out _, out _, out _)) return false;

        var names = NavUseWhenPassing.ParseNames(settings.NavUseNames);
        double ax = ((cell >> 24) & 0xFF) * 192.0 + px, ay = ((cell >> 16) & 0xFF) * 192.0 + py;
        double reachM = NavUseWhenPassing.ClampReach(settings.NavUseReachYards) * 0.9144;
        var near = new List<PassingObject>();
        foreach (var wo in _objectCache.GetLandscapeObjects())
        {
            if (!NavUseWhenPassing.IsListed(wo.Name, names)) continue;
            if (!Host.TryGetObjectPosition(unchecked((uint)wo.Id), out uint ocell, out float ox, out float oy, out float oz)) continue;
            var o = new PassingObject(wo.Id, wo.Name,
                ((ocell >> 24) & 0xFF) * 192.0 + ox, ((ocell >> 16) & 0xFF) * 192.0 + oy, oz);
            // The wall check only for one within the reach (the map test isn't free).
            double flat = Math.Sqrt((o.X - ax) * (o.X - ax) + (o.Y - ay) * (o.Y - ay));
            if (flat <= reachM && !use.UsedRecently(wo.Id, now) && !UseWhenPassingInSight(cell, px, py, pz, ocell, ox, oy, oz))
            {
                if (_useWhenPassingWallLogged.Count > 64) _useWhenPassingWallLogged.Clear();
                if (_useWhenPassingWallLogged.Add(wo.Id))
                    Host.Log($"[RynthAi] Use When Passing: '{wo.Name}' 0x{(uint)wo.Id:X8} at {flat:0.0} m is behind a wall, not used");
                continue;
            }
            near.Add(o);
        }
        if (near.Count == 0) return false;

        if (use.Pick(near, settings.NavUseNames, settings.NavUseReachYards, ax, ay, pz, now, out double dist) is not PassingObject pick)
            return false;

        Host.Log($"[RynthAi] Use When Passing: using '{pick.Name}' 0x{(uint)pick.Id:X8} at {dist:0.0} m");
        use.Begin(pick, now);
        _navigationEngine?.Stop();
        if (Host.HasStopCompletely) Host.StopCompletelyBy("UseWhenPassing");
        return true;   // the use goes out on a later tick, once the stop has settled
    }

    /// <summary>
    /// In a dungeon, no wall between the character and the object on the dungeon map (knee to head height).
    /// True outdoors, in a building's rooms, or when the map can't say: only a dungeon is checked.
    /// </summary>
    private bool UseWhenPassingInSight(uint pcell, float px, float py, float pz, uint ocell, float ox, float oy, float oz)
    {
        if ((pcell & 0xFFFF) < 0x0100) return true;   // outdoors
        try
        {
            var gl = _raycast?.GeometryLoader;
            var cellDat = gl?.CellDat;
            uint lb = pcell >> 16;
            if (gl == null || cellDat == null || !cellDat.IsLoaded || _navPlanner == null || !_navPlanner.IsDungeonLandblock(lb, cellDat))
                return true;
            if ((ocell >> 16) != lb) return false;      // in a dungeon, another landblock is never in sight
            var geo = DungeonPathfinder.GetGeometry(lb, cellDat, gl.DungeonLOS);
            if (geo == null ||
                !NavCoordinateHelper.TryConvertPoseToCoords(pcell, px, py, out double pNs, out double pEw) ||
                !NavCoordinateHelper.TryConvertPoseToCoords(ocell, ox, oy, out double oNs, out double oEw))
                return true;
            return UseWhenPassingInSightOn(geo, pNs, pEw, pz, oNs, oEw, oz);
        }
        catch { return true; }
    }

    /// <summary>
    /// The sight test on a dungeon map, nav coordinates and world heights: the line from the character's floor to the
    /// object's floor crosses no wall reaching knee to head height (DungeonGeometry.SightClear). Tested on the real dats.
    /// </summary>
    internal static bool UseWhenPassingInSightOn(DungeonGeometry geo, double pNs, double pEw, double pz, double oNs, double oEw, double oz)
    {
        double ax = DungeonGeometry.NavToWorld(pEw), ay = DungeonGeometry.NavToWorld(pNs);
        double bx = DungeonGeometry.NavToWorld(oEw), by = DungeonGeometry.NavToWorld(oNs);
        if (!geo.TryFloorHeight(ax, ay, pz, 3.0, out double ah)) ah = pz;
        if (!geo.TryFloorHeight(bx, by, oz, 3.0, out double bh)) bh = oz;
        if (Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)) < 0.5) return true;
        return geo.SightClear(ax, ay, ah, bx, by, bh);
    }

    /// <summary>The server answered the use since it went out (no UseDone on this engine: never; the wait runs out).</summary>
    private bool UseWhenPassingAnswered()
    {
        try { return Host.HasUseDoneSeq && Host.GetUseDoneSeq() != _useWhenPassingSeqAtSend; }
        catch { return false; }
    }
}
