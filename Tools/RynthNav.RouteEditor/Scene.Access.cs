using System.Numerics;
using RynthNav.TownNet;

namespace RynthNav.RouteEditor;

// The ways between a dungeon's levels, numbered: stairs and ramps (a run of sloped floor that meets
// flat floor on two levels), and drops (a hole in a floor with a lower level under it).

internal enum AccessKind { Stairs, Drop }

/// <summary>One way between two levels: its upper end (go down here) and lower end (go up here / land).</summary>
internal sealed class FloorAccess
{
    public int Number;
    public AccessKind Kind;
    public int Upper, Lower;         // level indices
    public Vector3 Top, Bottom;
}

internal sealed partial class Scene
{
    public List<Vector3[]> Openings = new();     // flat holes in a cell's bottom (the cell above's side)
    public List<FloorAccess> Accesses = new();

    public void FindAccesses()
    {
        Accesses.Clear();
        if (Kind != SceneKind.Dungeon || !HasLevels) return;
        FindStairs();
        FindDrops();
        // Numbered from the top level down, then west to east: the same dungeon always reads the same.
        Accesses = Accesses.OrderByDescending(a => a.Upper).ThenBy(a => a.Top.X).ThenByDescending(a => a.Top.Y).ToList();
        for (int i = 0; i < Accesses.Count; i++) Accesses[i].Number = i + 1;
    }

    private void FindStairs()
    {
        var sloped = Floors.Where(f => f.Sloped).ToList();
        var flat = Floors.Where(f => !f.Sloped).ToList();
        var group = Enumerable.Range(0, sloped.Count).ToArray();
        int Root(int i) { while (group[i] != i) i = group[i] = group[group[i]]; return i; }
        var index = new Dictionary<FloorPoly, int>(ReferenceEqualityComparer.Instance);
        var grid = new Grid<FloorPoly>(8f);
        for (int i = 0; i < sloped.Count; i++) { index[sloped[i]] = i; grid.Add(sloped[i], sloped[i].MinX - 0.2f, sloped[i].MinY - 0.2f, sloped[i].MaxX + 0.2f, sloped[i].MaxY + 0.2f); }
        for (int i = 0; i < sloped.Count; i++)
        {
            var a = sloped[i];
            foreach (var b in grid.In(a.MinX, a.MinY, a.MaxX, a.MaxY))
                if (index[b] > i && Near(a, b) && Touching(a, b, out _)) group[Root(i)] = Root(index[b]);
        }

        var flatGrid = new Grid<FloorPoly>(8f);
        foreach (var f in flat) flatGrid.Add(f, f.MinX - 0.2f, f.MinY - 0.2f, f.MaxX + 0.2f, f.MaxY + 0.2f);
        foreach (var run in Enumerable.Range(0, sloped.Count).GroupBy(Root))
        {
            // Where the run of slopes meets flat floor, level by level.
            var ends = new SortedDictionary<int, List<Vector3>>();
            foreach (int i in run)
            {
                var p = sloped[i];
                foreach (var t in flatGrid.In(p.MinX, p.MinY, p.MaxX, p.MaxY))
                {
                    if (!Near(p, t) || !Touching(p, t, out var mid)) continue;
                    if (!ends.TryGetValue(t.Level, out var list)) ends[t.Level] = list = new();
                    list.Add(mid);
                }
            }
            var levels = ends.Keys.ToList();
            for (int k = 0; k + 1 < levels.Count; k++)
                AddAccess(AccessKind.Stairs, levels[k + 1], levels[k], MainSpot(ends[levels[k + 1]]), MainSpot(ends[levels[k]]));
        }
    }

    private void FindDrops()
    {
        var found = new List<(int Upper, int Lower, Vector3 Top, Vector3 Bottom)>();
        foreach (var hole in Openings)
        {
            var c = hole.Aggregate(Vector3.Zero, (a, v) => a + v) / hole.Length;
            int upper = LevelOf(c.Z + 0.3f);
            float land = float.NaN;
            foreach (var f in FloorsAt(c.X, c.Y))
            {
                float z = Geo.PlaneZ(f.P, c.X, c.Y);
                if (z < c.Z - 1f && (float.IsNaN(land) || z > land)) land = z;
            }
            if (float.IsNaN(land)) continue;
            int lower = LevelOf(land + 0.3f);
            if (lower >= upper) continue;
            // Only a hole someone up there can walk to: floor at its height beside it.
            float x0 = hole.Min(v => v.X) - 1f, x1 = hole.Max(v => v.X) + 1f, y0 = hole.Min(v => v.Y) - 1f, y1 = hole.Max(v => v.Y) + 1f;
            if (!Floors.Any(f => MathF.Abs(f.MaxZ - c.Z) < 0.4f && f.MinX < x1 && f.MaxX > x0 && f.MinY < y1 && f.MaxY > y0)) continue;
            // A stairwell's opening: the stairs through it already have a number.
            if (Accesses.Any(a => a.Kind == AccessKind.Stairs && a.Upper >= upper && a.Lower <= lower
                                  && (Flat(a.Top, c) < 8f || Flat(a.Bottom, c) < 8f))) continue;
            found.Add((upper, lower, c, new Vector3(c.X, c.Y, land)));
        }

        // A wide pit is many holes side by side: one number for each such patch.
        var group = Enumerable.Range(0, found.Count).ToArray();
        int Root(int i) { while (group[i] != i) i = group[i] = group[group[i]]; return i; }
        for (int i = 0; i < found.Count; i++)
            for (int j = i + 1; j < found.Count; j++)
                if (found[i].Upper == found[j].Upper && Flat(found[i].Top, found[j].Top) < 14.5f) group[Root(i)] = Root(j);
        foreach (var patch in Enumerable.Range(0, found.Count).GroupBy(Root).Select(g => g.Select(i => found[i]).ToList()))
        {
            var mean = patch.Aggregate(Vector3.Zero, (a, h) => a + h.Top) / patch.Count;
            var most = patch.GroupBy(h => h.Lower).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First();
            var pick = most.OrderBy(h => Vector3.DistanceSquared(h.Top, mean)).First();
            AddAccess(AccessKind.Drop, pick.Upper, pick.Lower, pick.Top, pick.Bottom);
        }
    }

    /// <summary>Adds a way between two levels unless one already stands at both its ends (a stair built in halves).</summary>
    private void AddAccess(AccessKind kind, int upper, int lower, Vector3 top, Vector3 bottom)
    {
        if (Accesses.Any(a => a.Upper == upper && a.Lower == lower && Flat(a.Top, top) < 5f && Flat(a.Bottom, bottom) < 5f)) return;
        Accesses.Add(new FloorAccess { Kind = kind, Upper = upper, Lower = lower, Top = top, Bottom = bottom });
    }

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));

    /// <summary>Of the places a run meets a level, one on its widest meeting (a real spot on an edge, never a mean in mid air).</summary>
    private static Vector3 MainSpot(List<Vector3> spots)
    {
        var widest = spots.OrderByDescending(s => spots.Count(o => Vector3.Distance(s, o) < 6f)).First();
        var near = spots.Where(o => Vector3.Distance(widest, o) < 6f).ToList();
        var mean = near.Aggregate(Vector3.Zero, (a, v) => a + v) / near.Count;
        return near.OrderBy(o => Vector3.DistanceSquared(o, mean)).First();
    }

    /// <summary>The two polygons have edges lying along each other (by 20 cm or more); the middle of that stretch.</summary>
    private static bool Touching(FloorPoly a, FloorPoly b, out Vector3 mid)
    {
        for (int i = 0; i < a.P.Length; i++)
        {
            Vector3 p = a.P[i], d = a.P[(i + 1) % a.P.Length] - p;
            float len = d.Length();
            if (len < 0.2f) continue;
            d /= len;
            for (int j = 0; j < b.P.Length; j++)
            {
                Vector3 u = b.P[j] - p, v = b.P[(j + 1) % b.P.Length] - p;
                float s = Vector3.Dot(u, d), t = Vector3.Dot(v, d);
                if ((u - d * s).LengthSquared() > 0.0225f || (v - d * t).LengthSquared() > 0.0225f) continue;
                float from = MathF.Max(0, MathF.Min(s, t)), to = MathF.Min(len, MathF.Max(s, t));
                if (to - from <= 0.2f) continue;
                mid = p + d * ((from + to) / 2);
                return true;
            }
        }
        mid = default;
        return false;
    }
}
