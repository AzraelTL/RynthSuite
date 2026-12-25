using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261204-141918-4808: an "Essence of ..." item, typed Pet in the Items list because "Essence" was
// anywhere in its name, was used as a pet essence about every minute. It had no charge count and its
// appraisal never landed, so PetDeviceKind could not rule it out; the server answered "The Essence of
// ... cannot be used" (or nothing at all, and the summon timed out). Now that answer, or two summons
// from it that bring nothing while it shows no charges, skip it for the session, said once in chat;
// and only a name ending in "Essence" (or "Essence (50)") is typed Pet.
internal static class PetNotAnEssenceTests
{
    private const uint Player = 0x50000D31;
    private const uint Mob = 0x80320010;
    private const uint Bogus = 0x80320001;
    private const uint Bogus2 = 0x80320002;
    private const uint Real = 0x80320003;
    private const uint StructureKey = 92;
    private const uint Lb = 0xA9B40000;
    private const string BogusName = "Essence of Zerzelikyr";

    public static void Register(Runner r)
    {
        r.Add("pets (R-20261204-141918-4808): 'The <item> cannot be used' skips that name for the session (every copy), said once in chat", RefusedSkipped);
        r.Add("pets (R-20261204-162443-5c2b): the refusal is the use's answer: combat and buffs stop waiting on it at once", RefusalAnswersTheUse);
        r.Add("pets (R-20261204-141918-4808): two silent summons from an item with no charges skip it; an essence with charges is never skipped so", SilentTimeoutsSkipped);
        r.Add("items list: only a name ending in 'Essence' (or 'Essence (50)') is typed Pet; 'Essence of ...' is not", PetEssenceNames);
    }

    private sealed class Rig : IDisposable
    {
        public long Now = 2_000_000;
        public readonly LegacyUiSettings S = new() { SummonPets = true, MonsterRange = 20, CustomPetRange = 5, PetAutoRefill = false };
        public readonly PetManager Pets;
        public readonly RynthCoreHost Host;

        public Rig(bool bogus = true, bool secondBogus = false, bool real = false)
        {
            FakeHost.Reset();
            FakeHost.WeaponCalls = true;   // UseObject, RequestId, HasAppraisalData
            Place(Player, "Pet Tester", 96, 96, creature: false);
            FakeHost.PlayerPose = (Lb | 0x1C, 96f, 96f, 0f);
            Place(Mob, "Drudge Skulker", 96, 99, creature: true);
            var known = new List<uint> { Mob };
            if (bogus) Item(Bogus, BogusName, known);
            if (secondBogus) Item(Bogus2, BogusName, known);
            if (real)
            {
                Item(Real, "Fire Moar Essence (50)", known);
                FakeHost.Ints[(Real, StructureKey)] = 50;
            }
            var host = FakeHost.Create(Player);
            Host = host;
            var cache = FakeHost.MakeCache(host, Player, known);
            S.IsMacroRunning = true;
            if (bogus) S.ConsumableRules.Add(new ConsumableRule { Id = unchecked((int)Bogus), Name = BogusName, Type = "Pet" });
            if (secondBogus) S.ConsumableRules.Add(new ConsumableRule { Id = unchecked((int)Bogus2), Name = BogusName, Type = "Pet" });
            if (real) S.ConsumableRules.Add(new ConsumableRule { Id = unchecked((int)Real), Name = "Fire Moar Essence (50)", Type = "Pet" });
            var combat = new CombatManager(host, S, cache);
            combat.SetPlayerId(Player);
            combat.ScanNearbyTargets();
            Check.True(combat.ScannedTargets.Count == 1, "rig: the monster is scanned");
            PetManager.Clock = () => Now;
            Pets = new PetManager(host, S, cache, combat, null);
        }

        private static void Item(uint id, string name, List<uint> known)
        {
            FakeHost.Names[id] = name;
            FakeHost.Containers[id] = Player;
            known.Add(id);
        }

        private static void Place(uint id, string name, float x, float y, bool creature)
        {
            FakeHost.Names[id] = name;
            FakeHost.Positions[id] = (Lb | 0x1C, x, y, 0f);
            if (creature) FakeHost.ItemTypes[id] = 0x10;
        }

        public void Run(long ms)
        {
            for (long t = 0; t < ms; t += 100)
            {
                Now += 100;
                Pets.OnHeartbeat(0);
            }
        }

        /// <summary>Runs until <paramref name="id"/> has been used <paramref name="n"/> times (or the time runs out).</summary>
        public void RunUntilUses(uint id, int n, long maxMs = 120_000)
        {
            for (long t = 0; t < maxMs && Uses(id) < n; t += 100)
            {
                Now += 100;
                Pets.OnHeartbeat(0);
            }
        }

        public static int Uses(uint id) => FakeHost.Uses.Count(u => u == id);

        public void Dispose() => PetManager.Clock = static () => Environment.TickCount64;
    }

    private static int ChatLines(string part) => FakeHost.Chat.Count(l => l.Contains(part, StringComparison.Ordinal));

    private static void RefusedSkipped()
    {
        using var rig = new Rig(secondBogus: true);
        rig.RunUntilUses(Bogus, 1);
        Check.Eq(Rig.Uses(Bogus), 1, "the listed item is tried once (no appraisal ever lands: unknown, so it is used)");
        rig.Pets.OnChatWindowText($"The {BogusName} cannot be used");
        Check.True(rig.Pets.UnusableNames.Contains(BogusName), "the name is skipped for the session");
        Check.Eq(ChatLines("is listed as a Pet in the Items list, but the server says it cannot be used"), 1, "one chat line says so and why");

        rig.Run(180_000);
        Check.Eq(Rig.Uses(Bogus), 1, "never used again");
        Check.Eq(Rig.Uses(Bogus2), 0, "nor its same-named copy");
        Check.Eq(ChatLines("is listed as a Pet"), 1, "still one chat line");

        // A "cannot be used" naming something else is not this essence's answer.
        using var other = new Rig();
        other.RunUntilUses(Bogus, 1);
        other.Pets.OnChatWindowText("The Lockpick cannot be used");
        Check.Eq(other.Pets.UnusableNames.Count, 0, "another item's refusal changes nothing");
    }

    private static void RefusalAnswersTheUse()
    {
        using var rig = new Rig();
        ActionPacer.Reset(); ActionPacer.Enabled = true; ActionPacer.NowMs = () => rig.Now;
        try
        {
            rig.RunUntilUses(Bogus, 1);
            // The plugin's use hook records it (RynthAiPlugin.Pacing); this rig has no plugin, so as it does.
            ActionPacer.Begin(rig.Host, PacedKind.ItemUse, Bogus, BogusName, "RynthAi/Pet", 0);
            rig.Now += 30;
            Check.True(ActionPacer.Outstanding(rig.Host, out _), "the summon's use waits for the server's answer");
            Check.False(ActionPacer.NoteRefused(Bogus + 99), "another item's refusal is not this use's answer");
            rig.Pets.OnChatWindowText($"The {BogusName} cannot be used");
            Check.False(ActionPacer.Outstanding(rig.Host, out _), "the refusal answered it: nothing waits the 3.5 s");
        }
        finally
        {
            ActionPacer.Enabled = false; ActionPacer.Reset(); ActionPacer.NowMs = () => Environment.TickCount64;
        }
    }

    private static void SilentTimeoutsSkipped()
    {
        using (var rig = new Rig())
        {
            rig.RunUntilUses(Bogus, 1);
            rig.Run(9_000);   // the 8 s summon timeout: no pet, no charge drop
            Check.Eq(rig.Pets.UnusableNames.Count, 0, "one silent summon: not yet");
            rig.RunUntilUses(Bogus, 2);
            Check.Eq(Rig.Uses(Bogus), 2, "tried again after the essence cooldown");
            rig.Run(9_000);
            Check.True(rig.Pets.UnusableNames.Contains(BogusName), "two silent summons, no charges: skipped");
            Check.Eq(ChatLines("2 summons from it brought no pet and it shows no charges"), 1, "said once in chat");
            rig.Run(180_000);
            Check.Eq(Rig.Uses(Bogus), 2, "never used again");
        }

        // A real essence (a charge count) whose summons time out is never skipped this way.
        using (var real = new Rig(bogus: false, real: true))
        {
            real.RunUntilUses(Real, 3, 300_000);
            real.Run(9_000);
            Check.True(Rig.Uses(Real) >= 3, $"still summoned from ({Rig.Uses(Real)} uses)");
            Check.Eq(real.Pets.UnusableNames.Count, 0, "never skipped: it shows charges");
        }
    }

    private static void PetEssenceNames()
    {
        foreach (string n in new[] { "Fire Moar Essence (50)", "Common Golem Essence", "Legendary Dark Shaman Essence", "Frost K'nath Essence (200)", " Wisp Essence " })
            Check.True(LegacyWeaponsUi.IsPetEssenceName(n), $"'{n}' is a pet essence name");
        foreach (string n in new[] { BogusName, "Essence of Kemeroi", "Scroll of Gift of Essence", "Essence", "Essence (50)", "Lockpick", "", null })
            Check.False(LegacyWeaponsUi.IsPetEssenceName(n), $"'{n}' is not");

        var bogus = new WorldObject(unchecked((int)Bogus), BogusName, AcObjectClass.Misc);
        Check.Eq(LegacyWeaponsUi.PackConsumableType(bogus), null, "Fill from pack leaves an 'Essence of ...' out");
        var real = new WorldObject(unchecked((int)Real), "Fire Moar Essence (50)", AcObjectClass.Misc);
        Check.Eq(LegacyWeaponsUi.PackConsumableType(real), "Pet", "and still lists a real essence");
        var detect = typeof(LegacyWeaponsUi).GetMethod("DetectConsumableType", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Check.Eq((string)detect.Invoke(null, new object[] { bogus })!, "General", "Add selected types it General, not Pet");
        Check.Eq((string)detect.Invoke(null, new object[] { real })!, "Pet", "and a real essence Pet");
    }
}
