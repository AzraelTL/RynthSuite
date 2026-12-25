using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// 2026-12-24: "couldn't tell" was "clear". A landblock whose load threw kept the walls it had got to, for the
// session; open country with nothing standing on it never had its hills looked at.
internal static class Unread
{
    public static int Check(TargetingFSM fsm, GeometryLoader geo)
    {
        Console.WriteLine();
        Console.WriteLine("=== Walls that couldn't be read, and bare hills ===");
        int fails = 0;
        void Ok(bool ok, string what) { Console.WriteLine($"     [{(ok ? "ok" : "FAIL")}]   {what}"); if (!ok) fails++; }
        const TargetingFSM.AttackType Bolt = TargetingFSM.AttackType.Linear;

        // Two feet apart on the flat of Holtburg's landblock, then in the hive (whose coordinates run outside its landblock).
        float hx = 0xA9 * 192f + 96f, hy = 0xB4 * 192f + 96f;
        var at = new Vector3(hx, hy, geo.GetTerrainZWorld(hx, hy)); var near = new Vector3(hx + 0.6f, hy, geo.GetTerrainZWorld(hx + 0.6f, hy));
        var next = new Vector3(hx + 130f, hy, geo.GetTerrainZWorld(hx + 130f, hy));
        uint field = 0xA9B40024, hive = 0x63460100;
        float far = fsm.MaxScanDistanceMeters;
        fsm.MaxScanDistanceMeters = 200f;
        long retry = GeometryLoader.UnreadRetryMs;
        try
        {
            GeometryLoader.UnreadRetryMs = 0;
            foreach (var (cell, bad, a, b, what) in new[] { (field, 0xA9B4u, at, near, "outdoors"), (field, 0xAAB4u, at, next, "outdoors, the target's landblock"), (hive, 0x6346u, at, near, "in a dungeon") })
            {
                geo.FlushCache();
                fsm.IsPathBlocked(cell, a, b, Bolt, out var d);
                Ok(!d.Unknown, what + ": read, there is an answer");
                geo.FlushCache();
                geo.FailLoad = key => key == bad;
                fsm.IsPathBlocked(cell, a, b, Bolt, out d);
                Ok(d.Unknown, what + ": not read, there is none");
                if (bad == 0xAAB4u)
                {
                    fsm.IsPathBlocked(cell, at, near, Bolt, out d);
                    Ok(!d.Unknown, "  and one that stays out of that landblock has its answer");
                }
                geo.FailLoad = null;
                fsm.IsPathBlocked(cell, a, b, Bolt, out d);
                Ok(!d.Unknown, what + ": tried again and read, there is one");
            }
        }
        finally { geo.FailLoad = null; GeometryLoader.UnreadRetryMs = retry; geo.FlushCache(); }

        // Landblocks with nothing on them or round them: a hill between two points 40 m apart.
        int bare = 0, hills = 0, passed = 0;
        for (uint x = 2; x < 0xFD && bare < 40; x += 3)
            for (uint y = 2; y < 0xFD && bare < 40; y += 3)
            {
                uint key = (x << 8) | y;
                float ox = x * 192f, oy = y * 192f;
                var hill = Hill(geo, ox, oy);
                if (hill == null || geo.GetLandblockGeometry((key << 16) | 1).Count != 0) continue;
                bare++;
                foreach (var (a, b) in hill)
                {
                    hills++;
                    if (!fsm.IsPathBlocked((key << 16) | 1, a, b, Bolt, out _)) passed++;
                }
            }
        fsm.MaxScanDistanceMeters = far;
        Ok(hills > 0, $"{bare} bare landblocks, {hills} lines through a hill");
        Ok(passed == 0, $"each is blocked ({passed} passed)");
        Ok(geo.DungeonLOS.RoomsUnread == 0, $"no room's walls failed to read ({geo.DungeonLOS.RoomsUnread})");
        return fails;
    }

    // Chest to chest at least 2 m under the ground somewhere on the way.
    private static List<(Vector3, Vector3)>? Hill(GeometryLoader geo, float ox, float oy)
    {
        List<(Vector3, Vector3)>? found = null;
        for (float x = 20; x <= 130; x += 22)
            for (float y = 10; y < 190; y += 30)
            {
                float za = geo.GetTerrainZWorld(ox + x, oy + y), zb = geo.GetTerrainZWorld(ox + x + 40, oy + y);
                for (float t = 0.2f; t < 0.9f; t += 0.1f)
                    if (geo.GetTerrainZWorld(ox + x + 40 * t, oy + y) > za + (zb - za) * t + 3f)
                    {
                        (found ??= new()).Add((new Vector3(ox + x, oy + y, za), new Vector3(ox + x + 40, oy + y, zb)));
                        break;
                    }
            }
        return found;
    }
}
