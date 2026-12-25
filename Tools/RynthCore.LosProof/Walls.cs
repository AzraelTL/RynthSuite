using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// --walls [hex landblock ...] [--every N] [--pairs N] [--list]
//
// The plugin's verdict against the game's own collision shapes, over many dungeon landblocks. Ground
// truth is every physics polygon of the landblock's EnvCells (plus, apart, the placed objects); the
// two ends are feet spots on walkable physics floor. Each miss (truth blocked, plugin clear) is put
// down to a cause.
internal static class Walls
{
    private sealed class Tri
    {
        public Vector3 A, B, C, Min, Max;
        public uint Cell;
    }

    private sealed class Totals
    {
        public int Blocks, Cells, CellsNoPhysics, CellsNoRender, Pairs, Blocked, Missed, Open, FalseBlock;
        public int MissNearShooter, MissNearTarget, MissNoMesh, MissNearHid, MissOther;
        public int WallSamples, WallSamplesUncovered;
        public readonly Dictionary<uint, int> ByBlock = new();
    }

    public static int Run(GeometryLoader geo, string[] args)
    {
        int every = Arg(args, "--every", 1), perBlock = Arg(args, "--pairs", 300);
        bool list = args.Contains("--list");
        var wanted = args.Where(a => a.Length == 4 && uint.TryParse(a, System.Globalization.NumberStyles.HexNumber, null, out _))
                         .Select(a => Convert.ToUInt32(a, 16)).ToList();
        if (wanted.Count == 0)
        {
            var all = new List<uint>();
            for (uint lb = 0; lb <= 0xFFFF; lb++)
                if (geo.CellDat.GetLandblockCellIds(lb).Count >= 8) all.Add(lb);
            wanted = all.Where((_, i) => i % every == 0).ToList();
            Console.WriteLine($"{all.Count} landblocks with 8+ EnvCells; testing {wanted.Count}");
        }

        bool outdoor = args.Contains("--outdoor");
        if (outdoor && !args.Any(a => a.Length == 4 && a.All(Uri.IsHexDigit)))
        {
            var town = new List<uint>();
            for (uint lb = 0; lb <= 0xFFFF; lb++)
            {
                var info = geo.CellDat.GetFileData((lb << 16) | 0xFFFE);
                if (info == null || info.Length < 16) continue;
                int off = 12 + 32 * (int)BitConverter.ToUInt32(info, 8);
                if (off + 2 <= info.Length && BitConverter.ToUInt16(info, off) >= 3) town.Add(lb);
            }
            wanted = town.Where((_, i) => i % every == 0).ToList();
            Console.WriteLine($"{town.Count} landblocks with 3+ buildings; testing {wanted.Count}");
        }

        var t = new Totals();
        var fsm = new TargetingFSM(geo, new BlacklistManager());
        foreach (uint lb in wanted)
        {
            One(geo, fsm, lb, perBlock, list, outdoor, t);
            if (++t.Blocks % 25 == 0) { geo.FlushCache(); Console.Error.Write($"\r{t.Blocks}/{wanted.Count}"); }
        }
        Console.Error.WriteLine();

        Console.WriteLine($"blocks {t.Blocks}, cells {t.Cells}: no physics polygons {t.CellsNoPhysics}, no render polygons {t.CellsNoRender}");
        Console.WriteLine($"physics wall sample points {t.WallSamples}, with no plugin wall within 0.2 m: {t.WallSamplesUncovered}");
        Console.WriteLine($"lines through a physics polygon: {t.Blocked}, MISSED (plugin says clear): {t.Missed}");
        Console.WriteLine($"  crossing under 0.5 m from the shooter: {t.MissNearShooter}");
        Console.WriteLine($"  crossing under 0.3 m from the target:  {t.MissNearTarget}");
        Console.WriteLine($"  no plugin triangle on the line at all: {t.MissNoMesh}");
        Console.WriteLine($"  plugin had the triangle, a nearer hit in the same mesh hid it: {t.MissNearHid}");
        Console.WriteLine($"  other: {t.MissOther}");
        Console.WriteLine($"open lines: {t.Open}, plugin blocked anyway: {t.FalseBlock}");
        Console.WriteLine("most missed: " + string.Join(" ", t.ByBlock.OrderByDescending(k => k.Value).Take(15).Select(k => $"{k.Key:X4}:{k.Value}")));
        return 0;
    }

    private static int Arg(string[] args, string name, int dflt)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? int.Parse(args[i + 1]) : dflt;
    }

    private static void One(GeometryLoader geo, TargetingFSM fsm, uint lb, int perBlock, bool list, bool outdoor, Totals t)
    {
        var cellIds = geo.CellDat.GetLandblockCellIds(lb).Where(c => (c & 0xFFFF) >= 0x100 && (c & 0xFFFF) < 0xFFFE).ToList();
        var physics = geo.DungeonLOS.GetDungeonCollisionPolygons(lb);
        if (outdoor)
        {
            // The buildings and placed objects too: their meshes (--models shows they are read whole).
            var rooms = new HashSet<BoundingVolume>(geo.DungeonLOS.GetDungeonWalls(lb));
            float x0 = (lb >> 8) * 192f, y0 = (lb & 0xFF) * 192f;
            foreach (var v in geo.GetLandblockGeometry((lb << 16) | 0x0001))
            {
                if (rooms.Contains(v) || v.MeshTriangles == null) continue;
                if (v.Center.X < x0 || v.Center.X >= x0 + 192 || v.Center.Y < y0 || v.Center.Y >= y0 + 192) continue;
                for (int i = 0; i + 2 < v.MeshTriangles.Length; i += 3)
                    physics.Add(new DungeonLOS.MapPolygon { Vertices = new[] { v.MeshTriangles[i], v.MeshTriangles[i + 1], v.MeshTriangles[i + 2] } });
            }
        }
        var render = geo.DungeonLOS.GetDungeonMapPolygons(lb);
        t.Cells += cellIds.Count;
        var withPhysics = physics.Select(p => p.CellId).ToHashSet();
        var withRender = render.Select(p => p.CellId).ToHashSet();
        t.CellsNoPhysics += cellIds.Count(c => !withPhysics.Contains(c));
        t.CellsNoRender += cellIds.Count(c => !withRender.Contains(c));
        if (physics.Count == 0) return;
        physics = physics.ToList();

        var tris = new List<Tri>();
        var floors = new List<Tri>();
        foreach (var p in physics)
        {
            var v = p.Vertices;
            for (int i = 1; i + 1 < v.Length; i++)
            {
                var tri = Make(v[0], v[i], v[i + 1], p.CellId);
                tris.Add(tri);
                if (DungeonLOS.IsWalkableFloor(v)) floors.Add(tri);
            }
        }
        var geometry = geo.GetLandblockGeometry((lb << 16) | (outdoor ? 1u : 0x100u));
        if (outdoor)
        {
            // Open ground within 6 m of a building or object, as floor to stand on.
            foreach (var w in tris.Where((_, i) => i % 40 == 0).ToList())
                for (int k = 0; k < 2; k++)
                {
                    float x = w.A.X + ((k * 7 + w.A.GetHashCode()) % 12 - 6), y = w.A.Y + ((k * 13 + w.B.GetHashCode()) % 12 - 6);
                    float z = geo.GetTerrainZWorld(x, y);
                    if (float.IsNaN(z)) continue;
                    floors.Add(Make(new Vector3(x - 1, y - 1, z), new Vector3(x + 1, y - 1, z), new Vector3(x, y + 1, z), 0));
                }
        }
        if (floors.Count == 0) return;

        // Every physics wall should have a plugin wall on it.
        var rnd = new Random((int)lb * 7919 + 1);
        foreach (var w in tris)
        {
            var n = Vector3.Cross(w.B - w.A, w.C - w.A);
            float len = n.Length();
            if (len < 0.5f || Math.Abs(n.Z) / len > 0.5f) continue;     // small or not a wall
            n = n / len;
            var mid = (w.A + w.B + w.C) * (1f / 3f);
            t.WallSamples++;
            if (!geometry.Any(v => v.RayIntersect(mid - n * 0.2f, n, 0.4f, out _))) t.WallSamplesUncovered++;
        }

        // Feet spots on the floor.
        var areas = new float[floors.Count];
        float total = 0;
        for (int i = 0; i < floors.Count; i++)
        {
            total += Vector3.Cross(floors[i].B - floors[i].A, floors[i].C - floors[i].A).Length();
            areas[i] = total;
        }
        (Vector3 P, uint Cell) Spot()
        {
            int i = Array.BinarySearch(areas, (float)rnd.NextDouble() * total);
            if (i < 0) i = Math.Min(~i, floors.Count - 1);
            float r1 = (float)Math.Sqrt(rnd.NextDouble()), r2 = (float)rnd.NextDouble();
            var f = floors[i];
            return (f.A * (1 - r1) + f.B * (r1 * (1 - r2)) + f.C * (r1 * r2), f.Cell);
        }

        var chest = new Vector3(0, 0, 1f);
        // A body is 0.48 m round: no one stands nearer a wall than that.
        bool Crowded(Vector3 feet)
        {
            var o = feet + chest;
            for (int k = 0; k < 16; k++)
            {
                double ang = k * Math.PI / 8;
                var dir = new Vector3((float)Math.Cos(ang), (float)Math.Sin(ang), 0);
                foreach (var w in tris)
                {
                    if (w.Min.X > o.X + 0.45f || w.Max.X < o.X - 0.45f || w.Min.Y > o.Y + 0.45f || w.Max.Y < o.Y - 0.45f || w.Min.Z > o.Z || w.Max.Z < o.Z) continue;
                    if (Hit(o, dir, w, out float h) && h < 0.45f) return true;
                }
            }
            return false;
        }
        int made = 0;
        for (int tries = 0; tries < perBlock * 30 && made < perBlock; tries++)
        {
            var (a, ac) = Spot();
            var (b, _) = Spot();
            float d = (b - a).Length();
            if (d < 1.5f || d > 25f || Math.Abs(b.Z - a.Z) > 4f || Crowded(a) || Crowded(b)) continue;
            made++;
            t.Pairs++;
            var from = a + chest; var to = b + chest;
            var dir = (to - from) / d;
            var lo = Vector3.Min(from, to); var hi = Vector3.Max(from, to);

            float first = float.MaxValue, last = float.MinValue;
            foreach (var w in tris)
            {
                if (w.Max.X < lo.X || w.Min.X > hi.X || w.Max.Y < lo.Y || w.Min.Y > hi.Y || w.Max.Z < lo.Z || w.Min.Z > hi.Z) continue;
                if (!Hit(from, dir, w, out float h) || h > d) continue;
                first = Math.Min(first, h); last = Math.Max(last, h);
            }
            if (outdoor && geo.RaycastLandscape(from, dir, d, out _, out _, out _)) { made--; t.Pairs--; continue; }
            bool truth = first < float.MaxValue;
            bool blocked = fsm.IsPathBlocked(ac != 0 ? ac : (lb << 16) | 1u, a, b, TargetingFSM.AttackType.Linear, out _);
            if (!truth)
            {
                t.Open++;
                if (blocked) t.FalseBlock++;
                continue;
            }
            t.Blocked++;
            if (blocked) continue;
            t.Missed++;
            t.ByBlock[lb] = t.ByBlock.GetValueOrDefault(lb) + 1;

            string cause;
            bool anyFar = false, anyMesh = false;
            foreach (var v in geometry)
            {
                if (v.MeshTriangles == null) continue;
                for (int i = 0; i + 2 < v.MeshTriangles.Length; i += 3)
                {
                    var m = Make(v.MeshTriangles[i], v.MeshTriangles[i + 1], v.MeshTriangles[i + 2], 0);
                    if (!Hit(from, dir, m, out float h) || h > d) continue;
                    anyMesh = true;
                    if (h > 0.5f && h < d - 0.3f) anyFar = true;
                }
            }
            if (last <= 0.5f) { t.MissNearShooter++; cause = "near-shooter"; }
            else if (first >= d - 0.3f) { t.MissNearTarget++; cause = "near-target"; }
            else if (!anyMesh) { t.MissNoMesh++; cause = "no-mesh"; }
            else if (anyFar) { t.MissNearHid++; cause = "near-hid"; }
            else { t.MissOther++; cause = "other"; }
            if (list)
                Console.WriteLine($"  {lb:X4} {cause} cell {ac:X8} a=({a.X:F2},{a.Y:F2},{a.Z:F2}) b=({b.X:F2},{b.Y:F2},{b.Z:F2}) d={d:F1} wall at {first:F2}..{last:F2}");
        }
    }

    private static Tri Make(Vector3 a, Vector3 b, Vector3 c, uint cell) => new()
    {
        A = a, B = b, C = c, Cell = cell,
        Min = Vector3.Min(a, Vector3.Min(b, c)),
        Max = Vector3.Max(a, Vector3.Max(b, c)),
    };

    private static bool Hit(Vector3 o, Vector3 dir, Tri w, out float t)
    {
        t = 0;
        var e1 = w.B - w.A; var e2 = w.C - w.A;
        var h = Vector3.Cross(dir, e2);
        float det = Vector3.Dot(e1, h);
        if (Math.Abs(det) < 1e-7f) return false;
        float f = 1f / det;
        var s = o - w.A;
        float u = f * Vector3.Dot(s, h);
        if (u < 0 || u > 1) return false;
        var q = Vector3.Cross(s, e1);
        float v = f * Vector3.Dot(dir, q);
        if (v < 0 || u + v > 1) return false;
        t = f * Vector3.Dot(e2, q);
        return t >= 0;
    }
}
