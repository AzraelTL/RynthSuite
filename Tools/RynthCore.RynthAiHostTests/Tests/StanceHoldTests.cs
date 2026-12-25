using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.PluginCore;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The manual stance hold (2026-12-09): the player puts the character into a combat stance
// themselves, and Peace Mode When Idle leaves it there until the looter next goes to open a corpse
// (then the peace before that open applies as usual). The player's Peace, a macro stop or start and a
// reset (death, portal space, logout) end it too. RynthAi's own stance changes, their echoes, the
// client following our wield and a server drop to peace are never the player's switch.
internal static class StanceHoldTests
{
    private const uint Player = 0x50000E31;
    private const uint Corpse = 0x80068B31;
    private const uint ItemTypeContainer = 0x200;
    private const uint LongDescKey = 16;
    private const string Me = "Me";
    private static readonly (uint Cell, float X, float Y, float Z) Me0 = (0xA9B40019u, 100f, 100f, 0f);
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;

    public static void Register(Runner r)
    {
        r.Add("stance hold: the player's own switch to Melee holds idle peace (logged once); ended, peace goes as before", PlayerSwitchHoldsIdlePeace);
        r.Add("stance hold: our own switch into a combat stance starts no hold", OurSwitchStartsNoHold);
        r.Add("stance hold: the echo of our request (cache heal, server echo) starts no hold; our fight's Magic during a hold keeps it", EchoStartsNoHold);
        r.Add("stance hold: player switch -> no idle peace -> the looter goes to open a corpse -> the hold ends and peace before that open goes out", LootOpenEndsHoldThenPeace);
        r.Add("stance hold: the looter's danger checks still apply after the hold ends (a hit: no peace, the corpse opens in Melee)", LootOpenEndsHoldDangerStillHolds);
        r.Add("stance hold: the player's switch to Peace ends it", PlayerPeaceEndsHold);
        r.Add("stance hold: a macro stop ends it, a reset (death) ends it, and with the macro off a switch starts none", MacroStopAndResetEndHold);
        r.Add("stance hold: a server drop to peace or the client following our wield is not the player's switch; the first notices after a load count for nothing", ServerDropIsNotPlayerSwitch);
    }

    private static long _t;

    private sealed class Rig
    {
        public readonly RynthAiPlugin P = new();
        public readonly LegacyUiSettings S = new()
        {
            IsMacroRunning = true, EnableLooting = true, EnableCombat = true, PeaceModeWhenIdle = true, LootOwnership = 0,
            LootContentSettleMs = 0, LootEmptyCorpseMs = 0, StopLootingWhenPackFull = false, MonsterRange = 20,
        };
        public readonly RynthCoreHost Host;
        public readonly CombatManager C;
        public StanceHold Hold => (StanceHold)typeof(RynthAiPlugin).GetField("_stanceHold", Any)!.GetValue(P)!;

        public Rig(bool corpse = false)
        {
            FakeHost.Reset();
            FakeHost.SalvageCalls = true;
            FakeHost.WeaponCalls = true;
            FakeHost.ServerGates = true;
            FakeHost.LastUseDoneCalls = true;
            FakeHost.StopCalls = true;
            FakeHost.BusyCalls = true;
            FakeHost.CombatModeCalls = true;
            FakeHost.CombatModeValue = CombatMode.NonCombat;
            FakeHost.Names[Player] = Me;
            FakeHost.Positions[Player] = Me0;
            FakeHost.PlayerPose = Me0;
            if (corpse)
            {
                FakeHost.Names[Corpse] = "Corpse of Olthoi Harvester";
                FakeHost.ItemTypes[Corpse] = ItemTypeContainer;
                FakeHost.Strings[(Corpse, LongDescKey)] = $"Killed by {Me}.";
                FakeHost.NotAttackable.Add(Corpse);
                FakeHost.Positions[Corpse] = (Me0.Cell, Me0.X + 1f, Me0.Y, Me0.Z);
            }
            Host = FakeHost.Create(Player);
            typeof(RynthPluginBase).GetMethod("Attach", Any)!.Invoke(P, new object[] { FakeHost.LastApi });
            var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
            typeof(LegacyDashboardRenderer).GetField("_profileLoaded", Any)!.SetValue(dash, true);
            typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, S);
            Set("_dashboard", dash);
            var cache = new WorldObjectCache(Host);
            cache.SetPlayerId(Player);
            Set("_objectCache", cache);
            Set("_playerId", Player);
            if (corpse) { cache.OnCreateObject(Corpse); cache.Tick(); }
            string profile = Path.Combine(Program.TempRoot, "stance-hold-test.json");
            new LootProfile { Name = "nothing" }.Save(profile);
            S.CurrentLootPath = profile;
            C = new CombatManager(Host, S, cache);
            C.SetPlayerId(Player);
            C.StanceHold = Hold;          // as RynthAiPlugin wires it
            Set("_combatManager", C);
            // The plugin's tick arms the watch; the first 5 s after a load count for nothing.
            Tick();
            _t += 5_100;
        }

        public void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(P, v);
        public void Tick() => typeof(RynthAiPlugin).GetMethod("TickStanceHold", Any)!.Invoke(P, new object[] { S.IsMacroRunning });

        /// <summary>The client now reads <paramref name="mode"/> and tells the plugin (the engine's notice).</summary>
        public void ClientMode(int mode)
        {
            int prev = FakeHost.CombatModeValue;
            FakeHost.CombatModeValue = mode;
            P.OnCombatModeChange(mode, prev);
        }

        /// <summary>One combat tick (the idle swap's 500 ms spacing is not what's tested).</summary>
        public void Think()
        {
            typeof(CombatManager).GetField("_lastPeaceAttempt", Any)!.SetValue(C, DateTime.MinValue);
            C.Think();
        }

        public void LootTick() { Set("_activity", BotActivity.Looting); typeof(RynthAiPlugin).GetMethod("TickCorpseOpening", Any)!.Invoke(P, null); }
    }

    private static void Paced(Action body)
    {
        _t = 30_000_000;
        ActionPacer.Reset();
        ActionPacer.Enabled = true;
        ActionPacer.NowMs = () => _t;
        UseAudit.Reset("RynthAi", () => true);
        UseAudit.NowMs = () => _t;
        MoveAudit.Reset();
        MoveAudit.NowMs = () => _t;
        var saved = RynthAiPlugin.CorpseClock;
        RynthAiPlugin.CorpseClock = () => _t;
        var rec = typeof(RynthAiPlugin).GetMethod("RecordUseForPacing", Any)!;
        UseAudit.AfterSend = (h, u) => rec.Invoke(null, new object[] { h, u });
        try { body(); }
        finally
        {
            RynthAiPlugin.CorpseClock = saved;
            ActionPacer.Enabled = false;
            ActionPacer.Reset();
            ActionPacer.NowMs = () => Environment.TickCount64;
            UseAudit.Reset("?", null);
            UseAudit.NowMs = () => Environment.TickCount64;
            MoveAudit.Reset();
            MoveAudit.NowMs = () => Environment.TickCount64;
        }
    }

    private static int Lines(string part) => FakeHost.Logs.Count(l => l.Contains(part, StringComparison.Ordinal));
    private static string Requests => string.Join(",", FakeHost.CombatModeRequests);

    private static void PlayerSwitchHoldsIdlePeace() => Paced(() =>
    {
        var r = new Rig();
        r.ClientMode(CombatMode.Melee);   // the player's key: no request of ours
        Check.True(r.Hold.Active, "the player's switch starts the hold");
        Check.Eq(r.Hold.Mode, CombatMode.Melee, "in Melee");
        Check.Eq(Lines("You switched to Melee yourself: Peace Mode When Idle waits until the next corpse open"), 1, "logged once");
        for (int i = 0; i < 5; i++) { _t += 1000; r.Think(); }
        Check.Eq(Requests, "", "idle, no monster: no swap to peace while the hold is on");

        typeof(RynthAiPlugin).GetMethod("EndStanceHold", Any)!.Invoke(r.P, new object[] { "test" });
        Check.Eq(Lines("Your Melee stance hold ended: test"), 1, "the end is logged with its reason");
        r.Think();
        Check.Eq(Requests, "1", "no hold: the idle swap to peace goes out as before");
    });

    private static void OurSwitchStartsNoHold() => Paced(() =>
    {
        var r = new Rig();
        Check.True(r.Host.ChangeCombatModeFor(CombatMode.Melee, "Combat", "stance"), "set-up: our change into Melee goes out");
        _t += 250;
        r.ClientMode(CombatMode.Melee);
        Check.False(r.Hold.Active, "our own switch: no hold");
        Check.Eq(Lines("yourself"), 0, "nothing logged");
        _t += 1000;
        r.Think();
        Check.Eq(Requests, "2,1", "idle peace still goes after our own switch");
    });

    private static void EchoStartsNoHold() => Paced(() =>
    {
        var r = new Rig();
        Check.True(r.Host.ChangeCombatModeFor(CombatMode.Magic, "Combat", "stance"), "set-up: our change into Magic");
        _t += 250;
        r.ClientMode(CombatMode.Magic);          // the engine's cache heal
        _t += 1500;
        r.P.OnCombatModeChange(CombatMode.Magic, CombatMode.Magic);   // the server's echo, later
        Check.False(r.Hold.Active, "the echo of our request: no hold");

        // A hold on (the player's Melee), then a fight of ours wants Magic: the hold stays, no new one.
        var h = new Rig();
        h.ClientMode(CombatMode.Melee);
        Check.True(h.Hold.Active, "set-up: the player's hold");
        _t += 2000;
        Check.True(h.Host.ChangeCombatModeFor(CombatMode.Magic, "Combat", "stance"), "our fight's change into Magic");
        _t += 300;
        h.ClientMode(CombatMode.Magic);
        Check.True(h.Hold.Active, "our own change during the hold does not end it");
        Check.Eq(Lines("You switched to"), 1, "and starts no second one");
        Check.Eq(Lines("stance hold ended"), 0, "nothing ended");
    });

    private static void LootOpenEndsHoldThenPeace() => Paced(() =>
    {
        var r = new Rig(corpse: true);
        r.S.EnableLooting = false;              // the fight is over, nothing to loot yet
        r.ClientMode(CombatMode.Melee);
        Check.True(r.Hold.Active, "the player's switch: the hold");
        for (int i = 0; i < 3; i++) { _t += 1000; r.Think(); }
        Check.Eq(Requests, "", "the hold: no idle peace");

        r.S.EnableLooting = true;               // the looter goes on: a corpse to open
        for (int i = 0; i < 20 && FakeHost.CombatModeRequests.Count == 0; i++) { r.LootTick(); _t += 100; }
        Check.False(r.Hold.Active, "the looter went to open the corpse: the hold ended");
        Check.Eq(Lines("Your Melee stance hold ended: the looter goes to open a corpse"), 1, "logged with its reason");
        Check.Eq(Requests, "1", "and the peace before that open goes out");
        Check.Eq(FakeHost.Uses.Count, 0, "the open waits for the peace");
    });

    private static void LootOpenEndsHoldDangerStillHolds() => Paced(() =>
    {
        var r = new Rig(corpse: true);
        r.ClientMode(CombatMode.Melee);
        Check.True(r.Hold.Active, "set-up: the hold");
        r.C.HandleChatForDamage("Olthoi Harvester bites your leg for 3 points of piercing damage!");
        for (int i = 0; i < 20 && FakeHost.Uses.Count == 0; i++) { r.LootTick(); _t += 100; }
        Check.False(r.Hold.Active, "the open ended the hold");
        Check.Eq(Requests, "", "a hit just now: no peace before the open");
        Check.True(FakeHost.Uses.Contains(Corpse), "the corpse opens in Melee");
    });

    private static void PlayerPeaceEndsHold() => Paced(() =>
    {
        var r = new Rig();
        r.ClientMode(CombatMode.Missile);
        Check.True(r.Hold.Active, "set-up: the player's Missile hold");
        _t += 3000;
        r.ClientMode(CombatMode.NonCombat);
        Check.False(r.Hold.Active, "the player's Peace ends it");
        Check.Eq(Lines("Your Missile stance hold ended: you went to Peace yourself"), 1, "logged");

        // Our own Peace during a hold (a kit's peace) does not end it.
        var k = new Rig();
        k.ClientMode(CombatMode.Melee);
        _t += 6000;
        Check.True(k.Host.ChangeCombatModeFor(CombatMode.NonCombat, "Buff", "kit"), "set-up: our change to Peace");
        _t += 200;
        k.ClientMode(CombatMode.NonCombat);
        Check.True(k.Hold.Active, "our own Peace keeps the hold");
    });

    private static void MacroStopAndResetEndHold() => Paced(() =>
    {
        var r = new Rig();
        r.ClientMode(CombatMode.Melee);
        Check.True(r.Hold.Active, "set-up: the hold");
        r.S.IsMacroRunning = false;
        r.Tick();
        Check.False(r.Hold.Active, "the macro stopped: the hold ended");
        Check.Eq(Lines("stance hold ended: the macro stopped"), 1, "logged");

        _t += 1000;
        r.ClientMode(CombatMode.Magic);
        Check.False(r.Hold.Active, "with the macro off a switch starts no hold (a macro start would end it)");
        r.S.IsMacroRunning = true;
        r.Tick();
        Check.Eq(Lines("stance hold ended: the macro started"), 0, "nothing to end at the start");

        // A macro start with a hold on (started by hand here) ends it.
        r.S.IsMacroRunning = false; r.Tick();
        r.Hold.Start(CombatMode.Magic);
        r.S.IsMacroRunning = true; r.Tick();
        Check.False(r.Hold.Active, "the macro started: ended");
        Check.Eq(Lines("stance hold ended: the macro started"), 1, "logged");

        // A death (ActionPacer.Forget) ends it.
        _t += 6000;
        r.ClientMode(CombatMode.NonCombat);
        r.ClientMode(CombatMode.Melee);
        Check.True(r.Hold.Active, "set-up: a new hold");
        ActionPacer.Forget("death");
        r.Tick();
        Check.False(r.Hold.Active, "a death ends it");
        Check.Eq(Lines("stance hold ended: a reset (death)"), 1, "logged with the reset's reason");
    });

    private static void ServerDropIsNotPlayerSwitch() => Paced(() =>
    {
        var r = new Rig();
        Check.True(r.Host.ChangeCombatModeFor(CombatMode.Missile, "Combat", "stance"), "set-up: our Missile");
        _t += 300;
        r.ClientMode(CombatMode.Missile);
        _t += 8000;                              // long after our request
        r.ClientMode(CombatMode.NonCombat);      // the server drops us (the ammo ran out)
        Check.False(r.Hold.Active, "a drop to peace is never the player's switch into combat");
        Check.Eq(Lines("yourself"), 0, "nothing logged");

        // The client following a wield of ours (a sword put in hand in Missile mode turns it to Melee).
        _t += 6000;
        r.ClientMode(CombatMode.Missile);        // set-up (the player's: a hold)
        typeof(RynthAiPlugin).GetMethod("EndStanceHold", Any)!.Invoke(r.P, new object[] { "test" });
        ActionPacer.Begin(r.Host, PacedKind.ItemUse, 0x80000777, "Sword", "Combat", FakeHost.UseDoneSeq);
        _t += 400;
        r.ClientMode(CombatMode.Melee);
        Check.False(r.Hold.Active, "the stance change 0.4 s after our wield: not the player's");

        // Just loaded: the first notices report the mode the character already had.
        var fresh = new Rig();
        typeof(RynthAiPlugin).GetField("_stanceHoldArmedAt", Any)!.SetValue(fresh.P, 0L);
        fresh.Tick();                            // armed now, counts from 5 s on
        fresh.ClientMode(CombatMode.Magic);
        Check.False(fresh.Hold.Active, "a notice right after a load starts no hold");
    });
}
