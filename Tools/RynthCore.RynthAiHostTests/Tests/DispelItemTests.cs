using System.Linq;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

/// <summary>A Rune of Dispel on the Consumables list (R-20261219-222925-24de; BuffManager.Dispel.cs).</summary>
internal static class DispelItemTests
{
    private const uint Player = 0x50000B01;
    private const uint Rune = 0x80004444;
    private const uint Vuln = 15;      // Vulnerability Other I (a debuff)
    private const uint MireFoot = 3051;
    private const uint Vitae = 666;

    public static void Register(Runner r)
    {
        r.Add("dispel item (R-20261219-222925-24de): a listed Rune of Dispel is used on a debuff, not on Vitae or Mire Foot, and not again on one it didn't take off", Uses);
        r.Add("dispel item: a Rune of Dispel is typed Dispel when added or filled from the pack", Typed);
    }

    private static BuffManager Rig(bool listed)
    {
        FakeHost.Reset();
        FakeHost.WeaponCalls = true;   // uses are recorded
        FakeHost.Names[Rune] = "Rune of Dispel";
        var host = FakeHost.Create();
        var s = new LegacyUiSettings { IsMacroRunning = true, HealAt = 0, TopOffHP = 0, EmergencyHealAt = 0, StaminaToHealthAt = 0,
                                       GetManaAt = 0, TopOffMana = 0, RestamAt = 0, TopOffStam = 0, EnableBuffing = false };
        if (listed) s.ConsumableRules.Add(new ConsumableRule { Id = unchecked((int)Rune), Name = "Rune of Dispel", Type = "Dispel" });
        var sm = new SpellManager(host, s);
        var vitals = new PlayerVitalsCache { MaxHealth = 100, CurrentHealth = 100, MaxStamina = 100, CurrentStamina = 100, MaxMana = 100, CurrentMana = 100 };
        var b = new BuffManager(host, s, sm, vitals);
        b.SetWorldObjectCache(FakeHost.MakeCache(host, Player, new[] { Rune }));
        return b;
    }

    private static void Uses()
    {
        var b = Rig(listed: true);
        FakeHost.Enchantments.Add((Vitae, 0));
        FakeHost.Enchantments.Add((MireFoot, 0));
        Check.False(b.TryDispelItem(), "Vitae and Mire Foot only: the rune stays in the pack");
        Check.Eq(FakeHost.Uses.Count(u => u == Rune), 0, "not used");

        FakeHost.Enchantments.Add((Vuln, 0));
        System.Threading.Thread.Sleep(1100);
        Check.True(b.TryDispelItem(), "a Vulnerability on you: the rune is used");
        Check.Eq(FakeHost.Uses.Count(u => u == Rune), 1, "once");
        Check.True(FakeHost.Logs.Any(l => l.Contains("Dispel: using Rune of Dispel on Vulnerability Other I")), "logged with the debuff's name");

        // It stayed on: looked at after the verify time, not counted again.
        System.Threading.Thread.Sleep((int)BuffManager.DispelVerifyMs + 200);
        Check.False(b.TryDispelItem(), "the rune didn't take it off");
        Check.True(FakeHost.Logs.Any(l => l.Contains("stayed on after the dispel item")), "said once");
        System.Threading.Thread.Sleep((int)(BuffManager.DispelGapMs - BuffManager.DispelVerifyMs) + 300);
        Check.False(b.TryDispelItem(), "past the gap: not used again on the same debuff");
        Check.Eq(FakeHost.Uses.Count(u => u == Rune), 1, "still once");

        var none = Rig(listed: false);
        FakeHost.Enchantments.Add((Vuln, 0));
        Check.False(none.TryDispelItem(), "no Dispel item listed: nothing");
    }

    private static void Typed()
    {
        FakeHost.Reset();
        FakeHost.Names[Rune] = "Rune of Dispel";
        var host = FakeHost.Create();
        var cache = FakeHost.MakeCache(host, Player, new[] { Rune });
        var wo = cache[unchecked((int)Rune)]!;
        Check.Eq(LegacyWeaponsUi.PackConsumableType(wo), "Dispel", "filled from the pack: Dispel");
        Check.True(BuffManager.IsDispelItemName("Rune of Dispel"), "the name");
        Check.False(BuffManager.IsDispelItemName("Scroll of Dispel Magic"), "a scroll is no rune");
    }
}
