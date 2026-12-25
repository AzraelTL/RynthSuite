using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// First-run setup (2026-12-15; LegacyUi/FirstRunSetup.cs): the guess from the character's skills,
// which questions are asked for which answers, what Done writes for a sample pack, the flag, and
// the character's own profile Done saves (the starting profile left as it was).
internal static class FirstRunSetupTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("first-run setup: the fight guess comes from trained/specialized skills, Melee when none", Guess);
        r.Add("first-run setup: the questions follow the answers (Magic lists wands, not bows; ammo, looting, buffs only when they apply)", Branching);
        r.Add("first-run setup: Done writes the weapons, distances, ammo, kits and potions, looting upkeep and the flag", ApplyPack);
        r.Add("first-run setup: Done saves the character's own profile and makes it active, Default unchanged; Skip writes only the flag", Profiles);
    }

    private static System.Func<AcSkillType, (int, int)> Skills(Dictionary<AcSkillType, (int, int)> d) =>
        sk => d.TryGetValue(sk, out var v) ? v : (1, 10);

    private static readonly (WorldObject, bool)[] NoPack = System.Array.Empty<(WorldObject, bool)>();

    /// <summary>A sword (wielded), a longbow, a wand, arrows, a kit, a potion and pyreals.</summary>
    private static List<(WorldObject, bool)> Pack() => new()
    {
        (new WorldObject(1, "Steel Sword", AcObjectClass.MeleeWeapon), true),
        (new WorldObject(2, "Longbow", AcObjectClass.MissileWeapon), false),
        (new WorldObject(3, "Wand", AcObjectClass.WandStaffOrb), false),
        (new WorldObject(4, "Arrow", AcObjectClass.MissileWeapon), false),
        (new WorldObject(5, "Peerless Healing Kit", AcObjectClass.HealingKit), false),
        (new WorldObject(6, "Healing Elixir", AcObjectClass.Food), false),
        (new WorldObject(7, "Pyreal", AcObjectClass.Money), false),
    };

    private static void Guess()
    {
        var s = new LegacyUiSettings();
        Check.Eq(FirstRunSetup.Guess(Skills(new()), s, NoPack).Fight, FightKind.Melee, "nothing trained: Melee");
        var missile = FirstRunSetup.Guess(Skills(new() { [AcSkillType.MissileWeapons] = (3, 300), [AcSkillType.HeavyWeapons] = (2, 350) }), s, NoPack);
        Check.Eq(missile.Fight, FightKind.Missile, "specialized Missile wins over trained Heavy");
        var war = FirstRunSetup.Guess(Skills(new() { [AcSkillType.WarMagic] = (3, 400), [AcSkillType.VoidMagic] = (2, 200) }), s, NoPack);
        Check.Eq(FirstRunSetup.DamageName(war), "War Magic", "War specialized: War Magic");
        var voidOnly = FirstRunSetup.Guess(Skills(new() { [AcSkillType.VoidMagic] = (3, 400) }), s, NoPack);
        Check.Eq(FirstRunSetup.DamageName(voidOnly), "Void Magic", "Void without War: Void Magic");
        var tie = FirstRunSetup.Guess(Skills(new() { [AcSkillType.LightWeapons] = (3, 300), [AcSkillType.WarMagic] = (3, 320) }), s, NoPack);
        Check.Eq(tie.Fight, FightKind.Magic, "both specialized: the higher skill");
    }

    private static void Branching()
    {
        var s = new LegacyUiSettings { LootProfileIdx = 0 };
        var a = FirstRunSetup.Guess(Skills(new()), s, Pack());
        Check.Eq(a.Weapons.Count, 3, "sword, bow, wand (the arrows are ammo, not a weapon)");
        Check.True(a.Weapons.Single(w => w.Id == 1).Picked, "the wielded sword is ticked");
        Check.True(a.Weapons.Single(w => w.Id == 2).Picked && a.Weapons.Single(w => w.Id == 3).Picked, "nothing wielded of a kind: its first is ticked");
        Check.Eq(a.Consumables.Count, 2, "the kit and the potion");
        Check.True(!a.AskBuff, "no buff magic trained: no buff question");

        a.Fight = FightKind.Magic;
        var magic = FirstRunSetup.Pages(a, 1);
        Check.True(FirstRunSetup.WeaponChoices(a).Select(w => w.Name).SequenceEqual(new[] { "Wand" }), "Magic lists the wand only");
        Check.True(magic.Contains(FirstRunPage.Weapons) && !magic.Contains(FirstRunPage.Ammo), "Magic: weapons, no ammo");
        Check.True(!magic.Contains(FirstRunPage.Buffs) && !magic.Contains(FirstRunPage.Loot) && !magic.Contains(FirstRunPage.Upkeep), "no buffs, no loot profiles, not looting");

        a.Fight = FightKind.Missile;
        Check.True(FirstRunSetup.WeaponChoices(a).Select(w => w.Name).SequenceEqual(new[] { "Longbow" }), "Missile lists the bow");
        Check.True(FirstRunSetup.Pages(a, 3).Contains(FirstRunPage.Ammo), "a ticked bow: the ammo question");
        a.Weapons.Single(w => w.Id == 2).Picked = false;
        Check.True(!FirstRunSetup.Pages(a, 3).Contains(FirstRunPage.Ammo), "bow unticked: no ammo question");
        Check.True(FirstRunSetup.Pages(a, 3).Contains(FirstRunPage.Loot), "loot profiles: the loot question");
        a.LootIdx = 1;
        Check.True(FirstRunSetup.Pages(a, 3).Contains(FirstRunPage.Upkeep), "looting: the while-looting question");

        var b = FirstRunSetup.Guess(Skills(new() { [AcSkillType.LifeMagic] = (2, 100) }), s, NoPack);
        var bp = FirstRunSetup.Pages(b, 1);
        Check.True(bp.Contains(FirstRunPage.Buffs) && !bp.Contains(FirstRunPage.Weapons) && !bp.Contains(FirstRunPage.Heal), "Life trained, empty pack: buffs asked, no weapons or kits");

        FirstRunSetup.Step(b, 1, +1);
        Check.Eq(b.Page, FirstRunPage.Range, "Next from the fight question: the distances (no weapons carried)");
        Check.True(b.AttackYd == 20 && b.HuntYd == 40, "melee distances filled");
        FirstRunSetup.Step(b, 1, -1);
        b.Fight = FightKind.Magic;
        FirstRunSetup.Step(b, 1, +1);
        Check.True(b.AttackYd == 40 && b.HuntYd == 60, "the style changed: magic distances");
    }

    private static (string, string) Element(int id, string name) => ("Fire", "name");

    private static void ApplyPack()
    {
        var s = new LegacyUiSettings { EnableBuffing = true, LootProfileIdx = 2, EnableAutocram = true };
        s.ItemRules.Add(new ItemRule { Id = 1, Name = "Steel Sword", Element = "Slash", Action = "Weapon" });
        s.ItemRules.Add(new ItemRule { Id = 9, Name = "Buckler", Action = WeaponList.ShieldAction });
        s.ConsumableRules.Add(new ConsumableRule { Id = 6, Name = "Healing Elixir", Type = "HealthPotion" });
        s.ConsumableRules.Add(new ConsumableRule { Id = 8, Name = "Intricate Lockpick", Type = "Lockpick" });
        Check.True(!s.FirstRunSetupDone, "a new profile hasn't had the setup");

        var a = FirstRunSetup.Guess(Skills(new() { [AcSkillType.MissileWeapons] = (3, 300) }), s, Pack());
        Check.Eq(a.Fight, FightKind.Missile, "missile");
        FirstRunSetup.FillRange(a);
        a.Consumables.Single(c => c.Id == 6).Picked = false;
        a.ManaTap = false;
        FirstRunSetup.Apply(s, a, Element);

        Check.Eq(s.MonsterRules[0].PreferredDamage, "Missile", "the Default row's damage");
        Check.True(s.ItemRules.Select(r => r.Id).SequenceEqual(new[] { 2, 1, 9 }), "the bow first; the sword and the shield stay");
        Check.Eq(s.ItemRules[0].Element, "Fire", "a new weapon's element is read");
        Check.True(s.MonsterRange == 40 && (int)s.OutdoorHuntRange == 60, "missile distances");
        Check.True(s.MakeAmmoWhenLow && s.EnableMissileCrafting, "make ammo when low");
        Check.True(s.ConsumableRules.Select(r => r.Id).OrderBy(i => i).SequenceEqual(new[] { 5, 8 }), "kit added, potion removed, lockpick untouched");
        Check.True(!s.UsePotions, "every potion unticked: potions off");
        Check.True(s.EnableLooting && s.EnableAutostack && s.EnableAutocram && s.EnableCombineSalvage && s.CombineBagsDuringSalvage && !s.EnableManaTapping, "looting and its upkeep");
        Check.True(s.EnableBuffing, "no buff question: buffing unchanged");
        Check.True(s.FirstRunSetupDone && !s.IsMacroRunning, "flag set, nothing started");
        Check.True(FirstRunSetup.Summary(a, new[] { "None", "A", "B" }).Contains("Loot with B"), "the summary names the loot profile");

        var ctx = RynthAiJsonContext.Default.LegacyUiSettings;
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(s, ctx), ctx)!;
        Check.True(back.FirstRunSetupDone, "the flag is saved with the profile");
        Check.True(!JsonSerializer.Deserialize("{\"EnableLooting\":true}", ctx)!.FirstRunSetupDone, "an older profile loads without it");
        var dst = new LegacyUiSettings();
        typeof(LegacyDashboardRenderer).GetMethod("CopySettings", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { back, dst });
        Check.True(dst.FirstRunSetupDone, "a profile load copies it");
    }

    private static void Profiles()
    {
        string root = Path.Combine(Program.TempRoot, "first-run");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);
        string baseBefore = LegacyDashboardRenderer.ProfilesBase, monstersBefore = LegacyDashboardRenderer.MonstersBase;
        LegacyDashboardRenderer.ProfilesBase = Path.Combine(root, "SettingsProfiles");
        LegacyDashboardRenderer.MonstersBase = Path.Combine(root, "MonsterProfiles");
        try
        {
            FakeHost.Reset();
            DataWriteGuard.Reset();
            FakeHost.WorldName = "TestWorld";
            var dash = new LegacyDashboardRenderer(FakeHost.Create());
            FakeHost.WorldName = "TestWorld";
            var s = (LegacyUiSettings)typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.GetValue(dash)!;
            dash.LoadSettings("Eitri Ketilsson");
            string dir = Path.Combine(LegacyDashboardRenderer.ProfilesBase, "TestWorld", "Eitri_Ketilsson");
            string def = Path.Combine(dir, "Default.json");
            dash.SaveSettings();
            string defBefore = File.ReadAllText(def);
            Check.Eq(dash.FirstRunProfileName, "Eitri Ketilsson", "the profile is named after the character");
            Check.True(!dash.HasFirstRunProfile, "none yet");

            // Skip: the flag on the profile in use, nothing else.
            var ctx = RynthAiJsonContext.Default.LegacyUiSettings;
            s.FirstRunSetupDone = true;
            dash.SaveSettings();
            var skipped = JsonSerializer.Deserialize(File.ReadAllText(def), ctx)!;
            skipped.FirstRunSetupDone = false;
            Check.Eq(JsonSerializer.Serialize(skipped, ctx), JsonSerializer.Serialize(JsonSerializer.Deserialize(defBefore, ctx)!, ctx), "Skip: Default differs only by the flag");
            Check.True(!dash.HasFirstRunProfile && Directory.GetFiles(dir, "*.json").Length == 1, "Skip: no profile made");
            s.FirstRunSetupDone = false;
            dash.SaveSettings();
            defBefore = File.ReadAllText(def);

            // Done.
            var a = FirstRunSetup.Guess(Skills(new()), s, Pack());
            a.ProfileName = dash.FirstRunProfileName;
            var r = dash.SaveFirstRunProfile(() => FirstRunSetup.Apply(s, a, Element));
            Check.True(r.Ok, "saved: " + r.Text);
            Check.Eq(s.SelectedProfile, "Eitri Ketilsson", "the new profile is in use");
            Check.Eq(File.ReadAllText(Path.Combine(dir, "active_profile.txt")).Trim(), "Eitri Ketilsson", "and active on the next login");
            var saved = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(dir, "Eitri Ketilsson.json")), ctx)!;
            Check.True(saved.FirstRunSetupDone && saved.MonsterRange == 20 && saved.ItemRules.Count > 0 && saved.ItemRules[0].Id == 1, "the answers are in it");
            Check.Eq(File.ReadAllText(def), defBefore, "Default.json unchanged");
            Check.True(dash.HasFirstRunProfile, "the character has its profile: not asked again");
            Check.True(FirstRunSetup.Summary(a, new[] { "None" }).Contains("Saved as profile \"Eitri Ketilsson\""), "the summary says so");
        }
        finally
        {
            LegacyDashboardRenderer.ProfilesBase = baseBefore;
            LegacyDashboardRenderer.MonstersBase = monstersBefore;
        }
    }
}
