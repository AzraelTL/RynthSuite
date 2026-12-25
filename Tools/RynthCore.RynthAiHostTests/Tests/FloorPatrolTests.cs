using System;
using System.Collections.Generic;

using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Raycasting;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The floor map the dungeon patrol is laid on (DungeonFloorMap, 2026-12-15), on a small dungeon made here:
//
//   cell 1  a room x 0..10, y 0..10, floor at 0
//   cell 2  a ramp x 10..20, y 3..7, up from 0 to 5 (27 degrees)
//   cell 3  a room x 20..30, y 0..10, floor at 5
//   cell 4  a room x 0..10, y 10..20, floor at -6: an opening from cell 1 over a 6 m drop
// and the doors the patrol can't open (RynthAiPlugin.PatrolDoors.cs). The laps on the real dungeons are walked by the
// game's physics outside these tests.
internal static class FloorPatrolTests
{
    public static void Register(Runner r)
    {
        r.Add("floor map: up a ramp to the next floor, the heights the ramp's own; not over a 6 m drop", RampAndDrop);
        r.Add("floor map: a straight walk follows the floor and ends on its level, not under or over it", EndsOnItsLevel);
        r.Add("floor map: an opening closed (a shut door) is not walked through, and is again once open", ShutOpening);
        r.Add("floor map: a wall across a room is walked round, not through", RoundAWall);
        r.Add("floor map: a route point on the floor at height 0 carries a height (0 means not recorded)", HeightZero);
        r.Add("floor map: a run along a wall closer than a body fits is no straight walk", AlongAWall);
        r.Add("floor map: a wall's corner standing out between two spots blocks the straight walk; there is a step aside", RoundACorner);
        r.Add("patrol: a portal the lap keeps clear of already doesn't lay a new one; one on it does", PortalOffTheLap);
        r.Add("patrol doors: the openings of a shut door are kept out of only in the dungeon the patrol is in", ShutDoorsKept);
    }

    private static Vector3 V(double x, double y, double z) => new((float)x, (float)y, (float)z);
    private static Vector3[] Floor(double x0, double y0, double x1, double y1, double z0, double z1) => new[] { V(x0, y0, z0), V(x1, y0, z1), V(x1, y1, z1), V(x0, y1, z0) };
    private static Vector3[] Wall(double x0, double y0, double x1, double y1, double z0, double z1) => new[] { V(x0, y0, z0), V(x1, y1, z0), V(x1, y1, z1), V(x0, y0, z1) };

    private static DungeonFloorMap Dungeon(params Vector3[][] more)
    {
        var polys = new List<(uint Cell, Vector3[] Verts)>
        {
            (1, Floor(0, 0, 10, 10, 0, 0)), (2, Floor(10, 3, 20, 7, 0, 5)), (3, Floor(20, 0, 30, 10, 5, 5)), (4, Floor(0, 10, 10, 20, -6, -6)),
            (1, Wall(10, 0, 10, 3, 0, 4)), (1, Wall(10, 7, 10, 10, 0, 4)), (2, Wall(10, 3, 20, 3, 0, 9)), (2, Wall(10, 7, 20, 7, 0, 9)),
            (3, Wall(20, 0, 20, 3, 5, 9)), (3, Wall(20, 7, 20, 10, 5, 9)),
        };
        foreach (var p in more) polys.Add((1u, p));
        return DungeonFloorMap.Build(0, polys, null, new (uint A, uint B)[] { (1, 2), (2, 3), (1, 4) })!;
    }

    private static void RampAndDrop()
    {
        var m = Dungeon();
        int from = m.Stand(5, 5, 0), top = m.Stand(25, 5, 5), low = m.Stand(5, 15, -6);
        Check.True(from >= 0 && top >= 0 && low >= 0, "a place to stand in each room");
        var reach = m.Reach(from);
        Check.True(reach[top], "the upper room is walked to");
        Check.False(reach[low], "the room under the drop isn't");
        var path = m.Path(from, top, 1.0);
        Check.True(path != null, "a way up");
        foreach (int s in path!)
        {
            var (x, y, z) = m.At(s);
            double floor = x <= 10 ? 0 : x >= 20 ? 5 : (x - 10) / 2;
            Check.Near(z, floor, 0.05, $"the height at ({x:F1},{y:F1}) is the floor's");
        }
        Check.True(m.Path(from, low, 1.0) == null, "no way to the room under the drop");
    }

    private static void EndsOnItsLevel()
    {
        var m = Dungeon();
        Check.True(m.StraightWalk(5, 5, 0, 25, 5, 0.5, out double z), "straight up the ramp");
        Check.Near(z, 5, 0.05, "ends on the upper floor");
        Check.False(m.StraightWalk(5, 5, 0, 5, 15, 0.5, out _), "not over the drop");
    }

    private static void ShutOpening()
    {
        var m = Dungeon();
        int from = m.Stand(5, 5, 0), top = m.Stand(25, 5, 5);
        var shut = new DungeonFloorMap.Avoid { Openings = new HashSet<ulong> { DungeonFloorMap.PairKey(2, 1) } };
        Check.True(m.Path(from, top, 1.0, shut) == null, "no way through the shut opening");
        Check.False(m.Reach(from, shut)[top], "nor is the far side reached");
        Check.False(m.StraightWalk(5, 5, 0, 25, 5, 0.5, out _, shut), "nor walked straight to");
        Check.True(m.Path(from, top, 1.0) != null, "open again: the way is back");
    }

    private static void RoundAWall()
    {
        var m = Dungeon(Wall(5, 0, 5, 7, 0, 4));   // 3 m left to go round
        Check.False(m.StraightWalk(2, 2, 0, 8, 2, 0.5, out _), "not straight through");
        var path = m.Path(m.Stand(2, 2, 0), m.Stand(8, 2, 0), 1.0);
        Check.True(path != null, "a way round");
        foreach (int s in path!) { var (x, y, _) = m.At(s); Check.True(Math.Abs(x - 5) > 0.3 || y > 7.3, $"({x:F1},{y:F1}) isn't in the wall"); }
    }

    private static void HeightZero()
    {
        Check.True(DungeonPathfinder.RouteZ(0) != 0 && Math.Abs(DungeonPathfinder.RouteZ(0)) < 0.05, "0: written just over it");
        Check.Eq(DungeonPathfinder.RouteZ(-6), -6.0, "any other: as it is");
    }

    private static void AlongAWall()
    {
        var m = Dungeon();   // the ramp's side wall at y = 3
        Check.True(m.StraightWalk(8, 4.2, 0, 22, 4.2, 0.34, out _), "1.2 m off it: clear");
        Check.False(m.StraightWalk(8, 3.3, 0, 22, 3.3, 0.2, out _), "0.3 m off it: not, whatever room is asked for");
    }

    private static void RoundACorner()
    {
        var m = Dungeon(Wall(5, 0, 5, 5, 0, 4));   // its end at (5, 5)
        Check.False(m.StraightWalk(3, 5.3, 0, 7, 5.3, 0.0, out _), "0.3 m past its end: a body doesn't fit");
        Check.True(m.StraightWalk(3, 6.2, 0, 7, 6.2, 0.0, out _), "1.2 m past it: it does");
        int aside = m.StepAside(4.4, 5.2, 0, 8, 4);
        Check.True(aside >= 0, "a step aside from beside it");
        var (x, y, _) = m.At(aside);
        Check.True(m.StraightWalk(x, y, 0, 8, 4, 0.0, out _), $"the walk on from ({x:F1},{y:F1}) is clear");
    }

    private static void PortalOffTheLap()
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
        var p = new RynthAiPlugin();
        var lap = new NavRouteParser { RouteType = NavRouteType.Circular };
        foreach (var (x, y) in new[] { (100.0, 100.0), (120.0, 100.0), (120.0, 120.0) })
            lap.Points.Add(new NavPoint { NS = DungeonGeometry.WorldToNav(y), EW = DungeonGeometry.WorldToNav(x), Z = 0.01 / 240 });
        typeof(RynthAiPlugin).GetField("_dunPatrolRoute", any)!.SetValue(p, lap);
        bool Clear(double x, double y) => (bool)typeof(RynthAiPlugin).GetMethod("PatrolKeepsClearOf", any)!.Invoke(p, new object[] { new PatrolPortal { X = x, Y = y, Z = 0, Radius = 3.5 } })!;
        Check.True(Clear(110, 90.5), "9.5 m off the lap");
        Check.False(Clear(110, 98), "2 m off it");
    }

    private static void ShutDoorsKept()
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
        var p = new RynthAiPlugin();
        T Get<T>(string f) => (T)typeof(RynthAiPlugin).GetField(f, any)!.GetValue(p)!;
        void Set(string f, object v) => typeof(RynthAiPlugin).GetField(f, any)!.SetValue(p, v);
        HashSet<ulong>? Shut() => (HashSet<ulong>?)typeof(RynthAiPlugin).GetMethod("PatrolShutOpenings", any)!.Invoke(p, null);
        Set("_dunPatrolActive", true); Set("_dunPatrolLandblock", 0x5B46u); Set("_dunPatrolStuckLb", 0x5B46u);
        Check.True(Shut() == null, "nothing shut: nothing kept out of");
        ulong key = DungeonFloorMap.PairKey(1, 2);
        Get<Dictionary<uint, HashSet<ulong>>>("_dunPatrolShutDoors")[7] = new HashSet<ulong> { key };
        Check.True(Shut()?.Contains(key) == true, "the shut door's opening");
        Set("_dunPatrolLandblock", 0x00C7u);
        Check.True(Shut() == null, "another dungeon: not there");
    }
}
