using System;
using RynthCore.Plugin.RynthAi.Raycasting;
using RynthCore.TerrainData;

namespace RynthCore.LosProof;

// 2026-12-23: the hill test's ground cut every 24 m cell along the same diagonal; the client picks one per cell
// (CLandBlockStruct::ConstructPolygons, 0x00532A50). Half the uneven cells had the wrong ground, up to 100 m off.
internal static class Ground
{
    public static int Check(GeometryLoader geo)
    {
        Console.WriteLine();
        Console.WriteLine("=== The ground's height inside a cell ===");
        int fails = 0;
        void Ok(bool ok, string what) { Console.WriteLine($"     [{(ok ? "ok" : "FAIL")}]   {what}"); if (!ok) fails++; }
        int cells = 0, uneven = 0, wrong = 0, wrongRay = 0;
        foreach (uint key in new uint[] { 0xB89E, 0xC6B4, 0x0710, 0x24BC, 0x3C98, 0xA9B4 })
            for (int c = 0; c < 64; c++)
            {
                uint gx = (key >> 8) * 8 + (uint)(c >> 3), gy = (key & 0xFF) * 8 + (uint)(c & 7);
                float x0 = gx * 24f, y0 = gy * 24f;
                // The corners as the loader has them (a hair inside the landblock), and the client's hash.
                float H(int i, int j) => geo.GetTerrainZWorld(x0 + i * 23.999f, y0 + j * 23.999f);
                float sw = H(0, 0), se = H(1, 0), nw = H(0, 1), ne = H(1, 1);
                uint hash = unchecked(gy * (214614067u * gx + 1813693831u) - 1109124029u * gx - 1369149221u);
                bool swToNe = hash * 2.3283064e-10 >= 0.5;
                float want = swToNe ? (sw + ne) / 2 : (se + nw) / 2;   // the cell's middle lies on its cut
                cells++;
                if (Math.Abs(sw + ne - se - nw) > 0.5f) uneven++;
                if (Math.Abs(geo.GetTerrainZWorld(x0 + 12f, y0 + 12f) - want) > 0.05f) wrong++;
                float px = x0 + 9f, py = y0 + 7f, z = geo.GetTerrainZWorld(px, py);   // off the cut
                if (!geo.RaycastLandscape(new Vector3(px, py, z + 200f), new Vector3(0, 0, -1), 400f, out float d, out _, out _) || Math.Abs(d - 200f) > 0.05f) wrongRay++;
            }
        Ok(uneven > 50, $"{cells} cells, {uneven} of them uneven");
        Ok(wrong == 0, $"the middle of each lies on the client's cut ({wrong} wrong)");
        Ok(wrongRay == 0, $"and a ray down meets the same ground ({wrongRay} wrong)");
        return fails;
    }
}
