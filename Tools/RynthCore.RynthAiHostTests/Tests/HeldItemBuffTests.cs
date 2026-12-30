using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// A buff an item in the hand gives, and the rebuff run that casts nothing
// (BuffManager.HeldItemBuffs.cs, 2026-12-30). A melee character's buffing wand had Hermetic Link on
// it, with "Cast buffs even when an item gives them" off: sword out, the buff was gone and a rebuff
// was due; the run took the wand out, the buff was back, the run cast nothing and ended; combat took
// the sword out, and it was due again. 38 runs in a row, five seconds apart, and no attack between.
internal static class HeldItemBuffTests
{
    private const uint Player = 0x50000F01;
    private const uint STypeCreature = 31, STypeItem = 32;
    private const uint Wand = 0x80000801, Sword = 0x80000802, Orb = 0x80000803;
    private const uint MeleeSlot = 0x00100000, HeldSlot = 0x01000000;
    private const string Str6 = "Strength Self VI", Str7 = "Might of the Lugians";
    private const string Link = "Aura of Hermetic Link Self VI";
    private const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Register(Runner r)
    {
        r.Add("held item buff: the buffing wand's buff, sword out, is not due; it was, and started a rebuff, before", WandAwayNotDue);
        r.Add("held item buff: the wand's Hermetic Link (a weapon aura), sword out, is not due", WandAuraNotDue);
        r.Add("held item buff: the item back in the hand without the buff, sold, or dropped: due again", NotTheItemsAfterAll);
        r.Add("held item buff: a permanent buff seen with empty hands (armor's) that goes is due, as before", ArmorBuffStillDue);
        r.Add("held item buff: a level under the one we'd cast never counts; CastBuffsOverItemBuffs on is unchanged; no tracker is unchanged", LevelSettingTracker);
        r.Add("empty rebuff run: two in a row started by one family rest it; a run that casts, or a different family, starts the count again", EmptyRunsRest);
        r.Add("empty rebuff run: the rest ends, a forced rebuff is never counted, and the chat line names the buff", EmptyRunsRestEnds);
    }

    private static int Id(string name) => SpellTable.Named(name).Select(r => r.Id).First();
    private static int FamilyOf(string name) => SpellTableStub.GetById(Id(name))?.Family ?? 0;

    private sealed class Rig
    {
        public readonly LegacyUiSettings S = new() { EnableBuffing = true, CastBuffsOverItemBuffs = false, SkipUnusableBuffs = false };
        public readonly BuffManager B;
        public readonly RynthCoreHost Host;

        /// <summary>Creature and Item magic 300 (tier 6). A wand and a sword owned; <paramref name="tracker"/>:
        /// the engine answers what is wielded.</summary>
        public Rig(bool tracker = true, params string[] known)
        {
            FakeHost.Reset();
            foreach (string n in known.Length == 0 ? new[] { Str6 } : known)
                foreach (var row in SpellTable.Named(n)) FakeHost.Spellbook.Add((uint)row.Id);
            FakeHost.Skills[(Player, STypeCreature)] = (300, 2);
            FakeHost.Skills[(Player, STypeItem)] = (300, 2);
            FakeHost.EquippedCalls = tracker;
            foreach (var (id, name) in new[] { (Wand, "Staff"), (Sword, "Shashqa"), (Orb, "Orb") })
            {
                FakeHost.Names[id] = name;
                FakeHost.Containers[id] = Player;
            }
            Host = FakeHost.Create(Player);
            var skills = new CharacterSkills(Host);
            skills.SetPlayerId(Player);
            var sm = new SpellManager(Host, S);
            sm.InitializeNatively();
            sm.SetCharacterSkills(skills);
            B = new BuffManager(Host, S, sm, new PlayerVitalsCache());
            B.SetCharacterSkills(skills);
            Own(Wand, Sword, Orb);
            FakeHost.ServerTime = 100_000;
        }

        public void Own(params uint[] ids) => B.SetWorldObjectCache(FakeHost.MakeCache(Host, Player, ids));

        /// <summary>What is in the hands now.</summary>
        public void Hold(params (uint Id, uint Slot)[] items)
        {
            FakeHost.Equipped.Clear();
            foreach (var (id, slot) in items) FakeHost.Equipped[id] = slot;
            EquippedState.Invalidate();
        }

        /// <summary>Sets the live enchantment registry and reads it (remaining seconds; MaxValue = permanent).</summary>
        public void Live(params (string Name, double Remaining)[] enchantments)
        {
            FakeHost.Enchantments.Clear();
            foreach (var (name, remaining) in enchantments)
                FakeHost.Enchantments.Add(((uint)Id(name), remaining == double.MaxValue ? double.MaxValue : FakeHost.ServerTime + remaining));
            EquippedState.Invalidate();
            B.RefreshFromLiveMemory();
        }

        public bool Away(string spell) => B.GivenByItemPutAway(FamilyOf(spell));

        public void RunStarts() =>
            typeof(BuffManager).GetMethod("NoteRunStartedBy", F)!.Invoke(B, new object[] { B.BuildDynamicBuffList(), S.RebuffSecondsRemaining });
        public void RunEnds(bool auto = true, int cast = 0) =>
            typeof(BuffManager).GetMethod("NoteRunEnded", F)!.Invoke(B, new object[] { auto, cast });
    }

    private static void WandAwayNotDue()
    {
        var rig = new Rig();
        rig.Hold((Wand, HeldSlot));
        rig.Live((Str6, double.MaxValue));
        Check.False(rig.B.NeedsAnyBuff(), "wand in hand, its Strength on: nothing due");
        Check.False(rig.Away(Str6), "the item is in the hand: not away");

        // Combat takes the sword out: the wand goes into a pack and its buff with it.
        rig.Hold((Sword, MeleeSlot));
        rig.Live();
        Check.True(rig.Away(Str6), "the buff left with the wand, and the wand is still ours");
        Check.False(rig.B.NeedsAnyBuff(), "sword out: the wand's buff is not due (it started a rebuff here before)");
        rig.Live();
        Check.False(rig.B.NeedsAnyBuff(), "still not due on the next read");

        // Hands empty between the two (mid swap): the wand is still away.
        rig.Hold();
        rig.Live();
        Check.False(rig.B.NeedsAnyBuff(), "hands empty, the wand in a pack: not due");

        // The wand back for a rebuff: the buff is on, nothing to cast, and the sword after it changes nothing.
        rig.Hold((Wand, HeldSlot));
        rig.Live((Str6, double.MaxValue));
        Check.False(rig.B.NeedsAnyBuff(), "wand back: on");
        rig.Hold((Sword, MeleeSlot));
        rig.Live();
        Check.False(rig.B.NeedsAnyBuff(), "and away again: still nothing due, so no run starts");

        // The log line that names the item, once.
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("comes from") && l.Contains("'Staff'")), 1, "the log names the wand, once");
    }

    private static void WandAuraNotDue()
    {
        var rig = new Rig(true, Link);
        rig.Hold((Wand, HeldSlot));
        rig.Live((Link, double.MaxValue));
        Check.False(rig.B.NeedsAnyBuff(), "wand in hand, its Hermetic Link on: nothing due");
        rig.Hold((Sword, MeleeSlot));
        rig.Live();
        Check.True(rig.Away(Link), "Hermetic Link left with the wand");
        Check.False(rig.B.NeedsAnyBuff(), "sword out: Hermetic Link is not due");

        // The same without the rule (the tracker can't answer): due, as it was.
        var old = new Rig(false, Link);
        old.Live((Link, double.MaxValue));
        Check.False(old.B.NeedsAnyBuff(), "no tracker: on while it is there");
        old.Live();
        Check.True(old.B.NeedsAnyBuff(), "no tracker: gone is due (unchanged)");
    }

    private static void NotTheItemsAfterAll()
    {
        // Back in the hand and the buff isn't: it was never the wand's.
        var rig = new Rig();
        rig.Hold((Wand, HeldSlot));
        rig.Live((Str6, double.MaxValue));
        rig.Hold((Sword, MeleeSlot));
        rig.Live();
        Check.False(rig.B.NeedsAnyBuff(), "away with the wand");
        rig.Hold((Wand, HeldSlot));
        rig.Live();
        Check.False(rig.Away(Str6), "the wand is back and the buff is not: forgotten");
        Check.True(rig.B.NeedsAnyBuff(), "due");
        rig.Hold((Sword, MeleeSlot));
        rig.Live();
        Check.True(rig.B.NeedsAnyBuff(), "and it stays due with the sword out");

        // The wand is no longer ours (sold, given, dropped).
        var sold = new Rig();
        sold.Hold((Wand, HeldSlot));
        sold.Live((Str6, double.MaxValue));
        sold.Hold((Sword, MeleeSlot));
        sold.Own(Sword, Orb);
        sold.Live();
        Check.False(sold.Away(Str6), "the wand is gone from the inventory");
        Check.True(sold.B.NeedsAnyBuff(), "due: nothing will bring it back");

        // A timed buff of ours takes over while the wand is away, then runs out: due on its own timer.
        var timed = new Rig();
        timed.Hold((Wand, HeldSlot));
        timed.Live((Str6, double.MaxValue));
        timed.Hold((Sword, MeleeSlot));
        timed.Live((Str6, 3000));
        Check.False(timed.B.NeedsAnyBuff(), "our own cast, 3000 s left: fine");
        timed.Live((Str6, 100));
        Check.False(timed.B.NeedsAnyBuff(), "our own cast running out, the wand's still comes back: not due");
    }

    private static void ArmorBuffStillDue()
    {
        var rig = new Rig();
        rig.Hold();
        rig.Live((Str6, double.MaxValue));
        Check.False(rig.B.NeedsAnyBuff(), "a permanent buff with empty hands (armor, jewelry): on");
        rig.Live();
        Check.False(rig.Away(Str6), "nothing was in the hands: no item to wait for");
        Check.True(rig.B.NeedsAnyBuff(), "gone: due, as before");

        // Seen with the sword out and still gone with the same sword out: not the sword's.
        var same = new Rig();
        same.Hold((Sword, MeleeSlot));
        same.Live((Str6, double.MaxValue));
        same.Live();
        Check.False(same.Away(Str6), "the hands didn't change");
        Check.True(same.B.NeedsAnyBuff(), "due");
    }

    private static void LevelSettingTracker()
    {
        // The wand gives VI, and VII is castable: the VII is cast, wand in hand or not (the existing rule).
        var low = new Rig(true, Str6, Str7);
        FakeHost.Skills[(Player, STypeCreature)] = (340, 2);
        low.Hold((Wand, HeldSlot));
        low.Live((Str6, double.MaxValue));
        Check.True(low.B.NeedsAnyBuff(), "a permanent VI while VII is castable: due (existing rule)");
        low.Hold((Sword, MeleeSlot));
        low.Live();
        Check.True(low.B.NeedsAnyBuff(), "and still due with the wand away");

        // CastBuffsOverItemBuffs on: an item's buff never counts, in the hand or away.
        var over = new Rig();
        over.S.CastBuffsOverItemBuffs = true;
        over.Hold((Wand, HeldSlot));
        over.Live((Str6, double.MaxValue));
        Check.True(over.B.NeedsAnyBuff(), "on: our own is cast over the item's");
        over.Hold((Sword, MeleeSlot));
        over.Live();
        Check.False(over.Away(Str6), "on: nothing is remembered");
        Check.True(over.B.NeedsAnyBuff(), "on: due");

        // Switched on while the wand is away: the next read forgets it.
        var flip = new Rig();
        flip.Hold((Wand, HeldSlot));
        flip.Live((Str6, double.MaxValue));
        flip.Hold((Sword, MeleeSlot));
        flip.Live();
        Check.False(flip.B.NeedsAnyBuff(), "off: away with the wand");
        flip.S.CastBuffsOverItemBuffs = true;
        Check.True(flip.B.NeedsAnyBuff(), "switched on: due at once");
        flip.Live();
        Check.False(flip.Away(Str6), "and forgotten at the next read");
    }

    private static void EmptyRunsRest()
    {
        // No tracker, so the cure above is out of the way: the family is due, run after run.
        var rig = new Rig(false);
        rig.Live();
        Check.True(rig.B.NeedsAnyBuff(), "Strength is due");
        rig.RunStarts(); rig.RunEnds();
        Check.True(rig.B.NeedsAnyBuff(), "one run that cast nothing: still due");
        rig.RunStarts(); rig.RunEnds();
        Check.False(rig.B.NeedsAnyBuff(), "a second in a row: the family rests, Buffing lets go");

        // A run that casts something in between starts the count again.
        var mixed = new Rig(false);
        mixed.Live();
        mixed.RunStarts(); mixed.RunEnds();
        mixed.RunStarts(); mixed.RunEnds(cast: 1);
        mixed.RunStarts(); mixed.RunEnds();
        Check.True(mixed.B.NeedsAnyBuff(), "empty, cast, empty: not two in a row");
        mixed.RunStarts(); mixed.RunEnds();
        Check.False(mixed.B.NeedsAnyBuff(), "then a second empty one: rests");

        // A run this family didn't start (it was on) doesn't count against it.
        var other = new Rig(false);
        other.Live();
        other.RunStarts(); other.RunEnds();
        other.Live((Str6, 3000));
        other.RunStarts(); other.RunEnds();
        other.Live();
        Check.True(other.B.NeedsAnyBuff(), "the second run wasn't started by Strength: its count began again");
        other.RunStarts(); other.RunEnds();
        Check.True(other.B.NeedsAnyBuff(), "one empty run");
        other.RunStarts(); other.RunEnds();
        Check.False(other.B.NeedsAnyBuff(), "two: rests");
    }

    private static void EmptyRunsRestEnds()
    {
        var saved = RynthClock.TestNow;
        try
        {
            DateTime now = new(2026, 12, 30, 17, 30, 0);
            RynthClock.TestNow = () => now;
            var rig = new Rig(false);
            rig.S.ChatStatus = true;
            rig.Live();

            // A forced rebuff (the button) is never counted.
            rig.RunStarts(); rig.RunEnds(auto: false);
            rig.RunStarts(); rig.RunEnds(auto: false);
            Check.True(rig.B.NeedsAnyBuff(), "forced runs don't count");

            rig.RunStarts(); rig.RunEnds();
            rig.RunStarts(); rig.RunEnds();
            Check.False(rig.B.NeedsAnyBuff(), "rested");
            Check.True(FakeHost.Chat.Any(l => l.Contains("Strength Self VI") && l.Contains("10 minutes")), "the chat line names the buff and the time");
            Check.True(FakeHost.Logs.Any(l => l.Contains("rebuff runs in a row that cast nothing")), "and the log says why");

            now = now.AddSeconds(BuffManager.EmptyRunRestSec - 1);
            Check.False(rig.B.NeedsAnyBuff(), "still resting a second before the end");
            now = now.AddSeconds(2);
            Check.True(rig.B.NeedsAnyBuff(), "the rest is over: due again");
        }
        finally { RynthClock.TestNow = saved; }
    }
}
