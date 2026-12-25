using System;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261208-195041-e555: ACE refuses every kit (health, stamina, mana) with Healing untrained
// (UseDone 0x4FC). The heal chain skipped the kit for Kit Min Success %, then used it as the last
// resort anyway and the server refused it. With Healing known untrained no kit is picked or counted;
// a 0x4FC refusal stops kits until Healing's training changes. Unknown skill data: unchanged.
internal static class KitSkillTests
{
    private const uint Player = 0x500000C3;
    private const uint Wand = 0x80072001;
    private const uint Kit = 0x80072002;
    private const uint StamKit = 0x80072003;
    private const uint HealPot = 0x80072005;
    private const uint STypeHealing = 21;
    private const uint CurrentWieldedLocation = 10;
    private const uint HeldSlot = 0x01000000;
    private static readonly BindingFlags Np = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Register(Runner r)
    {
        r.Add("kit skill: Healing untrained: no healing kit, no last resort despite Kit Min Success; Heal Self's wand swap goes", UntrainedNoHealthKit);
        r.Add("kit skill: Healing untrained: the health potion is drunk, no kit", UntrainedPotionInstead);
        r.Add("kit skill: Healing untrained: Heal Self is cast in Magic stance with Use Kits in Magic Mode on", UntrainedSpellInMagic);
        r.Add("kit skill: Healing untrained: no stamina kit (stamina step, mana step's refill, Stamina to Mana's floor); Revitalize goes", UntrainedNoStaminaKit);
        r.Add("kit skill: Healing untrained: the why says so and the log line comes once per change, not every tick", UntrainedWhyAndLogOnce);
        r.Add("kit skill: Healing trained, low chance: the kit despite Kit Min Success is still the last resort", TrainedLowChanceUnchanged);
        r.Add("kit skill: no skill data (the capable stub): kits as before", UnknownSkillUnchanged);
        r.Add("kit skill: a kit refused with 0x4FC: no kit until Healing's training changes; another refusal code doesn't stop kits", Refused4FCStopsKits);
    }

    private static LegacyUiSettings S = new();

    private static BuffManager Rig(int mode, uint[] items, int healingTraining, int healingBuffed = 28, int kitMinSuccess = 0,
        bool usePotions = false, bool wandWielded = false, bool kitAnswers = false, bool healingKnown = true)
    {
        FakeHost.Reset();
        uint[] carried = new[] { Wand }.Concat(items).ToArray();
        FakeHost.WeaponCalls = true;
        FakeHost.CombatModeCalls = true;
        FakeHost.UseOnCalls = true;
        if (kitAnswers) { FakeHost.ServerGates = true; FakeHost.LastUseDoneCalls = true; }
        FakeHost.CombatModeValue = mode;
        foreach (var row in SpellTable.Rows) FakeHost.Spellbook.Add((uint)row.Id);
        FakeHost.Skills[(Player, 33)] = (400, 2);   // Life Magic
        if (healingKnown) FakeHost.Skills[(Player, STypeHealing)] = (healingBuffed, healingTraining);
        FakeHost.Names[Wand] = "Wand";
        FakeHost.ItemTypes[Wand] = 0x8000;
        FakeHost.Appraised.Add(Wand);
        if (wandWielded) FakeHost.Ints[(Wand, CurrentWieldedLocation)] = unchecked((int)HeldSlot);
        FakeHost.Names[Kit] = "Treated Healing Kit";
        FakeHost.Names[StamKit] = "Lesser Stamina Kit";
        FakeHost.Names[HealPot] = "Healing Elixir";
        var host = FakeHost.Create(Player);
        S = new LegacyUiSettings
        {
            IsMacroRunning = true, EnableCombat = true, HealAt = 75, TopOffHP = 75, EmergencyHealAt = 0, StaminaToHealthAt = 0,
            GetManaAt = 0, TopOffMana = 0, RestamAt = 0, TopOffStam = 0, UsePotions = usePotions, EnableBuffing = false,
            KitMinSuccessPct = kitMinSuccess, StaminaKitMinSuccessPct = kitMinSuccess, PeaceModeForKits = false,
        };
        S.ItemRules.Add(new ItemRule { Id = unchecked((int)Wand), Name = "Wand", Element = "Fire" });
        if (items.Contains(HealPot)) S.ConsumableRules.Add(new ConsumableRule { Id = unchecked((int)HealPot), Name = "Healing Elixir", Type = "HealthPotion" });
        var skills = new CharacterSkills(host);
        skills.SetPlayerId(Player);
        var sm = new SpellManager(host, S);
        sm.InitializeNatively();
        sm.SetCharacterSkills(skills);
        var v = new PlayerVitalsCache { MaxHealth = 100, CurrentHealth = 40, MaxStamina = 100, CurrentStamina = 100, MaxMana = 100, CurrentMana = 100 };
        var b = new BuffManager(host, S, sm, v);
        b.SetCharacterSkills(skills);
        b.MarkLiveBuffsReadyForTests();
        b.InCombatOverride = () => true;
        b.SetWorldObjectCache(FakeHost.MakeCache(host, Player, carried));
        DateTime now = new DateTime(2026, 1, 1, 18, 0, 0);
        b.Clock = () => now;
        return b;
    }

    private static string Why(BuffManager b) => (string)typeof(BuffManager).GetField("_vitalWhy", Np)!.GetValue(b)!;

    private static bool HealthKit(BuffManager b, bool ignoreMinSuccess = false)
        => (bool)typeof(BuffManager).GetMethod("AttemptHealthKitUse", Np, new[] { typeof(bool) })!.Invoke(b, new object[] { ignoreMinSuccess })!;

    private static bool Private(BuffManager b, string name)
        => (bool)typeof(BuffManager).GetMethod(name, Np, Type.EmptyTypes)!.Invoke(b, null)!;

    private static bool SwapActive(BuffManager b)
    {
        object swap = typeof(BuffManager).GetField("_wandSwap", Np)!.GetValue(b)!;
        return (bool)swap.GetType().GetProperty("Active")!.GetValue(swap)!;
    }

    private static void SetVitals(BuffManager b, uint health, uint stamina, uint mana)
    {
        var v = (PlayerVitalsCache)typeof(BuffManager).GetField("_vitals", Np)!.GetValue(b)!;
        v.CurrentHealth = health; v.CurrentStamina = stamina; v.CurrentMana = mana;
    }

    private static bool LoggedDespite() => FakeHost.Logs.Any(l => l.Contains("despite Kit Min Success", StringComparison.Ordinal));

    private static void UntrainedNoHealthKit()
    {
        foreach (int min in new[] { 70, 0 })
        {
            var b = Rig(CombatMode.Melee, new[] { Kit }, healingTraining: 1, kitMinSuccess: min);
            Check.True(b.CheckVitals(), $"min {min}: 40% under Heal At 75%: the chain acts");
            Check.Eq(FakeHost.UsesOn.Count, 0, $"min {min}: no kit use");
            Check.False(LoggedDespite(), $"min {min}: no last resort");
            Check.True(SwapActive(b), $"min {min}: Heal Self's wand swap goes (the kit refuses no swap)");
            Check.False(Private(b, "HasUsableHealthKit"), $"min {min}: the gate counts no kit");
        }
        // Inactive (0) is under Trained too.
        var z = Rig(CombatMode.Melee, new[] { Kit }, healingTraining: 0, healingBuffed: 5);
        Check.True(z.CheckVitals(), "training 0: acts");
        Check.Eq(FakeHost.UsesOn.Count, 0, "training 0: no kit use");
    }

    private static void UntrainedPotionInstead()
    {
        var b = Rig(CombatMode.Melee, new[] { Kit, HealPot }, healingTraining: 1, kitMinSuccess: 70, usePotions: true);
        Check.True(b.CheckVitals(), "the chain acts");
        Check.Eq(FakeHost.UsesOn.Count, 0, "no kit use");
        Check.True(FakeHost.Uses.Contains(HealPot), "the potion is drunk");
        Check.False(LoggedDespite(), "no last resort");
    }

    private static void UntrainedSpellInMagic()
    {
        var b = Rig(CombatMode.Magic, new[] { Kit }, healingTraining: 1, wandWielded: true);
        S.UseKitsInMagicMode = true;
        Check.True(b.CheckVitals(), "the chain acts: " + Why(b));
        Check.Eq(FakeHost.UsesOn.Count, 0, "no kit use");
        Check.Eq(FakeHost.Casts.Count, 1, "Heal Self is cast");

        var t = Rig(CombatMode.Magic, new[] { Kit }, healingTraining: 2, wandWielded: true);
        S.UseKitsInMagicMode = true;
        Check.True(t.CheckVitals(), "control, trained: acts");
        Check.Eq(FakeHost.UsesOn.Count, 1, "control: the kit goes first");
        Check.Eq(FakeHost.Casts.Count, 0, "control: no cast");
    }

    private static void UntrainedNoStaminaKit()
    {
        var b = Rig(CombatMode.Melee, new[] { StamKit }, healingTraining: 1);
        S.RestamAt = 50; S.TopOffStam = 50; S.HealAt = 0; S.TopOffHP = 0;
        SetVitals(b, 100, 20, 100);
        Check.True(b.CheckVitals(), "stamina 20% under Re-stam At 50%: acts: " + Why(b));
        Check.Eq(FakeHost.UsesOn.Count, 0, "no stamina kit");
        Check.True(SwapActive(b), "Revitalize's wand swap goes");
        Check.False(Private(b, "HasUsableStaminaKit"), "the gate counts no stamina kit");

        // The between-fights top-off (no Revitalize out of Magic unless the kit was skipped): Revitalize goes.
        var o = Rig(CombatMode.Melee, new[] { StamKit }, healingTraining: 1);
        o.InCombatOverride = () => false;
        S.TopOffStam = 60; S.RestamAt = 10; S.HealAt = 0; S.TopOffHP = 0;
        SetVitals(o, 100, 40, 100);
        Check.True(o.CheckVitals(), "top-off: acts: " + Why(o));
        Check.Eq(FakeHost.UsesOn.Count, 0, "top-off: no stamina kit");
        Check.True(SwapActive(o), "top-off: Revitalize's wand swap goes");

        // The mana step's stamina refill.
        var m = Rig(CombatMode.Melee, new[] { StamKit }, healingTraining: 1);
        SetVitals(m, 100, 10, 10);
        object[] args = { 10, false };
        typeof(BuffManager).GetMethod("AttemptManaRefill", Np)!.Invoke(m, args);
        Check.Eq(FakeHost.UsesOn.Count, 0, "mana step: no stamina kit");
        Check.False(Private(m, "StaminaAllowsStaminaToMana"), "a stamina kit that can't be used doesn't let Stamina to Mana go at 10% stamina");

        // Control: trained, the stamina kit goes.
        var c = Rig(CombatMode.Melee, new[] { StamKit }, healingTraining: 2);
        S.RestamAt = 50; S.TopOffStam = 50; S.HealAt = 0; S.TopOffHP = 0;
        SetVitals(c, 100, 20, 100);
        Check.True(c.CheckVitals(), "control: acts");
        Check.Eq(FakeHost.UsesOn.Count, 1, "control: the stamina kit goes");
        Check.Eq(FakeHost.UsesOn[0].Source, StamKit, "control: that kit");
    }

    private static void UntrainedWhyAndLogOnce()
    {
        var b = Rig(CombatMode.Melee, new[] { Kit }, healingTraining: 1, kitMinSuccess: 70);
        Check.False(HealthKit(b), "no kit");
        Check.Eq(Why(b), BuffManager.KitWhyHealingUntrained, "the why: " + Why(b));
        Check.False(HealthKit(b, ignoreMinSuccess: true), "not even ignoring Kit Min Success");
        for (int i = 0; i < 5; i++) { b.CheckVitals(); HealthKit(b); }
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("no healing, stamina or mana kit is used", StringComparison.Ordinal)), 1, "logged once");

        // Trained now (a skill bought): kits go again, said once.
        FakeHost.Skills[(Player, STypeHealing)] = (28, 2);
        S.KitMinSuccessPct = 0;   // its 2% chance aside
        Check.True(HealthKit(b), "trained: the kit goes: " + Why(b));
        HealthKit(b);
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("kits may be used again", StringComparison.Ordinal)), 1, "the change logged once");
    }

    private static void TrainedLowChanceUnchanged()
    {
        var b = Rig(CombatMode.Melee, new[] { Kit }, healingTraining: 2, healingBuffed: 10, kitMinSuccess: 95);
        Check.True(b.CheckVitals(), "the chain acts");
        Check.Eq(FakeHost.UsesOn.Count, 1, "one kit use");
        Check.Eq(FakeHost.UsesOn[0].Source, Kit, "the kit Kit Min Success skipped");
        Check.True(LoggedDespite(), "the last resort is logged");
        Check.False(FakeHost.Logs.Any(l => l.Contains("no healing, stamina or mana kit", StringComparison.Ordinal)), "no block logged");
    }

    private static void UnknownSkillUnchanged()
    {
        var b = Rig(CombatMode.Melee, new[] { Kit }, healingTraining: 0, kitMinSuccess: 0, healingKnown: false);
        Check.True(b.CheckVitals(), "the chain acts");
        Check.Eq(FakeHost.UsesOn.Count, 1, "the kit goes, as before");
        Check.False(FakeHost.Logs.Any(l => l.Contains("no healing, stamina or mana kit", StringComparison.Ordinal)), "no block logged");
    }

    private static void SendAndRefuse(BuffManager b, uint err)
    {
        typeof(BuffManager).GetField("_kitRefusedAt", Np)!.SetValue(b, DateTime.MinValue);
        int uses = FakeHost.UsesOn.Count;
        Check.True(HealthKit(b), "the kit goes out: " + Why(b));
        Check.Eq(FakeHost.UsesOn.Count, uses + 1, "sent");
        FakeHost.UseDone(err);
        Check.False(b.KitPending(), "refused: the wait ends");
    }

    private static void Refused4FCStopsKits()
    {
        // Healing reads trained (a stale read), the server says it isn't.
        var b = Rig(CombatMode.Melee, new[] { Kit }, healingTraining: 2, healingBuffed: 300, kitAnswers: true);
        FakeHost.UseDoneSeq = 10;
        SendAndRefuse(b, BuffManager.KitErrorHealingUntrained);
        typeof(BuffManager).GetField("_kitRefusedAt", Np)!.SetValue(b, DateTime.MinValue);   // past the retry wait
        Check.False(HealthKit(b), "after 0x4FC: no kit");
        Check.True(Why(b).StartsWith(BuffManager.KitWhyHealingUntrained, StringComparison.Ordinal), "the why: " + Why(b));
        Check.False(HealthKit(b, ignoreMinSuccess: true), "no last resort either");
        Check.False(Private(b, "HasUsableHealthKit"), "the gate counts no kit");
        int uses = FakeHost.UsesOn.Count;
        for (int i = 0; i < 3; i++) b.CheckVitals();
        Check.Eq(FakeHost.UsesOn.Count, uses, "the vitals send no kit");

        // Healing's training changes (specialized): kits go again.
        FakeHost.Skills[(Player, STypeHealing)] = (300, 3);
        Check.True(HealthKit(b), "training changed: the kit goes: " + Why(b));

        // Another refusal (too busy) doesn't stop kits.
        var c = Rig(CombatMode.Melee, new[] { Kit }, healingTraining: 2, healingBuffed: 300, kitAnswers: true);
        FakeHost.UseDoneSeq = 10;
        SendAndRefuse(c, 0x1D);
        typeof(BuffManager).GetField("_kitRefusedAt", Np)!.SetValue(c, DateTime.MinValue);
        Check.True(HealthKit(c), "after 0x1D: the kit goes again");
    }
}
