using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// The Dungeon Patrol keeps out of portals (2026-10-23). A portal fires when the character touches
/// it, and the patrol walked into one: in Tiny Hive (0x0289, coverage Everything) waypoint 1 sat on
/// the Surface Portal at the back of a nook two cells north of the start, and a client that began
/// its lap there was teleported out. Here: the portals the client knows in the dungeon (live
/// objects, PatrolPortalsIn) go to the patrol builder (DungeonPathfinder.Portals.cs) as circles to
/// keep out of; a character standing in one walks out first; a portal that comes into view after
/// the build rebuilds the patrol, as a new hazard does (TickDunPatrolHazardReroute). One log line per
/// portal says what was done about it.
/// </summary>
public sealed partial class RynthAiPlugin
{
    private const uint PatrolItemTypePortal = 0x00010000;
    /// <summary>A running patrol looks for portals it doesn't know this often.</summary>
    private const long PatrolPortalCheckMs = 1000;

    /// <summary>The portals the running patrol was built round.</summary>
    private readonly HashSet<uint> _dunPatrolPortalIds = new();
    private long _dunPatrolPortalCheckAt;

    /// <summary>The keep-out radius for the current nav settings: the touch distance plus the corner a
    /// point's reach (FollowNavMin) or the corner rounding (NavLookaheadYards) can cut.</summary>
    private double PatrolPortalRadius()
    {
        var s = _dashboard?.Settings;
        double reach = Math.Max(LegacyUiSettings.FollowNavMinLowest, s?.FollowNavMin ?? 1.5f);
        double cut = Math.Max(reach, NavigationEngine.CornerLookaheadYards(s?.NavLookaheadYards ?? 4.0f, reach));
        return DungeonPathfinder.PortalKeepOutRadius(cut);
    }

    // ── Portals out of sight are still there (2026-11-29) ─────────────────────
    // Lugian Excavations (0x02E7) has two Drift Network portals ~500 m apart. The client is sent a dungeon's objects in
    // sight and forgets them 25 s after they're out of it, so the patrol, laid round the portals the client knew, came round
    // to one, saw it "come into view", laid itself again round it alone (the other forgotten by then), and on the far side
    // the other one "came into view" in turn: laid again every 6-14 minutes all session (47 and 67 points by turns), each
    // time starting over across the dungeon. The portals seen in the dungeon are remembered until the character leaves it;
    // one the client hasn't got for 5 s while the character sees its cell is gone (a summoned one) and forgotten.

    /// <summary>A remembered portal whose cell the character sees, this close (flat), that the client hasn't got ...</summary>
    private const double PatrolPortalGoneMeters = 60.0;
    /// <summary>... for this long (the server's create can lag a step into sight) is gone.</summary>
    private const long PatrolPortalGoneMs = 5000;

    /// <summary>The portals seen in dungeon <see cref="_seenPortalsLb"/>, by id: where they stand.</summary>
    private readonly Dictionary<uint, PatrolPortal> _seenPortals = new();
    private readonly Dictionary<uint, long> _portalMissingSince = new();
    private uint _seenPortalsLb = uint.MaxValue;
    /// <summary>The clock the gone test reads (ms; tests set it).</summary>
    internal static Func<long> PortalClock = static () => Environment.TickCount64;

    /// <summary>
    /// Every portal in dungeon landblock <paramref name="landblock"/> the client knows (static and
    /// summoned: object class Portal, or an unclassified object whose item type says portal), with
    /// its world position and cell, and those seen there before that are out of sight now, sorted by id.
    /// </summary>
    private List<PatrolPortal> PatrolPortalsIn(uint landblock)
    {
        var list = new List<PatrolPortal>();
        if (_objectCache == null || !Host.HasGetObjectPosition) return list;
        if (_seenPortalsLb != landblock) { _seenPortals.Clear(); _portalMissingSince.Clear(); _seenPortalsLb = landblock; }
        double radius = PatrolPortalRadius();
        var live = new HashSet<uint>();
        foreach (var wo in _objectCache.GetLandscapeObjects())
        {
            uint uid = unchecked((uint)wo.Id);
            bool portal = wo.ObjectClass == AcObjectClass.Portal
                || (wo.ObjectClass == AcObjectClass.Unknown && Host.TryGetItemType(uid, out uint type) && (type & PatrolItemTypePortal) != 0);
            if (!portal) continue;
            if (!Host.TryGetObjectPosition(uid, out uint cell, out float x, out float y, out float z) || cell == 0) continue;
            if ((cell >> 16) != landblock || (cell & 0xFFFF) < 0x0100) continue;
            var p = new PatrolPortal
            {
                Id = uid, Name = wo.Name ?? "", Cell = cell,
                X = ((cell >> 24) & 0xFF) * 192.0 + x, Y = ((cell >> 16) & 0xFF) * 192.0 + y, Z = z,
                Radius = radius,
            };
            list.Add(p);
            live.Add(uid);
            _seenPortals[uid] = new PatrolPortal { Id = p.Id, Name = p.Name, Cell = p.Cell, X = p.X, Y = p.Y, Z = p.Z };
        }

        foreach (uint id in live) _portalMissingSince.Remove(id);
        if (_seenPortals.Count > live.Count)
        {
            long now = PortalClock();
            List<uint>? gone = null;
            foreach (var (id, s) in _seenPortals)
            {
                if (live.Contains(id)) continue;
                if (PortalShouldBeKnown(landblock, s))
                {
                    if (!_portalMissingSince.TryGetValue(id, out long since)) _portalMissingSince[id] = since = now;
                    if (now - since >= PatrolPortalGoneMs) { (gone ??= new List<uint>()).Add(id); continue; }
                }
                else _portalMissingSince.Remove(id);
                // A fresh copy each time: the patrol build fills in a portal's cell and radius.
                list.Add(new PatrolPortal { Id = s.Id, Name = s.Name, Cell = s.Cell, X = s.X, Y = s.Y, Z = s.Z, Radius = radius });
            }
            if (gone != null)
                foreach (uint id in gone)
                {
                    var s = _seenPortals[id];
                    _seenPortals.Remove(id);
                    _portalMissingSince.Remove(id);
                    Host.Log($"[RynthAi] Dungeon portals: 0x{id:X8} '{s.Name}' at ({s.X:F1},{s.Y:F1},{s.Z:F1}) isn't there any more (its cell is in sight): forgotten");
                }
        }
        list.Sort((a, b) => a.Id.CompareTo(b.Id));
        return list;
    }

    /// <summary>
    /// The client would have portal <paramref name="s"/> if it were there: the character stands in its cell or in one that
    /// sees it (cell.dat's visible cells: what the server sends, ACE ObjectMaint), within PatrolPortalGoneMeters (flat).
    /// False where that can't be told (no map, no visible-cell lists, out of the dungeon).
    /// </summary>
    private bool PortalShouldBeKnown(uint landblock, PatrolPortal s)
    {
        if (s.Cell == 0 || !Host.HasGetPlayerPose
            || !Host.TryGetPlayerPose(out uint pc, out float plx, out float ply, out _, out _, out _, out _, out _)
            || (pc >> 16) != landblock || (pc & 0xFFFF) < 0x0100)
            return false;
        double dx = s.X - (((pc >> 24) & 0xFF) * 192.0 + plx), dy = s.Y - (((pc >> 16) & 0xFF) * 192.0 + ply);
        if (dx * dx + dy * dy > PatrolPortalGoneMeters * PatrolPortalGoneMeters) return false;
        if (pc == s.Cell) return true;
        Dictionary<uint, DungeonNavNode>? graph;
        try
        {
            var map = DungeonMapOverride?.Invoke(landblock);
            var cellDat = DungeonMapOverride == null ? _raycast?.GeometryLoader.CellDat : null;
            graph = map?.Graph ?? (cellDat is { IsLoaded: true } ? DungeonPathfinder.GetGraph(landblock, cellDat) : null);
        }
        catch { return false; }
        return graph != null && graph.TryGetValue(pc, out var n) && n.Visible != null && Array.IndexOf(n.Visible, s.Cell) >= 0;
    }

    /// <summary>
    /// The portals within NavigationEngine.EscapePortalRangeMeters of the character, indoors or out
    /// (world x east, y north, z), for the navigation engine's stuck escapes: a burst must not run into
    /// one (2026-11-15, DreamWeave Thread 0x00B5: out through the Thread Exit, twice). Asked only when
    /// an escape is about to run.
    /// </summary>
    private IReadOnlyList<(double X, double Y, double Z)> EscapePortalsNear()
    {
        var list = new List<(double X, double Y, double Z)>();
        if (_objectCache == null || !Host.HasGetObjectPosition || !Host.HasGetPlayerPose) return list;
        if (!Host.TryGetPlayerPose(out uint pc, out float px, out float py, out float pz, out _, out _, out _, out _) || pc == 0) return list;
        double wx = ((pc >> 24) & 0xFF) * 192.0 + px, wy = ((pc >> 16) & 0xFF) * 192.0 + py;
        double range = NavigationEngine.EscapePortalRangeMeters;
        foreach (var wo in _objectCache.GetLandscapeObjects())
        {
            uint uid = unchecked((uint)wo.Id);
            bool portal = wo.ObjectClass == AcObjectClass.Portal
                || (wo.ObjectClass == AcObjectClass.Unknown && Host.TryGetItemType(uid, out uint type) && (type & PatrolItemTypePortal) != 0);
            if (!portal) continue;
            if (!Host.TryGetObjectPosition(uid, out uint cell, out float x, out float y, out float z) || cell == 0) continue;
            double ox = ((cell >> 24) & 0xFF) * 192.0 + x, oy = ((cell >> 16) & 0xFF) * 192.0 + y;
            if (Math.Abs(ox - wx) > range || Math.Abs(oy - wy) > range) continue;
            list.Add((ox, oy, z));
        }
        return list;
    }

    /// <summary>
    /// The running patrol's dungeon has a portal it wasn't built round (one that arrived after the
    /// build: a dungeon's objects stream in after portal space, a summoned portal). Checked every
    /// PatrolPortalCheckMs.
    /// </summary>
    private bool PatrolPortalAppeared()
    {
        long now = Environment.TickCount64;
        if (now < _dunPatrolPortalCheckAt) return false;
        _dunPatrolPortalCheckAt = now + PatrolPortalCheckMs;
        foreach (var p in PatrolPortalsIn(_dunPatrolLandblock))
        {
            if (_dunPatrolPortalIds.Contains(p.Id)) continue;
            if (PatrolKeepsClearOf(p))   // the lap as it is: no new one, which may go round the other way from here (Tusker Cave, 2026-12-15)
            {
                _dunPatrolPortalIds.Add(p.Id);
                Host.Log($"[RynthAi] DunNav-Patrol: portal 0x{p.Id:X8} '{p.Name}' came into view; the lap keeps clear of it already");
                continue;
            }
            Host.Log($"[RynthAi] DunNav-Patrol: portal 0x{p.Id:X8} '{p.Name}' came into view at ({p.X:F1},{p.Y:F1},{p.Z:F1}) cell {p.Cell:X8}: rebuilding round it");
            return true;
        }
        return false;
    }

    /// <summary>Notes the portals a patrol was built round (so only a new one rebuilds it).</summary>
    private void MarkPatrolPortals(List<PatrolPortal> portals)
    {
        _dunPatrolPortalIds.Clear();
        foreach (var p in portals) _dunPatrolPortalIds.Add(p.Id);
        _dunPatrolPortalCheckAt = Environment.TickCount64 + PatrolPortalCheckMs;
    }

    /// <summary>
    /// Leads the character from where it stands (or from <paramref name="walkOut"/>, the spot it
    /// walks to out of a portal's circle) to the route's first point <paramref name="startIdx"/>
    /// without passing a portal: the walk-out spot and any corners round a circle in the way go in
    /// front of it, the legs joining them to the rest of the loop are kept out too. Returns the
    /// index to start at.
    /// </summary>
    private int LeadPatrolPastPortals(NavRouteParser route, Dictionary<uint, DungeonNavNode> graph, DungeonGeometry? geometry,
                                      List<PatrolPortal> portals, List<PortalAvoidance>? report, NavPoint? walkOut,
                                      double playerWX, double playerWY, double playerWZ, int startIdx, double wall,
                                      bool loop = true)
    {
        if (portals.Count == 0 || route.Points.Count == 0) return startIdx;
        if (report != null)
            foreach (var r in report)
                if (DungeonPathfinder.InsidePortal(r.Portal, playerWX, playerWY, playerWZ)) r.StartInside = true;
        startIdx = Math.Clamp(startIdx, 0, route.Points.Count - 1);
        var from = walkOut ?? new NavPoint
        {
            Type = NavPointType.Point,
            EW = DungeonGeometry.WorldToNav(playerWX), NS = DungeonGeometry.WorldToNav(playerWY), Z = playerWZ / 240.0,
        };
        var corners = DungeonPathfinder.PortalLeadIn(graph, geometry, portals, from, route.Points[startIdx], wall, report);
        var way = new List<NavPoint> { from };
        way.AddRange(corners);
        way.Add(route.Points[startIdx]);
        bool clear = true;
        for (int i = 0; i + 1 < way.Count && clear; i++) clear = DungeonPathfinder.PortalLegClear(null, portals, way[i], way[i + 1]);
        if (!clear)
        {
            // No way round to that one: the nearest waypoint the walk to keeps out (and is walkable).
            int best = -1;
            double bestD = double.MaxValue;
            for (int i = 0; i < route.Points.Count; i++)
            {
                var q = route.Points[i];
                double d = Math.Sqrt((q.NS - from.NS) * (q.NS - from.NS) + (q.EW - from.EW) * (q.EW - from.EW)) * 240.0;
                if (d < bestD && DungeonPathfinder.PortalLegClear(geometry, portals, from, q)) { bestD = d; best = i; }
            }
            if (best >= 0) { startIdx = best; corners.Clear(); }
            Host.Log(best >= 0
                ? $"[RynthAi] DunNav-Patrol: no way round a portal to the first waypoint in sight; starting at waypoint {best} instead"
                : "[RynthAi] DunNav-Patrol: no way to the patrol from here that keeps out of the portal(s)");
        }
        var lead = new List<NavPoint>();
        if (walkOut != null) lead.Add(walkOut);
        lead.AddRange(corners);
        if (lead.Count == 0) return startIdx;
        route.Points.InsertRange(startIdx, lead);
        DungeonPathfinder.KeepOutOfPortals(route.Points, closed: loop, graph, geometry, portals, report, wall);
        for (int i = 0; i < route.Points.Count; i++)
            if (ReferenceEquals(route.Points[i], lead[0])) return i;
        return Math.Min(startIdx, route.Points.Count - 1);
    }

    /// <summary>One log line per portal the patrol was built round.</summary>
    private void LogPatrolPortals(List<PortalAvoidance>? report, List<PatrolPortal> portals, NavRouteParser route)
    {
        if (portals.Count == 0) return;
        try
        {
            if (report == null)
            {
                Host.Log($"[RynthAi] DunNav-Patrol: {portals.Count} portal(s) known, none reached by the patrol's dungeon");
                return;
            }
            foreach (var r in report)
            {
                r.Nearest = DungeonPathfinder.NearestApproach(route.Points, closed: true, r.Portal);
                Host.Log("[RynthAi] DunNav-Patrol " + r.Describe());
            }
        }
        catch (Exception ex)
        {
            Host.Log($"[RynthAi] DunNav-Patrol portal log failed: {ex.Message}");
        }
    }
}
