// DungeonPathfinder, the patrol on the floor map (2026-12-15).
//
// What to look at is planned as before (the coverage setting, dead ends left out, the sweep's stops and its tour, or every
// doorway once); where the walk goes is the floor map's (DungeonFloorMap): the cells that can be walked to from where the
// character stands, which of them really join, and the walk between one stop and the next, down the middle of corridors and
// wide round corners, up and down whatever floor there is. Portals, lava, openings it couldn't get through are kept out of
// the same walk. So a point is always on floor the character gets to, and the leg to the next one can always be walked.

using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

internal static partial class DungeonPathfinder
{
    /// <summary>Off: the patrol is laid on the cells and their openings as before (tests compare).</summary>
    internal static bool FloorPatrolEnabled = true;

    // A point with less room than this round it is gone to exactly (NavPoint.Doorway: no corner cut there).
    private const double TightClear = 1.2;

    /// <summary>The floor reached from the character: the map, what is kept out of, and the cells on it.</summary>
    private sealed class FloorWalk
    {
        public DungeonFloorMap Map = null!;
        public DungeonFloorMap.Avoid Avoid = null!;
        public int Start;
        public Dictionary<uint, DungeonFloorMap.CellFloor> Cells = null!;
        public Dictionary<uint, DungeonNavNode> Graph = null!;   // the cells that can be walked to, joined where the floor joins them
        public double Wall;
    }

    // Where the character stands on the map, and what is kept out of.
    private static FloorWalk? WalkStart(Dictionary<uint, DungeonNavNode> graph, uint startCell, IReadOnlySet<uint>? hazards,
                                        DungeonGeometry geo, double wall, IReadOnlyList<PatrolPortal>? portals, (double X, double Y, double Z)? startAt)
    {
        var map = geo.FloorMap;
        if (map == null) return null;
        var avoid = new DungeonFloorMap.Avoid { Cells = hazards is { Count: > 0 } ? hazards : null, Openings = OpeningsClosedIn(graph) };
        if (portals != null) foreach (var p in portals) avoid.Circles.Add((p.X, p.Y, p.Z, p.Radius > 0 && double.IsFinite(p.Radius) ? p.Radius : PortalKeepOutDefault));
        int start = -1;
        if (startAt is { } s) start = map.Stand(s.X, s.Y, s.Z, 3.0, 2.0);
        if (start < 0 && geo.TryCellFloorCentre(startCell, out double x, out double y, out double z)) start = map.Stand(x, y, z, 4.0, 3.0);
        if (start < 0 && graph.TryGetValue(startCell, out var sn)) start = map.Stand(DungeonGeometry.NavToWorld(sn.EW), DungeonGeometry.NavToWorld(sn.NS), sn.Z, 5.0, 4.0);
        return start < 0 ? null : new FloorWalk { Map = map, Avoid = avoid, Start = start, Wall = wall };
    }

    private static FloorWalk? WalkFrom(Dictionary<uint, DungeonNavNode> graph, uint startCell, IReadOnlySet<uint>? hazards,
                                       DungeonGeometry geo, double wall, IReadOnlyList<PatrolPortal>? portals, (double X, double Y, double Z)? startAt)
    {
        var w = WalkStart(graph, startCell, hazards, geo, wall, portals, startAt);
        if (w == null) return null;
        var (cells, joins) = w.Map.CellsOf(w.Map.Reach(w.Start, w.Avoid), w.Avoid);
        var g = new Dictionary<uint, DungeonNavNode>(cells.Count);
        foreach (uint c in cells.Keys)
        {
            if (!graph.TryGetValue(c, out var n)) continue;
            g[c] = new DungeonNavNode { CellId = c, NS = n.NS, EW = n.EW, Z = n.Z, Visible = n.Visible, OnFloor = true };
        }
        foreach (var (c, to) in joins)
            if (g.TryGetValue(c, out var n))
                foreach (uint b in to) if (g.ContainsKey(b)) n.Neighbors.Add(b);
        (w.Cells, w.Graph) = (cells, g);
        return w;
    }

    // The openings this graph has closed that the dungeon's own has (a locked door, something it couldn't get through).
    private static HashSet<ulong>? OpeningsClosedIn(Dictionary<uint, DungeonNavNode> graph)
    {
        var whole = _cachedGraph;
        if (whole == null || ReferenceEquals(whole, graph)) return null;
        HashSet<ulong>? closed = null;
        foreach (var n in whole.Values)
        {
            if (!graph.TryGetValue(n.CellId, out var now) || now.Neighbors.Count == n.Neighbors.Count) continue;
            foreach (uint nb in n.Neighbors)
                if (!now.Neighbors.Contains(nb)) (closed ??= new HashSet<ulong>()).Add(DungeonFloorMap.PairKey(n.CellId, nb));
        }
        return closed;
    }

    /// <summary>The patrol laid on the floor map; null when there is no map or the floor it stands on leads nowhere on it (the caller
    /// lays it on the cells then: 0x02AB's start room is left by a gap the size of a body, too fine for the map).</summary>
    private static NavRouteParser? BuildFloorPatrol(Dictionary<uint, DungeonNavNode> graph, uint startCell, IReadOnlySet<uint>? hazards,
                                                    DungeonGeometry geo, DungeonPatrolOptions o, IReadOnlyList<PatrolPortal>? portals,
                                                    (double X, double Y, double Z)? startAt)
    {
        if (!FloorPatrolEnabled) return null;
        var w = WalkFrom(graph, startCell, hazards, geo, o.WallClearance, portals, startAt);
        if (w == null || w.Cells.Count < 2) return null;
        uint at = w.Map.CellOf(w.Start);
        if (!w.Graph.ContainsKey(at)) return null;
        var route = new NavRouteParser { RouteType = NavRouteType.Circular };

        // Dead ends are judged from the part of the dungeon that goes round, not from where the character happens to stand:
        // arriving in a closet doesn't make the closet part of every lap.
        uint root = LapRoot(w.Graph, at);
        var rooms = BuildRooms(w.Graph, geo, null);
        var mainRoute = GetMainRouteNodes(w.Graph, root, null, o, rooms);

        List<int>? visits = o.Coverage == PatrolCoverage.Sweep ? SweepVisits(w, root, mainRoute, geo, o) : null;
        visits ??= DoorwayVisits(w, root, mainRoute, rooms, o);
        visits ??= SweepVisits(w, root, mainRoute, geo, o with { SightMeters = 1 });   // one hall, all in sight: round its cells
        if (visits == null || visits.Count < 2) return route;

        LayOnFloor(w, visits, route.Points);
        if (route.Points.Count < 2) { route.Points.Clear(); return route; }
        StartNearest(w, route.Points);
        if (PointLog != null)
            MainRouteNote = $"floor map: {w.Map.Count} spots, {w.Cells.Count} of {graph.Count} cells can be walked to; " + MainRouteNote + $"; {visits.Count} stops";
        if (portals is { Count: > 0 })
        {
            var reports = new List<PortalAvoidance>();
            foreach (var p in portals) reports.Add(new PortalAvoidance { Portal = p, Laid = 1, Nearest = NearestApproach(route.Points, closed: true, p) });
            LastPortalAvoidance = reports;
        }
        return route;
    }

    // A cell of the part that goes round (a loop or between two junctions), the nearest to the start; the start when nothing does.
    private static uint LapRoot(Dictionary<uint, DungeonNavNode> g, uint start)
    {
        var (_, core) = ReachableAndCore(g, start, null);
        var seen = new HashSet<uint> { start };
        var queue = new Queue<uint>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            uint c = queue.Dequeue();
            int inCore = 0;
            foreach (uint nb in g[c].Neighbors) if (core.Contains(nb)) inCore++;
            if (core.Contains(c) && inCore >= 2) return c;
            foreach (uint nb in g[c].Neighbors) if (seen.Add(nb)) queue.Enqueue(nb);
        }
        return start;
    }

    // The sweep's stops in the order of its tour, each the best spot to stand in its cell.
    private static List<int>? SweepVisits(FloorWalk w, uint start, HashSet<uint> mainRoute, DungeonGeometry geo, DungeonPatrolOptions o)
    {
        var pos = new Dictionary<uint, (double X, double Y, double Z)>();
        foreach (uint c in mainRoute) if (w.Cells.TryGetValue(c, out var f)) pos[c] = w.Map.At(f.Spot);
        if (pos.Count < 2 || !pos.ContainsKey(start)) return null;
        var tour = SweepTour(w.Graph, pos, start, geo, o.SightMeters, withStart: false);
        if (tour == null) return null;
        var visits = new List<int>(tour.Count);
        foreach (uint c in tour) visits.Add(w.Cells[c].Spot);
        return visits;
    }

    // Every doorway between rooms once (the other coverages): the cells of BuildRoomPatrol's walk, a big room's middle once.
    private static List<int>? DoorwayVisits(FloorWalk w, uint start, HashSet<uint> mainRoute, DungeonRooms rooms, DungeonPatrolOptions o)
    {
        var walk = RoomWalk(w.Graph, start, mainRoute, null, rooms);
        if (walk == null) return null;
        var visits = new List<int>();
        var looked = new HashSet<int>();
        foreach (var e in walk)
        {
            if (w.Cells.TryGetValue(e.To, out var f)) visits.Add(f.Spot);
            if (!looked.Add(e.Room) || RoomSpreadMeters(w.Graph, rooms.Cells[e.Room]) < o.LookInRoomMeters) continue;
            // the cell nearest the room's middle
            double sx = 0, sy = 0; int n = 0;
            foreach (uint c in rooms.Cells[e.Room]) if (w.Cells.TryGetValue(c, out var cf)) { var p = w.Map.At(cf.Spot); sx += p.X; sy += p.Y; n++; }
            int mid = -1; double best = double.MaxValue;
            foreach (uint c in rooms.Cells[e.Room])
                if (w.Cells.TryGetValue(c, out var cf)) { var p = w.Map.At(cf.Spot); double d = Sq(p.X - sx / n) + Sq(p.Y - sy / n); if (d < best) { best = d; mid = cf.Spot; } }
            if (mid >= 0) visits.Add(mid);
        }
        return visits.Count >= 2 ? visits : null;
    }

    /// <summary>A floor's height as a route point carries it. Exactly 0 there means "not recorded" and is read as the character's
    /// own level, and 0 is the main floor of a great many dungeons: from a landing 6 m over it the nav went for the landing.
    /// So that floor is written a centimetre up.</summary>
    internal static double RouteZ(double z) => Math.Abs(z) < 0.01 ? 0.01 : z;

    /// <summary>The walk over the floor map from one spot to another (world metres), its corners only (neither end); null when there
    /// is no map or no way on it. What <paramref name="graph"/> has closed, lava and the portals' circles are kept out of.</summary>
    internal static List<NavPoint>? FloorWay(Dictionary<uint, DungeonNavNode> graph, uint startCell, IReadOnlySet<uint>? hazards, DungeonGeometry? geo, double wall,
                                             IReadOnlyList<PatrolPortal>? portals, (double X, double Y, double Z) from, (double X, double Y, double Z) to)
    {
        if (!FloorPatrolEnabled || geo == null) return null;
        var w = WalkStart(graph, startCell, hazards, geo, wall, portals, from);
        int goal = w == null ? -1 : w.Map.Stand(to.X, to.Y, to.Z, 2.0, 1.5);
        if (w == null || goal < 0 || w.Map.Path(w.Start, goal, wall, w.Avoid) is not { } path) return null;
        var pts = new List<NavPoint>();
        var pulled = w.Map.Pull(path, wall, w.Avoid);
        for (int k = 1; k < pulled.Count - 1; k++) pts.Add(FloorPoint(w.Map, pulled[k]));
        return pts;
    }

    private static NavPoint FloorPoint(DungeonFloorMap map, int spot)
    {
        var p = map.At(spot);
        return WorldPoint(p.X, p.Y, RouteZ(p.Z), map.ClearOf(spot) < TightClear);
    }

    // The walk from stop to stop, round to the first again.
    private static void LayOnFloor(FloorWalk w, List<int> visits, List<NavPoint> pts)
    {
        for (int i = 0; i < visits.Count; i++)
        {
            int a = visits[i], b = visits[(i + 1) % visits.Count];
            if (a == b) continue;
            var path = w.Map.Path(a, b, w.Wall, w.Avoid);
            if (path == null)   // no way there after all: that stop is left out, the walk goes on to the next
            {
                if (visits.Count > 2 && i + 1 < visits.Count) visits.RemoveAt(i-- + 1);
                continue;
            }
            var pulled = w.Map.Pull(path, w.Wall, w.Avoid);
            for (int k = 0; k < pulled.Count - 1; k++)   // the last one is the next leg's first
            {
                Append(pts, Note(Tag(FloorPoint(w.Map, pulled[k]), k == 0 ? "stop" : "floor-walk"), w.Map.CellOf(pulled[k])));
            }
        }
        DropCollinear(pts, closed: true);
    }

    // The lap starts at the point nearest the character on foot.
    private static void StartNearest(FloorWalk w, List<NavPoint> pts)
    {
        int best = 0; double least = double.MaxValue;
        var s = w.Map.At(w.Start);
        var order = new List<int>();
        for (int i = 0; i < pts.Count; i++) order.Add(i);
        double Flat(int i) => Math.Sqrt(Sq(X(pts[i]) - s.X) + Sq(Y(pts[i]) - s.Y)) + Math.Abs(pts[i].Z * 240.0 - s.Z) * 2;
        order.Sort((a, b) => Flat(a).CompareTo(Flat(b)));
        for (int n = 0; n < Math.Min(6, order.Count); n++)
        {
            var p = pts[order[n]];
            int to = w.Map.Stand(X(p), Y(p), p.Z * 240.0, 1.0, 0.5);
            var path = w.Map.Path(w.Start, to, 1.0, w.Avoid);
            if (path == null || path.Count >= least) continue;
            least = path.Count; best = order[n];
        }
        if (best == 0) return;
        var head = pts.GetRange(0, best);
        pts.RemoveRange(0, best);
        pts.AddRange(head);
    }
}
