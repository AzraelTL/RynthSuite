using System;
using System.Linq;
using System.Threading;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261228-020426-83c2: Cast Dispel Self and Use Dispel Items did nothing (BuffManager.DispelSelf.cs, .Dispel.cs).
internal static class DispelSelfTests
{
    private const uint Player = 0x50000B31;
    private const uint Gem = 0x80005001, BadGem = 0x80005002, Scroll = 0x80005003;
    private const uint VulnCreature1 = 15, PierceVulnLife5 = 1155, BladeVuln8 = 4475;
    // Nullify All Magic Self, three spells of one name: all, helpful, harmful.
    private const uint NullifyAll = 1880, NullifyHelpful = 1881, NullifyHarmful = 1882;
    private const uint IncantationHarmful = 4331, EvaporateHarmful = 1852;
    private const uint STypeLife = 33, STypeCreature = 31;

    public static void Register(Runner r)
    {
        r.Add("dispel self (R-20261228-020426-83c2): a debuff on you: the harmful-only dispel is cast on yourself, never its same-named twins", CastsTheHarmfulOne);
        r.Add("dispel self: off, or no debuff, or one no known dispel reaches: nothing is cast and the tick isn't held", NothingToDo);
        r.Add("dispel self: in a fight only in Magic stance", FightRule);
        r.Add("dispel self: a debuff that stays on is left alone after three casts, until it goes off", GivesUp);
        r.Add("dispel self: the buff heartbeat reaches it", Heartbeat);
        r.Add("use dispel items: an unlisted dispel item in the pack is used with the setting on only; a helpful-spell dispel and a scroll never", PackItems);
    }

    private static (BuffManager B, LegacyUiSettings S) Rig(bool on = true, int skill = 400, params uint[] known)
    {
        FakeHost.Reset();
        FakeHost.WeaponCalls = true;
        FakeHost.CombatModeValue = CombatMode.Magic;
        foreach (uint id in known) FakeHost.Spellbook.Add(id);
        FakeHost.Skills[(Player, STypeLife)] = (skill, 3);
        FakeHost.Skills[(Player, STypeCreature)] = (skill, 3);
        FakeHost.Positions[Player] = (0xA9B40019u, 100f, 100f, 0f);
        foreach (var (id, name) in new[] { (Gem, "Cleansing Gem"), (BadGem, "Gem of Unmaking"), (Scroll, "Scroll of Nullify All Magic Self") }) FakeHost.Names[id] = name;
        var host = FakeHost.Create(Player);
        var s = new LegacyUiSettings { IsMacroRunning = true, CastDispelSelf = on, HealAt = 0, TopOffHP = 0, EmergencyHealAt = 0, StaminaToHealthAt = 0,
                                       GetManaAt = 0, TopOffMana = 0, RestamAt = 0, TopOffStam = 0, UsePotions = false, EnableBuffing = false };
        var skills = new CharacterSkills(host);
        skills.SetPlayerId(Player);
        var sm = new SpellManager(host, s);
        sm.InitializeNatively();
        sm.SetCharacterSkills(skills);
        var v = new PlayerVitalsCache { MaxHealth = 500, CurrentHealth = 500, MaxStamina = 500, CurrentStamina = 500, MaxMana = 900, CurrentMana = 900 };
        var b = new BuffManager(host, s, sm, v) { InCombatOverride = () => false };
        b.SetCharacterSkills(skills);
        b.SetWorldObjectCache(FakeHost.MakeCache(host, Player, new[] { Gem, BadGem, Scroll }));
        return (b, s);
    }

    private static void CastsTheHarmfulOne()
    {
        var (b, _) = Rig(known: new[] { NullifyAll, NullifyHelpful, NullifyHarmful, EvaporateHarmful });
        FakeHost.Enchantments.Add((PierceVulnLife5, 0));
        Check.True(b.WantsDispelSelfNow(), "a debuff on you: wanted");
        Check.True(b.WantsVitalRecharge, "and the tick is asked for");
        Check.True(b.CheckDispelSelf(), "cast");
        Check.Eq(FakeHost.Casts.Count, 1, "one cast");
        Check.Eq(FakeHost.Casts[0].SpellId, (int)NullifyHarmful, "the harmful-only one");
        Check.Eq(FakeHost.Casts[0].Target, Player, "on yourself");
        Check.False(b.WantsDispelSelfNow(), "not again within the gap");
    }

    private static void NothingToDo()
    {
        var (off, _) = Rig(on: false, known: NullifyHarmful);
        FakeHost.Enchantments.Add((PierceVulnLife5, 0));
        Check.False(off.WantsDispelSelfNow(), "off: nothing");

        var (none, _) = Rig(known: NullifyHarmful);
        Check.False(none.WantsDispelSelfNow(), "no debuff: nothing");

        var (low, _) = Rig(known: NullifyHarmful);
        FakeHost.Enchantments.Add((BladeVuln8, 0));
        Check.False(low.WantsDispelSelfNow(), "a level 8 debuff is past Nullify (level 6 or lower)");
        Check.False(low.CheckDispelSelf(), "and the tick isn't held");
        Check.Eq(FakeHost.Casts.Count, 0, "nothing cast");
        Check.True(FakeHost.Logs.Any(l => l.Contains("no dispel you know reaches it")), "the log says why");

        var (high, _) = Rig(skill: 450, known: new[] { NullifyHarmful, IncantationHarmful });
        FakeHost.Enchantments.Add((BladeVuln8, 0));
        Check.True(high.CheckDispelSelf(), "the Incantation reaches it");
        Check.Eq(FakeHost.Casts[0].SpellId, (int)IncantationHarmful, "so it is the one cast");
    }

    private static void FightRule()
    {
        var (b, _) = Rig(known: NullifyHarmful);
        FakeHost.Enchantments.Add((PierceVulnLife5, 0));
        b.InCombatOverride = () => true;
        FakeHost.CombatModeValue = CombatMode.Melee;
        Check.False(b.WantsDispelSelfNow(), "a melee fight: the weapon stays out");
        FakeHost.CombatModeValue = CombatMode.Magic;
        Check.True(b.WantsDispelSelfNow(), "a mage's fight: cast");
    }

    private static void GivesUp()
    {
        var (b, _) = Rig(known: NullifyHarmful);
        FakeHost.Enchantments.Add((VulnCreature1, 0));
        for (int i = 0; i < 5; i++)
        {
            b.CheckDispelSelf();
            Thread.Sleep((int)BuffManager.DispelGapMs + 100);
        }
        Check.Eq(FakeHost.Casts.Count, BuffManager.DispelSelfTriesMax, "three casts, then left alone");
        FakeHost.Enchantments.Clear();
        b.WantsDispelSelfNow();
        Thread.Sleep(1100);
        FakeHost.Enchantments.Add((VulnCreature1, 0));
        Check.True(b.WantsDispelSelfNow(), "it went off and came back: tried again");
    }

    private static void Heartbeat()
    {
        var (b, _) = Rig(known: NullifyHarmful);
        FakeHost.Enchantments.Add((PierceVulnLife5, 0));
        FakeHost.ServerGates = true; FakeHost.LastUseDoneCalls = true;
        b.MarkLiveBuffsReadyForTests();
        for (int i = 0; i < 20 && FakeHost.Casts.Count == 0; i++) { b.OnHeartbeat(); Thread.Sleep(50); }
        Check.True(FakeHost.Casts.Count >= 1, "a cast went out: " + b.LastBuffSkipReason + " | " + string.Join(" | ", FakeHost.Logs.TakeLast(6)));
        if (FakeHost.Casts.Count > 0) Check.Eq(FakeHost.Casts[0].SpellId, (int)NullifyHarmful, "the dispel");
    }

    private static void PackItems()
    {
        var (b, s) = Rig(on: false);
        FakeHost.DataIds[(BadGem, 28)] = NullifyAll;
        FakeHost.DataIds[(Scroll, 28)] = NullifyHarmful;
        FakeHost.DataIds[(Gem, 28)] = NullifyHarmful;
        FakeHost.Enchantments.Add((PierceVulnLife5, 0));
        Check.False(b.TryDispelItem(), "the setting off, nothing listed: nothing");
        Check.Eq(FakeHost.Uses.Count, 0, "not used");
        s.UseDispelItems = true;
        Thread.Sleep(1100);
        Check.True(b.TryDispelItem(), "on: used");
        Check.Eq(FakeHost.Uses.Count, 1, "one use");
        Check.Eq(FakeHost.Uses[0], Gem, "the harmful-only gem, not the one that strips buffs, nor the scroll");
    }
}
