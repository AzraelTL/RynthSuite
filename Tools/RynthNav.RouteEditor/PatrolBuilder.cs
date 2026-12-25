using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using GeometryLoader = RynthCore.Plugin.RynthAi.Raycasting.GeometryLoader;
using Vector3 = System.Numerics.Vector3;

namespace RynthNav.RouteEditor;

internal sealed class PatrolResult
{
    public List<NavPoint> Points = new();
    public string Error = "";
    public List<string> Notes = new();
    public bool Ok => Error.Length == 0;
}

/// <summary>
/// The Dungeon Patrol RynthAi lays in game (/ra dunnav-patrol, /ra dunpatrol-save), built offline
/// for the loaded dungeon with RynthAi's own sources: the lap only, starting nearest the chosen
/// spot. What only a live client knows is missing: portals are taken from the Atlas (placed at
/// their cell's middle), and doors, creatures and server objects aren't seen.
/// </summary>
internal sealed class PatrolBuilder : IDisposable
{
    private GeometryLoader? _geo;
    private string _folder = "";
    private readonly object _gate = new();

    public PatrolResult Build(string datFolder, Scene scene, Vector3? start, DungeonPatrolOptions options, bool avoidPortals)
    {
        // The pathfinder keeps its notes in statics: one build at a time.
        lock (_gate)
        {
            try { return BuildLocked(datFolder, scene, start, options.Clamped(), avoidPortals); }
            catch (Exception ex)
            {
                Program.Log($"patrol {scene.Landblock:X4}: {ex}");
                return new PatrolResult { Error = $"The patrol couldn't be built: {ex.Message}" };
            }
        }
    }

    private PatrolResult BuildLocked(string datFolder, Scene scene, Vector3? from, DungeonPatrolOptions options, bool avoidPortals)
    {
        var result = new PatrolResult();
        if (scene.Kind != SceneKind.Dungeon) { result.Error = "Patrol is for dungeons: load one first."; return result; }

        if (_geo == null || _folder != datFolder)
        {
            _geo?.Dispose();
            _geo = null;
            var loader = new GeometryLoader();
            if (!loader.Initialize(datFolder)) { result.Error = "Dungeon geometry didn't load: " + loader.StatusMessage; loader.Dispose(); return result; }
            _geo = loader;
            _folder = datFolder;
            // As the plugin wires it once its raycast is up: the objects the cells place (pillars, tables,
            // webs) are walls on the patrol's map and close the doorways they stand across.
            DungeonPathfinder.StaticMeshSource = lb => loader.GetDungeonStaticMeshes(lb);
        }

        uint lb = scene.Landblock;
        var graph = DungeonPathfinder.GetGraph(lb, _geo.CellDat);
        if (graph.Count == 0) { result.Error = $"Landblock {lb:X4} has no dungeon cells to walk."; return result; }

        // No spot given: a cell of the biggest joined part of the dungeon.
        Vector3 start = from ?? MainStart(scene, graph);

        // The cell under the start (the floor's own), else the nearest.
        double ns = NavMath.Ns(lb, start.Y), ew = NavMath.Ew(lb, start.X);
        uint startCell = scene.PickGround(start.X, start.Y, start.Z, -1).Cell;
        if (!graph.ContainsKey(startCell)) startCell = DungeonPathfinder.NearestCell(graph, ns, ew, start.Z);
        if (startCell == 0) { result.Error = "No dungeon cell near that spot."; return result; }

        // Hazards as in game: lava/acid floor textures and the pools RynthAi has recorded.
        var surface = DungeonHazardSurfaces.ComputeHazardCells(lb, _geo.DungeonLOS, _geo.PortalDat);
        var marked = DungeonHazardStore.Load(lb);
        var all = new HashSet<uint>(surface);
        all.UnionWith(marked);
        var hazards = DungeonPathfinder.PatrolHazards(all, surface, options.AvoidHazardFloors ? null : marked, options);
        if (options.AvoidHazardFloors && DungeonPathfinder.HazardFloorsShutIn(graph, startCell, hazards, surface, out _, out _))
        {
            hazards = DungeonPathfinder.PatrolHazards(all, surface, marked, options with { AvoidHazardFloors = false });
            result.Notes.Add("lava/acid floors are walked: avoiding them would shut the patrol in");
        }
        if (hazards is { Count: > 0 } && hazards.Contains(startCell))
        {
            uint safe = DungeonPathfinder.NearestSafeCell(graph, startCell, hazards, start.Z);
            if (safe != 0) startCell = safe;
        }
        if (hazards is { Count: > 0 }) result.Notes.Add($"{hazards.Count} hazard cell(s) kept out of");

        var geometry = DungeonPathfinder.GetGeometry(lb, _geo.CellDat, _geo.DungeonLOS);

        var portals = new List<PatrolPortal>();
        if (avoidPortals)
        {
            uint id = 1;
            foreach (var m in scene.Markers.Where(m => m.Type == "Portal"))
                portals.Add(new PatrolPortal { Id = id++, Name = m.Name, X = m.Pos.X + scene.OriginX, Y = m.Pos.Y + scene.OriginY, Z = m.Pos.Z });
        }

        (double X, double Y, double Z) startAt = (start.X + scene.OriginX, start.Y + scene.OriginY, start.Z);
        if (portals.Count > 0)
        {
            var walkOut = DungeonPathfinder.PortalWalkOut(geometry, portals, startAt.X, startAt.Y, startAt.Z, options.WallClearance, graph: graph, startCell: startCell);
            if (walkOut != null)
            {
                startAt = (DungeonGeometry.NavToWorld(walkOut.EW), DungeonGeometry.NavToWorld(walkOut.NS), walkOut.Z * NavMath.ZScale);
                uint outCell = DungeonPathfinder.CellAt(graph, geometry, walkOut);
                if (graph.ContainsKey(outCell) && (hazards == null || !hazards.Contains(outCell))) startCell = outCell;
            }
        }

        var route = DungeonPathfinder.BuildPatrolRoute(graph, startCell, hazards, geometry, options, portals, startAt);
        if (route.Points.Count == 0) { result.Error = "No walkable patrol from that spot (a one-cell room, or shut in by hazards or portals)."; return result; }
        if (portals.Count > 0) result.Notes.Add($"kept clear of {portals.Count} Atlas portal(s), placed at their cell's middle");
        if (geometry == null || geometry.DoorwayCount == 0) result.Notes.Add("no doorway geometry here: a cell-centre walk");

        result.Points = StartNearest(scene, route.Points, new Vector3((float)(startAt.X - scene.OriginX), (float)(startAt.Y - scene.OriginY), (float)startAt.Z));
        return result;
    }

    /// <summary>The floor of the lowest-numbered cell in the largest set of joined cells (side rooms
    /// behind portals are sets of their own).</summary>
    private static Vector3 MainStart(Scene scene, Dictionary<uint, DungeonNavNode> graph)
    {
        var seen = new HashSet<uint>();
        var best = new List<uint>();
        foreach (uint id in graph.Keys.OrderBy(k => k))
        {
            if (!seen.Add(id)) continue;
            var part = new List<uint> { id };
            for (int i = 0; i < part.Count; i++)
                foreach (uint nb in graph[part[i]].Neighbors)
                    if (graph.ContainsKey(nb) && seen.Add(nb)) part.Add(nb);
            if (part.Count > best.Count) best = part;
        }
        var node = graph[best.Min()];
        var v = new Vector3((float)NavMath.X(scene.Landblock, node.EW), (float)NavMath.Y(scene.Landblock, node.NS), (float)node.Z);
        var ground = scene.PickGround(v.X, v.Y, v.Z, -1);
        if (ground.OnFloor) v.Z = ground.Z;
        return v;
    }

    /// <summary>The lap turned so that it begins at the point nearest the start: one in clear reach on
    /// the same level when there is one.</summary>
    private static List<NavPoint> StartNearest(Scene scene, List<NavPoint> lap, Vector3 start)
    {
        var order = Enumerable.Range(0, lap.Count)
            .Select(i => (i, v: NavMath.Local(scene.Landblock, lap[i])))
            .OrderBy(t => Vector3.Distance(t.v, start) + MathF.Abs(t.v.Z - start.Z) * 4)
            .ToList();
        int first = order[0].i;
        foreach (var (i, v) in order.Take(8))
            if (MathF.Abs(v.Z - start.Z) < 3 && !RouteCheck.Blocked(scene, start, v, out _, out _)) { first = i; break; }
        return first == 0 ? lap : lap.GetRange(first, lap.Count - first).Concat(lap.GetRange(0, first)).ToList();
    }

    /// <summary>
    /// Pause and chat steps of the route being replaced, put into the new lap after the point
    /// nearest where each stood (they happen in place, so they take that point's position).
    /// Returns how many.
    /// </summary>
    public static int CarrySteps(uint lb, IReadOnlyList<NavPoint> old, List<NavPoint> lap)
    {
        if (lap.Count == 0) return 0;
        var after = new Dictionary<int, List<NavPoint>>();
        int n = 0;
        foreach (var step in old)
        {
            if (step.Type is not (NavPointType.Pause or NavPointType.Chat)) continue;
            var v = NavMath.Local(lb, step);
            int best = 0; float bestD = float.MaxValue;
            for (int i = 0; i < lap.Count; i++)
            {
                var w = NavMath.Local(lb, lap[i]);
                float d = Vector3.Distance(w, v) + MathF.Abs(w.Z - v.Z) * 4;
                if (d < bestD) { bestD = d; best = i; }
            }
            if (!after.TryGetValue(best, out var list)) after[best] = list = new List<NavPoint>();
            var copy = NavMath.Clone(step);
            copy.NS = lap[best].NS; copy.EW = lap[best].EW; copy.Z = lap[best].Z;
            list.Add(copy);
            n++;
        }
        foreach (int i in after.Keys.OrderByDescending(k => k)) lap.InsertRange(i + 1, after[i]);
        return n;
    }

    public void Dispose()
    {
        _geo?.Dispose();
        _geo = null;
    }
}
