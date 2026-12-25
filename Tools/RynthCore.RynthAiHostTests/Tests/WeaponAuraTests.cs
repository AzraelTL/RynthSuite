using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// Weapon auras on later-era servers (a 2026-12-17 #rynthsuite Discord ask). Blood Drinker, Hermetic
// Link, Heart Seeker, Defender, Swift Killer and Spirit Drinker are "Aura of ..." spells that land on
// the PLAYER there, with real durations, so the player's live enchantments decide on/off and expiry.
// Older-era servers cast them on the weapon: the item timer still decides. The routing is read from
// the live registry (never configured), and a freshly cast aura is not cast again before the registry
// shows it.
internal static class WeaponAuraTests
{
    private const uint Player = 0x50000E01;
    private const string Aura = "Aura of Blood Drinker Self VI";
    private const string Other = "Aura of Swift Killer Self VI";
    private const string Armor = "Impenetrability VI";
    private const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Register(Runner r)
    {
        r.Add("weapon auras: the six families are recognised in both name forms; armor spells and player buffs are not", Names);
        r.Add("weapon auras: routing - live on the player decides; never seen there means the weapon's item timer; gone after being seen means recast unless just cast", Routing);
        r.Add("weapon auras: older-era server (not on the player) keeps the item timer path", OldEra);
        r.Add("weapon auras: later-era server (on the player) - the live enchantment gives on/off and expiry, over the item timer", LaterEra);
        r.Add("weapon auras: seen on the player then gone is recast; just cast waits for the registry; a dispelled aura does not come back from an old timer", GoneAfterSeen);
        r.Add("weapon auras: the families seen on the player are saved and loaded, so a relog knows before the first read", Persisted);
        r.Add("weapon auras: armor spells are untouched (the item timer alone)", ArmorUntouched);
    }

    private static int Id(string name) => SpellTable.Named(name).Select(r => r.Id).First();
    private static int Family(string name) => new SpellInfo(0, name).Family;

    private static BuffManager Make(out LegacyUiSettings s)
    {
        FakeHost.Reset();
        var host = FakeHost.Create(Player);
        s = new LegacyUiSettings { EnableBuffing = true, RebuffSecondsRemaining = 300 };
        var sm = new SpellManager(host, s);
        FakeHost.ServerTime = 100_000;
        return new BuffManager(host, s, sm, new PlayerVitalsCache());
    }

    private static bool Active(BuffManager b, string spell) =>
        (bool)typeof(BuffManager).GetMethod("IsBuffActive", F)!.Invoke(b, new object?[] { Id(spell), null })!;

    private static void PutItem(BuffManager b, string spell, DateTime cast, DateTime expires)
    {
        var dict = typeof(BuffManager).GetField("_itemSpellTimers", F)!.GetValue(b)!;
        var recType = typeof(BuffManager).GetNestedType("ItemSpellRecord", BindingFlags.NonPublic)!;
        object rec = Activator.CreateInstance(recType)!;
        recType.GetField("CastAt")!.SetValue(rec, cast);
        recType.GetField("ExpiresAt")!.SetValue(rec, expires);
        recType.GetField("SpellName")!.SetValue(rec, spell);
        recType.GetField("SpellLevel")!.SetValue(rec, 6);
        dict.GetType().GetMethod("set_Item")!.Invoke(dict, new[] { (object)Family(spell), rec });
    }

    private static bool HasRam(BuffManager b, string spell)
    {
        var dict = typeof(BuffManager).GetField("_ramBuffTimers", F)!.GetValue(b)!;
        return (bool)dict.GetType().GetMethod("ContainsKey")!.Invoke(dict, new object[] { Family(spell) })!;
    }

    /// <summary>Sets the live registry (remaining seconds each) and reads it.</summary>
    private static void Live(BuffManager b, params (string Name, double Remaining)[] entries)
    {
        FakeHost.Enchantments.Clear();
        foreach (var (name, remaining) in entries)
            FakeHost.Enchantments.Add(((uint)Id(name), FakeHost.ServerTime + remaining));
        b.RefreshFromLiveMemory();
    }

    private static void Names()
    {
        foreach (string n in new[] { Aura, "Aura of Hermetic Link Self VI", "Aura of Heart Seeker Self VI", "Aura of Defender Self VI",
                                     "Aura of Swift Killer Self VI", "Aura of Spirit Drinker Self VI", "Blood Drinker Self VI",
                                     "Incantation of Blood Drinker Self", "Aura of Infected Caress", "Aura of Cragstone's Will" })
            Check.True(WeaponAuraRules.IsWeaponAura(n), n);
        foreach (string n in new[] { Armor, "Flame Bane VI", "Strength Self VII", "Aura of Defense", "" })
            Check.False(WeaponAuraRules.IsWeaponAura(n), "not an aura: " + n);
    }

    private static void Routing()
    {
        // Not an aura: never the player's registry.
        Check.False(WeaponAuraRules.UsePlayerEnchantments(false, true, true, null), "armor spell");
        // On the player now: always the live read.
        Check.True(WeaponAuraRules.UsePlayerEnchantments(true, true, true, 5), "on the player, just cast");
        Check.True(WeaponAuraRules.UsePlayerEnchantments(true, true, false, null), "on the player, first sight");
        // Never on the player: the weapon's item timer.
        Check.False(WeaponAuraRules.UsePlayerEnchantments(true, false, false, 9999), "older-era server");
        Check.False(WeaponAuraRules.UsePlayerEnchantments(true, false, false, null), "older-era server, no timer");
        // Seen on the player but not now: gone, unless just cast.
        Check.True(WeaponAuraRules.UsePlayerEnchantments(true, false, true, null), "seen, gone, no cast");
        Check.True(WeaponAuraRules.UsePlayerEnchantments(true, false, true, 600), "seen, gone, cast long ago");
        Check.False(WeaponAuraRules.UsePlayerEnchantments(true, false, true, 10), "seen, not shown yet, cast 10 s ago");
        Check.True(WeaponAuraRules.UsePlayerEnchantments(true, false, true, WeaponAuraRules.JustCastGraceSeconds), "grace ends");
    }

    private static void OldEra()
    {
        var b = Make(out _);
        Live(b, ("Strength Self VI", 3000));   // the registry works, and never holds an aura
        DateTime now = RynthClock.Now;
        PutItem(b, Aura, now.AddMinutes(-10), now.AddMinutes(40));
        Check.True(Active(b, Aura), "the weapon's item timer says on");
        Check.False(b.AuraSeenOnPlayer(Family(Aura)), "never on the player");
        PutItem(b, Aura, now.AddMinutes(-60), now.AddSeconds(100));
        Check.False(Active(b, Aura), "the item timer under the rebuff line says recast");
        Live(b, ("Strength Self VI", 3000));
        Check.True(Active(b, Armor) == false, "no armor timer, no armor");
    }

    private static void LaterEra()
    {
        var b = Make(out _);
        DateTime now = RynthClock.Now;
        Live(b, (Aura, 3000));
        Check.True(b.AuraSeenOnPlayer(Family(Aura)), "seen on the player");
        Check.True(Active(b, Aura), "live, 50 minutes: on, with no item timer at all");

        // Live expiry beats a long item timer (the cast line's optimistic one).
        PutItem(b, Aura, now.AddMinutes(-5), now.AddMinutes(85));
        Live(b, (Aura, 120));
        Check.False(Active(b, Aura), "live 2 minutes left under the rebuff line: recast, whatever the item timer says");
        Live(b, (Aura, 2000));
        PutItem(b, Aura, now.AddMinutes(-90), now.AddSeconds(-5));
        Check.True(Active(b, Aura), "live time left beats an expired item timer");

        // Two auras are two families.
        Check.False(Active(b, Other), "the other aura is not on");
        Live(b, (Aura, 2000), (Other, 2500));
        Check.True(Active(b, Other), "and now is");
    }

    private static void GoneAfterSeen()
    {
        var b = Make(out _);
        DateTime now = RynthClock.Now;
        Live(b, (Aura, 2000), ("Strength Self VI", 3000));
        Check.True(Active(b, Aura), "on the player");

        // Dispelled: the registry no longer holds it (another buff keeps the registry non-empty).
        PutItem(b, Aura, now.AddMinutes(-20), now.AddMinutes(25));
        Live(b, ("Strength Self VI", 3000));
        Check.False(HasRam(b, Aura), "no timer carried over from the old read");
        Check.False(Active(b, Aura), "gone from the player, cast 20 minutes ago: recast");

        // Just cast: the registry hasn't caught up.
        PutItem(b, Aura, now.AddSeconds(-10), now.AddMinutes(60));
        Check.True(Active(b, Aura), "cast 10 seconds ago: wait for the registry");
        PutItem(b, Aura, now.AddSeconds(-90), now.AddMinutes(60));
        Check.False(Active(b, Aura), "still not on the player after the grace: cast again");
    }

    private static void Persisted()
    {
        string folder = Path.Combine(Program.TempRoot, "weaponaura");
        Directory.CreateDirectory(folder);
        foreach (string x in Directory.GetFiles(folder)) File.Delete(x);
        var a = Make(out _);
        a.SetTimerPath(folder);
        Live(a, (Aura, 2000));
        Check.True(File.ReadAllLines(Path.Combine(folder, "bufftimers.txt")).Any(l => l == $"auraplayer|{Family(Aura)}"), "saved");

        var b = Make(out _);
        b.SetTimerPath(folder);
        Check.True(b.AuraSeenOnPlayer(Family(Aura)), "loaded back");
        Check.False(b.AuraSeenOnPlayer(Family(Other)), "only that family");

        // An older file (no such line) loads and leaves the weapon path.
        File.WriteAllLines(Path.Combine(folder, "bufftimers.txt"), new[] { "unknown|5" });
        var c = Make(out _);
        c.SetTimerPath(folder);
        Check.False(c.AuraSeenOnPlayer(Family(Aura)), "an old file: not seen");
    }

    private static void ArmorUntouched()
    {
        var b = Make(out _);
        DateTime now = RynthClock.Now;
        Live(b, (Aura, 2000));
        PutItem(b, Armor, now.AddMinutes(-10), now.AddMinutes(40));
        Check.True(Active(b, Armor), "armor timer");
        PutItem(b, Armor, now.AddMinutes(-60), now.AddSeconds(-1));
        Check.False(Active(b, Armor), "armor expired");
    }
}
