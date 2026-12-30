// ============================================================================
//  RynthAi - RynthAiPlugin.Camp.cs
//  Camp (2026-11-01): for dungeons where players hold one spot, the monsters come
//  back in the same places, and routing the dungeon isn't allowed. Camp finds a
//  free spot, walks there once and stays: it fights from there, loots only what
//  is within reach of the spot, and steps back onto it when pushed off.
//
//    the spots       Camp/CampSpotData.cs (marked + learned, one file per server
//                    and dungeon), Camp/CampPlanner.cs (groups, stand points,
//                    emptiness, the choice), Camp/CampController.cs (the states).
//    learning        while Camp is on or its window is open: each monster's first
//                    sighting in this dungeon is a spawn sighting.
//    the walk        DungeonPathfinder's path through the dungeon (the dungeon map:
//                    doorways, rooms), a Once route; no nav file.
//    the hold        a one-point route at the spot: navigation stands still on it
//                    and walks back to it after a fight (NavigationEngine's camp
//                    route), combat and looting have the character as usual.
//    the leash       CombatManager.SkipTarget: monsters farther than Fight Radius
//                    from the spot are left alone; CampAllowsLootAt: corpses and
//                    ground items farther than Loot Reach from it are not looted.
//  The UI: the dashboard's Camp key (click: on/off; right-click: the window,
//  RynthAiPlugin.CampWindow.cs). /ra camp [on|off|mark|forget|status|panel].
//  A meta: Embedded Nav Route "Camp" (MetaManager), or /ra camp on.
//  Off by default: nothing here runs until Camp is turned on or its window opened.
// ============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RynthCore.Plugin.RynthAi.Camp;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private readonly CampController _camp = new();
    private CampSpotData? _campData;                 // this dungeon's spots (tick thread)
    private string _campWorld = "";
    private uint _campLandblock;                     // the dungeon _campData is for; 0 none
    private int _campBuiltVersion = -1;              // _campData.Version the spot list was built from
    private bool _campBuiltWithMap;                  // the list was built with the dungeon map (stand points)
    private long _campNextBuildAt;
    private List<CampSpot> _campSpots = new();
    private readonly Dictionary<string, (CampPoint Stand, string Note)> _campStandMemo = new(StringComparer.Ordinal);
    private int _campSavedVersion;
    private long _campSaveDueAt;
    private readonly HashSet<int> _campSeen = new(); // monsters already counted in this dungeon
    private NavRouteParser? _campRoute;              // the route Camp installed (another one loaded ends Camp)
    private bool _campRouteIsHold;
    private bool _campStartedMacro;
    private uint _campAfterDeathLb;                  // Camp ran here at a death: starts again back in it (Keep Hunting After Death); 0 none
    private NavRouteParser? _campAfterDeathRoute;     // the route Camp left (another one = a meta took over)
    private long _campNextTickAt, _campNextLearnAt;
    private volatile bool _campActiveFlag;           // the tick writes, the dashboard reads
    private volatile CampView? _campView;            // the tick writes, the window reads

    private const long CampTickMs = 250, CampLearnMs = 1000, CampSaveDelayMs = 10_000, CampRebuildMs = 3000;
    private const string CampUsage = "/ra camp [on|off|mark [name]|forget [id]|status|panel] | /ra camp radius <yd>";

    /// <summary>Camp is on (the dashboard key's light).</summary>
    internal bool CampActive => _campActiveFlag;

    /// <summary>What the Camp window shows: built on the tick, drawn on the render thread.</summary>
    internal sealed record CampSpotRow(string Id, string Key, string Label, bool Marked, int Players, double Distance,
        bool Chosen, bool Unreachable, string Note);

    internal sealed record CampView(bool InDungeon, uint Landblock, bool Active, string State, string Status, string Detail,
        IReadOnlyList<CampSpotRow> Rows, int SpawnPoints, int Sightings, string FilePath, bool MapLoaded);

    internal CampView? CampViewNow => _campView;
    internal CampController CampMode => _camp;
    internal IReadOnlyList<CampSpot> CampSpotsNow => _campSpots;

    // ── The tick ────────────────────────────────────────────────────────────

    private void TickCamp(LegacyUiSettings settings)
    {
        long now = Environment.TickCount64;
        if (now < _campNextTickAt) return;
        _campNextTickAt = now + CampTickMs;
        bool wanted = _camp.Active || _campPanelOpen || _campAfterDeathLb != 0;
        if (!wanted && _campData == null) return;   // off, and never used here: nothing at all

        if (!Host.HasGetPlayerPose || !Host.TryGetPlayerPose(out uint cell, out float lx, out float ly, out float lz, out _, out _, out _, out _))
            return;
        bool inDungeon = (cell & 0xFFFF) >= 0x0100;
        uint lb = cell >> 16;
        if (_camp.Active && (!inDungeon || lb != _campLandblock))
        {
            // Keep Hunting After Death (2026-11-13): a death took the character out; Camp starts again once
            // it is back in this dungeon (a recall, the meta, by hand) with the death's steps done.
            bool keep = settings.KeepHuntingAfterDeath && settings.IsMacroRunning
                        && _lastDeathAt != 0 && now - _lastDeathAt < PatrolFollowDeathMs;
            _campAfterDeathLb = keep ? _campLandblock : 0;
            StopCamp(keep ? $"you died; it starts again when you're back in dungeon 0x{_campLandblock:X4} (Keep Hunting After Death)"
                          : inDungeon ? "a different dungeon" : "left the dungeon", say: true, stopMacro: false);
            _campAfterDeathRoute = keep ? settings.CurrentRoute : null;
        }
        TickCampAfterDeath(settings, inDungeon, lb);
        if (!inDungeon)
        {
            SaveCampNow();
            _campData = null;
            _campLandblock = 0;
            PublishCampView(false, default);
            return;
        }
        EnsureCampData(lb);
        var me = CampPoint.FromLocal(cell, lx, ly, lz);

        if (wanted && now >= _campNextLearnAt)
        {
            _campNextLearnAt = now + CampLearnMs;
            LearnCampSpawns(lb);
        }
        RebuildCampSpots(lb, now, force: false);
        if (_campData != null && _campData.Version != _campSavedVersion && now >= _campSaveDueAt)
            SaveCampNow();

        if (_camp.Active) RunCamp(settings, now, cell, lx, ly, lz, me);
        _campActiveFlag = _camp.Active;
        PublishCampView(true, me);
    }

    private void RunCamp(LegacyUiSettings settings, long now, uint cell, float lx, float ly, float lz, CampPoint me)
    {
        if (!settings.IsMacroRunning) { StopCamp("the macro was stopped", say: true, stopMacro: false); return; }
        if (_campRoute != null && !ReferenceEquals(settings.CurrentRoute, _campRoute))
        {
            StopCamp("another route was loaded", say: true, stopMacro: false, keepRoute: true);
            return;
        }

        var players = CampOtherPlayers(cell >> 16, settings);
        bool busy = _activity is BotActivity.Combat or BotActivity.Looting or BotActivity.Buffing;
        CampSpot? target = _camp.Target;
        // In sight, and walkable straight at a body's height: else the walk back is planned, not the hold route's line.
        bool inSight = target == null || (CampSight(me, target.Stand) && CampWalkClear(me, target.Stand));
        bool walkStopped = _camp.State == CampState.Walking && _campRoute != null && !_campRouteIsHold
                           && (!settings.EnableNavigation || settings.NavRouteFinished());
        // Arrived: within the navigation's own stop distance of the stand point (metas set it up to 20 yd).
        double arrive = LegacyUiSettings.ClampFollowNavMin(settings.FollowNavMin) + 1.0;
        var order = _camp.Tick(new CampInput(now, me, _campSpots, players, settings.CampEmptyRadiusYd, busy, inSight, walkStopped, arrive));
        switch (order)
        {
            case CampOrder.WalkTo when _camp.Target is { } t:
                if (!InstallCampWalk(settings, cell, lx, ly, lz, me, t, out string why))
                {
                    Host.Log($"[RynthAi] Camp: no way to {t.Id} ({why}).");
                    _camp.MarkUnreachable(why);
                }
                else Host.Log($"[RynthAi] Camp: {_camp.Status}");
                break;
            case CampOrder.Hold when _camp.Target is { } t:
                InstallCampHold(settings, t);
                Host.Log($"[RynthAi] Camp: holding {t.Id} at {t.Stand.X:0.0},{t.Stand.Y:0.0},{t.Stand.Z:0.0}.");
                break;
            case CampOrder.StandStill:
                ClearCampRoute(settings);
                break;
        }
        // Holding: the hold route is the one running (navigation switched off by something else comes back on).
        if (_camp.State == CampState.Holding && _camp.Target is { } held
            && (!_campRouteIsHold || !settings.EnableNavigation || !ReferenceEquals(settings.CurrentRoute, _campRoute)))
            InstallCampHold(settings, held);
    }

    // ── Spots: the file, learning, the list ─────────────────────────────────

    private string CampWorldName()
        => Host.HasGetWorldName && Host.TryGetWorldName(out string w) && !string.IsNullOrWhiteSpace(w) ? w.Trim() : "";

    private void EnsureCampData(uint lb)
    {
        string world = CampWorldName();
        if (_campData != null && lb == _campLandblock && world == _campWorld) return;
        SaveCampNow();
        _campWorld = world;
        _campLandblock = lb;
        _campData = CampSpotFile.Load(world, lb);
        _campSavedVersion = _campData.Version;
        _campBuiltVersion = -1;
        _campNextBuildAt = 0;
        _campSeen.Clear();
        _campStandMemo.Clear();
        _campSpots = new List<CampSpot>();
    }

    private void SaveCampNow()
    {
        var d = _campData;
        if (d == null || d.Version == _campSavedVersion || _campLandblock == 0) return;
        _campSavedVersion = d.Version;
        if (!CampSpotFile.Save(_campWorld, _campLandblock, d, out string error))
            Host.Log($"[RynthAi] Camp: couldn't save {CampSpotFile.PathFor(_campWorld, _campLandblock)}: {error}");
    }

    /// <summary>Each monster's first sighting in this dungeon is a spawn sighting (once per monster).</summary>
    private void LearnCampSpawns(uint lb)
    {
        var d = _campData;
        if (d == null || _objectCache == null) return;
        if (_campSeen.Count > 20_000) _campSeen.Clear();
        int before = d.Version;
        foreach (var wo in _objectCache.GetLandscape())
        {
            if (wo.ObjectClass != AcObjectClass.Monster || wo.Id == unchecked((int)_playerId)) continue;
            if (_campSeen.Contains(wo.Id)) continue;
            uint id = unchecked((uint)wo.Id);
            if (!Host.TryGetObjectPosition(id, out uint mc, out float mx, out float my, out float mz)) continue;   // asked again next time
            _campSeen.Add(wo.Id);
            if (mc >> 16 != lb || (mc & 0xFFFF) < 0x0100) continue;
            if (Host.HasObjectIsAttackable && !Host.ObjectIsAttackable(id)) continue;
            var p = CampPoint.FromLocal(mc, mx, my, mz);
            d.AddSighting(p.X, p.Y, p.Z, mc);
        }
        if (d.Version != before && _campSaveDueAt <= Environment.TickCount64)
            _campSaveDueAt = Environment.TickCount64 + CampSaveDelayMs;
    }

    private DungeonGeometry? CampGeometry(uint lb)
    {
        var cellDat = _raycast?.GeometryLoader?.CellDat;
        if (cellDat == null || !cellDat.IsLoaded) return null;
        try { return DungeonPathfinder.GetGeometry(lb, cellDat, _raycast?.GeometryLoader?.DungeonLOS); }
        catch (Exception ex) { Host.Log($"[RynthAi] Camp: dungeon map failed: {ex.Message}"); return null; }
    }

    /// <summary>The spot list, rebuilt when the spots changed (at most every few seconds) or the dungeon map came in.</summary>
    private void RebuildCampSpots(uint lb, long now, bool force)
    {
        var d = _campData;
        if (d == null) return;
        var geo = CampGeometry(lb);
        bool mapNow = geo != null;
        bool stale = d.Version != _campBuiltVersion || mapNow != _campBuiltWithMap;
        if (!stale || (!force && now < _campNextBuildAt && _campBuiltVersion >= 0)) return;
        _campNextBuildAt = now + CampRebuildMs;
        _campBuiltVersion = d.Version;
        _campBuiltWithMap = mapNow;
        ICampFloor? floor = geo != null ? new DungeonCampFloor(geo) : null;
        if (!mapNow) _campStandMemo.Clear();
        _campSpots = CampPlanner.BuildSpots(d, floor, standMemo: mapNow ? _campStandMemo : null);
    }

    /// <summary>The other players in this dungeon (fellows too unless Fellows Count is off), world metres.</summary>
    private List<CampPoint> CampOtherPlayers(uint lb, LegacyUiSettings s)
    {
        var list = new List<CampPoint>();
        if (_objectCache == null) return list;
        int me = unchecked((int)_playerId);
        foreach (var wo in _objectCache.GetLandscape())
        {
            if (!CampPlanner.IsOtherPlayer(wo.Id, me, wo.ObjectClass == AcObjectClass.Player)) continue;
            if (!s.CampFellowsCount && _fellowshipTracker?.IsMember(wo.Id) == true) continue;
            if (!Host.TryGetObjectPosition(unchecked((uint)wo.Id), out uint pc, out float px, out float py, out float pz)) continue;
            if (pc >> 16 != lb) continue;
            list.Add(CampPoint.FromLocal(pc, px, py, pz));
        }
        return list;
    }

    /// <summary>No wall between the character and the point (eye height). True without the dungeon map.</summary>
    private bool CampSight(CampPoint from, CampPoint to)
    {
        var geo = _campLandblock != 0 ? CampGeometry(_campLandblock) : null;
        if (geo == null) return true;
        try { return geo.SightClear(from.X, from.Y, from.Z + CampPlanner.EyeMeters, to.X, to.Y, to.Z + CampPlanner.EyeMeters); }
        catch { return true; }
    }

    /// <summary>
    /// The hold route's straight walk to the point passes on the dungeon map at a body's height (DungeonPathfinder
    /// .StraightWalkClear: on the floor all the way, through nothing the cells place). The sight line is tested from
    /// 1.45 m up, so a 1 m altar or a 0.9 m table between never stopped the straight hold walk (2026-11-18); now that
    /// walk is planned instead. True without the map. Only asked within RepathYd (farther, the walk is planned anyway).
    /// </summary>
    private bool CampWalkClear(CampPoint from, CampPoint to)
    {
        if (to.DistanceTo(from) > CampController.RepathYd) return true;
        var geo = _campLandblock != 0 ? CampGeometry(_campLandblock) : null;
        if (geo == null) return true;
        try { return DungeonPathfinder.StraightWalkClear(geo, CampNavPoint(from), CampNavPoint(to)); }
        catch { return true; }
    }

    // ── Routes ──────────────────────────────────────────────────────────────

    private static NavPoint CampNavPoint(CampPoint p) => new()
    {
        Type = NavPointType.Point,
        NS = DungeonGeometry.WorldToNav(p.Y),
        EW = DungeonGeometry.WorldToNav(p.X),
        Z = p.Z / NavCoordinateHelper.NavZScale,
    };

    private void InstallCampRoute(LegacyUiSettings s, NavRouteParser route, int startIdx, bool hold)
    {
        route.MadeBy = "Camp";
        s.CurrentNavPath = string.Empty;
        s.CurrentRoute = route;
        s.ActiveNavIndex = startIdx;
        s.EnableNavigation = route.Points.Count > 0;
        _campRoute = route;
        _campRouteIsHold = hold;
    }

    /// <summary>The one-point hold route at the spot (kept when it is already the one running).</summary>
    private void InstallCampHold(LegacyUiSettings s, CampSpot t)
    {
        if (_campRouteIsHold && _campRoute is { Points.Count: 1 } r && ReferenceEquals(s.CurrentRoute, r))
        {
            var p = CampNavPoint(t.Stand);
            if (Math.Abs(r.Points[0].NS - p.NS) < 1e-6 && Math.Abs(r.Points[0].EW - p.EW) < 1e-6)
            {
                if (!s.EnableNavigation) s.EnableNavigation = true;
                return;
            }
        }
        var route = new NavRouteParser { RouteType = NavRouteType.Linear };
        route.Points.Add(CampNavPoint(t.Stand));
        InstallCampRoute(s, route, 0, hold: true);
    }

    /// <summary>Camp's own empty route: nothing to walk, and nobody else's route runs meanwhile.</summary>
    private void ClearCampRoute(LegacyUiSettings s)
    {
        if (_campRoute != null && _campRoute.Points.Count == 0 && ReferenceEquals(s.CurrentRoute, _campRoute)) return;
        InstallCampRoute(s, new NavRouteParser { RouteType = NavRouteType.Once }, 0, hold: false);
        _navigationEngine?.Stop();
    }

    /// <summary>
    /// The way to the spot: in sight and close, the hold route walks it; otherwise a path through
    /// the dungeon's cells (DungeonPathfinder, round the hazards it knows), ending on the stand point.
    /// </summary>
    private bool InstallCampWalk(LegacyUiSettings s, uint cell, float lx, float ly, float lz, CampPoint me, CampSpot t, out string why)
    {
        why = "";
        if (t.Stand.DistanceTo(me) <= CampController.RepathYd && CampSight(me, t.Stand) && CampWalkClear(me, t.Stand))
        {
            InstallCampHold(s, t);
            return true;
        }
        var cellDat = _raycast?.GeometryLoader?.CellDat;
        if (cellDat == null || !cellDat.IsLoaded) { why = "the dungeon's cells aren't loaded yet"; return false; }
        uint lb = cell >> 16;
        var graph = DungeonPathfinder.GetGraph(lb, cellDat);
        if (graph.Count == 0) { why = "the dungeon graph is empty"; return false; }
        double pNS = DungeonGeometry.WorldToNav(me.Y), pEW = DungeonGeometry.WorldToNav(me.X);
        double dNS = DungeonGeometry.WorldToNav(t.Stand.Y), dEW = DungeonGeometry.WorldToNav(t.Stand.X);
        uint start = graph.ContainsKey(cell) ? cell : DungeonPathfinder.NearestCell(graph, pNS, pEW, (float)me.Z);
        uint goal = t.Cell != 0 && graph.ContainsKey(t.Cell) ? t.Cell : DungeonPathfinder.NearestCell(graph, dNS, dEW, (float)t.Stand.Z);
        if (start == 0 || goal == 0) { why = "no dungeon cell at " + (start == 0 ? "the character" : "the spot"); return false; }
        var hazards = _objectCache?.GetHazardCells();
        var path = DungeonPathfinder.FindPath(start, goal, graph, hazards);
        if (path.Count == 0) { why = $"no walkable path from cell {start:X8} to {goal:X8} (a drop or a hazard in the way?)"; return false; }
        var geo = CampGeometry(lb);
        var route = DungeonPathfinder.BuildNavRoute(path, graph, dNS, dEW, geo, hazards, pNS, pEW, me.Z, t.Stand.Z);
        // The last point is the stand point itself.
        var end = CampNavPoint(t.Stand);
        if (route.Points.Count == 0 || Math.Abs(route.Points[^1].NS - end.NS) > 0.0005 || Math.Abs(route.Points[^1].EW - end.EW) > 0.0005)
            route.Points.Add(end);
        route.RouteType = NavRouteType.Once;
        int startIdx = FindFirstLineOfSightWaypoint(route, cell, lx, ly, lz, walkMap: geo);
        InstallCampRoute(s, route, startIdx, hold: false);
        return true;
    }

    // ── The leash (combat and looting ask) ──────────────────────────────────

    /// <summary>The spot Camp holds now (or walks back to after being knocked off it), else null.</summary>
    private CampSpot? CampHeldSpot()
        => _camp.Target is { } t && (_camp.State == CampState.Holding || (_camp.State == CampState.Walking && _camp.Returning)) ? t : null;

    /// <summary>CombatManager.SkipTarget: holding a spot, a monster farther than Fight Radius from it is left alone.</summary>
    internal bool CampSkipsTarget(int id)
    {
        if (CampHeldSpot() is not { } t) return false;
        float r = _dashboard?.Settings?.CampFightRadiusYd ?? 0;
        if (r <= 0) return false;
        if (!Host.TryGetObjectPosition(unchecked((uint)id), out uint c, out float x, out float y, out float z)) return false;
        return CampPoint.FromLocal(c, x, y, z).FlatDistanceTo(t.Stand) > r;
    }

    /// <summary>Holding a spot: a corpse or ground item is looted only within Loot Reach of it.</summary>
    internal bool CampAllowsLootAt(int id)
    {
        if (CampHeldSpot() is not { } t) return true;
        float reach = _dashboard?.Settings?.CampLootReachYd ?? 0;
        if (reach <= 0) return true;
        if (!Host.TryGetObjectPosition(unchecked((uint)id), out uint c, out float x, out float y, out float z)) return true;
        return CampPoint.FromLocal(c, x, y, z).FlatDistanceTo(t.Stand) <= reach;
    }

    // ── On, off, mark, forget ───────────────────────────────────────────────

    /// <summary>The dashboard's Camp key and the window's Start/Stop (on the plugin tick).</summary>
    public void ToggleCamp()
    {
        if (_camp.Active) StopCamp("stopped", say: true, stopMacro: true);
        else StartCamp();
    }

    /// <summary>Camp paused by a death (Keep Hunting After Death): back in its dungeon, it starts again.</summary>
    private void TickCampAfterDeath(LegacyUiSettings settings, bool inDungeon, uint lb)
    {
        if (_campAfterDeathLb == 0 || _camp.Active) return;
        string? drop = !settings.KeepHuntingAfterDeath ? ""
            : !settings.IsMacroRunning ? "the macro is off"
            : !ReferenceEquals(settings.CurrentRoute, _campAfterDeathRoute) || settings.CurrentNavPath.Length > 0 ? $"{PatrolReplacementName(settings)} is the route now"
            : null;
        if (drop != null)
        {
            _campAfterDeathLb = 0;
            _campAfterDeathRoute = null;
            if (drop.Length > 0) ChatLine($"[RynthAi] Keep Hunting After Death: Camp didn't start again: {drop}.");
            return;
        }
        if (!inDungeon || lb != _campAfterDeathLb || _deathHolding || _deathRecall != null
            || _ownCorpseTravel != OwnCorpseTravelState.None || (Host.HasIsPortaling && Host.IsPortaling())
            || _raycast?.GeometryLoader?.CellDat?.IsLoaded != true)
            return;
        _campAfterDeathLb = 0;
        _campAfterDeathRoute = null;
        ChatLine("[RynthAi] Back in the dungeon after the death: Camp on again (Keep Hunting After Death).");
        StartCamp();
    }

    internal void StartCamp()
    {
        _campAfterDeathLb = 0;   // started now, by whichever: nothing waits for the way back
        var s = _dashboard?.Settings;
        if (s == null) { ReplyFail("[RynthAi] Camp: settings not ready."); return; }
        if (_camp.Active) { ReplyOk($"[RynthAi] Camp is already on: {_camp.Status}"); return; }
        if (!Host.HasGetPlayerPose || !Host.TryGetPlayerPose(out uint cell, out _, out _, out _, out _, out _, out _, out _))
        { ReplyFail("[RynthAi] Camp: can't read your position."); return; }
        if ((cell & 0xFFFF) < 0x0100) { ReplyFail("[RynthAi] Camp works inside a dungeon; you're outdoors. " + CampUsage); return; }
        var cellDat = _raycast?.GeometryLoader?.CellDat;
        if (cellDat == null || !cellDat.IsLoaded) { ReplyFail("[RynthAi] Camp: the dungeon's cells aren't loaded yet (the raycast system is still starting). Try again in a few seconds."); return; }

        if (!s.IsMacroRunning)
        {
            if (RefuseMacroStartForVTank()) return;   // one bot per client (Decal bridge)
            s.SetMacroRunning(true, "camp mode");
            _macroWasRunning = true;   // Camp chooses where to go: no macro-start nearest-waypoint pick
            _campStartedMacro = true;
        }
        else _campStartedMacro = false;
        // The dungeon patrol stands down (its route is replaced; TickDunPatrolHazardReroute stops it).
        bool patrolWas = _dunPatrolActive;
        _dunPatrolActive = false;

        uint lb = cell >> 16;
        EnsureCampData(lb);
        RebuildCampSpots(lb, Environment.TickCount64, force: true);
        _camp.Start();
        _campNextTickAt = 0;
        ClearCampRoute(s);
        _campActiveFlag = true;
        int n = _campSpots.Count;
        ReplyOk($"[RynthAi] Camp on: choosing a free spot ({n} known in this dungeon{(patrolWas ? "; the dungeon patrol stopped" : "")}). "
                + (n == 0 ? "None yet: stand on one and use Mark this spot (/ra camp mark), or let it learn where monsters appear. " : "")
                + "Right-click the Camp key (or /ra camp panel) for the window.");
    }

    /// <summary>Camp off. <paramref name="stopMacro"/>: the macro too, when Camp started it (Stop on the key or the window).</summary>
    internal void StopCamp(string reason, bool say, bool stopMacro, bool keepRoute = false)
    {
        bool was = _camp.Active;
        _camp.Stop(reason);
        _campActiveFlag = false;
        var s = _dashboard?.Settings;
        if (s != null && !keepRoute && _campRoute != null && ReferenceEquals(s.CurrentRoute, _campRoute))
        {
            s.CurrentRoute = new NavRouteParser();
            s.EnableNavigation = false;
            _navigationEngine?.Stop();
        }
        _campRoute = null;
        _campRouteIsHold = false;
        bool macroStopped = false;
        if (stopMacro && _campStartedMacro && s != null && s.IsMacroRunning)
        {
            s.SetMacroRunning(false, "camp mode ending (it started the macro)");
            macroStopped = true;
        }
        _campStartedMacro = false;
        SaveCampNow();
        if (!say) return;
        if (!was) { ReplyOk("[RynthAi] Camp is off."); return; }
        string line = $"[RynthAi] Camp off: {reason}." + (macroStopped ? " The macro is stopped too (Camp started it)." : "");
        if (reason == "stopped") ReplyOk(line); else ChatLine(line);
    }

    /// <summary>"Mark this spot": where the character stands is a camp spot of this dungeon.</summary>
    internal void CampMarkHere(string name)
    {
        if (!Host.HasGetPlayerPose || !Host.TryGetPlayerPose(out uint cell, out float x, out float y, out float z, out _, out _, out _, out _))
        { ReplyFail("[RynthAi] Camp: can't read your position."); return; }
        if ((cell & 0xFFFF) < 0x0100) { ReplyFail("[RynthAi] Camp spots are for dungeons; you're outdoors."); return; }
        uint lb = cell >> 16;
        EnsureCampData(lb);
        var p = CampPoint.FromLocal(cell, x, y, z);
        if (!_campData!.Mark(p.X, p.Y, p.Z, cell, name))
        { ReplyFail("[RynthAi] Camp: there's a marked spot right here already."); return; }
        SaveCampNow();
        RebuildCampSpots(lb, Environment.TickCount64, force: true);
        var spot = _campSpots.FirstOrDefault(sp => sp.Kind == CampSpotKind.Marked && sp.Stand.DistanceTo(p) < 0.1);
        ReplyOk($"[RynthAi] Camp: marked {(spot?.Id ?? "this spot")}{(name.Length > 0 ? " '" + name.Trim() + "'" : "")} in dungeon 0x{lb:X4} "
                + $"({_campData.Marked.Count} marked here). Saved to {CampSpotFile.PathFor(_campWorld, lb)}.");
    }

    /// <summary>Forgets a spot: by id ("M2", "L1"), by key (the window), or the one nearest you.</summary>
    internal void CampForget(string which)
    {
        if (_campData == null || _campLandblock == 0)
        { ReplyFail("[RynthAi] Camp: no spots here (in a dungeon, with spots marked or learned)."); return; }
        which = (which ?? "").Trim();
        CampSpot? spot = null;
        if (which.Length > 0)
            spot = _campSpots.FirstOrDefault(sp => string.Equals(sp.Id, which, StringComparison.OrdinalIgnoreCase) || sp.Key == which);
        else if (Host.HasGetPlayerPose && Host.TryGetPlayerPose(out uint cell, out float x, out float y, out float z, out _, out _, out _, out _))
        {
            var me = CampPoint.FromLocal(cell, x, y, z);
            spot = _campSpots.OrderBy(sp => sp.Stand.DistanceTo(me)).FirstOrDefault(sp => sp.Stand.DistanceTo(me) <= 20.0);
        }
        if (spot == null)
        {
            ReplyFail(which.Length > 0
                ? $"[RynthAi] Camp: no spot '{which}' here. Spots: {(_campSpots.Count == 0 ? "none" : string.Join(", ", _campSpots.Select(sp => sp.Id)))}."
                : "[RynthAi] Camp: no spot within 20 yd of you. /ra camp forget <id> (M1, L2 ... from /ra camp status).");
            return;
        }
        if (spot.Kind == CampSpotKind.Marked) _campData.ForgetMarked(spot.MarkedIndex);
        else _campData.ForgetLearned(spot.Centre);
        SaveCampNow();
        RebuildCampSpots(_campLandblock, Environment.TickCount64, force: true);
        ReplyOk($"[RynthAi] Camp: forgot {spot.Id} ({(spot.Kind == CampSpotKind.Marked ? "marked" : "learned; it won't be offered again here")}). {_campSpots.Count} spot(s) left here.");
    }

    // ── /ra camp ────────────────────────────────────────────────────────────

    private void HandleCampCommand(string[] parts)
    {
        string arg = parts.Length > 2 ? parts[2].ToLowerInvariant() : "";
        string rest = parts.Length > 3 ? string.Join(" ", parts, 3, parts.Length - 3) : "";
        switch (arg)
        {
            case "":
                if (_camp.Active) StopCamp("stopped", say: true, stopMacro: true); else StartCamp();
                break;
            case "on": case "start":
                StartCamp();
                break;
            case "off": case "stop":
                StopCamp("stopped", say: true, stopMacro: true);
                break;
            case "mark":
                CampMarkHere(rest);
                break;
            case "forget":
                CampForget(rest);
                break;
            case "status":
                foreach (string line in CampStatusLines()) ChatLine(line);
                break;
            case "panel": case "window": case "settings":
                ToggleCampPanel();
                ReplyOk(_campPanelOpen ? "[RynthAi] Camp window shown." : "[RynthAi] Camp window hidden.");
                break;
            case "radius":
                SetCampRadius(rest);
                break;
            default:
                ReplyFail($"[RynthAi] Camp: '{parts[2]}' isn't a camp command. Usage: {CampUsage}");
                break;
        }
    }

    private void SetCampRadius(string value)
    {
        var s = _dashboard?.Settings;
        if (s == null) { ReplyFail("[RynthAi] Camp: settings not ready."); return; }
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double yd))
        { ReplyFail($"[RynthAi] Camp: empty radius is {s.CampEmptyRadiusYd:0} yd. /ra camp radius <yd> ({CampRadiusMin:0}-{CampRadiusMax:0}) to change it."); return; }
        float set = (float)Math.Clamp(yd, CampRadiusMin, CampRadiusMax);
        s.CampEmptyRadiusYd = set;
        ReplyOk($"[RynthAi] Camp: empty radius {set:0} yd (another player this close to a spot takes it){(set != yd ? $"; {yd:0} is outside {CampRadiusMin:0}-{CampRadiusMax:0}" : "")}.");
    }

    internal const float CampRadiusMin = 3f, CampRadiusMax = 60f;

    private IEnumerable<string> CampStatusLines()
    {
        var v = _campView;
        yield return $"[RynthAi] Camp: {(_camp.Active ? "on" : "off")}. {_camp.Status}" + (_camp.Detail.Length > 0 ? " " + _camp.Detail : "");
        if (v == null || !v.InDungeon) { yield return "[RynthAi] Camp: not in a dungeon (spots are kept per server and dungeon)."; yield break; }
        var s = _dashboard?.Settings;
        if (s != null)
            yield return $"[RynthAi] Camp settings: empty radius {s.CampEmptyRadiusYd:0} yd, fight radius {(s.CampFightRadiusYd > 0 ? s.CampFightRadiusYd.ToString("0", CultureInfo.InvariantCulture) + " yd" : "Monster Range")}, loot reach {s.CampLootReachYd:0} yd, fellows {(s.CampFellowsCount ? "count" : "share a spot")}.";
        yield return $"[RynthAi] Camp: dungeon 0x{v.Landblock:X4}, {v.Rows.Count} spot(s), {v.SpawnPoints} spawn point(s) seen {v.Sightings} time(s).";
        foreach (var r in v.Rows)
            yield return $"[RynthAi]   {r.Label}: {(r.Players > 0 ? $"taken ({r.Players} player{(r.Players == 1 ? "" : "s")})" : "free")}, {r.Distance:0} yd{(r.Chosen ? ", chosen" : "")}{(r.Unreachable ? ", can't walk there" : "")}.";
    }

    private void PublishCampView(bool inDungeon, CampPoint me)
    {
        var s = _dashboard?.Settings;
        if (!inDungeon || s == null || _campData == null)
        {
            _campView = new CampView(false, 0, _camp.Active, _camp.State.ToString(), _camp.Status, _camp.Detail,
                Array.Empty<CampSpotRow>(), 0, 0, "", false);
            return;
        }
        var players = CampOtherPlayers(_campLandblock, s);
        var rows = new List<CampSpotRow>(_campSpots.Count);
        foreach (var sp in _campSpots)
            rows.Add(new CampSpotRow(sp.Id, sp.Key, sp.Label, sp.Kind == CampSpotKind.Marked,
                CampPlanner.PlayersNear(sp.Stand, players, s.CampEmptyRadiusYd), sp.Stand.DistanceTo(me),
                _camp.Target?.Key == sp.Key, _camp.Unreachable.Contains(sp.Key), sp.StandNote));
        int sightings = 0;
        foreach (var sp in _campData.Spawns) sightings += sp.Sightings;
        _campView = new CampView(true, _campLandblock, _camp.Active, _camp.State.ToString(), _camp.Status, _camp.Detail,
            rows, _campData.Spawns.Count, sightings, CampSpotFile.PathFor(_campWorld, _campLandblock), _campBuiltWithMap);
    }
}

/// <summary>DungeonGeometry as Camp's floor (stand points, sight lines).</summary>
internal sealed class DungeonCampFloor : ICampFloor
{
    private readonly DungeonGeometry _g;
    public DungeonCampFloor(DungeonGeometry g) => _g = g;
    public bool OnWalkableFloor(double x, double y, double z) => _g.OnWalkableFloor(x, y, z);
    public double Clearance(double x, double y, double z, double maxR) => _g.ClearanceMemo(x, y, z, maxR);
    public bool SightClear(double x0, double y0, double z0, double x1, double y1, double z1) => _g.SightClear(x0, y0, z0, x1, y1, z1);
}
