using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginCore;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261209-172633-ab6a: Loot From = My Kills Only, a fellow's corpse. Its killer is unknown until the ID
// lands, so the corpse counted as lootable and the open went out at once; the killer name arrived 43 ms
// later and the claim was dropped, but the server's open still came back and the looter adopted the corpse.
// Now an unknown killer holds the open (bounded), and a late open of a corpse that is not ours is released.
internal static class LootKillerHoldTests
{
    private const uint Player = 0x50000D61;
    private const uint Corpse = 0x80266100;
    private const uint Gem = 0x80266101;
    private const uint ItemTypeContainer = 0x200, ItemTypeGem = 0x800;
    private const uint LongDescKey = 16;
    private const string Me = "Test Hunter";
    private const string Other = "Other Fellow";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const long TickMs = 25;
    private static (uint Cell, float X, float Y, float Z) Me0 => (0x482D0102u, 40f, 60f, 0f);

    public static void Register(Runner r)
    {
        r.Add("loot killer hold (R-20261209-172633-ab6a): the decision table - unknown killer waits, then skips in a fellowship, opens outside one", DecisionTable);
        r.Add("loot killer hold (R-20261209-172633-ab6a): an unknown-killer corpse is not opened until the killer is known; then it is, if ours", WaitsForKiller);
        r.Add("loot killer hold (R-20261209-172633-ab6a): no killer ever: opened after the wait outside a fellowship, skipped in one", NoKillerEver);
        r.Add("loot killer hold (R-20261209-172633-ab6a): a late open of a corpse whose claim was dropped is released, not looted; a hand-opened corpse still is", LateOpenReleased);
    }

    private static long _now;

    private static void Clocked(Action body)
    {
        var old = RynthAiPlugin.CorpseClock;
        _now = 90_000_000;
        RynthAiPlugin.CorpseClock = () => _now;
        try { body(); }
        finally { RynthAiPlugin.CorpseClock = old; }
    }

    private static void World(string? killer)
    {
        FakeHost.Reset();
        FakeHost.SalvageCalls = true;   // UseObject + MoveItemExternal
        FakeHost.WeaponCalls = true;    // RequestId, HasAppraisalData
        FakeHost.CloseContainerCalls = true;
        FakeHost.Names[Player] = Me;
        FakeHost.Positions[Player] = Me0;
        FakeHost.PlayerPose = Me0;
        FakeHost.Names[Corpse] = "Corpse of Olthoi Swarm Drone";
        FakeHost.ItemTypes[Corpse] = ItemTypeContainer;
        if (killer != null) FakeHost.Strings[(Corpse, LongDescKey)] = $"Killed by {killer}.";
        FakeHost.NotAttackable.Add(Corpse);
        FakeHost.Positions[Corpse] = (Me0.Cell, Me0.X + 1.0f, Me0.Y, Me0.Z);
        FakeHost.Names[Gem] = "Black Opal";
        FakeHost.ItemTypes[Gem] = ItemTypeGem;
        FakeHost.Containers[Gem] = Corpse;
        FakeHost.Appraised.Add(Gem);
    }

    private sealed class Bot
    {
        public readonly RynthAiPlugin P = new();
        public readonly LegacyUiSettings S = new()
        {
            IsMacroRunning = true, EnableLooting = true, EnableCombat = false, LootOwnership = 0,
            LootContentSettleMs = 0, LootEmptyCorpseMs = 0, StopLootingWhenPackFull = false,
        };
        public readonly WorldObjectCache Cache;
        private int _seenMoves;

        public Bot(RynthCoreHost host, bool inFellowship)
        {
            typeof(RynthPluginBase).GetMethod("Attach", Any)!.Invoke(P, new object[] { FakeHost.LastApi });
            var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
            typeof(LegacyDashboardRenderer).GetField("_profileLoaded", Any)!.SetValue(dash, true);
            typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, S);
            Set("_dashboard", dash);
            Cache = new WorldObjectCache(host);
            Cache.SetPlayerId(Player);
            Set("_objectCache", Cache);
            Set("_playerId", Player);
            Set("_vitals", new PlayerVitalsCache { MaxHealth = 100, CurrentHealth = 100, MaxStamina = 100, CurrentStamina = 100, MaxMana = 100, CurrentMana = 100 });
            P.InFellowshipOverride = () => inFellowship;

            string profile = Path.Combine(Program.TempRoot, "loot-killer-hold.json");
            var p = new LootProfile { Name = "gems" };
            var rule = new LootRule { Name = "Gems", Action = LootAction.Keep };
            rule.Conditions.Add(new ObjectClassCondition { ObjectClass = AcObjectClass.Gem });
            p.Rules.Add(rule);
            p.Save(profile);
            S.CurrentLootPath = profile;
            Cache.OnCreateObject(Corpse);
            Cache.OnCreateObject(Gem);
            Cache.Tick();
        }

        public void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(P, v);
        public T Get<T>(string f) => (T)typeof(RynthAiPlugin).GetField(f, Any)!.GetValue(P)!;

        public void Tick()
        {
            _now += TickMs;
            Set("_activity", BotActivity.Looting);
            typeof(RynthAiPlugin).GetMethod("TickCorpseOpening", Any)!.Invoke(P, null);
            while (_seenMoves < FakeHost.ExternalMoves.Count)
            {
                var m = FakeHost.ExternalMoves[_seenMoves++];
                FakeHost.Containers[m.Id] = m.Target;
            }
        }

        public void TickFor(long ms) { long end = _now + ms; while (_now < end) Tick(); }
        public bool Opened => FakeHost.Uses.Contains(Corpse);
        public int Claimed => Get<int>("_targetCorpseId");
        public int OpenContainer => Get<int>("_openedContainerId");
        public bool Completed => Get<Dictionary<int, long>>("_completedCorpses").ContainsKey(unchecked((int)Corpse));
    }

    private static bool Logged(string part) => FakeHost.Logs.Any(l => l.Contains(part, StringComparison.Ordinal));

    private static void DecisionTable()
    {
        var wait = RynthAiPlugin.KillerOpenHold.Wait;
        var open = RynthAiPlugin.KillerOpenHold.Open;
        var skip = RynthAiPlugin.KillerOpenHold.Skip;
        long w = RynthAiPlugin.KillerIdWaitMs;
        Check.Eq(RynthAiPlugin.KillerOpenHoldFor(0, false, "", false, 0), wait, "My Kills Only, no killer yet: waits");
        Check.Eq(RynthAiPlugin.KillerOpenHoldFor(0, false, null, true, w - 1), wait, "still inside the wait");
        Check.Eq(RynthAiPlugin.KillerOpenHoldFor(0, false, "", true, w), skip, "no killer after the wait, in a fellowship: skipped");
        Check.Eq(RynthAiPlugin.KillerOpenHoldFor(0, false, "", false, w), open, "no killer after the wait, alone: opened as before");
        Check.Eq(RynthAiPlugin.KillerOpenHoldFor(0, false, Other, true, 0), open, "killer known: no hold (the decision judges it)");
        Check.Eq(RynthAiPlugin.KillerOpenHoldFor(2, false, "", true, 0), open, "All Corpses: never waits");
        Check.Eq(RynthAiPlugin.KillerOpenHoldFor(0, true, "", true, 0), open, "your own death corpse: never waits");
    }

    private static void WaitsForKiller() => Clocked(() =>
    {
        World(killer: null);
        var bot = new Bot(FakeHost.Create(Player), inFellowship: false);
        bot.TickFor(1000);
        Check.Eq(bot.Claimed, unchecked((int)Corpse), "the corpse is claimed (the walk side may go ahead)");
        Check.False(bot.Opened, "but no open is sent while the killer is unknown");
        Check.True(FakeHost.IdRequests.Contains(Corpse), "its ID was asked for");

        FakeHost.Strings[(Corpse, LongDescKey)] = $"Killed by {Me}.";   // the ID lands
        bot.Tick(); bot.Tick();
        Check.True(bot.Opened, "once the killer is known and ours, the open goes out");
    });

    private static void NoKillerEver() => Clocked(() =>
    {
        World(killer: null);
        var alone = new Bot(FakeHost.Create(Player), inFellowship: false);
        alone.TickFor(RynthAiPlugin.KillerIdWaitMs - 300);
        Check.False(alone.Opened, "inside the wait: not opened");
        alone.TickFor(600);
        Check.True(alone.Opened, "outside a fellowship the open goes out after the wait (the server refuses others' corpses)");

        World(killer: null);
        var fellow = new Bot(FakeHost.Create(Player), inFellowship: true);
        fellow.TickFor(RynthAiPlugin.KillerIdWaitMs + 1000);
        Check.False(fellow.Opened, "in a fellowship an unknown killer after the wait is skipped, never opened");
        Check.Eq(fellow.Claimed, 0, "the claim is released");
        Check.True(Logged("has no killer after"), "and the skip is logged");
    });

    private static void LateOpenReleased() => Clocked(() =>
    {
        // The report: the open goes out, then the killer name lands as someone else's.
        World(killer: null);
        var bot = new Bot(FakeHost.Create(Player), inFellowship: false);
        bot.TickFor(RynthAiPlugin.KillerIdWaitMs + 200);
        Check.True(bot.Opened, "the open was sent (alone, killer never known in time)");
        FakeHost.Strings[(Corpse, LongDescKey)] = $"Killed by {Other}.";
        bot.TickFor(100);
        Check.Eq(bot.Claimed, 0, "the claim is dropped when the killer lands");

        bot.P.OnViewObjectContents(Corpse);   // the server's open answer arrives anyway
        Check.Eq(bot.OpenContainer, 0, "the corpse is not adopted as the open container");
        Check.Eq(bot.Claimed, 0, "and not claimed");
        Check.True(bot.Completed, "it is marked done");
        Check.True(Logged("opened late but killer='Other Fellow' is not ours"), "one line says why");
        Check.False(Logged("switching active corpse target"), "no target switch");
        bot.TickFor(1000);
        Check.False(FakeHost.ExternalMoves.Any(m => m.Id == Gem), "nothing is taken from it");

        // A corpse the player opened by hand (no open of ours for it) is looted as before.
        World(killer: Other);
        var manual = new Bot(FakeHost.Create(Player), inFellowship: false);
        manual.P.OnViewObjectContents(Corpse);
        Check.Eq(manual.OpenContainer, unchecked((int)Corpse), "a hand-opened corpse is taken up as before");
        Check.False(manual.Completed, "and not marked done");
    });
}
