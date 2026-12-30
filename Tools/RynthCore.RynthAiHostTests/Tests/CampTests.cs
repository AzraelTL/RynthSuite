using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.Camp;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// Camp (2026-11-01): dungeons where players hold one spot and the monsters come back in the same
// places. Camp learns spots from where monsters are first seen (and the player marks them), picks a
// free one (no other player within the empty radius), walks there once and holds it; a player who
// comes later doesn't move it. The pure parts: the spots file, the grouping of spawn points, the
// stand point (clear floor nearest the group's centre, in sight of it, off the spawn points), the
// choice, the hold decision and the state machine; and CombatManager's SkipTarget leash.
internal static class CampTests
{
    public static void Register(Runner r)
    {
        r.Add("camp: a sighting within 3 m is the same spawn point (counted, moved to the mean); farther, a new one", Sightings);
        r.Add("camp: marking twice in one place adds one spot; forgetting a marked spot removes it", MarkAndForget);
        r.Add("camp: the spots file round-trips (marked, spawn, forget), per server folder and landblock; bad lines are skipped", FileRoundTrip);
        r.Add("camp: spawn points group by room (12 m links, floors apart stay apart)", Grouping);
        r.Add("camp: a group seen 3 times is a learned spot; marked spots first (M1..), learned by sightings (L1..)", BuildSpots);
        r.Add("camp: a marked spot in a learned group's room covers it; a forgotten learned spot isn't offered", CoveredAndForgotten);
        r.Add("camp: the stand point is clear floor nearest the centre, in sight of it, not on a spawn point", StandPoint);
        r.Add("camp: a spot with another player within the empty radius (about its height) is taken", Emptiness);
        r.Add("camp: another player is known by the player id range too (the cache files players as monsters), never the character", OtherPlayer);
        r.Add("camp: the choice is the nearest free spot, marked before learned, skipping unreachable ones", Choice);
        r.Add("camp: holding - nothing near the spot, walk back a little off it, a new path far off or out of sight", HoldDecision);
        r.Add("camp: controller - no spots: stands still and says how to get some", ControllerNoSpots);
        r.Add("camp: controller - walks to the free spot, arrives, holds; a player arriving later doesn't move it", ControllerWalkAndHold);
        r.Add("camp: controller - a player takes the spot on the way: it goes for another", ControllerTakenOnTheWay);
        r.Add("camp: controller - every spot taken: waits, says so, looks again after 5 s", ControllerAllTaken);
        r.Add("camp: controller - knocked far off: a path back, and a player at the spot then doesn't matter", ControllerKnockedOff);
        r.Add("camp: controller - a path that keeps ending short makes the spot unreachable; one ending near it holds", ControllerWalkStops);
        r.Add("camp: controller - the held spot forgotten: it chooses again", ControllerSpotForgotten);
        r.Add("camp: CombatManager.SkipTarget leaves a far monster out of the scan, never the one being fought", CombatLeash);
        r.Add("camp: settings default off-path values (empty radius 20, fight 25, loot reach 6, fellows count)", SettingsDefaults);
    }

    // ── Data ────────────────────────────────────────────────────────────────

    private static void Sightings()
    {
        var d = new CampSpotData();
        d.AddSighting(10, 10, 0, 0x00830101);
        d.AddSighting(12, 10, 0, 0x00830101);   // 2 m away: the same point
        Check.Eq(d.Spawns.Count, 1, "one spawn point");
        Check.Eq(d.Spawns[0].Sightings, 2, "seen twice");
        Check.True(Math.Abs(d.Spawns[0].X - 11) < 1e-9, $"moved to the mean (x {d.Spawns[0].X})");
        d.AddSighting(20, 10, 0, 0x00830102);   // 9 m: a new point
        Check.Eq(d.Spawns.Count, 2, "a new spawn point farther off");
        int v = d.Version;
        d.AddSighting(double.NaN, 0, 0, 0);
        Check.Eq(d.Version, v, "a garbage position is ignored");
    }

    private static void MarkAndForget()
    {
        var d = new CampSpotData();
        Check.True(d.Mark(5, 5, 0, 0x00830105, "door"), "marked");
        Check.False(d.Mark(5.5, 5, 0, 0x00830105), "again within 2 m: not a second spot");
        Check.Eq(d.Marked.Count, 1, "one marked spot");
        Check.Eq(d.Marked[0].Name, "door", "with its name");
        Check.True(d.ForgetMarked(0), "forgotten");
        Check.Eq(d.Marked.Count, 0, "gone");
        Check.False(d.ForgetMarked(3), "a bad index does nothing");
        d.ForgetLearned(new CampPoint(30, 30, 0));
        Check.True(d.IsForgotten(new CampPoint(33, 30, 0)), "a forget point covers 8 m");
        d.Mark(31, 30, 0, 0);
        Check.False(d.IsForgotten(new CampPoint(30, 30, 0)), "marking there takes the forget back");
    }

    private static void FileRoundTrip()
    {
        var d = new CampSpotData();
        d.Mark(1.25, 2.5, -6, 0x00830105, "by the\tpillar");
        d.AddSighting(40, 41, -6, 0x00830110);
        d.AddSighting(40, 41, -6, 0x00830110);
        d.ForgetLearned(new CampPoint(70, 70, 0));
        var lines = d.ToLines("Some World", 0x0083);
        lines.Add("spawn\tbanana\t1\t2\t00830101\t3");   // unreadable: skipped
        lines.Add("nonsense line");
        var back = CampSpotData.Parse(lines);
        Check.Eq(back.Marked.Count, 1, "the marked spot");
        Check.Eq(back.Marked[0].Name, "by the pillar", "its name (tabs cleaned)");
        Check.Eq(back.Marked[0].Cell, 0x00830105u, "its cell");
        Check.Eq(back.Spawns.Count, 1, "one spawn point (the bad line skipped)");
        Check.Eq(back.Spawns[0].Sightings, 2, "its sightings");
        Check.Eq(back.Forgotten.Count, 1, "the forget point");

        string path = CampSpotFile.PathFor("Some World: Two", 0x00830000);
        Check.True(path.StartsWith(CampSpotFile.Folder, StringComparison.OrdinalIgnoreCase), "under the camp folder: " + path);
        Check.True(path.EndsWith(Path.Combine("Some_World__Two", "0083.txt"), StringComparison.OrdinalIgnoreCase), "server folder, landblock file: " + path);
        Check.True(CampSpotFile.Save("Some World: Two", 0x0083, d, out string err), "saved " + err);
        var loaded = CampSpotFile.Load("Some World: Two", 0x0083);
        Check.Eq(loaded.Marked.Count + loaded.Spawns.Count + loaded.Forgotten.Count, 3, "loaded back");
        Check.Eq(CampSpotFile.Load("Other World", 0x0083).Marked.Count, 0, "another server: its own (empty) file");
    }

    // ── Planner ─────────────────────────────────────────────────────────────

    private static CampSpawnPoint Sp(double x, double y, double z = 0, int seen = 1, uint cell = 0x00830101)
        => new() { X = x, Y = y, Z = z, Sightings = seen, Cell = cell };

    private static void Grouping()
    {
        var spawns = new List<CampSpawnPoint>
        {
            Sp(0, 0), Sp(8, 0), Sp(16, 0),   // a chain: 8 m links
            Sp(60, 0), Sp(62, 3),            // another room
            Sp(0, 0, 20),                    // a floor above the first
        };
        var groups = CampPlanner.Group(spawns);
        Check.Eq(groups.Count, 3, "three groups");
        Check.Eq(groups[0].Count, 3, "the chain is one group");
        Check.Eq(groups[1].Count, 2, "the far room");
        Check.Eq(groups[2].Count, 1, "the floor above stays apart");
        var c = CampPlanner.Centre(new List<CampSpawnPoint> { Sp(0, 0, 0, 3), Sp(4, 0, 0, 1) });
        Check.True(Math.Abs(c.X - 1) < 1e-9, $"centre weighted by sightings ({c.X})");
    }

    private static void BuildSpots()
    {
        var d = new CampSpotData();
        foreach (var s in new[] { Sp(0, 0, 0, 2), Sp(5, 0, 0, 2) }) d.Spawns.Add(s);          // 4 sightings
        foreach (var s in new[] { Sp(100, 0, 0, 5), Sp(104, 2, 0, 5) }) d.Spawns.Add(s);      // 10 sightings
        d.Spawns.Add(Sp(200, 0, 0, 2));                                                       // 2: not a spot
        d.Marked.Add(new CampMarkedSpot { X = 300, Y = 0, Z = 0, Cell = 0x00830120 });
        var spots = CampPlanner.BuildSpots(d, null);
        Check.Eq(string.Join(",", spots.Select(s => s.Id)), "M1,L1,L2", "M1 then the learned spots");
        Check.Eq(spots[1].Sightings, 10, "L1 is the most seen");
        Check.Eq(spots[1].SpawnPoints, 2, "with two spawn points");
        Check.True(spots[0].Kind == CampSpotKind.Marked && spots[0].Stand.X == 300, "the marked spot stands on its mark");
        Check.True(spots.All(s => s.Stand.X < 150 || s.Stand.X > 250), "the 2-sighting point isn't a spot");
        Check.True(spots[1].StandNote.Contains("no dungeon map"), "no map: stands at the centre, and says so");
    }

    private static void CoveredAndForgotten()
    {
        var d = new CampSpotData();
        foreach (var s in new[] { Sp(0, 0, 0, 3), Sp(5, 0, 0, 3) }) d.Spawns.Add(s);
        foreach (var s in new[] { Sp(100, 0, 0, 3) }) d.Spawns.Add(s);
        d.Mark(3, 1, 0, 0);
        var spots = CampPlanner.BuildSpots(d, null);
        Check.Eq(string.Join(",", spots.Select(s => s.Id)), "M1,L1", "the marked spot covers its room's learned spot");
        d.ForgetLearned(spots[1].Centre);
        Check.Eq(string.Join(",", CampPlanner.BuildSpots(d, null).Select(s => s.Id)), "M1", "a forgotten learned spot isn't offered");
    }

    /// <summary>A 20 x 20 room (0..20), a wall along x = 10 from y = 0 to y = 12.</summary>
    private sealed class RoomFloor : ICampFloor
    {
        public int Calls;
        public bool OnWalkableFloor(double x, double y, double z) { Calls++; return x > 0 && x < 20 && y > 0 && y < 20 && Math.Abs(z) < 1; }
        public double Clearance(double x, double y, double z, double maxR)
        {
            double c = Math.Min(Math.Min(x, 20 - x), Math.Min(y, 20 - y));
            if (y <= 12) c = Math.Min(c, Math.Abs(x - 10));
            else c = Math.Min(c, Math.Sqrt((x - 10) * (x - 10) + (y - 12) * (y - 12)));
            return Math.Min(Math.Max(0, c), maxR);
        }
        public bool SightClear(double x0, double y0, double z0, double x1, double y1, double z1)
        {
            if ((x0 - 10) * (x1 - 10) >= 0) return true;   // same side of the wall line
            double t = (10 - x0) / (x1 - x0);
            double y = y0 + t * (y1 - y0);
            return y > 12;                                  // crosses past the wall's end
        }
    }

    private static void StandPoint()
    {
        var floor = new RoomFloor();
        // Spawns round (5, 5): the centre is a spawn point itself.
        var g = new List<CampSpawnPoint> { Sp(5, 5), Sp(6, 5), Sp(5, 6) };
        var c = CampPlanner.Centre(g);
        var p = CampPlanner.FindStandPoint(c, g, floor, out string note);
        Check.True(g.All(s => p.FlatDistanceTo(s.At) >= CampPlanner.StandKeepOutMeters - 1e-9), $"off every spawn point ({p.X:0.0},{p.Y:0.0})");
        Check.True(floor.OnWalkableFloor(p.X, p.Y, p.Z), "on the floor");
        Check.True(floor.Clearance(p.X, p.Y, p.Z, 2) >= CampPlanner.StandClearanceMeters, "clear of the walls");
        Check.True(floor.SightClear(p.X, p.Y, p.Z, c.X, c.Y, c.Z), "in sight of the centre");
        Check.True(p.FlatDistanceTo(c) <= CampPlanner.StandKeepOutMeters + 1.5, $"near the centre ({p.FlatDistanceTo(c):0.0} m): {note}");

        // Against the wall: the centre at (9, 4), the near side only (the far side is behind the wall).
        var g2 = new List<CampSpawnPoint> { Sp(9, 4), Sp(9, 3) };
        var c2 = CampPlanner.Centre(g2);
        var p2 = CampPlanner.FindStandPoint(c2, g2, floor, out _);
        Check.True(p2.X < 10, $"stays on the centre's side of the wall ({p2.X:0.0},{p2.Y:0.0})");

        // The centre in the wall (an L of spawns either side): it looks at the nearest spawn point instead.
        var g3 = new List<CampSpawnPoint> { Sp(8, 2), Sp(12, 2) };
        var c3 = CampPlanner.Centre(g3);
        var p3 = CampPlanner.FindStandPoint(c3, g3, new WallCentreFloor(floor), out string n3);
        Check.True(floor.OnWalkableFloor(p3.X, p3.Y, p3.Z) && !n3.Contains("no clear floor"), $"found one ({p3.X:0.0},{p3.Y:0.0}): {n3}");

        // No floor data: the centre.
        var p4 = CampPlanner.FindStandPoint(c, g, null, out string n4);
        Check.True(p4 == c && n4.Contains("no dungeon map"), "no map: the centre");
    }

    /// <summary>The room, with the wall line itself not floor (the centre of g3 lies on it).</summary>
    private sealed class WallCentreFloor : ICampFloor
    {
        private readonly RoomFloor _r;
        public WallCentreFloor(RoomFloor r) => _r = r;
        public bool OnWalkableFloor(double x, double y, double z) => _r.OnWalkableFloor(x, y, z) && !(Math.Abs(x - 10) < 0.3 && y <= 12);
        public double Clearance(double x, double y, double z, double maxR) => _r.Clearance(x, y, z, maxR);
        public bool SightClear(double x0, double y0, double z0, double x1, double y1, double z1) => _r.SightClear(x0, y0, z0, x1, y1, z1);
    }

    private static CampSpot Spot(string id, double x, double y, CampSpotKind kind = CampSpotKind.Learned)
        => new() { Id = id, Kind = kind, Centre = new CampPoint(x, y, 0), Stand = new CampPoint(x, y, 0) };

    private static void Emptiness()
    {
        var at = new CampPoint(0, 0, 0);
        var players = new List<CampPoint> { new(15, 0, 0), new(5, 0, 30), new(25, 0, 0) };
        Check.Eq(CampPlanner.PlayersNear(at, players, 20), 1, "one within 20 yd at its height (the one 30 m up is another floor)");
        Check.Eq(CampPlanner.PlayersNear(at, players, 10), 0, "none within 10");
        Check.True(Math.Abs(CampPlanner.NearestPlayer(at, players, 30) - 15) < 1e-9, "nearest 15 yd");
        Check.Eq(CampPlanner.NearestPlayer(at, players, 10), -1.0, "none within 10: -1");
    }

    private static void OtherPlayer()
    {
        int me = unchecked((int)0x5000008Eu);
        int other = unchecked((int)0x500004D6u);
        Check.True(CampPlanner.IsOtherPlayer(other, me, classedPlayer: false), "a player id the cache classed Monster is a player");
        Check.True(CampPlanner.IsOtherPlayer(other, me, classedPlayer: true), "classed Player: a player");
        Check.False(CampPlanner.IsOtherPlayer(me, me, classedPlayer: true), "the character itself isn't another player");
        Check.False(CampPlanner.IsOtherPlayer(unchecked((int)0x8057A101u), me, classedPlayer: false), "a monster (0x8xxxxxxx) isn't");
        Check.False(CampPlanner.IsOtherPlayer(unchecked((int)0x7015A001u), me, classedPlayer: false), "a landblock static (0x7xxxxxxx) isn't");
        Check.False(CampPlanner.IsOtherPlayer(0, me, classedPlayer: true), "id 0 isn't");
    }

    private static void Choice()
    {
        var me = new CampPoint(0, 0, 0);
        var near = Spot("L1", 10, 0);
        var far = Spot("L2", 50, 0);
        var marked = Spot("M1", 80, 0, CampSpotKind.Marked);
        var spots = new List<CampSpot> { near, far, marked };
        Check.True(CampPlanner.Choose(spots, me, new List<CampPoint>(), 20, null, out _) == marked, "a free marked spot first, though farther");
        var atMarked = new List<CampPoint> { new(82, 0, 0) };
        Check.True(CampPlanner.Choose(spots, me, atMarked, 20, null, out int taken) == near && taken == 1, "marked taken: the nearest learned one");
        var skip = new HashSet<string> { near.Key };
        Check.True(CampPlanner.Choose(spots, me, atMarked, 20, skip, out _) == far, "the unreachable one skipped");
        var everywhere = new List<CampPoint> { new(10, 0, 0), new(50, 0, 0), new(80, 0, 0) };
        Check.True(CampPlanner.Choose(spots, me, everywhere, 20, null, out int t2) == null && t2 == 3, "all taken: none, 3 taken");
    }

    private static void HoldDecision()
    {
        Check.Eq(CampPlanner.Hold(1, true, false, 3, 10), CampHoldAction.None, "on the spot");
        Check.Eq(CampPlanner.Hold(6, true, false, 3, 10), CampHoldAction.WalkBack, "a little off, in sight: the hold route walks back");
        Check.Eq(CampPlanner.Hold(6, false, false, 3, 10), CampHoldAction.Repath, "out of sight: a path");
        Check.Eq(CampPlanner.Hold(15, true, false, 3, 10), CampHoldAction.Repath, "far: a path");
        Check.Eq(CampPlanner.Hold(15, false, true, 3, 10), CampHoldAction.None, "busy (fighting, looting): nothing");
    }

    // ── Controller ──────────────────────────────────────────────────────────

    private static readonly List<CampPoint> NoPlayers = new();

    private static void ControllerNoSpots()
    {
        var c = new CampController();
        Check.Eq(c.Tick(new CampInput(0, default, new List<CampSpot>(), NoPlayers, 20)), CampOrder.None, "off: nothing");
        c.Start();
        Check.Eq(c.Tick(new CampInput(0, default, new List<CampSpot>(), NoPlayers, 20)), CampOrder.StandStill, "no spots: stand still");
        Check.True(c.State == CampState.Waiting && c.Detail.Contains("Mark this spot"), "and say how: " + c.Detail);
        Check.Eq(c.Tick(new CampInput(1000, default, new List<CampSpot>(), NoPlayers, 20)), CampOrder.None, "not again before 5 s");
    }

    private static void ControllerWalkAndHold()
    {
        var c = new CampController();
        var spot = Spot("L1", 40, 0);
        var spots = new List<CampSpot> { spot };
        c.Start();
        Check.Eq(c.Tick(new CampInput(0, new CampPoint(0, 0, 0), spots, NoPlayers, 20)), CampOrder.WalkTo, "walk to the free spot");
        Check.True(c.State == CampState.Walking && c.Target == spot && c.Status.Contains("Walking to L1"), c.Status);
        Check.Eq(c.Tick(new CampInput(500, new CampPoint(20, 0, 0), spots, NoPlayers, 20)), CampOrder.None, "on the way");
        Check.Eq(c.Tick(new CampInput(1000, new CampPoint(39, 0, 0), spots, NoPlayers, 20)), CampOrder.Hold, "arrived: hold");
        Check.Eq(c.State, CampState.Holding, "holding");
        // A player arrives at the spot later: it keeps holding, and says so.
        var p = new List<CampPoint> { new(44, 0, 0) };
        Check.Eq(c.Tick(new CampInput(2000, new CampPoint(40, 0, 0), spots, p, 20)), CampOrder.None, "keeps holding");
        Check.True(c.State == CampState.Holding && c.Detail.Contains("was here first"), c.Detail);
        // Pushed 6 yd off with the spot in sight: the hold route walks back (no order).
        Check.Eq(c.Tick(new CampInput(2500, new CampPoint(46, 0, 0), spots, p, 20)), CampOrder.None, "a little off: the hold route steps back");
        Check.True(c.Status.Contains("stepping back"), c.Status);
        // A wide arrival distance (a meta's FollowNavMin of 6): 5 yd off counts as there.
        var c2 = new CampController();
        c2.Start();
        Check.Eq(c2.Tick(new CampInput(0, new CampPoint(35, 0, 0), spots, NoPlayers, 20, arriveYd: 7)), CampOrder.Hold, "inside the navigation's stop distance: holding at once");
    }

    private static void ControllerTakenOnTheWay()
    {
        var c = new CampController();
        var a = Spot("L1", 40, 0);
        var b = Spot("L2", -60, 0);
        var spots = new List<CampSpot> { a, b };
        c.Start();
        c.Tick(new CampInput(0, new CampPoint(0, 0, 0), spots, NoPlayers, 20));
        Check.True(c.Target == a, "going for L1 (nearer)");
        var p = new List<CampPoint> { new(38, 0, 0) };
        Check.Eq(c.Tick(new CampInput(2500, new CampPoint(10, 0, 0), spots, p, 20)), CampOrder.None, "a player took it");
        Check.True(c.State == CampState.Waiting && c.Detail.Contains("took L1"), c.Detail);
        Check.Eq(c.Tick(new CampInput(2600, new CampPoint(10, 0, 0), spots, p, 20)), CampOrder.WalkTo, "goes for another at once");
        Check.True(c.Target == b, "L2");
    }

    private static void ControllerAllTaken()
    {
        var c = new CampController();
        var spots = new List<CampSpot> { Spot("L1", 40, 0), Spot("L2", -40, 0) };
        var p = new List<CampPoint> { new(40, 2, 0), new(-40, 2, 0) };
        c.Start();
        Check.Eq(c.Tick(new CampInput(0, new CampPoint(0, 0, 0), spots, p, 20)), CampOrder.StandStill, "every spot taken: wait where it is");
        Check.True(c.Detail.Contains("Every spot is taken") && c.Detail.Contains("2 of 2"), c.Detail);
        Check.Eq(c.Tick(new CampInput(4000, new CampPoint(0, 0, 0), spots, NoPlayers, 20)), CampOrder.None, "looks again only after 5 s");
        Check.Eq(c.Tick(new CampInput(5000, new CampPoint(0, 0, 0), spots, NoPlayers, 20)), CampOrder.WalkTo, "a spot came free: goes");
    }

    private static void ControllerKnockedOff()
    {
        var c = new CampController();
        var spot = Spot("M1", 0, 0, CampSpotKind.Marked);
        var spots = new List<CampSpot> { spot };
        c.Start();
        Check.Eq(c.Tick(new CampInput(0, new CampPoint(1, 0, 0), spots, NoPlayers, 20)), CampOrder.Hold, "starts on the spot: holds");
        Check.Eq(c.Tick(new CampInput(500, new CampPoint(15, 0, 0), spots, NoPlayers, 20, busy: true)), CampOrder.None, "fighting 15 yd off: nothing yet");
        Check.Eq(c.Tick(new CampInput(1000, new CampPoint(15, 0, 0), spots, NoPlayers, 20)), CampOrder.WalkTo, "the fight over: a path back");
        Check.True(c.Returning && c.Status.Contains("Back to M1"), c.Status);
        var p = new List<CampPoint> { new(3, 0, 0) };
        Check.Eq(c.Tick(new CampInput(4000, new CampPoint(8, 0, 0), spots, p, 20)), CampOrder.None, "a player at the spot meanwhile: still going back");
        Check.Eq(c.State, CampState.Walking, "not abandoned");
        Check.Eq(c.Tick(new CampInput(4500, new CampPoint(1, 0, 0), spots, p, 20)), CampOrder.Hold, "back on it: holds");
        Check.Eq(c.Tick(new CampInput(5000, new CampPoint(6, 0, 0), spots, NoPlayers, 20, targetInSight: false)), CampOrder.WalkTo, "6 yd off round a corner: a path");
    }

    private static void ControllerWalkStops()
    {
        var c = new CampController();
        var a = Spot("L1", 50, 0);
        var b = Spot("L2", -50, 0);
        var spots = new List<CampSpot> { a, b };
        c.Start();
        c.Tick(new CampInput(0, default, spots, NoPlayers, 20));
        Check.True(c.Target == a, "L1");
        long t = 0;
        for (int i = 1; i <= CampController.MaxWalkTries; i++)
            Check.Eq(c.Tick(new CampInput(t += 100, new CampPoint(5, 0, 0), spots, NoPlayers, 20, walkStopped: true)), CampOrder.WalkTo, "path again " + i);
        Check.Eq(c.Tick(new CampInput(t += 100, new CampPoint(5, 0, 0), spots, NoPlayers, 20, walkStopped: true)), CampOrder.None, "too many tries");
        Check.True(c.State == CampState.Waiting && c.Unreachable.Contains(a.Key), "L1 unreachable: " + c.Detail);
        Check.Eq(c.Tick(new CampInput(t += 100, new CampPoint(5, 0, 0), spots, NoPlayers, 20)), CampOrder.WalkTo, "another");
        Check.True(c.Target == b, "L2");
        // A path that ends 7 yd short with the spot in sight: the hold route does the rest.
        Check.Eq(c.Tick(new CampInput(t += 100, new CampPoint(-43, 0, 0), spots, NoPlayers, 20, walkStopped: true)), CampOrder.Hold, "near, in sight: hold");
    }

    private static void ControllerSpotForgotten()
    {
        var c = new CampController();
        var a = Spot("M1", 0, 0, CampSpotKind.Marked);
        var b = Spot("L1", 30, 0);
        c.Start();
        c.Tick(new CampInput(0, new CampPoint(0, 0, 0), new List<CampSpot> { a, b }, NoPlayers, 20));
        Check.Eq(c.State, CampState.Holding, "holding M1");
        Check.Eq(c.Tick(new CampInput(500, new CampPoint(0, 0, 0), new List<CampSpot> { b }, NoPlayers, 20)), CampOrder.None, "M1 forgotten");
        Check.True(c.State == CampState.Waiting && c.Detail.Contains("gone"), c.Detail);
        Check.Eq(c.Tick(new CampInput(600, new CampPoint(0, 0, 0), new List<CampSpot> { b }, NoPlayers, 20)), CampOrder.WalkTo, "goes for L1");
        c.Stop("stopped");
        Check.True(!c.Active && c.Status.StartsWith("Off"), c.Status);
    }

    // ── The combat leash ────────────────────────────────────────────────────

    private const uint Player = 0x50000F31;
    private const uint Lb = 0x00830000;
    private static readonly BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static void CombatLeash()
    {
        FakeHost.Reset();
        FakeHost.Names[Player] = "Me";
        FakeHost.Positions[Player] = (Lb | 0x0105, 96f, 96f, 0f);
        FakeHost.PlayerPose = (Lb | 0x0105, 96f, 96f, 0f);
        uint nearMob = 0x80000901, farMob = 0x80000902;
        foreach (var (id, north) in new[] { (nearMob, 5f), (farMob, 20f) })
        {
            FakeHost.Names[id] = "Drudge Skulker";
            FakeHost.Positions[id] = (Lb | 0x0105, 96f, 96f + north, 0f);
            FakeHost.ItemTypes[id] = 0x10;
        }
        var s = new LegacyUiSettings { MonsterRange = 30 };
        var host = FakeHost.Create();
        var cache = FakeHost.MakeCache(host, Player, new List<uint> { nearMob, farMob });
        var c = new CombatManager(host, s, cache);
        c.SetPlayerId(Player);
        c.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
        void Scan() { typeof(CombatManager).GetField("_lastScanTime", Any)?.SetValue(c, DateTime.MinValue); c.ScanNearbyTargets(); }
        bool Scanned(uint id) => c.ScannedTargets.Any(t => (uint)t.Id == id);

        Scan();
        Check.True(Scanned(nearMob) && Scanned(farMob), "no hook: both scanned");
        c.SkipTarget = id => (uint)id == farMob;
        Scan();
        Check.True(Scanned(nearMob) && !Scanned(farMob), "the far one left out");
        // The one being fought is kept whatever the hook says.
        c.SkipTarget = null;
        Scan();
        c.HandleCombatTrigger();
        uint fought = (uint)c.activeTargetId;
        Check.True(fought != 0, "a target is locked");
        c.SkipTarget = id => true;
        Scan();
        Check.True(Scanned(fought), "the target being fought stays in the scan");
    }

    private static void SettingsDefaults()
    {
        var s = new LegacyUiSettings();
        Check.Eq(s.CampEmptyRadiusYd, 20f, "empty radius");
        Check.Eq(s.CampFightRadiusYd, 25f, "fight radius");
        Check.Eq(s.CampLootReachYd, 6f, "loot reach");
        Check.True(s.CampFellowsCount, "fellows count as other players");
    }
}
