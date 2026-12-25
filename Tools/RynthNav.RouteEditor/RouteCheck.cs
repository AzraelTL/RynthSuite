using System.Numerics;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthNav.RouteEditor;

/// <summary>What's wrong with one leg or one point of the route.</summary>
internal sealed class RouteIssues
{
    /// <summary>Per leg i (point i to i+1; the last one back to the start on a circular route): why it's blocked, or null.</summary>
    public string?[] Legs = Array.Empty<string>();
    /// <summary>Per leg: where it first runs into something (scene-local).</summary>
    public Vector3?[] LegHit = Array.Empty<Vector3?>();
    /// <summary>Per point: a warning, or null.</summary>
    public string?[] Points = Array.Empty<string>();

    public int Count => Legs.Count(l => l != null) + Points.Count(p => p != null);
}

/// <summary>
/// Checks a route against the scene: a leg that runs through a wall or a solid object (tested
/// at knee and chest height above the line between its two points), a point that isn't on any
/// floor (inside a dungeon) or off the baked navmesh. Advice only: nothing is changed.
/// </summary>
internal static class RouteCheck
{
    private static readonly float[] Heights = { 0.55f, 1.25f };

    public static RouteIssues Run(Scene s, NavRouteType type, IReadOnlyList<NavPoint> pts)
    {
        var r = new RouteIssues();
        int n = pts.Count;
        var local = pts.Select(p => NavMath.Local(s.Landblock, p)).ToArray();
        r.Points = new string?[n];
        bool closed = type == NavRouteType.Circular && n > 2;
        int legs = n < 2 ? 0 : closed ? n : n - 1;
        r.Legs = new string?[legs];
        r.LegHit = new Vector3?[legs];

        for (int i = 0; i < n; i++)
        {
            if (IsInPlace(pts[i].Type)) continue;   // done where the previous step left you
            var p = local[i];
            if (s.Kind == SceneKind.Dungeon)
            {
                bool on = s.FloorsAt(p.X, p.Y).Any(f => MathF.Abs(TownNet.Geo.PlaneZ(f.P, p.X, p.Y) - p.Z) < 1.5f);
                if (!on) r.Points[i] = "not on a floor (check its height or level)";
            }
            if (r.Points[i] == null && s.Pathing != null && !s.Pathing.OnMesh(p))
                r.Points[i] = "off the baked navmesh (inside something, or somewhere RynthNav thinks can't be stood on)";
        }

        for (int i = 0; i < legs; i++)
        {
            if (Teleports(pts[i].Type) || IsInPlace(pts[(i + 1) % n].Type)) continue;
            Vector3 a = local[i], b = local[(i + 1) % n];
            if (NavMath.Dist2D(a, b) < 0.05) continue;
            if (Blocked(s, a, b, out string why, out Vector3 at)) { r.Legs[i] = why; r.LegHit[i] = at; }
        }
        return r;
    }

    /// <summary>A step done where you stand (its own position is just where it was recorded).</summary>
    public static bool IsInPlace(NavPointType t) => t is NavPointType.Recall or NavPointType.Chat or NavPointType.Pause;

    /// <summary>A step after which you are somewhere else (a recall, a portal): the next leg isn't walked.</summary>
    public static bool Teleports(NavPointType t) => t is NavPointType.Recall or NavPointType.PortalNPC;

    /// <summary>
    /// Does the walk from a to b run into something? Walked straight across the map, but over the
    /// ground (up and down ramps and stairs, over the land), at knee and chest height: a straight
    /// 3D line between two floors at different heights would cut under the top of a ramp.
    /// </summary>
    public static bool Blocked(Scene s, Vector3 a, Vector3 b, out string why, out Vector3 at)
    {
        why = ""; at = default;
        var near = s.SolidsNear(a.X, a.Y, b.X, b.Y).ToList();
        if (near.Count == 0) return false;
        var walk = OverGround(s, a, b);
        for (int k = 1; k < walk.Count; k++)
        {
            Vector3 u = walk[k - 1], v = walk[k];
            float best = float.MaxValue;
            foreach (var sol in near)
            {
                if (MathF.Max(u.X, v.X) < sol.MinX || MathF.Min(u.X, v.X) > sol.MaxX || MathF.Max(u.Y, v.Y) < sol.MinY || MathF.Min(u.Y, v.Y) > sol.MaxY) continue;
                foreach (float h in Heights)
                {
                    var p0 = u + new Vector3(0, 0, h);
                    var p1 = v + new Vector3(0, 0, h);
                    if ((sol.P == null ? HitDisc(sol, p0, p1, out float t) : HitPoly(sol.P, p0, p1, out t)) && t < best)
                    {
                        best = t;
                        at = Vector3.Lerp(u, v, t);
                        why = sol.IsObject ? $"runs into an object ({sol.Source})" : $"runs through a wall ({sol.Source})";
                    }
                }
            }
            if (best < float.MaxValue) return true;
        }
        return false;
    }

    /// <summary>The straight walk a to b as a polyline about a metre a step, each step on the ground under it.</summary>
    private static List<Vector3> OverGround(Scene s, Vector3 a, Vector3 b)
    {
        int steps = Math.Clamp((int)MathF.Ceiling((float)NavMath.Dist2D(a, b) / 1.0f), 1, 600);
        var list = new List<Vector3>(steps + 1) { a };
        float z = a.Z;
        for (int i = 1; i < steps; i++)
        {
            var p = Vector3.Lerp(a, b, i / (float)steps);
            var g = s.PickGround(p.X, p.Y, z, -1);
            // Follow the floor while it's within a step or a ramp's rise; else (a gap) the straight line.
            z = g.OnFloor && MathF.Abs(g.Z - z) < 1.6f ? g.Z : p.Z;
            list.Add(new Vector3(p.X, p.Y, z));
        }
        list.Add(b);
        return list;
    }

    private static bool HitPoly(Vector3[] poly, Vector3 p0, Vector3 p1, out float t)
    {
        t = float.MaxValue;
        bool hit = false;
        for (int k = 1; k + 1 < poly.Length; k++)
            if (HitTri(poly[0], poly[k], poly[k + 1], p0, p1, out float tt) && tt < t) { t = tt; hit = true; }
        return hit;
    }

    /// <summary>Segment p0-p1 against a triangle (either side); t along the segment.</summary>
    private static bool HitTri(Vector3 A, Vector3 B, Vector3 C, Vector3 p0, Vector3 p1, out float t)
    {
        t = 0;
        Vector3 d = p1 - p0, e1 = B - A, e2 = C - A;
        Vector3 h = Vector3.Cross(d, e2);
        float det = Vector3.Dot(e1, h);
        if (MathF.Abs(det) < 1e-9f) return false;
        float inv = 1f / det;
        Vector3 sv = p0 - A;
        float u = Vector3.Dot(sv, h) * inv;
        if (u < 0 || u > 1) return false;
        Vector3 q = Vector3.Cross(sv, e1);
        float v = Vector3.Dot(d, q) * inv;
        if (v < 0 || u + v > 1) return false;
        t = Vector3.Dot(e2, q) * inv;
        return t >= 0 && t <= 1;
    }

    private static bool HitDisc(Solid s, Vector3 p0, Vector3 p1, out float t)
    {
        t = 0;
        var d = new Vector2(p1.X - p0.X, p1.Y - p0.Y);
        var f = new Vector2(p0.X - s.C.X, p0.Y - s.C.Y);
        float a = d.LengthSquared();
        if (a < 1e-9f) return false;
        float b = 2 * Vector2.Dot(f, d), c = f.LengthSquared() - s.R * s.R;
        float disc = b * b - 4 * a * c;
        if (disc < 0) return false;
        float sq = MathF.Sqrt(disc);
        float t0 = (-b - sq) / (2 * a), t1 = (-b + sq) / (2 * a);
        if (t1 < 0 || t0 > 1) return false;
        t = Math.Max(t0, 0);
        float z = p0.Z + (p1.Z - p0.Z) * t;
        return z >= s.MinZ && z <= s.MaxZ;
    }
}
