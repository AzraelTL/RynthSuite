using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Loot;
using RynthCore.PluginCore;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261211-035331-2b70: a fellowship without Share Loot. The server refused each fellow's corpse with a
// transient string and opened nothing; the use check counted each as "answered, not opened", jumped, told the
// player to relog and paused all looting. Now a fellow known not to share is not tried, and a corpse the
// server says is not ours is given up on without touching the use check.
internal static class LootRightsTests
{
    private const uint Player = 0x50000D71;
    private const uint ItemTypeContainer = 0x200;
    private const uint LongDescKey = 16;
    private const string Me = "Test Hunter";
    private const string FellowA = "Fellow Alpha";
    private const string FellowB = "Fellow Beta";
    private const string NoRight = "You do not yet have the right to loot the Corpse of Ancient Dragon.";
    private const string RareRefusal = "You may not loot the Corpse of Ancient Dragon because the Corpse of Ancient Dragon has generated a rare item.";
    private const string PkRefusal = "You may not loot the Corpse of Ancient Dragon because the death was caused by a player killer.";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static (uint Cell, float X, float Y, float Z) Me0 => (0x482D0102u, 40f, 60f, 0f);
    private static uint CorpseId(int n) => 0x80266300u + (uint)n;

    public static void Register(Runner r)
    {
        r.Add("loot rights (R-20261211-035331-2b70): share lines, the end line, a refusal and leaving the fellowship", TrackerRules);
        r.Add("loot rights (R-20261211-035331-2b70): in a fellowship without sharing, a fellow's kill is skipped once a refusal says so", FellowSkippedWhenNotSharing);
        r.Add("loot rights (R-20261211-035331-2b70): after the fellow's share line their kill is opened", ShareLineOpens);
        r.Add("loot rights (R-20261211-035331-2b70): a refused corpse is given up for good and the use check neither pauses nor says relog", RefusalGivesUp);
        r.Add("loot rights (R-20261211-035331-2b70): the rare and player-killer refusals give up too, without learning that nobody shares", OtherRefusalStrings);
        r.Add("loot rights (R-20261211-035331-2b70): opens answered with nothing opened and no such string still trip the use check", PlainStallStillTrips);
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

    private static void World(params string?[] killers)
    {
        FakeHost.Reset();
        FakeHost.SalvageCalls = true;
        FakeHost.WeaponCalls = true;
        FakeHost.ServerGates = true;
        FakeHost.LastUseDoneCalls = true;
        FakeHost.StopCalls = true;
        FakeHost.CloseContainerCalls = true;
        FakeHost.Names[Player] = Me;
        FakeHost.Positions[Player] = Me0;
        FakeHost.PlayerPose = Me0;
        for (int i = 0; i < killers.Length; i++)
        {
            uint id = CorpseId(i);
            FakeHost.Names[id] = "Corpse of Ancient Dragon";
            FakeHost.ItemTypes[id] = ItemTypeContainer;
            if (killers[i] != null) FakeHost.Strings[(id, LongDescKey)] = $"Killed by {killers[i]}.";
            FakeHost.NotAttackable.Add(id);
            FakeHost.Positions[id] = (Me0.Cell, Me0.X + 1.0f + 0.5f * i, Me0.Y, Me0.Z);
        }
    }

    private sealed class Bot
    {
        public readonly RynthAiPlugin P = new();
        public readonly LegacyUiSettings S = new()
        {
            IsMacroRunning = true, EnableLooting = true, EnableCombat = false, LootOwnership = 1,
            LootContentSettleMs = 0, LootEmptyCorpseMs = 0, StopLootingWhenPackFull = false,
        };
        private long _answerAt;
        private string? _answerLine;
        private int _usesSeen;

        public Bot(RynthCoreHost host, int corpses, bool inFellowship)
        {
            typeof(RynthPluginBase).GetMethod("Attach", Any)!.Invoke(P, new object[] { FakeHost.LastApi });
            var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
            typeof(LegacyDashboardRenderer).GetField("_profileLoaded", Any)!.SetValue(dash, true);
            typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, S);
            Set("_dashboard", dash);
            var cache = new WorldObjectCache(host);
            cache.SetPlayerId(Player);
            Set("_objectCache", cache);
            Set("_playerId", Player);
            Set("_vitals", new PlayerVitalsCache { MaxHealth = 100, CurrentHealth = 100, MaxStamina = 100, CurrentStamina = 100, MaxMana = 100, CurrentMana = 100 });
            P.InFellowshipOverride = () => inFellowship;
            string profile = Path.Combine(Program.TempRoot, "loot-rights.json");
            new LootProfile { Name = "nothing" }.Save(profile);
            S.CurrentLootPath = profile;
            for (int i = 0; i < corpses; i++) cache.OnCreateObject(CorpseId(i));
            cache.Tick();
        }

        public void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(P, v);
        public T Get<T>(string f) => (T)typeof(RynthAiPlugin).GetField(f, Any)!.GetValue(P)!;

        /// <summary>One 100 ms step. Each open is answered (UseDone, no error) 60 ms later, with
        /// <paramref name="line"/> as the server's text beside it when given; nothing opens.</summary>
        public void Step(string? line)
        {
            Set("_activity", BotActivity.Looting);
            typeof(RynthAiPlugin).GetMethod("TickCorpseOpening", Any)!.Invoke(P, null);
            if (FakeHost.Uses.Count > _usesSeen) { _usesSeen = FakeHost.Uses.Count; _answerAt = _now + 60; _answerLine = line; }
            _now += 100;
            if (_answerAt != 0 && _now >= _answerAt)
            {
                FakeHost.UseDone(0);
                if (_answerLine != null) P.NoteLootRightsText(_answerLine);
                _answerAt = 0;
            }
        }

        public void Run(int steps, string? line) { for (int i = 0; i < steps; i++) Step(line); }
        public int OpensOf(uint id) => FakeHost.Uses.Count(u => u == id);
        public bool Done(uint id) => Get<Dictionary<int, long>>("_completedCorpses").ContainsKey(unchecked((int)id));
    }

    private static bool Logged(string part) => FakeHost.Logs.Any(l => l.Contains(part, StringComparison.Ordinal));

    private static void TrackerRules()
    {
        var t = new LootShareTracker();
        long now = 1000;
        Check.Eq(t.For(FellowA, "a|b"), LootShareTracker.Share.Unknown, "nothing known: try once");
        Check.True(t.NoteLine($"{FellowA} has given you permission to loot his or her kills.", now), "a share line is read");
        Check.True(t.NoteLine("Fellow Beta may now loot your kills.", now) == false, "'may now loot your kills' is about them, not us");
        Check.Eq(t.For(FellowA, "a|b"), LootShareTracker.Share.Yes, "that fellow shares");
        Check.Eq(t.For("+" + FellowA, "a|b"), LootShareTracker.Share.Yes, "a GM sigil makes no difference");
        Check.Eq(t.For(FellowB, "a|b"), LootShareTracker.Share.Unknown, "another fellow is still unknown");
        Check.True(t.NoteLine($"You have lost permission to loot the kills of {FellowA}.", now), "a fellow leaving takes their share away");
        Check.Eq(t.For(FellowA, "a|b"), LootShareTracker.Share.Unknown, "unknown again");

        t.NoteLine($"{FellowA} has given you permission to loot his or her kills.", now);
        Check.True(t.NoteLine("You no longer have permission to loot anyone else's kills.", now), "the end line");
        Check.Eq(t.For(FellowA, "a|b"), LootShareTracker.Share.Unknown, "cleared");

        t.NoteRefused(FellowA, "a|b");
        Check.Eq(t.For(FellowA, "a|b"), LootShareTracker.Share.No, "a refusal: that fellow does not share");
        Check.Eq(t.For(FellowB, "a|b"), LootShareTracker.Share.No, "nor, as the fellowship stands, anyone else");
        Check.Eq(t.For(FellowB, "a|b|c"), LootShareTracker.Share.Unknown, "a changed member list asks again");
        t.NoteLine($"{FellowA} has given you permission to loot his or her kills.", now);
        Check.Eq(t.For(FellowA, "a|b"), LootShareTracker.Share.Yes, "a share line beats an old refusal");
        Check.Eq(t.For(FellowB, "a|b"), LootShareTracker.Share.Unknown, "and lifts the fellowship-wide one");

        t.NoteRefused(FellowB, "a|b");
        t.Observe(false, now);
        t.Observe(false, now + LootShareTracker.LeftGraceMs - 1);
        Check.Eq(t.For(FellowB, "a|b"), LootShareTracker.Share.No, "a short gap outside the fellowship forgets nothing");
        t.Observe(true, now + LootShareTracker.LeftGraceMs);
        t.Observe(false, now + LootShareTracker.LeftGraceMs + 10);
        t.Observe(false, now + 2 * LootShareTracker.LeftGraceMs + 10);
        Check.Eq(t.For(FellowB, "a|b"), LootShareTracker.Share.Unknown, "gone from the fellowship for good: forgotten");
    }

    private static void FellowSkippedWhenNotSharing() => Clocked(() =>
    {
        World(FellowA, FellowB);
        var bot = new Bot(FakeHost.Create(Player), 2, inFellowship: true);
        // Sharing unknown: the first fellow's corpse is tried once, and the server's answer is the lesson.
        bot.Run(40, NoRight);
        Check.Eq(bot.OpensOf(CorpseId(0)), 1, "unknown sharing: the first fellow's kill is tried once");
        Check.True(bot.Done(CorpseId(0)), "and given up on");
        Check.True(Logged("is treated as not sharing loot"), "the log says what was learned");
        bot.Run(80, NoRight);
        Check.Eq(bot.OpensOf(CorpseId(1)), 0, "the other fellow's kill is skipped, not opened");
        Check.True(Logged("does not share loot"), "the skip is logged like the ownership skips");
    });

    private static void ShareLineOpens() => Clocked(() =>
    {
        World(FellowA, FellowA);
        var bot = new Bot(FakeHost.Create(Player), 1, inFellowship: true);
        bot.P.NoteLootRightsText($"{FellowB} has given you permission to loot his or her kills.");
        bot.P.NoteLootRightsText($"{FellowA} has given you permission to loot his or her kills.");
        bot.Run(40, null);
        Check.True(bot.OpensOf(CorpseId(0)) >= 1, "once the fellow shares, their kill is opened");

        // Refused earlier, shares since: opened again.
        World(FellowA, FellowA);
        var later = new Bot(FakeHost.Create(Player), 1, inFellowship: true);
        later.Run(40, NoRight);
        Check.Eq(later.OpensOf(CorpseId(0)), 1, "refused once, given up");
        FakeHost.Uses.Clear();
        var cache = later.Get<WorldObjectCache>("_objectCache");
        FakeHost.Positions[CorpseId(1)] = (Me0.Cell, Me0.X + 2f, Me0.Y, Me0.Z);
        cache.OnCreateObject(CorpseId(1)); cache.Tick();
        later.Run(30, null);
        Check.Eq(later.OpensOf(CorpseId(1)), 0, "while the fellowship does not share: skipped");
        later.P.NoteLootRightsText($"{FellowA} has given you permission to loot his or her kills.");
        later.Run(40, null);
        Check.True(later.OpensOf(CorpseId(1)) >= 1, "after the share line: opened");
    });

    private static void RefusalGivesUp() => Clocked(() =>
    {
        // The share line came, yet the server refuses (the fellowship was made without Share Loot, the line
        // was missed or stale): the refusal is final for that corpse and teaches the rest.
        World(FellowA, FellowA, FellowA);
        var bot = new Bot(FakeHost.Create(Player), 3, inFellowship: true);
        bot.P.NoteLootRightsText($"{FellowA} has given you permission to loot his or her kills.");
        bot.Run(900, NoRight);
        Check.Eq(bot.OpensOf(CorpseId(0)), 1, "the first corpse: opened once");
        Check.True(bot.Done(CorpseId(0)), "and given up for good");
        Check.Eq(bot.OpensOf(CorpseId(1)) + bot.OpensOf(CorpseId(2)), 0, "the fellow's other kills are not tried");
        Check.False(Logged("Use check:"), "the use check never acts");
        Check.False(FakeHost.Chat.Any(c => c.Contains("relog")), "no 'a relog fixes it'");
        Check.False(FakeHost.Logs.Any(l => l.Contains("UseCheck")), "no clean stop");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("won't let this character loot")), 1, "one log line");
        Check.Eq(bot.Get<int>("_targetCorpseId"), 0, "nothing held");
        Check.False(bot.Get<UseRefusalWatch>("_useRefusals").HoldsOpens(_now), "looting is not paused");
        Check.Eq(bot.Get<UseRefusalWatch>("_useRefusals").Refusals, 0, "no refusal counted");
    });

    private static void OtherRefusalStrings() => Clocked(() =>
    {
        World(FellowA, FellowA, FellowB, FellowB, FellowA, FellowB);
        var bot = new Bot(FakeHost.Create(Player), 6, inFellowship: true);
        bot.P.NoteLootRightsText($"{FellowA} has given you permission to loot his or her kills.");
        bot.P.NoteLootRightsText($"{FellowB} has given you permission to loot his or her kills.");
        var lines = new[] { RareRefusal, PkRefusal };
        for (int i = 0; i < 6; i++) bot.Run(150, lines[i % 2]);
        for (int i = 0; i < 6; i++)
            Check.True(bot.Done(CorpseId(i)) && bot.OpensOf(CorpseId(i)) == 1, $"corpse {i}: tried once, then given up");
        Check.False(Logged("Use check:"), "the use check never acts");
        Check.False(FakeHost.Chat.Any(c => c.Contains("relog")), "no relog line");
        Check.False(Logged("treated as not sharing"), "a rare or player-killer refusal says nothing about sharing");
    });

    private static void PlainStallStillTrips() => Clocked(() =>
    {
        World(Me, Me, Me, Me);
        var bot = new Bot(FakeHost.Create(Player), 4, inFellowship: false);
        bot.Run(120, null);
        Check.True(Logged("one clean stop"), "answered but not opened, no string: the use check's clean stop");
        bot.Run(500, null);
        Check.True(FakeHost.Chat.Any(c => c.Contains("isn't letting this character use objects")), "and the stuck verdict, as before");

        // The server's text for a corpse that is not ours arriving late does nothing to a stall already judged.
        bot.P.NoteLootRightsText("You may not loot the Corpse of Ancient Dragon because the death was caused by a player killer.");
    });
}
