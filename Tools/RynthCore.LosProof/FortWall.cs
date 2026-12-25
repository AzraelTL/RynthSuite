using System;
using System.Collections.Generic;
using System.Reflection;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// The Drudge Fort's wall pieces are creatures the server places; no dat has them. CombatManager.Walls.cs
// puts their model (0x020016F7) where each stands: here one of them, at its retail spot in landblock 0xB89E.
internal static class FortWall
{
    public static int Check(TargetingFSM fsm, GeometryLoader geo)
    {
        Console.WriteLine();
        Console.WriteLine("=== A wall the server places (Drudge Fort, 0xB89E) ===");
        var at = new Vector3(0xB8 * 192 + 156f, 0x9E * 192 + 106.8f, 67.125f);
        var mesh = new List<BoundingVolume>();
        geo.AddPlacedCollision(0x020016F7, new Frame { OriginX = at.X, OriginY = at.Y, OriginZ = at.Z, RotW = 1 }, 1f, 0, 0, mesh);
        var live = typeof(TargetingFSM).GetField("_liveNow", BindingFlags.Instance | BindingFlags.NonPublic);
        // Feet on the ground: the wall stands on a slope.
        Vector3 On(float dx, float dy) => new(at.X + dx, at.Y + dy, geo.GetTerrainZWorld(at.X + dx, at.Y + dy));
        var from = On(0, -4);
        var to = On(0, 4);
        const uint cell = 0xB89E0035;
        bool without = fsm.IsPathBlocked(cell, from, to, TargetingFSM.AttackType.Linear, out _);
        live.SetValue(fsm, mesh);
        bool with = fsm.IsPathBlocked(cell, from, to, TargetingFSM.AttackType.Linear, out _);
        live.SetValue(fsm, null);
        bool beside = fsm.IsPathBlocked(cell, On(-6, -4), On(-6, 4), TargetingFSM.AttackType.Linear, out _)
                   && fsm.IsPathBlocked(cell, On(6, -4), On(6, 4), TargetingFSM.AttackType.Linear, out _);
        var up = new Vector3(0, 0, 1);
        bool past = RaycastEngine.IsLinearPathBlocked(On(6, -4) + up, On(6, 4) + up, mesh);
        int fails = 0;
        void Ok(bool ok, string what) { Console.WriteLine($"     [{(ok ? "ok" : "FAIL")}]   {what}"); if (!ok) fails++; }
        Ok(mesh.Count == 1, "the wall's model has collision polygons");
        Ok(!without, "the dats alone leave a gap there");
        Ok(with, "with the live wall's polygons, a line across it is blocked");
        Ok(beside, "the fort's own walls stand on both sides of the gap it fills");
        Ok(!past, "the live wall itself ends where its model does (8 m wide)");

        // A shot at the wall itself. The wrong cut of the ground (Ground.cs) had its foot 1.8 m under a slope.
        Ok(!fsm.IsPathBlocked(cell, On(0, -15), at, TargetingFSM.AttackType.Linear, out _), "the wall can be shot at from 15 m");

        // The server lets a shot through every creature but its target, and these walls are creatures; a body stops.
        var read = typeof(TargetingFSM).GetMethod("ReadLiveWalls", BindingFlags.Instance | BindingFlags.NonPublic);
        fsm.LiveWalls = _ => mesh;
        bool Across(TargetingFSM.AttackType type)
        {
            read.Invoke(fsm, new object[] { 2u, type });
            return fsm.IsPathBlocked(cell, from, to, type, out _);
        }
        Ok(!Across(TargetingFSM.AttackType.Linear) && !Across(TargetingFSM.AttackType.BowArc) && !Across(TargetingFSM.AttackType.MagicArc),
           "a shot at a monster behind it goes through");
        Ok(Across(TargetingFSM.AttackType.Melee), "melee at that monster is blocked");
        fsm.LiveWalls = null;
        live.SetValue(fsm, null);
        return fails;
    }
}
