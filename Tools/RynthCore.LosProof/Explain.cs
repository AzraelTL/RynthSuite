using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// --explain <cellhex> ax ay az bx by bz: the physics polygons a chest line crosses, and what the render
// set has there (nothing, a portal, or a wall).
internal static class Explain
{
    public static int Run(GeometryLoader geo, string[] args)
    {
        int i = Array.IndexOf(args, "--explain");
        uint lb = Convert.ToUInt32(args[i + 1], 16) >> 16;
        float F(int k) => float.Parse(args[i + k], System.Globalization.CultureInfo.InvariantCulture);
        var a = new Vector3(F(2), F(3), F(4) + 1); var b = new Vector3(F(5), F(6), F(7) + 1);
        float d = (b - a).Length(); var dir = (b - a) / d;
        var render = geo.DungeonLOS.GetDungeonMapPolygons(lb);
        foreach (var p in geo.DungeonLOS.GetDungeonCollisionPolygons(lb))
        {
            if (!Hit(a, dir, p.Vertices, out float t) || t > d) continue;
            var at = a + dir * t;
            var n = Vector3.Cross(p.Vertices[1] - p.Vertices[0], p.Vertices[2] - p.Vertices[0]); n = n / n.Length();
            Console.WriteLine($"physics hit at {t:F2} cell {p.CellId:X8} normal ({n.X:F2},{n.Y:F2},{n.Z:F2}) verts {string.Join(" ", p.Vertices.Select(v => $"({v.X:F1},{v.Y:F1},{v.Z:F1})"))}");
            foreach (var r in render.Where(r => Vector3.Dot(n, r.Vertices[0] - at) is > -0.3f and < 0.3f && Hit(at - n * 0.3f, n, r.Vertices, out float h) && h < 0.6f))
                Console.WriteLine($"    render: cell {r.CellId:X8} key {r.PolyKey} {(r.IsPortal ? "PORTAL" : "wall")}");
        }
        return 0;
    }

    private static bool Hit(Vector3 o, Vector3 dir, Vector3[] v, out float best)
    {
        best = float.MaxValue;
        for (int i = 1; i + 1 < v.Length; i++)
        {
            var e1 = v[i] - v[0]; var e2 = v[i + 1] - v[0];
            var h = Vector3.Cross(dir, e2); float det = Vector3.Dot(e1, h);
            if (Math.Abs(det) < 1e-7f) continue;
            var s = o - v[0]; float u = Vector3.Dot(s, h) / det;
            var q = Vector3.Cross(s, e1); float w = Vector3.Dot(dir, q) / det;
            if (u < 0 || w < 0 || u + w > 1) continue;
            float t = Vector3.Dot(e2, q) / det;
            if (t >= 0) best = Math.Min(best, t);
        }
        return best < float.MaxValue;
    }
}
