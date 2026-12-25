using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261208-193115-1a80: Peace Mode When Idle went to peace with monsters behind walls hitting the
// character, and after one swap back to Magic the server answered every cast 'too busy' while the
// character stood in its peace pose; a change to Peace and back cleared it.
//   1. Combat's idle swap to peace waits while a monster is in range behind a wall or right after a hit
//      (the looter's peace before an open: ActionPacingTests, "peace before open").
//   2. Two 'too busy' answers within 5 s of our own change into Magic, nothing of ours in flight: Peace
//      and back to Magic, once.
internal static class IdlePeaceDangerTests
{
    private const uint Player = 0x50000E21;
    private const uint Mob = 0x80000521;
    private const uint Lb = 0xA9B40000;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;

    public static void Register(Runner r)
    {
        r.Add("idle peace (R-20261208-193115-1a80): a monster in range behind a wall holds the idle swap to peace (logged once); out of range, peace goes", NoIdlePeaceBehindWall);
        r.Add("idle peace (R-20261208-193115-1a80): a hit on us holds the idle swap for 5 s (logged once); after it, peace goes", NoIdlePeaceAfterHit);
        r.Add("idle peace (R-20261208-193115-1a80): truly idle (no monster, no hit) the swap to peace goes at once", IdlePeaceWhenTrulyIdle);
        r.Add("magic too busy (R-20261208-193115-1a80): two 'too busy' answers after our change into Magic -> Peace, then Magic again, once", MagicBusyRecoveryOnce);
        r.Add("magic too busy (R-20261208-193115-1a80): no Peace-and-back while a loot move, the busy count or a paced action of ours is open", MagicBusyRecoveryWaitsForOurs);
        r.Add("magic too busy (R-20261208-193115-1a80): no recovery when the change into Magic wasn't ours, or the player toggled since", MagicBusyRecoveryNotForOthers);
        r.Add("magic too busy (R-20261208-193115-1a80): one answer, or answers after the 5 s window, start nothing", MagicBusyRecoveryNeedsTwoInWindow);
        r.Add("magic too busy (R-20261217-183359-1a9e): a stance already wedged (no change of ours) -> nothing but 'too busy' for 20 s brings Peace-and-back, once a minute", MagicBusyRecoveryOnLongRun);
    }

    // ── Combat's idle swap to peace ─────────────────────────────────────────────────────────

    private sealed class Idle
    {
        public readonly LegacyUiSettings S = new() { IsMacroRunning = true, EnableCombat = true, PeaceModeWhenIdle = true, MonsterRange = 20 };
        public readonly HashSet<uint> Blocked = new();
        public readonly CombatManager C;
        public DateTime T = new(2026, 12, 8, 19, 29, 40);
        private static readonly FieldInfo LastScan = typeof(CombatManager).GetField("_lastScanTime", Any)!;
        private static readonly FieldInfo LastPeace = typeof(CombatManager).GetField("_lastPeaceAttempt", Any)!;

        /// <param name="mobNorth">A monster this many metres north (null = none).</param>
        public Idle(double? mobNorth)
        {
            FakeHost.Reset();
            FakeHost.WeaponCalls = true;
            FakeHost.CombatModeCalls = true;
            FakeHost.CombatModeValue = CombatMode.Magic;   // a fight just ended in Magic
            FakeHost.Names[Player] = "Me";
            FakeHost.Positions[Player] = (Lb | 0x1C, 96f, 96f, 0f);
            FakeHost.PlayerPose = (Lb | 0x1C, 96f, 96f, 0f);
            var ids = new List<uint>();
            if (mobNorth is double n) { Place(n); ids.Add(Mob); }
            var host = FakeHost.Create(Player);
            var cache = FakeHost.MakeCache(host, Player, ids, null);
            C = new CombatManager(host, S, cache);
            C.SetPlayerId(Player);
            C.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
            C.LosBlockedOverride = id => Blocked.Contains(unchecked((uint)id));
            C.TargetClock = () => T;
        }

        public static void Place(double north)
        {
            FakeHost.Names[Mob] = "Olthoi Harvester";
            FakeHost.Positions[Mob] = (Lb | 0x1C, 96f, (float)(96 + north), 0f);
            FakeHost.ItemTypes[Mob] = 0x10;
        }

        /// <summary>One combat tick with a fresh scan; the idle swap's 500 ms spacing is not what's tested.</summary>
        public void Think()
        {
            LastScan.SetValue(C, DateTime.MinValue);
            LastPeace.SetValue(C, DateTime.MinValue);
            C.Think();
        }

        public static int Skips(string part) => FakeHost.Logs.Count(l => l.Contains("idle peace-mode swap skipped") && l.Contains(part));
    }

    private static void NoIdlePeaceBehindWall()
    {
        var w = new Idle(mobNorth: 8);
        w.Blocked.Add(Mob);
        for (int i = 0; i < 5; i++) w.Think();
        Check.False(w.C.HasTargets, "set-up: the monster behind the wall is no target");
        Check.True(w.C.HasNearbyMonsters, "set-up: but it is a monster nearby");
        Check.Eq(FakeHost.CombatModeRequests.Count, 0, "no swap to peace with a monster in range behind a wall");
        Check.Eq(Idle.Skips("behind a wall"), 1, "the reason is logged once over five ticks");
        Check.True(FakeHost.Logs.Any(l => l.Contains("the stance stays Magic")), "and says the stance stays Magic");

        Idle.Place(north: 60);   // it walked off, out of Monster Range
        w.Think();
        Check.False(w.C.HasNearbyMonsters, "out of range: no monster nearby");
        Check.Eq(string.Join(",", FakeHost.CombatModeRequests), "1", "truly idle now: the swap to peace goes out");
    }

    private static void NoIdlePeaceAfterHit()
    {
        var w = new Idle(mobNorth: null);
        w.C.HandleChatForDamage("Olthoi Harvester bites your leg for 3 points of piercing damage!");
        w.Think();
        w.T = w.T.AddSeconds(2);
        w.Think();
        w.T = w.T.AddSeconds(2.5);
        w.Think();
        Check.Eq(FakeHost.CombatModeRequests.Count, 0, "no swap to peace within 5 s of a hit (no monster in sight or behind a wall)");
        Check.Eq(Idle.Skips("attacked us"), 1, "one log line, though the seconds in it change");

        w.T = w.T.AddSeconds(1);   // 5.5 s after the hit
        w.Think();
        Check.Eq(string.Join(",", FakeHost.CombatModeRequests), "1", "5 s after the hit: the swap to peace goes out");

        // A miss is a swing at us too.
        var miss = new Idle(mobNorth: null);
        miss.C.HandleChatForDamage("You evaded Olthoi Harvester!");
        miss.Think();
        Check.Eq(FakeHost.CombatModeRequests.Count, 0, "a swing that missed holds it too");
    }

    private static void IdlePeaceWhenTrulyIdle()
    {
        var w = new Idle(mobNorth: null);
        w.Think();
        Check.Eq(string.Join(",", FakeHost.CombatModeRequests), "1", "no monster, no hit: peace at once");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("idle peace-mode swap skipped")), 0, "nothing logged as skipped");

        var far = new Idle(mobNorth: 60);   // a monster far out of range, behind a wall or not
        far.Blocked.Add(Mob);
        far.Think();
        Check.Eq(string.Join(",", FakeHost.CombatModeRequests), "1", "a monster out of Monster Range holds nothing");
    }

    // ── Magic answers 'too busy' after our change into it ───────────────────────────────────

    private static long _t;

    private sealed class Busy
    {
        public readonly LegacyUiSettings S = new() { IsMacroRunning = true, EnableCombat = true, PeaceModeWhenIdle = false, MonsterRange = 20 };
        public readonly RynthCoreHost Host;
        public readonly CombatManager C;
        private static readonly MethodInfo Tick = typeof(CombatManager).GetMethod("TickMagicBusyRecovery", Any)!;

        public Busy(int mode = CombatMode.NonCombat)
        {
            ActionPacer.Reset();   // each rig starts with nothing in flight (Enabled and the clock stay)
            FakeHost.Reset();
            FakeHost.WeaponCalls = true;
            FakeHost.ServerGates = true;
            FakeHost.LastUseDoneCalls = true;
            FakeHost.CombatModeCalls = true;
            FakeHost.StopCalls = true;
            FakeHost.BusyCalls = true;
            FakeHost.CombatModeValue = mode;
            FakeHost.Names[Player] = "Me";
            FakeHost.Positions[Player] = (Lb | 0x1C, 96f, 96f, 0f);
            FakeHost.PlayerPose = (Lb | 0x1C, 96f, 96f, 0f);
            Host = FakeHost.Create(Player);
            var cache = FakeHost.MakeCache(Host, Player, Array.Empty<uint>(), null);
            C = new CombatManager(Host, S, cache);
            C.SetPlayerId(Player);
            ActionPacer.MayStart(Host, "Combat", HealNeed.None, out _);   // the pacer's first read sets its UseDone baseline
        }

        /// <summary>Our change into Magic, as combat's stance step sends it; the client reads Magic and it settles.</summary>
        public void OurMagic()
        {
            Check.True(Host.ChangeCombatModeFor(CombatMode.Magic, "Combat", "stance"), "set-up: our change into Magic goes out");
            FakeHost.CombatModeValue = CombatMode.Magic;
            ActionPacer.NoteClientMode(CombatMode.Magic);
            _t += ActionPacer.ModeSettleMs + 50;
            Check.True(ActionPacer.Current(Host) == null, "set-up: the change has settled");
        }

        /// <summary>A 'too busy' UseDone the pacer reads (combat's next MayStart).</summary>
        public void TooBusy(long afterMs)
        {
            _t += afterMs;
            FakeHost.UseDone(ActionPacer.TooBusyErr);
            ActionPacer.MayStart(Host, "Combat", HealNeed.None, out _);
        }

        public bool Recover() => (bool)Tick.Invoke(C, null)!;
        public string Requests => string.Join(",", FakeHost.CombatModeRequests);
    }

    private static void WithPacer(Action body)
    {
        _t = 20_000_000;
        ActionPacer.Reset();
        ActionPacer.Enabled = true;
        ActionPacer.NowMs = () => _t;
        try { body(); }
        finally
        {
            ActionPacer.Enabled = false;
            ActionPacer.Reset();
            ActionPacer.NowMs = () => Environment.TickCount64;
        }
    }

    private static int RecoveryLines() => FakeHost.Logs.Count(l => l.Contains("Magic 'too busy' recovery:") && l.Contains("Peace, then Magic again"));

    private static void MagicBusyRecoveryOnce() => WithPacer(() =>
    {
        var b = new Busy();
        b.OurMagic();
        b.TooBusy(1300);   // the log: 1.3 s and 3.4 s after the change
        Check.False(b.Recover(), "one 'too busy' answer: nothing yet");
        b.TooBusy(2100);
        Check.True(b.Recover(), "the second, 3.4 s after our change: the recovery takes the tick");
        Check.Eq(b.Requests, "8,1", "Peace goes out");
        Check.Eq(RecoveryLines(), 1, "logged");

        Check.True(b.Recover(), "the client still reads Magic: the Peace step waits");
        Check.Eq(b.Requests, "8,1", "nothing else meanwhile");

        FakeHost.CombatModeValue = CombatMode.NonCombat;
        ActionPacer.NoteClientMode(CombatMode.NonCombat);
        _t += ActionPacer.ModeSettleMs + 50;
        Check.False(b.Recover(), "Peace read: the step ends");
        Check.Eq(b.Requests, "8,1,8", "and Magic is asked again");
        Check.True(FakeHost.Logs.Any(l => l.Contains("recovery: back to Magic")), "logged");

        // The way back is ours too, but it opens no second episode.
        FakeHost.CombatModeValue = CombatMode.Magic;
        ActionPacer.NoteClientMode(CombatMode.Magic);
        _t += ActionPacer.ModeSettleMs + 50;
        b.TooBusy(500);
        b.TooBusy(500);
        Check.False(b.Recover(), "more 'too busy' answers after the way back: no second Peace-and-back");
        Check.Eq(b.Requests, "8,1,8", "no further mode change");

        // A new change of ours into Magic within the cooldown: logged, not flipped again.
        FakeHost.CombatModeValue = CombatMode.NonCombat;
        b.OurMagic();
        b.TooBusy(500);
        b.TooBusy(500);
        Check.False(b.Recover(), "within 60 s of the last recovery: not again");
        Check.Eq(b.Requests, "8,1,8,8", "only the new change into Magic itself");
        Check.True(FakeHost.Logs.Any(l => l.Contains("not again so soon")), "said why");
        Check.Eq(RecoveryLines(), 1, "one recovery in all");
    });

    private static void MagicBusyRecoveryWaitsForOurs() => WithPacer(() =>
    {
        // A loot move of ours in flight (the hook RynthAiPlugin sets).
        var b = new Busy();
        string ours = "the loot move of 0x80048641";
        b.C.OursInFlight = () => ours;
        b.OurMagic();
        b.TooBusy(1000);
        b.TooBusy(1000);
        Check.False(b.Recover(), "a loot move of ours in flight: no Peace (it would cancel the move on the server)");
        Check.False(b.Recover(), "still none");
        Check.Eq(b.Requests, "8", "no mode change");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("Peace-and-back waits for the loot move")), 1, "the wait is logged once");
        ours = "";
        Check.True(b.Recover(), "the move answered: the recovery goes");
        Check.Eq(b.Requests, "8,1", "Peace");

        // The busy count.
        var busy = new Busy();
        busy.OurMagic();
        busy.C.BusyCount = 1;
        busy.TooBusy(1000);
        busy.TooBusy(1000);
        Check.False(busy.Recover(), "busy count 1: no Peace");
        Check.Eq(busy.Requests, "8", "no mode change");

        // A paced action of ours unanswered (a corpse use).
        var used = new Busy();
        used.OurMagic();
        used.TooBusy(1000);
        used.TooBusy(1000);
        ActionPacer.Begin(used.Host, PacedKind.WorldUse, 0x8004F573, "Corpse", "RynthAi/Loot", FakeHost.UseDoneSeq);
        Check.False(used.Recover(), "a corpse use of ours unanswered: no Peace");
        Check.Eq(used.Requests, "8", "no mode change");
    });

    private static void MagicBusyRecoveryNotForOthers() => WithPacer(() =>
    {
        // The player's own change into Magic: the engine's notice only, no request of ours.
        var b = new Busy(CombatMode.Magic);
        ActionPacer.NoteClientMode(CombatMode.Magic);
        b.TooBusy(1000);
        b.TooBusy(1000);
        Check.False(b.Recover(), "the change wasn't ours: no recovery");
        Check.Eq(b.Requests, "", "no mode change");

        // Ours, then the player toggled Peace and Magic by hand: the episode is over.
        var t = new Busy();
        t.OurMagic();
        t.TooBusy(1000);
        FakeHost.CombatModeValue = CombatMode.NonCombat;
        ActionPacer.NoteClientMode(CombatMode.NonCombat);
        FakeHost.CombatModeValue = CombatMode.Magic;
        ActionPacer.NoteClientMode(CombatMode.Magic);
        t.TooBusy(500);
        Check.False(t.Recover(), "the player's toggle since our change: no recovery");
        Check.Eq(t.Requests, "8", "only our first change");

        // Our later change to Peace (a kit's peace) ends the Magic episode too.
        var k = new Busy();
        k.OurMagic();
        k.TooBusy(1000);
        Check.True(k.Host.ChangeCombatModeFor(CombatMode.NonCombat, "Buff", "kit"), "set-up: our change to Peace");
        FakeHost.CombatModeValue = CombatMode.NonCombat;
        _t += ActionPacer.ModeSettleMs + 50;
        ActionPacer.Current(k.Host);
        FakeHost.CombatModeValue = CombatMode.Magic;
        k.TooBusy(500);
        Check.False(k.Recover(), "the last change of ours was to Peace: no recovery");
        Check.Eq(k.Requests, "8,1", "nothing more");
    });

    private static void MagicBusyRecoveryNeedsTwoInWindow() => WithPacer(() =>
    {
        var one = new Busy();
        one.OurMagic();
        one.TooBusy(1000);
        for (int i = 0; i < 3; i++) Check.False(one.Recover(), "one answer only: nothing");
        Check.Eq(one.Requests, "8", "no mode change");

        var late = new Busy();
        late.OurMagic();
        late.TooBusy(ActionPacer.MagicBusyWindowMs);        // past the window (the settle took ~0.85 s)
        late.TooBusy(1000);
        Check.False(late.Recover(), "answers more than 5 s after our change: a busy server, not the wedged stance");
        Check.Eq(late.Requests, "8", "no mode change");
    });

    private static void MagicBusyRecoveryOnLongRun() => WithPacer(() =>
    {
        // The minute between recoveries is on RynthAi's clock: run it on the pacer's simulated one.
        var start = new DateTime(2026, 12, 17, 18, 0, 0);
        long t0 = _t;
        RynthClock.TestNow = () => start.AddMilliseconds(_t - t0);
        try { LongRunBody(); }
        finally { RynthClock.TestNow = null; }
    });

    private static void LongRunBody()
    {
        // The report: Magic already, no change of ours, every cast 'too busy' about every 4 s.
        var b = new Busy(CombatMode.Magic);
        for (int i = 0; i < 4; i++) { b.TooBusy(4000); Check.False(b.Recover(), $"answer {i + 1}, {(i + 1) * 4} s: a busy server, nothing yet"); }
        Check.Eq(b.Requests, "", "no mode change");

        // Another answer ends the run: it starts again from nothing.
        _t += 1000;
        FakeHost.UseDone(0);
        ActionPacer.MayStart(b.Host, "Combat", HealNeed.None, out _);
        for (int i = 0; i < 4; i++) { b.TooBusy(4000); Check.False(b.Recover(), $"a new run, answer {i + 1}: nothing"); }
        Check.Eq(b.Requests, "", "still no mode change");

        b.TooBusy(4000);   // 5 answers over 16 s: short of 20 s
        Check.False(b.Recover(), "5 answers but only 16 s: nothing");
        b.TooBusy(4000);   // 6 over 20 s
        Check.True(b.Recover(), "nothing but 'too busy' for 20 s: the recovery takes the tick");
        Check.Eq(b.Requests, "1", "Peace goes out");
        Check.True(FakeHost.Logs.Any(l => l.Contains("the stance is wedged") && l.Contains("R-20261217-183359-1a9e")), "logged with the reason");

        FakeHost.CombatModeValue = CombatMode.NonCombat;
        ActionPacer.NoteClientMode(CombatMode.NonCombat);
        _t += ActionPacer.ModeSettleMs + 50;
        Check.False(b.Recover(), "Peace read: the step ends");
        Check.Eq(b.Requests, "1,8", "and Magic is asked again");

        // Still wedged: the run starts again after the stance change and waits out the minute.
        FakeHost.CombatModeValue = CombatMode.Magic;
        ActionPacer.NoteClientMode(CombatMode.Magic);
        for (int i = 0; i < 8; i++) { b.TooBusy(4000); Check.False(b.Recover(), $"within a minute of the last ({(i + 1) * 4} s): not again"); }
        Check.Eq(b.Requests, "1,8", "no further mode change");
        Check.False(FakeHost.Logs.Any(l => l.Contains("not again so soon")), "the long run waits quietly");
        for (int i = 0; i < 8; i++) b.TooBusy(4000);
        Check.True(b.Recover(), "past the minute, still nothing but 'too busy': once more");
        Check.Eq(b.Requests, "1,8,1", "Peace again");
        Check.Eq(RecoveryLines(), 2, "two recoveries in all");

        // The macro off: never.
        var off = new Busy(CombatMode.Magic);
        off.S.IsMacroRunning = false;
        for (int i = 0; i < 8; i++) off.TooBusy(4000);
        Check.False(off.Recover(), "macro off: the player's own stance is left alone");
        Check.Eq(off.Requests, "", "no mode change");
    }
}
