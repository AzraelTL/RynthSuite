using System.Numerics;
using RynthNav.TownNet;

namespace RynthNav.RouteEditor;

// Keeping points inside a dungeon's walls: a point can only be drawn, inserted or dragged to a spot
// with a floor under it (a cell floor, or baked walkable ground such as a bridge made of objects).
internal sealed partial class MapView
{
    /// <summary>Refuse points with no floor under them (dungeons; outdoors the land is everywhere).</summary>
    public bool KeepInside { get; set; } = true;

    /// <summary>The spot a point may take at (x, y) on <paramref name="level"/> (-1 = any). False: outside the walls.</summary>
    private bool Standable(float x, float y, float preferZ, int level, out float z)
    {
        var s = Scene!;
        var g = s.PickGround(x, y, preferZ, level);
        z = g.Z;
        if (!KeepInside || s.Kind != SceneKind.Dungeon || g.OnFloor) return true;
        float best = float.NaN, want = !float.IsNaN(preferZ) ? preferZ : level >= 0 && level < s.Levels.Count ? s.Levels[level].Z : float.NaN;
        foreach (var m in s.Mesh)
        {
            if (!Geo.InsideXY(m, x, y)) continue;
            float mz = Geo.PlaneZ(m, x, y);
            if (level >= 0 && s.HasLevels && s.LevelOf(mz + 0.3f) != level) continue;
            if (float.IsNaN(best) || (float.IsNaN(want) ? mz > best : MathF.Abs(mz - want) < MathF.Abs(best - want))) best = mz;
        }
        if (float.IsNaN(best)) return false;
        z = best;
        return true;
    }

    private string OutsideText(int level) => level >= 0 && Scene is { HasLevels: true } s && s.FloorsAt(_aim.X, _aim.Y).Any()
        ? $"No floor of Level {s.Levels.Count - level} there (another level's floor is: click its plan, or All levels)"
        : "Outside the dungeon walls: points go on a floor";

    private Vector2 _aim;   // the spot last refused or hovered, for the message

    /// <summary>The middle of the floor nearest to a spot: where a step goes when nothing says where.</summary>
    private Vector3 NearestFloorSpot(Vector3 v)
    {
        Vector3 best = v;
        float bd = float.MaxValue;
        foreach (var f in Scene!.Floors)
        {
            var c = f.P.Aggregate(Vector3.Zero, (a, q) => a + q) / f.P.Length;
            float d = Vector3.DistanceSquared(c, v);
            if (d < bd) { bd = d; best = c; }
        }
        return best;
    }
}
