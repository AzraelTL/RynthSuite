using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthDefective.Appraisal;
using RynthCore.Plugin.RynthDefective.Model;
using RynthCore.PluginSdk;

namespace RynthDefective.Tests
{
    // The Appraisal window's words (2026-11-28): retail's examine lines for a weapon, armor, a caster, a
    // creature and a player, the wield requirements, the flags, and the "All properties" list.
    internal static partial class Program
    {
        private static AppraisalInput Item(uint itemType, params (uint Key, int Value)[] ints)
        {
            var o = new AppraisalInput { Id = 0x8000_1234, Name = "Test Item", ItemType = itemType, Identified = true, SpellName = SpellTable.Name };
            o.Ints[1] = (int)itemType;
            foreach (var (k, v) in ints) o.Ints[k] = v;
            return o;
        }

        private static List<string> Lines(AppraisalDoc d, string section) =>
            d.Sections.FirstOrDefault(s => s.Title == section)?.Lines.Select(l => l.Text).ToList() ?? new List<string>();

        private static void AppraiseWeapon()
        {
            // A heavy sword: 50 max, variance 0.5, slash/pierce, speed 35, +12% attack, +15% melee defense.
            var o = Item(0x1, (19, 12345), (5, 150), (48, 0x2C), (353, 2), (44, 50), (45, 0x3), (49, 35),
                (158, 1), (159, 0x2C), (160, 400), (270, 7), (272, 180), (105, 8), (131, 64), (265, 13), (370, 3), (372, 1), (179, 0x4), (166, 1));
            o.Floats[22] = 0.5; o.Floats[62] = 1.12; o.Floats[29] = 1.15; o.Floats[138] = 2.5;
            o.Spells.Add(6);
            AppraisalDoc d = AppraisalText.Build(o);

            Eq(d.Kind, "Heavy Weapons (Sword)", "kind");
            Check(d.Facts.Contains(("Value", "12,345")) && d.Facts.Contains(("Burden", "150")), "value and burden: " + string.Join("; ", d.Facts));
            var w = Lines(d, "Weapon");
            Check(w.Contains("Skill: Heavy Weapons (Sword)"), "skill line: " + string.Join(" | ", w));
            Check(w.Contains("Damage: 25 - 50, Slashing/Piercing"), "damage line");
            Check(w.Contains("Speed: Average (35)"), "speed line");
            Check(w.Contains("Bonus to Attack Skill: +12%."), "attack bonus");
            Check(w.Contains("Bonus to Melee Defense: +15%."), "melee defense bonus");
            Check(w.Contains("Slayer: Olthoi (x2.5 damage)"), "slayer");
            Check(w.Contains("Imbued: Armor Rending"), "imbue");
            var r = Lines(d, "Requirements");
            Check(r.Contains("Wield requires Heavy Weapons 400") && r.Contains("Wield requires level 180"), "wield lines: " + string.Join(" | ", r));
            var p = Lines(d, "Properties");
            Check(p.Contains("Workmanship: Utterly flawless (8)") && p.Contains("Material: Steel") && p.Contains("Set: Soldier's Set"), "workmanship, material, set: " + string.Join(" | ", p));
            Check(p.Contains("Ratings: Damage +3, Crit +1"), "ratings");
            Check(Lines(d, "Magic").Contains("Spells: Heal Self I"), "spells by name");
            Check(!d.IsCreature && d.Bars.Count == 0, "an item without mana has no bars");
        }

        private static void AppraiseArmorAndMana()
        {
            var o = Item(0x2, (28, 600), (4, 0x0400 | 0x0800 | 0x1000 | 0x2000), (107, 1234), (108, 2000), (106, 400), (109, 300), (33, 1), (114, 1), (36, 9999));
            o.Floats[13] = 1.2; o.Floats[14] = 0.6; o.Floats[5] = -1.0 / 20.0;
            o.Bools[91] = true;
            AppraisalDoc d = AppraisalText.Build(o);

            Eq(d.Kind, "Armor", "kind");
            var a = Lines(d, "Armor");
            Check(a.Contains("Armor Level: 600") && a.Contains("Slashing: Above Average (720)") && a.Contains("Piercing: Below Average (360)"), "protections: " + string.Join(" | ", a));
            Check(a.Contains("Covers: Chest, Abdomen, Upper Arms, Lower Arms"), "coverage");
            var m = Lines(d, "Magic");
            Check(m.Contains("Mana: 1,234 / 2,000") && m.Contains("Mana Cost: 1 point per 20 seconds.") && m.Contains("Spellcraft: 400."), "mana lines: " + string.Join(" | ", m));
            Check(Lines(d, "Requirements").Contains("Activation requires Arcane Lore: 300"), "arcane lore");
            Check(Lines(d, "Properties").Contains("Properties: Bonded, Attuned (can't be given), Retained, Unenchantable"), "flags: " + string.Join(" | ", Lines(d, "Properties")));
            Check(d.Bars.Count == 1 && d.Bars[0].Kind == AppraiseBarKind.Mana && d.Bars[0].Current == 1234 && d.Bars[0].Max == 2000, "the mana bar");

            // #rynth-issues 2026-12-01: a worn shirt's banes (ACE flags enchantments 0x80000000) are buffs, not its spells.
            var shirt = Item(0x4);
            shirt.Spells.Add(2149);
            shirt.Spells.Add(4407u | AppraisalText.CastOnItemFlag);
            var sm = Lines(AppraisalText.Build(shirt), "Magic");
            string own = sm.FirstOrDefault(l => l.StartsWith("Spells: ")) ?? "";
            string buffs = sm.FirstOrDefault(l => l.StartsWith("Buffs on it: ")) ?? "";
            Check(own.Length > 0 && buffs.Length > 0 && !own.Contains(shirt.SpellName(4407)) && buffs.Contains(shirt.SpellName(4407)),
                "buffs cast on an item get their own line: " + string.Join(" | ", sm));
        }

        private static void AppraiseCaster()
        {
            var o = Item(0x8000, (45, 0x10));
            o.Floats[144] = 0.05; o.Floats[152] = 1.15; o.Floats[150] = 1.10;
            AppraisalDoc d = AppraisalText.Build(o);
            var c = Lines(d, "Caster");
            Check(c.Contains("Bonus to Mana Conversion: +5%."), "mana conversion: " + string.Join(" | ", c));
            Check(c.Contains("Damage bonus for Fire spells: +15% vs. Monsters, +3.75% vs. Players."), "elemental bonus");
            Check(c.Contains("Bonus to Magic Defense: +10%."), "magic defense");
        }

        private static void AppraiseCreatureAndPlayer()
        {
            var m = Item(0x10, (25, 112), (2, 1));
            m.Name = "Olthoi Soldier";
            m.Vitals = (500, 1000, 200, 400, 0, 0);
            m.HealthRatio = 0.4f;
            m.Attributes = new uint[] { 200, 180, 190, 210, 100, 90 };
            m.EnchantBits = (1u << 0) | (1u << 16) | (1u << 3);   // Strength up, Coordination down
            AppraisalDoc d = AppraisalText.Build(m);
            Check(d.IsCreature, "a creature");
            Eq(d.Kind, "Level 112 · Olthoi", "creature kind");
            Check(d.Bars.Count == 2 && d.Bars[0].Label == "Health" && Math.Abs(d.Bars[0].Ratio - 0.4f) < 1e-6 && d.Bars[1].Label == "Stamina", "health (the server's ratio) and stamina; no mana bar without max mana");
            Check(d.Attributes.Count == 6 && d.Attributes[0] == ("Strength", 200u, true, true) && d.Attributes[3] == ("Coordination", 210u, true, false), "attributes and their buffs");
            Check(d.Facts.Count == 0, "no value or burden for a creature");

            var p = Item(0x10, (25, 275), (188, 1), (113, 1), (134, 4), (30, 5));
            p.IsPlayer = true;
            p.Strings[2] = "the Bold"; p.Strings[47] = "Test Allegiance";
            AppraisalDoc pd = AppraisalText.Build(p);
            Eq(pd.Kind, "Level 275 · Aluvian Male", "player kind");
            var c = Lines(pd, "Character");
            Check(c.Contains("Title: the Bold") && c.Contains("Player Killer") && c.Contains("Allegiance: Test Allegiance") && c.Contains("Rank: 5"), "character lines: " + string.Join(" | ", c));

            // Ratings on a player (the identify's totals) with Vitality, the worn gear's max health (2026-12-11).
            Check(!c.Any(l => l.StartsWith("Ratings:", StringComparison.Ordinal)), "no ratings known: no ratings line");
            p.Ints[307] = 41; p.Ints[308] = 16; p.Ints[379] = 23; p.Ints[381] = 0;
            c = Lines(AppraisalText.Build(p), "Character");
            Check(c.Contains("Ratings: Damage 41, Damage Resist 16, Vitality 23"), "player ratings with Vitality: " + string.Join(" | ", c));
            var vp = Item(0x10, (25, 50), (379, 7));
            vp.IsPlayer = true;
            Check(Lines(AppraisalText.Build(vp), "Character").Contains("Ratings: Vitality 7"), "Vitality alone");

            // Gear with Vitality: "Vitality +4" among the item's ratings.
            var amulet = Item(0x8, (379, 4), (370, 1));
            Check(Lines(AppraisalText.Build(amulet), "Properties").Contains("Ratings: Damage +1, Vitality +4"), "gear Vitality: " + string.Join(" | ", Lines(AppraisalText.Build(amulet), "Properties")));

            var unknown = Item(0x10);
            unknown.Identified = false;
            AppraisalDoc ud = AppraisalText.Build(unknown);
            Check(ud.Sections.Any(s => s.Lines.Any(l => l.Text.StartsWith("Not assessed yet", StringComparison.Ordinal))), "an unassessed creature says so");
        }

        private static void AppraiseWordsAndRaw()
        {
            Eq(AppraisalText.WieldLine(8, 0x0B, 3), "Wield requires specialized Sword", "training requirement");
            Eq(AppraisalText.WieldLine(3, 1, 200), "Wield requires Strength 200", "attribute requirement");
            Eq(AppraisalText.WieldLine(12, 0, 3), "Wield requires Sho race", "heritage requirement");
            Eq(AppraisalText.SpeedName(10), "Very Fast", "speed 10");
            Eq(AppraisalText.SpeedName(80), "Very Slow", "speed 80");
            Eq(AppraisalText.Pct(0.0375), "+3.75%", "a fractional percent");
            Eq(AppraisalText.Pct(-0.05), "-5%", "a negative percent");
            Eq(AppraisalText.Coverage(0x4000 | 0x8000 | 0x10000), "Head, Hands, Feet", "coverage order");

            var o = Item(0x8, (19, 10));
            o.Strings[16] = "A long description.";
            o.Floats[5] = -0.05;
            o.DataIds[37] = 0x21;   // ItemSkillLimit: Life Magic
            o.Ints[115] = 250;
            o.InstanceIds[2] = 0x5000_0001;
            o.Spells.Add(6);
            AppraisalDoc d = AppraisalText.Build(o);
            Eq(d.Description, "A long description.", "the long description");
            Check(Lines(d, "Requirements").Contains("Activation requires Life Magic: 250"), "activation skill");
            Check(d.Raw.Any(r => r.Kind == "Int" && r.Key == 19 && r.Name == "Value" && r.Value == "10"), "raw: an int by name");
            Check(d.Raw.Any(r => r.Kind == "Float" && r.Name == "ManaRate" && r.Value == "-0.05"), "raw: a float");
            Check(d.Raw.Any(r => r.Kind == "InstanceId" && r.Value == "0x50000001"), "raw: an instance id");
            Check(d.Raw.Any(r => r.Kind == "Spell" && r.Name == "Heal Self I"), "raw: the spell by name");
            int ints = d.Raw.Count(r => r.Kind == "Int");
            Eq(ints, o.Ints.Count, "every int listed once");
            string text = d.ToText();
            Check(text.StartsWith("Test Item", StringComparison.Ordinal) && text.Contains("Value: 10") && text.Contains("A long description."), "copy as text");
        }

        private static void AppraiseTrigger()
        {
            // Which picks the window takes (2026-12-11: a middle button mapped to autorun, appraising by key).
            var M = AppraisalTrigger.MiddleClick; var N = AppraisalTrigger.None;
            Check(AppraisalPickRule.Decide(RynthPickKind.MiddleClick, false, M) == new AppraisalPickRule.Decision(true, true), "middle click trigger: a middle-click takes and opens");
            Check(AppraisalPickRule.Decide(RynthPickKind.MiddleClick, true, M) == new AppraisalPickRule.Decision(true, true), "pinned: a middle-click still changes it");
            Check(!AppraisalPickRule.Decide(RynthPickKind.MiddleClick, false, N).Take, "trigger none: a middle-click is left alone");
            Check(!AppraisalPickRule.Decide(RynthPickKind.MiddleClick, true, N).Take, "trigger none, pinned: left alone");
            foreach (var t in new[] { M, N })
                foreach (bool pinned in new[] { false, true })
                    Check(AppraisalPickRule.Decide(RynthPickKind.Hotkey, pinned, t) == new AppraisalPickRule.Decision(true, true), $"the Appraise key: always takes and opens ({t}, pinned {pinned})");
            Check(AppraisalPickRule.Decide(RynthPickKind.Selected, false, N) == new AppraisalPickRule.Decision(true, false), "own selection: taken, the window not opened");
            Check(!AppraisalPickRule.Decide(RynthPickKind.Selected, true, M).Take, "own selection while pinned: not taken");
            Check(!AppraisalPickRule.Decide(RynthPickKind.None, false, M).Take && !AppraisalPickRule.Decide((RynthPickKind)9, false, M).Take, "unknown kinds: ignored");

            Check(AppraisalPickRule.TryParse("none", out AppraisalTrigger p1) && p1 == N, "parse none");
            Check(AppraisalPickRule.TryParse(" Middle ", out AppraisalTrigger p2) && p2 == M, "parse middle");
            Check(AppraisalPickRule.TryParse("key", out AppraisalTrigger p3) && p3 == N, "parse key");
            Check(!AppraisalPickRule.TryParse("sideways", out _), "parse junk");
            Check(AppraisalPickRule.Names.Length == 2 && AppraisalPickRule.Names[(int)M] == "Middle click", "settings list in enum order");
            Check(AppraisalPickRule.PinnedBy(N) == "your Appraise key", "pinned words with none");

            DefCommand c = DefCommandParser.Parse("appraisal trigger none");
            Check(c.Verb == DefVerb.Appraisal && c.Text == "trigger none", "/rdef appraisal trigger none");

            // The trigger, in the character's file; a file from before (or a bad number) is the middle click.
            var d = new DefData();
            d.Settings.AppraisalTrigger = N;
            Check(DefStore.Parse(System.Text.Json.JsonDocument.Parse(DefStore.ToJson(d)).RootElement).Settings.AppraisalTrigger == N, "trigger none: saved and read");
            Check(DefStore.Parse(System.Text.Json.JsonDocument.Parse("{\"settings\":{\"quantityBox\":true}}").RootElement).Settings.AppraisalTrigger == M, "a file from before: middle click");
            Check(DefStore.Parse(System.Text.Json.JsonDocument.Parse("{\"settings\":{\"appraisalTrigger\":7}}").RootElement).Settings.AppraisalTrigger == M, "a bad number: middle click");
        }

        private static void AppraiseCommand()
        {
            DefCommand c = DefCommandParser.Parse("appraisal");
            Check(c.Verb == DefVerb.Appraisal && c.Text == "", "/rdef appraisal");
            c = DefCommandParser.Parse("appraise pin");
            Check(c.Verb == DefVerb.Appraisal && c.Text == "pin", "/rdef appraise pin");
            c = DefCommandParser.Parse("examine 0x80001234");
            Check(c.Verb == DefVerb.Appraisal && c.Text == "0x80001234", "/rdef examine <id>");
            c = DefCommandParser.Parse("appraisal popout");
            Check(c.Verb == DefVerb.Appraisal && c.Text == "popout", "/rdef appraisal popout");

            // Pop out / dock answers.
            Check(DefReplies.PoppedOut("Appraisal window", 1).Ok && DefReplies.PoppedOut("Appraisal window", 1).Text.Contains("popped out"), "popped out");
            Check(DefReplies.PoppedOut("Appraisal window", 0).Ok && DefReplies.PoppedOut("Appraisal window", 0).Text.Contains("docked"), "docked");
            Check(!DefReplies.PoppedOut("Appraisal window", -1).Ok && DefReplies.PoppedOut("Appraisal window", -1).Text.Contains("open it first"), "not open: says to open it");

            // The pin, in the character's file.
            var d = new DefData();
            d.Settings.AppraisalPinned = true;
            Check(DefStore.Parse(System.Text.Json.JsonDocument.Parse(DefStore.ToJson(d)).RootElement).Settings.AppraisalPinned, "pinned: saved and read");
            Check(!DefStore.Parse(System.Text.Json.JsonDocument.Parse("{\"settings\":{\"quantityBox\":true}}").RootElement).Settings.AppraisalPinned, "a file from before: not pinned");
        }
    }
}
