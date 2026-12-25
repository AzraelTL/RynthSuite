using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// --close [hex landblock ...] [--every N] [--list]
//
// Outdoor walls with the character pressed against them (0.48 m, a body's radius, to 0.8 m), the target on
// the other side, square on and at a slant. Every outdoor landblock with a wall of 3 m or more is a
// candidate, so forts built of placed pieces count as much as ones that are "buildings". Two questions:
// the chest line crosses a collision polygon and the plugin says clear (a miss); the line passes within
// 0.09 m of one, where a bolt or arrow (0.1 m radius) clips it, and the plugin says clear (a graze).
internal static class Close
{
    private const float Radius = 0.09f;   // just inside a projectile's 0.1 m

    private sealed class Tri { public Vector3 A, B, C, Min, Max; }

    public static int Run(GeometryLoader geo, string[] args)
    {
        int every = Arg(args, "--every", 1);
        bool list = args.Contains("--list");
        var wanted = args.Where(a => a.Length == 4 && a.All(Uri.IsHexDigit)).Select(a => Convert.ToUInt32(a, 16)).ToList();
        if (wanted.Count == 0)
        {
            var all = new List<uint>();
            for (uint lb = 0; lb <= 0xFFFF; lb++)
            {
                var info = geo.CellDat.GetFileData((lb << 16) | 0xFFFE);
                if (info == null || info.Length < 16) continue;
                uint objects = BitConverter.ToUInt32(info, 8);
                int off = 12 + 32 * (int)objects;
                if (objects >= 4 || (off + 2 <= info.Length && BitConverter.ToUInt16(info, off) >= 1)) all.Add(lb);
            }
            wanted = all.Where((_, i) => i % every == 0).ToList();
            Console.WriteLine($"{all.Count} outdoor landblocks with buildings or objects; testing {wanted.Count}");
        }

        var fsm = new TargetingFSM(geo, new BlacklistManager());
        int blocks = 0, blocked = 0, missed = 0, clear = 0, grazes = 0, grazeClear = 0;
        var byBlock = new Dictionary<uint, int>();
        foreach (uint lb in wanted)
        {
            if (++blocks % 50 == 0) { geo.FlushCache(); Console.Error.Write($"\r{blocks}/{wanted.Count}"); }
            float x0 = (lb >> 8) * 192f, y0 = (lb & 0xFF) * 192f;
            var rooms = new HashSet<BoundingVolume>(geo.DungeonLOS.GetDungeonWalls(lb));
            var tris = new List<Tri>();
            foreach (var p in geo.DungeonLOS.GetDungeonCollisionPolygons(lb))
                for (int i = 1; i + 1 < p.Vertices.Length; i++) tris.Add(Make(p.Vertices[0], p.Vertices[i], p.Vertices[i + 1]));
            foreach (var v in geo.GetLandblockGeometry((lb << 16) | 1u))
            {
                if (rooms.Contains(v) || v.MeshTriangles == null) continue;
                if (v.Max.X < x0 || v.Min.X > x0 + 192 || v.Max.Y < y0 || v.Min.Y > y0 + 192) continue;
                for (int i = 0; i + 2 < v.MeshTriangles.Length; i += 3)
                    tris.Add(Make(v.MeshTriangles[i], v.MeshTriangles[i + 1], v.MeshTriangles[i + 2]));
            }

            var walls = tris.Where(w =>
            {
                var n = Vector3.Cross(w.B - w.A, w.C - w.A);
                float len = n.Length();
                return len > 2f && Math.Abs(n.Z) / len < 0.3f && w.Max.Z - w.Min.Z >= 3f;
            }).ToList();
            if (walls.Count == 0) continue;

            var rnd = new Random((int)lb * 31 + 7);
            int made = 0;
            for (int tries = 0; tries < 3000 && made < 150; tries++)
            {
                var w = walls[rnd.Next(walls.Count)];
                var n = Vector3.Cross(w.B - w.A, w.C - w.A);
                n = new Vector3(n.X, n.Y, 0); n = n / n.Length();
                if (rnd.Next(2) == 0) n = n * -1f;
                var side = new Vector3(-n.Y, n.X, 0);
                // A point on the wall a standing character's chest is level with: over the ground at its foot.
                float r1 = (float)Math.Sqrt(rnd.NextDouble()), r2 = (float)rnd.NextDouble();
                var q = w.A * (1 - r1) + w.B * (r1 * (1 - r2)) + w.C * (r1 * r2);
                float near = new[] { 0.48f, 0.55f, 0.8f }[rnd.Next(3)];
                var a = q + n * near;
                float ga = geo.GetTerrainZWorld(a.X, a.Y);
                if (float.IsNaN(ga)) continue;
                q.Z = ga + 1f; a.Z = ga;
                float far = new[] { 1f, 3f, 8f, 15f }[rnd.Next(4)];
                var b = q - n * far + side * (((float)rnd.NextDouble() * 2 - 1) * far * 1.5f);
                float gb = geo.GetTerrainZWorld(b.X, b.Y);
                if (float.IsNaN(gb) || Math.Abs(gb - ga) > 2f) continue;
                b.Z = gb;
                var from = a + new Vector3(0, 0, 1); var to = b + new Vector3(0, 0, 1);
                float d = (to - from).Length();
                if (d < 1.2f || d > 40f) continue;
                if (Crowded(from, tris) || Crowded(to, tris)) continue;
                var dir = (to - from) / d;
                if (geo.RaycastLandscape(from, dir, d, out _, out _, out _)) continue;
                made++;

                bool truth = Crosses(tris, from, to, out float at);
                bool plugin = fsm.IsPathBlocked((lb << 16) | 1u, a, b, TargetingFSM.AttackType.Linear, out _);
                if (truth)
                {
                    blocked++;
                    if (plugin) continue;
                    missed++;
                    byBlock[lb] = byBlock.GetValueOrDefault(lb) + 1;
                    if (list) Console.WriteLine($"  {lb:X4} miss a=({a.X:F2},{a.Y:F2},{a.Z:F2}) b=({b.X:F2},{b.Y:F2},{b.Z:F2}) d={d:F1} wall at {at:F2}");
                    continue;
                }
                clear++;
                var lat = Vector3.Cross(dir, new Vector3(0, 0, 1)); lat = lat / lat.Length() * Radius;
                // From 0.6 m out: nearer, the offset line starts in the wall the character leans on.
                var s = from + dir * 0.6f; var e = to - dir * 0.4f;
                if (!Crosses(tris, s + lat, e + lat, out _) && !Crosses(tris, s - lat, e - lat, out _)) continue;
                grazes++;
                if (!plugin) grazeClear++;
            }
        }
        Console.Error.WriteLine();
        Console.WriteLine($"lines through a wall, standing against it: {blocked}, MISSED (plugin says clear): {missed}");
        Console.WriteLine($"lines clear of it: {clear}; of those passing within {Radius} m of a wall or corner: {grazes}, plugin says clear: {grazeClear}");
        Console.WriteLine("most missed: " + string.Join(" ", byBlock.OrderByDescending(k => k.Value).Take(15).Select(k => $"{k.Key:X4}:{k.Value}")));
        return 0;
    }

    private static bool Crowded(Vector3 o, List<Tri> tris)
    {
        for (int k = 0; k < 16; k++)
        {
            double ang = k * Math.PI / 8;
            var end = o + new Vector3((float)Math.Cos(ang), (float)Math.Sin(ang), 0) * 0.45f;
            if (Crosses(tris, o, end, out _)) return true;
        }
        return false;
    }

    private static bool Crosses(List<Tri> tris, Vector3 from, Vector3 to, out float first)
    {
        first = float.MaxValue;
        float d = (to - from).Length();
        var dir = (to - from) / d;
        var lo = Vector3.Min(from, to); var hi = Vector3.Max(from, to);
        foreach (var w in tris)
        {
            if (w.Max.X < lo.X || w.Min.X > hi.X || w.Max.Y < lo.Y || w.Min.Y > hi.Y || w.Max.Z < lo.Z || w.Min.Z > hi.Z) continue;
            var e1 = w.B - w.A; var e2 = w.C - w.A;
            var h = Vector3.Cross(dir, e2);
            float det = Vector3.Dot(e1, h);
            if (Math.Abs(det) < 1e-7f) continue;
            var s = from - w.A;
            float u = Vector3.Dot(s, h) / det;
            var q = Vector3.Cross(s, e1);
            float v = Vector3.Dot(dir, q) / det;
            if (u < 0 || v < 0 || u + v > 1) continue;
            float t = Vector3.Dot(e2, q) / det;
            if (t >= 0 && t <= d) first = Math.Min(first, t);
        }
        return first < float.MaxValue;
    }

    private static int Arg(string[] args, string name, int dflt)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? int.Parse(args[i + 1]) : dflt;
    }

    private static Tri Make(Vector3 a, Vector3 b, Vector3 c) => new()
    {
        A = a, B = b, C = c,
        Min = Vector3.Min(a, Vector3.Min(b, c)),
        Max = Vector3.Max(a, Vector3.Max(b, c)),
    };
}
