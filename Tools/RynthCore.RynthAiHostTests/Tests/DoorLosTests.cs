using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Raycasting;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// A closed door between the character and a monster (R-20261208-184141-bf95, R-20261208-184431-5b12): the
// line-of-sight raycast knows only the dungeon's dat walls, where a doorway is an opening, so a monster behind
// a closed gate was locked and cast at, the bolts hitting the gate. The scan now leaves such a monster out
// (CombatManager.Doors.cs), without counting it as out of sight (losBlk), which would hold the patrol.
// Also: a "resists your spell" whose name another monster nearby shares no longer counts as the target's.
internal static class DoorLosTests
{
    private const uint Player = 0x50000F01;
    private const uint Lb = 0x66790000;
    private const uint Cell = Lb | 0x02AC;   // a dungeon cell
    private const uint A = 0x80000F01, B = 0x80000F02;
    private const uint Door = 0x76679058, Door2 = 0x76679055;
    private const uint Closed = 0x00010008, Open = 0x00010008 | 0x4;
    private const float X0 = 120f, Y0 = -50f;

    public static void Register(Runner r)
    {
        r.Add("door LOS: a closed door between the character and the monster - not the target, not counted as out of sight", ClosedDoorBetween);
        r.Add("door LOS: the same door open - the target", OpenDoor);
        r.Add("door LOS: a closed door off to the side of the line - the target", DoorOffToTheSide);
        r.Add("door LOS: a closed double door - its outer half counts too, past its end doesn't", DoubleDoor);
        r.Add("door LOS: a doorway is measured to its walls; none near means a double door", DoorwayMeasured);
        r.Add("door LOS: a closed door behind the monster or behind the character - the target", DoorBehind);
        r.Add("door LOS: a closed door on another floor, or a door state the engine can't read - the target", DoorOtherFloorOrUnknown);
        r.Add("door LOS: melee within reach through walls is left as it was; magic at the same spot is stopped", MeleeWithinReach);
        r.Add("door LOS: a door that closes between the character and the engaged target drops it after the scan grace", EngagedDroppedWhenDoorCloses);
        r.Add("resist by name: another monster of that name nearby - the resist is neither a hit nor a reset of the no-damage streak", AmbiguousResist);
    }

    // ── Rig ─────────────────────────────────────────────────────────────────

    private sealed class Scan
    {
        public readonly LegacyUiSettings S = new() { MonsterRange = 60, TargetSelection = 1, TargetLock = true };
        private readonly List<uint> _ids = new();
        private CombatManager? _c;
        public CombatManager C => _c!;
        private static readonly FieldInfo LastScan =
            typeof(CombatManager).GetField("_lastScanTime", BindingFlags.NonPublic | BindingFlags.Instance)!;

        public Scan(int mode = CombatMode.Magic)
        {
            FakeHost.Reset();
            FakeHost.Names[Player] = "Me";
            FakeHost.Positions[Player] = (Cell, X0, Y0, 0f);
            FakeHost.PlayerPose = (Cell, X0, Y0, 0f);
            FakeHost.WeaponCalls = true;
            FakeHost.CombatModeValue = mode;
        }

        /// <summary>A monster <paramref name="north"/>/<paramref name="east"/> m from the character.</summary>
        public void Mob(uint id, double north, double east = 0, string name = "Olthoi Worker")
        {
            FakeHost.Names[id] = name;
            FakeHost.Positions[id] = (Cell, X0 + (float)east, Y0 + (float)north, 0f);
            FakeHost.ItemTypes[id] = 0x10;
            if (!_ids.Contains(id)) _ids.Add(id);
        }

        /// <summary>A door (static id, BF_DOOR) <paramref name="north"/>/<paramref name="east"/> m from the character.</summary>
        public void AddDoor(uint id, double north, double east = 0, bool closed = true, double up = 0, bool stateReadable = true)
        {
            FakeHost.Names[id] = "Door";
            FakeHost.Positions[id] = (Cell, X0 + (float)east, Y0 + (float)north, (float)up);
            FakeHost.Bitfields[id] = 0x1000;
            if (stateReadable) FakeHost.ObjectStates[id] = closed ? Closed : Open;
            if (!_ids.Contains(id)) _ids.Add(id);
        }

        public uint Tick()
        {
            if (_c == null)
            {
                var host = FakeHost.Create(playerId: Player);   // Think's range check reads the player id
                var cache = FakeHost.MakeCache(host, Player, _ids, null);
                _c = new CombatManager(host, S, cache);
                _c.SetPlayerId(Player);
                _c.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
                _c.LosBlockedOverride = _ => false;   // the dat walls see nothing in the way
            }
            LastScan.SetValue(_c, DateTime.MinValue);
            _c.ScanNearbyTargets();
            _c.HandleCombatTrigger();
            return unchecked((uint)_c.activeTargetId);
        }

        /// <summary>A whole combat tick (Think: the scan, the engaged target's checks with the scan grace, the pick).</summary>
        public uint Think()
        {
            LastScan.SetValue(_c, DateTime.MinValue);
            _c!.Think();
            return unchecked((uint)_c.activeTargetId);
        }
    }

    // ── Tests ───────────────────────────────────────────────────────────────

    private static void ClosedDoorBetween()
    {
        var s = new Scan();
        s.Mob(A, north: 45);
        s.AddDoor(Door, north: 20, east: 0.8);   // in the doorway, a little off the line's centre
        Check.Eq(s.Tick(), 0u, "a closed door 20 m up the line to a monster 45 m off: not the target");
        Check.Eq(s.C.LastScanLosBlocked, 0, "not counted as LOS-blocked (losBlk)");
        Check.False(s.C.HasNearbyMonsters, "nor as a monster nearby out of sight, so navigation isn't held");
        Check.True(FakeHost.Logs.Any(l => l.Contains("closed door 0x76679058 between", StringComparison.Ordinal)), "the log names the door");
        int lines = FakeHost.Logs.Count(l => l.Contains("closed door 0x76679058 between", StringComparison.Ordinal));
        s.Tick();
        s.Tick();
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("closed door 0x76679058 between", StringComparison.Ordinal)), lines, "once per monster and door, not once per scan");

        // A second monster with a clear line: that one is fought.
        var s2 = new Scan();
        s2.Mob(A, north: 45);
        s2.Mob(B, north: -10);
        s2.AddDoor(Door, north: 20);
        Check.Eq(s2.Tick(), B, "the monster behind the door is passed over for one in sight");
    }

    private static void OpenDoor()
    {
        var s = new Scan();
        s.Mob(A, north: 45);
        s.AddDoor(Door, north: 20, closed: false);
        Check.Eq(s.Tick(), A, "the door open: the target");
    }

    private static void DoorOffToTheSide()
    {
        var s = new Scan();
        s.Mob(A, north: 45);
        s.AddDoor(Door, north: 20, east: 3.0);   // the next doorway along a wall, 3 m off the line
        Check.Eq(s.Tick(), A, "a closed door 3 m beside the line: the target");
    }

    /// <summary>A door 20 m up the line, its middle <paramref name="east"/> m to the side, its doorway already measured.</summary>
    private static Scan Beside(double east, double half)
    {
        var s = new Scan();
        s.Mob(A, north: 45);
        s.AddDoor(Door, north: 20);
        Check.Eq(s.Tick(), 0u, "the door across the line: nothing locked yet (a locked target is kept through the scan grace)");
        s.AddDoor(Door, north: 20, east: east);
        var spans = (Dictionary<uint, DoorSpan>)typeof(CombatManager).GetField("_doorSpans", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(s.C)!;
        spans[Door] = new DoorSpan(1, 0, half, half);
        return s;
    }

    private static void DoubleDoor()
    {
        var wide = Beside(2.3, 2.7);
        Check.Eq(wide.Tick(), 0u, "2.3 m from the middle of a 5.4 m door: into the door");
        Check.True(wide.C.ClosedDoorInTheWay(A, out uint at) && at == Door, "/ra lostest names it");
        Check.Eq(Beside(-2.3, 2.7).Tick(), 0u, "the other half");
        Check.Eq(Beside(2.9, 2.7).Tick(), A, "past its end: the target");
        Check.Eq(Beside(2.3, 1.6).Tick(), A, "past a single door: the target");
    }

    private static void DoorwayMeasured()
    {
        // A wall along y = 0 with a doorway from x = -2.7 to 2.7, and one with single door's.
        List<BoundingVolume> Opening(float half)
        {
            var t = new List<Vector3>();
            foreach (float way in new[] { -1f, 1f })
            {
                var a = new Vector3(half * way, 0, 0); var b = new Vector3(20 * way, 0, 0); var up = new Vector3(0, 0, 4);
                t.AddRange(new[] { a, b, b + up, a, b + up, a + up });
            }
            return new() { new() { Type = BoundingVolume.VolumeType.TriangleMesh, MeshTriangles = t.ToArray(), NoAabbFallback = true,
                                   Min = new Vector3(-20, 0, 0), Max = new Vector3(20, 0, 4) } };
        }
        var wide = DoorSpan.Measure(Opening(2.7f), 0, 0, 0, 0, 1.6);
        Check.Near(wide.Back, 2.7, 0.11, "double, one side");
        Check.Near(wide.Ahead, 2.7, 0.11, "double, the other");
        Check.Near(DoorSpan.Measure(Opening(1.6f), 0, 0, 0, 0, 1.6).Ahead, 1.6, 0.01, "single");
        Check.Near(DoorSpan.Measure(Opening(8f), 0, 0, 0, 0, 1.6).Ahead, 2.7, 0.01, "an opening too wide to measure");
    }

    private static void DoorBehind()
    {
        var behindMob = new Scan();
        behindMob.Mob(A, north: 20);
        behindMob.AddDoor(Door, north: 25);
        Check.Eq(behindMob.Tick(), A, "a closed door 5 m past the monster: the target");

        var behindMe = new Scan();
        behindMe.Mob(A, north: 20);
        behindMe.AddDoor(Door, north: -3);
        Check.Eq(behindMe.Tick(), A, "a closed door behind the character: the target");

        var atMe = new Scan();
        atMe.Mob(A, north: 20);
        atMe.AddDoor(Door, north: 0.1);
        Check.Eq(atMe.Tick(), A, "the character standing in the door's own spot: not between");
    }

    private static void DoorOtherFloorOrUnknown()
    {
        var upstairs = new Scan();
        upstairs.Mob(A, north: 20);
        upstairs.AddDoor(Door, north: 10, up: 6);
        Check.Eq(upstairs.Tick(), A, "a closed door on the floor above, over the line: the target");

        var unknown = new Scan();
        unknown.Mob(A, north: 20);
        unknown.AddDoor(Door, north: 10, stateReadable: false);
        Check.Eq(unknown.Tick(), A, "no door state from the engine: unknown is not closed, the target");
    }

    private static void MeleeWithinReach()
    {
        var melee = new Scan(CombatMode.Melee);
        melee.Mob(A, north: 3);
        melee.AddDoor(Door, north: 1.5);
        Check.Eq(melee.Tick(), A, "melee, 3 m, a closed door between: within the Melee through walls reach, as before");

        var magic = new Scan(CombatMode.Magic);
        magic.Mob(A, north: 3);
        magic.AddDoor(Door, north: 1.5);
        Check.Eq(magic.Tick(), 0u, "magic at the same spot: not the target");
    }

    private static void EngagedDroppedWhenDoorCloses()
    {
        DateTime now = new(2026, 12, 8, 18, 40, 54);
        RynthClock.TestNow = () => now;
        try
        {
            var s = new Scan();
            s.S.EnableCombat = true;
            s.Mob(A, north: 30);
            s.AddDoor(Door, north: 15, closed: false);
            s.AddDoor(Door2, north: 40);   // a closed door past the monster: never in the way
            Check.Eq(s.Tick(), A, "the door open: locked");

            FakeHost.ObjectStates[Door] = Closed;          // the door swings shut between
            now = now.AddMilliseconds(2100);               // the door ids are walked again on their own clock
            Check.Eq(s.Think(), A, "the door just closed: kept through the scan grace");
            now = now.AddMilliseconds(1000);
            Check.Eq(s.Think(), A, "1 s on: still within the grace");
            now = now.AddMilliseconds(1000);
            Check.Eq(s.Think(), 0u, "past the grace: dropped");
            Check.True(FakeHost.Logs.Any(l => l.Contains("a closed door stands between", StringComparison.Ordinal)), "the drop says why");
            Check.Eq(s.C.LastScanLosBlocked, 0, "and it is not counted as out of sight");

            FakeHost.ObjectStates[Door] = Open;
            now = now.AddMilliseconds(500);
            Check.Eq(s.Think(), A, "the door opens again: the target again");
        }
        finally { RynthClock.TestNow = null; }
    }

    /// <summary>
    /// Casts at A with no hit line, except one "Olthoi Worker resists your spell". With B (also an Olthoi
    /// Worker) nearby that resist may be B's, so it doesn't reset the streak: three misses blacklist A. With A
    /// the only one of the name, the resist is A's and the streak starts over. Resists alone never blacklist.
    /// </summary>
    private static void AmbiguousResist()
    {
        const string Resist = "Olthoi Worker resists your spell";

        CombatManager Rig(bool twin)
        {
            FakeHost.Reset();
            FakeHost.WeaponCalls = true;
            FakeHost.CombatModeValue = CombatMode.Magic;
            FakeHost.Names[Player] = "Me";
            FakeHost.Positions[Player] = (Cell, X0, Y0, 0f);
            FakeHost.PlayerPose = (Cell, X0, Y0, 0f);
            var ids = new List<uint> { A };
            FakeHost.Names[A] = "Olthoi Worker";
            FakeHost.Positions[A] = (Cell, X0, Y0 + 10f, 0f);
            FakeHost.ItemTypes[A] = 0x10;
            if (twin)
            {
                FakeHost.Names[B] = "Olthoi Worker";
                FakeHost.Positions[B] = (Cell, X0 + 4f, Y0 + 12f, 0f);
                FakeHost.ItemTypes[B] = 0x10;
                ids.Add(B);
            }
            var s = new LegacyUiSettings { MonsterRange = 30, EnableRaycasting = false, BlacklistAttempts = 3, BlacklistCastSettleMs = 0 };
            var host = FakeHost.Create();
            var cache = FakeHost.MakeCache(host, Player, ids);
            var c = new CombatManager(host, s, cache);
            c.SetPlayerId(Player);
            c.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
            c.EngageForTest(unchecked((int)A));
            return c;
        }

        // Each RecordOffensiveCast judges the cast before it (settle 0) and opens its own window.
        void Casts(CombatManager c, params string?[] chats)
        {
            foreach (string? chat in chats)
            {
                c.RecordOffensiveCast(unchecked((int)A));
                if (chat != null) c.HandleChatForDamage(chat, 7);
            }
            c.RecordOffensiveCast(unchecked((int)A));
        }
        bool Blacklisted() => FakeHost.Chat.Any(l => l.Contains("casts with no damage", StringComparison.Ordinal));

        var twin = Rig(twin: true);
        Casts(twin, null, null, Resist, null);
        Check.True(Blacklisted(), "another Olthoi Worker nearby: miss, miss, a resist that may be the other's, miss - blacklisted");

        var only = Rig(twin: false);
        Casts(only, null, null, Resist, null);
        Check.False(Blacklisted(), "the only Olthoi Worker: the resist is its own, the streak starts over");

        var resists = Rig(twin: true);
        Casts(resists, Resist, Resist, Resist, Resist, Resist);
        Check.False(Blacklisted(), "resists alone, name shared: never judged a miss, never blacklisted");
    }
}
