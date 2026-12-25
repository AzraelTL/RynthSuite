using System.Numerics;
using LandblockData = RynthCore.Plugin.RynthAi.Raycasting.LandblockData;
using RynthCore.TerrainData;
using RynthNav.TownNet;

namespace RynthNav.RouteEditor;

// What a loaded map holds. Every position is "scene-local": metres in the frame of the scene's
// landblock (x east, y north, z up), the frame AC itself uses inside a landblock and its cells.
// A dungeon's cells run well outside 0..192 in that frame; an outdoor 3x3 area's neighbours sit at
// x, y = -192 .. 384. Nav coordinates (NS/EW, z/240) are worked out from this frame in NavMath.

internal enum SceneKind { Outdoor, Dungeon }

/// <summary>A walkable floor polygon of a cell (physics polygon facing up).</summary>
internal sealed class FloorPoly
{
    public Vector3[] P = Array.Empty<Vector3>();
    public uint Cell;
    public float MinZ, MaxZ;
    public bool Sloped;          // a ramp or stairs (not level)
    public int Level;
    public float MinX, MaxX, MinY, MaxY;
    public List<int>? ClimbsTo;  // higher levels the ramp or stair this is part of leads up to
}

/// <summary>Something solid: a cell wall polygon, a static object's physics polygon, or a disc (cylinder / sphere).</summary>
internal sealed class Solid
{
    public Vector3[]? P;         // null for a disc
    public Vector2 C;
    public float R;
    public float MinZ, MaxZ;
    public bool IsObject;
    public int Level;
    public float MinX, MaxX, MinY, MaxY;
    public string Source = "";
}

/// <summary>A doorway between two cells (or out of the dungeon), seen from above as a line.</summary>
internal sealed class Doorway
{
    public Vector2 A, B;
    public float Z;
    public bool Exit;
    public int Level;
}

/// <summary>A named place from the Atlas (portal, NPC, vendor, lifestone...).</summary>
internal sealed class Marker
{
    public string Name = "", Type = "";
    public Vector3 Pos;
    /// <summary>Inside a dungeon the Atlas only knows the cell: the marker is at the cell's middle.</summary>
    public bool Approx;
    public int Level;
}

internal sealed class Level
{
    public float Z, Lo, Hi;
    public int Floors;
    public string Label = "";
}

/// <summary>Outdoor ground as a picture: BGRA pixels, row 0 at the north edge.</summary>
internal sealed class TerrainImage
{
    public int W, H;
    public float X0, Y1, MetresPerPixel;
    public uint[] Px = Array.Empty<uint>();
}

internal sealed partial class Scene
{
    public SceneKind Kind;
    public uint Landblock;
    public int Radius;
    public string Title = "";
    public float OriginX => ((Landblock >> 8) & 0xFF) * 192f;
    public float OriginY => (Landblock & 0xFF) * 192f;

    public List<FloorPoly> Floors = new();
    public List<Solid> Solids = new();
    public List<Vector3[]> Domes = new();        // ceiling domes' floors, left off the map (shown on request)
    public List<Doorway> Doors = new();
    public List<Marker> Markers = new();
    public List<Level> Levels = new();
    public List<Vector3[]> Mesh = new();         // RynthNav's baked walkable polygons
    public List<(Vector3, Vector3)> MeshEdges = new();   // ...and the edges of that walkable ground
    public TerrainImage? Terrain;
    public NavPathing? Pathing;
    public List<string> Notes = new();
    public float MinX, MinY, MaxX, MaxY;

    /// <summary>Outdoor land of the area by landblock offset from the scene's landblock.</summary>
    public Dictionary<(int, int), LandblockData> Land = new();

    private Grid<FloorPoly>? _floorGrid;
    private Grid<Solid>? _solidGrid;

    public bool HasLevels => Levels.Count > 1;

    public void BuildIndex()
    {
        _floorGrid = new Grid<FloorPoly>(8f);
        foreach (var f in Floors) _floorGrid.Add(f, f.MinX, f.MinY, f.MaxX, f.MaxY);
        _solidGrid = new Grid<Solid>(4f);
        foreach (var s in Solids) _solidGrid.Add(s, s.MinX, s.MinY, s.MaxX, s.MaxY);
    }

    public IEnumerable<FloorPoly> FloorsAt(float x, float y)
    {
        if (_floorGrid == null) yield break;
        foreach (var f in _floorGrid.At(x, y))
            if (x >= f.MinX - 0.01f && x <= f.MaxX + 0.01f && y >= f.MinY - 0.01f && y <= f.MaxY + 0.01f && Geo.InsideXY(f.P, x, y))
                yield return f;
    }

    public IEnumerable<Solid> SolidsNear(float x0, float y0, float x1, float y1)
        => _solidGrid == null ? Enumerable.Empty<Solid>() : _solidGrid.In(MathF.Min(x0, x1), MathF.Min(y0, y1), MathF.Max(x0, x1), MathF.Max(y0, y1));

    /// <summary>Terrain height at a scene position (NaN where the area has no land).</summary>
    public float TerrainZ(float x, float y)
    {
        int dx = (int)MathF.Floor(x / 192f), dy = (int)MathF.Floor(y / 192f);
        if (!Land.TryGetValue((dx, dy), out var lb)) return float.NaN;
        return TerrainSampler.GetTerrainZ(lb, x - dx * 192f, y - dy * 192f);
    }

    /// <summary>The level a height belongs to (0 when the scene has one).</summary>
    public int LevelOf(float z)
    {
        for (int i = Levels.Count - 1; i >= 0; i--)
            if (z >= Levels[i].Lo) return i;
        return 0;
    }

    /// <summary>
    /// A floor that belongs with <paramref name="level"/> when it's looked at alone: its own, or a
    /// piece of a ramp or stair that leads up to it from below.
    /// </summary>
    public bool ReachesLevel(FloorPoly f, int level) => f.Level == level || f.ClimbsTo?.Contains(level) == true;

    /// <summary>A point is on a level: at its heights, or standing on a ramp that reaches it.</summary>
    public bool OnLevel(Vector3 p, int level)
        => LevelOf(p.Z + 0.3f) == level || FloorsAt(p.X, p.Y).Any(f => ReachesLevel(f, level) && MathF.Abs(Geo.PlaneZ(f.P, p.X, p.Y) - p.Z) < 0.6f);

    /// <summary>
    /// The ground under (x, y) a waypoint should stand on: the floor (or terrain) nearest
    /// <paramref name="preferZ"/> (NaN: the level's floor, else the top floor; outdoors the
    /// terrain, or a building floor just above it). <paramref name="level"/> -1 = any level.
    /// </summary>
    public Ground PickGround(float x, float y, float preferZ, int level)
    {
        var cands = new List<Ground>();
        foreach (var f in FloorsAt(x, y))
        {
            if (level >= 0 && HasLevels && !ReachesLevel(f, level)) continue;
            cands.Add(new Ground(Geo.PlaneZ(f.P, x, y), f.Cell, true));
        }
        float tz = Kind == SceneKind.Outdoor ? TerrainZ(x, y) : float.NaN;
        if (!float.IsNaN(tz))
        {
            // Under a roof the land is hidden: a building floor a little above it is the ground.
            var near = cands.Where(c => c.Z >= tz - 1f && c.Z <= tz + 2.5f).OrderBy(c => MathF.Abs(c.Z - tz)).ToList();
            if (float.IsNaN(preferZ)) return near.Count > 0 ? near[0] : new Ground(tz, 0, true);
            cands.Add(new Ground(tz, 0, true));
        }
        if (cands.Count == 0)
        {
            float z = !float.IsNaN(preferZ) ? preferZ : level >= 0 && level < Levels.Count ? Levels[level].Z : 0f;
            return new Ground(z, 0, false);
        }
        if (float.IsNaN(preferZ))
            return level >= 0 && level < Levels.Count
                ? cands.OrderBy(c => MathF.Abs(c.Z - Levels[level].Z)).First()
                : cands.OrderByDescending(c => c.Z).First();
        return cands.OrderBy(c => MathF.Abs(c.Z - preferZ)).First();
    }

    /// <summary>Levels from the flat floors' heights: clusters more than 2.5 m apart.</summary>
    public void BuildLevels()
    {
        Levels.Clear();
        var zs = Floors.Where(f => !f.Sloped).Select(f => f.MinZ).OrderBy(z => z).ToList();
        if (Kind == SceneKind.Outdoor || zs.Count == 0)
        {
            Levels.Add(new Level { Z = 0, Lo = float.NegativeInfinity, Hi = float.PositiveInfinity, Label = "All", Floors = Floors.Count });
        }
        else
        {
            var starts = new List<float> { zs[0] };
            for (int i = 1; i < zs.Count; i++)
                if (zs[i] - zs[i - 1] > 2.5f) starts.Add(zs[i]);
            for (int i = 0; i < starts.Count; i++)
                Levels.Add(new Level
                {
                    Z = starts[i],
                    Lo = i == 0 ? float.NegativeInfinity : starts[i] - 1f,
                    Hi = i + 1 < starts.Count ? starts[i + 1] - 1f : float.PositiveInfinity,
                });
        }
        foreach (var f in Floors) { f.Level = LevelOf(f.MinZ + 0.01f); f.ClimbsTo = null; }
        foreach (var s in Solids) s.Level = LevelOf(s.MinZ + 0.3f);
        foreach (var d in Doors) d.Level = LevelOf(d.Z + 0.3f);
        foreach (var m in Markers) m.Level = LevelOf(m.Pos.Z + 0.3f);
        FindFlights();
        // Highest level first in the picker (the way a dungeon goes down), numbered from the top.
        for (int i = 0; i < Levels.Count; i++)
        {
            var l = Levels[i];
            l.Floors = Floors.Count(f => f.Level == i);
            if (Levels.Count > 1) l.Label = $"Level {Levels.Count - i}  (z {MathF.Round(l.Z, 1) + 0f:0.#})";   // + 0f: never "-0"
        }
    }

    /// <summary>
    /// For each level, the flights leading up to it: from the sloped pieces that end on one of its
    /// flat floors, down through the pieces each one stands on (and the other parts of its plane).
    /// A sloping cave wall that only comes near the height isn't one.
    /// </summary>
    private void FindFlights()
    {
        if (Levels.Count < 2) return;
        var sloped = Floors.Where(f => f.Sloped).ToList();
        for (int level = 1; level < Levels.Count; level++)
        {
            var below = sloped.Where(f => f.Level < level).ToList();
            var tops = Floors.Where(f => !f.Sloped && f.Level == level).ToList();
            var todo = new Queue<FloorPoly>(below.Where(r => tops.Any(t => MathF.Abs(r.MaxZ - t.MinZ) < 0.15f && MeetAt(r, t, t.MinZ))));
            var seen = new HashSet<FloorPoly>(todo);
            while (todo.Count > 0)
            {
                var p = todo.Dequeue();
                (p.ClimbsTo ??= new()).Add(level);
                foreach (var q in below)
                {
                    if (seen.Contains(q) || !Near(p, q)) continue;
                    bool under = MathF.Abs(q.MaxZ - p.MinZ) < 0.15f && MeetAt(p, q, p.MinZ);
                    if (under || SamePlane(p, q)) { seen.Add(q); todo.Enqueue(q); }
                }
            }
        }
    }

    private static bool Near(FloorPoly a, FloorPoly b)
        => a.MinX <= b.MaxX + 0.2f && b.MinX <= a.MaxX + 0.2f && a.MinY <= b.MaxY + 0.2f && b.MinY <= a.MaxY + 0.2f;

    /// <summary>The two have level edges at height <paramref name="z"/> lying along each other.</summary>
    private static bool MeetAt(FloorPoly a, FloorPoly b, float z)
    {
        if (!Near(a, b)) return false;
        foreach (var (p, q) in EdgesAt(a, z))
        {
            var dir = new Vector2(q.X - p.X, q.Y - p.Y);
            float len = dir.Length();
            if (len < 0.2f) continue;
            dir /= len;
            foreach (var (u, v) in EdgesAt(b, z))
            {
                Vector2 du = new(u.X - p.X, u.Y - p.Y), dv = new(v.X - p.X, v.Y - p.Y);
                if (MathF.Abs(du.X * dir.Y - du.Y * dir.X) > 0.15f || MathF.Abs(dv.X * dir.Y - dv.Y * dir.X) > 0.15f) continue;
                float s = Vector2.Dot(du, dir), t = Vector2.Dot(dv, dir);
                if (MathF.Min(len, MathF.Max(s, t)) - MathF.Max(0, MathF.Min(s, t)) > 0.2f) return true;
            }
        }
        return false;
    }

    private static IEnumerable<(Vector3, Vector3)> EdgesAt(FloorPoly f, float z)
    {
        for (int i = 0; i < f.P.Length; i++)
        {
            Vector3 a = f.P[i], b = f.P[(i + 1) % f.P.Length];
            if (MathF.Abs(a.Z - z) < 0.12f && MathF.Abs(b.Z - z) < 0.12f) yield return (a, b);
        }
    }

    /// <summary>Two pieces of one slope (a ramp cut into triangles): the same plane, sharing a side.</summary>
    private static bool SamePlane(FloorPoly a, FloorPoly b)
    {
        Vector3 na = TownNet.CellDat.Normal(a.P), nb = TownNet.CellDat.Normal(b.P);
        if (Vector3.Dot(na, nb) < 0.999f || MathF.Abs(Vector3.Dot(na, b.P[0] - a.P[0])) > 0.08f) return false;
        return b.P.Count(v => a.P.Any(u => Vector3.DistanceSquared(u, v) < 0.01f)) >= 2;
    }

    public void ComputeBounds()
    {
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        void Add(float x, float y) { minX = MathF.Min(minX, x); minY = MathF.Min(minY, y); maxX = MathF.Max(maxX, x); maxY = MathF.Max(maxY, y); }
        foreach (var f in Floors) { Add(f.MinX, f.MinY); Add(f.MaxX, f.MaxY); }
        if (Kind == SceneKind.Outdoor) { Add(-Radius * 192f, -Radius * 192f); Add((Radius + 1) * 192f, (Radius + 1) * 192f); }
        if (minX > maxX) { minX = 0; minY = 0; maxX = 192; maxY = 192; }
        MinX = minX; MinY = minY; MaxX = maxX; MaxY = maxY;
    }
}

internal readonly record struct Ground(float Z, uint Cell, bool OnFloor);

/// <summary>A uniform bucket grid over XY for items with a bounding box.</summary>
internal sealed class Grid<T> where T : class
{
    private readonly float _size;
    private readonly Dictionary<(int, int), List<T>> _cells = new();
    public Grid(float size) { _size = size; }

    public void Add(T item, float x0, float y0, float x1, float y1)
    {
        int i0 = (int)MathF.Floor(x0 / _size), i1 = (int)MathF.Floor(x1 / _size);
        int j0 = (int)MathF.Floor(y0 / _size), j1 = (int)MathF.Floor(y1 / _size);
        if ((long)(i1 - i0 + 1) * (j1 - j0 + 1) > 4096) { i1 = i0 + 63; j1 = j0 + 63; }   // a runaway polygon
        for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
            {
                if (!_cells.TryGetValue((i, j), out var l)) _cells[(i, j)] = l = new List<T>();
                l.Add(item);
            }
    }

    public IEnumerable<T> At(float x, float y)
        => _cells.TryGetValue(((int)MathF.Floor(x / _size), (int)MathF.Floor(y / _size)), out var l) ? l : Enumerable.Empty<T>();

    public IEnumerable<T> In(float x0, float y0, float x1, float y1)
    {
        var seen = new HashSet<T>(ReferenceEqualityComparer.Instance);
        int i0 = (int)MathF.Floor(x0 / _size), i1 = (int)MathF.Floor(x1 / _size);
        int j0 = (int)MathF.Floor(y0 / _size), j1 = (int)MathF.Floor(y1 / _size);
        for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
                if (_cells.TryGetValue((i, j), out var l))
                    foreach (var t in l)
                        if (seen.Add(t)) yield return t;
    }
}
