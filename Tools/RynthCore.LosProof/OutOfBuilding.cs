using System;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// 2026-12-23: a character in a house or a tower stands in a cell like a dungeon's, and got its own landblock only
// and no hills. Of 4,912 shots out of buildings that read clear, 493 went into a hillside.
internal static class OutOfBuilding
{
    public static int Check(TargetingFSM fsm, GeometryLoader geo)
    {
        Console.WriteLine();
        Console.WriteLine("=== Shots out of a building ===");
        int fails = 0;
        void Ok(bool ok, string what) { Console.WriteLine($"     [{(ok ? "ok" : "FAIL")}]   {what}"); if (!ok) fails++; }
        // Room, where the character stands, where the target does (landblock metres).
        var hills = new (uint Room, float[] P)[]
        {
            (0x24BC0103, new[] { 153.5f, 107.0f, 48.7f, 170.1f, 112.1f, 43.9f }),
            (0x3C980101, new[] { 157.6f, 30.4f, 83.0f, 172.6f, 13.5f, 78.2f }),
            (0x3C980103, new[] { 152.0f, 33.8f, 82.0f, 150.0f, 52.2f, 79.9f }),
        };
        foreach (var (room, p) in hills)
        {
            float gx = (room >> 24) * 192f, gy = ((room >> 16) & 0xFF) * 192f;
            var from = new Vector3(gx + p[0], gy + p[1], p[2]); var to = new Vector3(gx + p[3], gy + p[4], p[5]);
            fsm.IsPathBlocked(room, from, to, TargetingFSM.AttackType.Linear, out var d);
            Ok(d.TerrainBlocked, $"0x{room:X8}: the hill between is seen from inside");
        }
        // A hill only the wrong cut of the ground had (Ground.cs): the real one is 1.15 m under this line.
        var over = new Vector3(0x4A * 192f + 114.4f, 0xE1 * 192f + 61.3f, 59.0f);
        fsm.IsPathBlocked(0x4AE10105, over, new Vector3(0x4A * 192f + 139.7f, 0xE1 * 192f + 32.1f, 59.3f), TargetingFSM.AttackType.Linear, out var open);
        Ok(!open.TerrainBlocked, "0x4AE10105: no hill where there is none");
        Ok(geo.RoomSeesOutside(0x24BC0103) && !geo.RoomSeesOutside(0x63460102), "a house's room sees outside, a dungeon's doesn't");
        return fails;
    }
}
