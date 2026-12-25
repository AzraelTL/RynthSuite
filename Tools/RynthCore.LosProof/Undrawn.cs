using System;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// 2026-12-23: cells where AC collides with a polygon it doesn't draw as a wall, so LOS had nothing there
// and spells and arrows went into it: walls with no drawn surface (0x5652), a floor with none (0x594B),
// a floor drawn and listed as a portal that is solid (0x0143). Spots from --walls --list.
internal static class Undrawn
{
    public static int Check(TargetingFSM fsm)
    {
        Console.WriteLine("\n=== Collision polygons that aren't drawn as walls ===");
        var lines = new (string What, uint Cell, float[] P)[]
        {
            ("wall, 0x5652",  0x56520148, new[] { 16601.01f, 15595.61f, -95.20f, 16612.47f, 15611.99f, -95.20f }),
            ("wall, 0x5652",  0x5652014B, new[] { 16608.07f, 15606.67f, -95.20f, 16596.54f, 15597.17f, -95.63f }),
            ("floor, 0x594B", 0x594B0168, new[] { 17099.56f, 14290.19f, 11.61f, 17102.45f, 14285.58f, 12.44f }),
            ("floor, 0x0143", 0x014301B7, new[] { 235.90f, 12816.10f, 6.80f, 234.17f, 12817.80f, 4.80f }),
        };
        int missed = 0;
        foreach (var (what, cell, p) in lines)
        {
            bool blocked = fsm.IsPathBlocked(cell, new Vector3(p[0], p[1], p[2]), new Vector3(p[3], p[4], p[5]),
                                             TargetingFSM.AttackType.Linear, out _);
            Console.WriteLine($"     [{(blocked ? "ok" : "FAIL")}]   {what}: blocked");
            if (!blocked) missed++;
        }
        return missed;
    }
}
