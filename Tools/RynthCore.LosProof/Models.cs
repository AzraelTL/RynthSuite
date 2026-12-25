using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// --models: every GfxObj with physics that the loader fails to read whole, and every landblock's
// buildings and objects that end up with fewer triangles than their models have.
internal static class Models
{
    public static int Run(GeometryLoader geo)
    {
        const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
        var load = typeof(GeometryLoader).GetMethod("LoadGfxObjMesh", F);
        int with = 0, failed = 0;
        var bad = new HashSet<uint>();
        foreach (var e in geo.PortalDat.EnumerateEntries())
        {
            uint id = e.ObjectId;
            if ((id >> 24) != 0x01) continue;
            var data = geo.PortalDat.GetFileData(id);
            if (data == null || data.Length < 8 || (BitConverter.ToUInt32(data, 4) & 1) == 0) continue;
            with++;
            if (load.Invoke(geo, new object[] { id }) == null) { failed++; bad.Add(id); }
        }
        Console.WriteLine($"GfxObj with physics: {with}, not read: {failed} {string.Join(" ", bad.Take(20).Select(i => i.ToString("X8")))}");

        var build = typeof(GeometryLoader).GetMethod("GetBuildingCompositeVolumes", F);
        var placed = new Dictionary<uint, int>();
        for (uint lb = 0; lb <= 0xFFFF; lb++)
        {
            var info = geo.CellDat.GetFileData((lb << 16) | 0xFFFE);
            if (info == null || info.Length < 16) continue;
            int off = 12 + 32 * (int)BitConverter.ToUInt32(info, 8);
            if (off + 4 > info.Length) continue;
            int n = BitConverter.ToUInt16(info, off), b = off + 4;
            for (int i = 0; i < n && b + 40 <= info.Length; i++)
            {
                uint model = BitConverter.ToUInt32(info, b);
                placed[model] = placed.GetValueOrDefault(model) + 1;
                uint portals = BitConverter.ToUInt32(info, b + 36);
                b += 40;
                for (uint p = 0; p < portals && b + 8 <= info.Length; p++)
                    b += (8 + BitConverter.ToUInt16(info, b + 6) * 2 + 3) & ~3;
            }
        }
        int box = 0, none = 0, capped = 0;
        foreach (var (model, count) in placed)
        {
            var v = (List<BoundingVolume>)build.Invoke(geo, new object[] { model });
            int tris = v.Sum(x => (x.MeshTriangles?.Length ?? 0) / 3);
            if (v.Count == 0) { none += count; Console.WriteLine($"  nothing for {model:X8} ({count} placed)"); }
            else if (tris == 0) { box += count; Console.WriteLine($"  no triangles for {model:X8} ({count} placed): {v[0].Type}"); }
            else if (tris >= 10000) { capped += count; Console.WriteLine($"  capped: {model:X8} ({count} placed) {tris}"); }
        }
        Console.WriteLine($"building models {placed.Count}, buildings {placed.Values.Sum()}: no volume {none}, no triangles {box}, at the triangle cap {capped}");
        return 0;
    }
}
