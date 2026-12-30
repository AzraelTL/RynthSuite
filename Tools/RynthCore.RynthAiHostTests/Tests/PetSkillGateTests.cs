using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261227-203301-b72d: essences the character's Summoning is too low for (PetManager.SkillGate.cs).
internal static class PetSkillGateTests
{
    private const uint Player = 0x50000D41;
    private const uint Mob = 0x80330010;
    private const uint High1 = 0x80330001, High2 = 0x80330002, Usable = 0x80330003;
    private const uint Lb = 0xA9B40000;
    private const uint STypeSummoning = 54;
    private const string Refusal = "Your Summoning is too low to use that item's magic.";

    public static void Register(Runner r)
    {
        r.Add("pet skill (R-20261227-203301-b72d): 'Summoning is too low' ends the summon at once and the next essence goes, down to one that can be used", RefusalGoesOn);
        r.Add("pet skill: a refused essence is left out until Summoning rises, then tried again", TriedAgainWhenRisen);
        r.Add("pet skill: an essence whose requirement reads too high goes behind the usable one, and is still tried when it is the only one", ReadTooHighGoesLast);
        r.Add("pet skill: the refusal answers the use, so combat and buffs stop waiting on it", RefusalAnswersTheUse);
    }

    private sealed class Rig : IDisposable
    {
        public long Now = 3_000_000;
        public readonly PetManager Pets;
        public readonly RynthCore.PluginSdk.RynthCoreHost Host;

        public Rig(int skill, params (uint Id, string Name, int Need)[] essences)
        {
            FakeHost.Reset();
            FakeHost.WeaponCalls = true;
            Place(Player, "Pet Tester", 96, false);
            FakeHost.PlayerPose = (Lb | 0x1C, 96f, 96f, 0f);
            Place(Mob, "Drudge Skulker", 99, true);
            FakeHost.Skills[(Player, STypeSummoning)] = (skill, 3);
            var known = new List<uint> { Mob };
            var s = new LegacyUiSettings { SummonPets = true, MonsterRange = 20, CustomPetRange = 5, PetAutoRefill = false, IsMacroRunning = true };
            foreach (var e in essences)
            {
                FakeHost.Names[e.Id] = e.Name;
                FakeHost.Containers[e.Id] = Player;
                FakeHost.Ints[(e.Id, 92)] = 50;
                if (e.Need > 0) { FakeHost.Ints[(e.Id, 366)] = 54; FakeHost.Ints[(e.Id, 367)] = e.Need; }
                known.Add(e.Id);
                s.ConsumableRules.Add(new ConsumableRule { Id = unchecked((int)e.Id), Name = e.Name, Type = "Pet" });
            }
            Host = FakeHost.Create(Player);
            var cache = FakeHost.MakeCache(Host, Player, known);
            var combat = new CombatManager(Host, s, cache);
            combat.SetPlayerId(Player);
            combat.ScanNearbyTargets();
            Check.Eq(combat.ScannedTargets.Count, 1, "rig: the monster is scanned");
            var skills = new CharacterSkills(Host);
            skills.SetPlayerId(Player);
            PetManager.Clock = () => Now;
            Pets = new PetManager(Host, s, cache, combat, skills);
        }

        private static void Place(uint id, string name, float y, bool creature)
        {
            FakeHost.Names[id] = name;
            FakeHost.Positions[id] = (Lb | 0x1C, 96f, y, 0f);
            if (creature) FakeHost.ItemTypes[id] = 0x10;
        }

        public void Run(long ms) { for (long t = 0; t < ms; t += 100) { Now += 100; Pets.OnHeartbeat(0); } }
        public static int Uses(uint id) => FakeHost.Uses.Count(u => u == id);
        public void Dispose() => PetManager.Clock = static () => Environment.TickCount64;
    }

    private static void RefusalGoesOn()
    {
        // No requirement read yet (not appraised): the order is the list's, so the refusals decide.
        using var rig = new Rig(530, (High1, "Atakir Essence", 0), (High2, "Protector Essence", 0), (Usable, "Wasp Essence (180)", 0));
        rig.Run(1_500);
        Check.Eq(Rig.Uses(High1), 1, "the first listed essence is tried");
        rig.Pets.OnChatWindowText(Refusal);
        rig.Run(1_500);
        Check.Eq(Rig.Uses(High2), 1, "refused: the second goes within 1.5 s, not after the 8 s timeout");
        rig.Pets.OnChatWindowText(Refusal);
        rig.Run(1_500);
        Check.Eq(Rig.Uses(Usable), 1, "and then the one the skill allows");
        rig.Run(120_000);
        Check.Eq(Rig.Uses(High1), 1, "the refused ones aren't tried again at the same skill");
        Check.Eq(Rig.Uses(High2), 1, "nor the second");
        Check.True(Rig.Uses(Usable) >= 2, $"the usable one is ({Rig.Uses(Usable)} uses)");
        Check.Eq(FakeHost.Chat.Count(l => l.Contains("Atakir Essence")), 1, "said once in chat");
    }

    private static void TriedAgainWhenRisen()
    {
        using var rig = new Rig(530, (High1, "Atakir Essence", 0));
        rig.Run(1_500);
        rig.Pets.OnChatWindowText(Refusal);
        rig.Run(60_000);
        Check.Eq(Rig.Uses(High1), 1, "left out at the same skill");
        FakeHost.Skills[(Player, STypeSummoning)] = (570, 3);   // a buff landed
        rig.Run(1_500);
        Check.Eq(Rig.Uses(High1), 2, "Summoning rose: tried again");
    }

    private static void ReadTooHighGoesLast()
    {
        using (var rig = new Rig(530, (High1, "Atakir Essence", 570), (Usable, "Wasp Essence (180)", 530)))
        {
            rig.Run(1_500);
            Check.Eq(Rig.Uses(Usable), 1, "needs 530 of 530: used first");
            Check.Eq(Rig.Uses(High1), 0, "needs 570: not tried before it");
        }
        using (var only = new Rig(530, (High1, "Atakir Essence", 570)))
        {
            only.Run(1_500);
            Check.Eq(Rig.Uses(High1), 1, "the only one: tried, the read may be wrong");
        }
    }

    private static void RefusalAnswersTheUse()
    {
        using var rig = new Rig(530, (High1, "Atakir Essence", 570));
        ActionPacer.Reset(); ActionPacer.Enabled = true; ActionPacer.NowMs = () => rig.Now;
        try
        {
            rig.Run(1_500);
            ActionPacer.Begin(rig.Host, PacedKind.ItemUse, High1, "Atakir Essence", "RynthAi/Pet", 0);
            rig.Now += 30;
            Check.True(ActionPacer.Outstanding(rig.Host, out _), "the use waits for its answer");
            rig.Pets.OnChatWindowText(Refusal);
            Check.False(ActionPacer.Outstanding(rig.Host, out _), "the refusal is the answer");
        }
        finally { ActionPacer.Enabled = false; ActionPacer.Reset(); ActionPacer.NowMs = () => Environment.TickCount64; }
    }
}
