using System;
using System.Collections.Generic;
using System.Text;
using RynthCore.Loot;
using RynthCore.Loot.Editing;
using RynthCore.Loot.VTank;

namespace RynthCore.LootSdkTests;

// The slayer bonus from the item text (2026-11-27; spotted by SilentKelpie, Forgejo rynth PR #12): ACE never
// sends float 138, servers built on ACECustom write "- Shadow Slayer: 1.5x Damage". The loot readers fall back
// to the text when no value was sent; a sent value wins; the Loot Editor says where the test can't work.
internal static partial class Program
{
    private static void RunSlayerTextTests()
    {
        Console.WriteLine("\n-- Slayer damage bonus from the item text --");

        Eq(SlayerText.BonusOf("Property Details:\n- Shadow Slayer: 1.5x Damage\n- Biting Strike"), 1.5, "slayer: the line's multiplier");
        Eq(SlayerText.BonusOf("Olthoi Slayer: 2x"), 2.0, "slayer: no dash, a whole multiplier");
        Eq(SlayerText.BonusOf("- Drudge Slayer: 1.25x Damage", "- All Creatures Slayer: 2.1x Damage"), 2.1, "slayer: the best of several texts");
        Eq(SlayerText.BonusOf("A fine blade.", null, ""), 0.0, "slayer: no line, 0");
        Eq(SlayerText.BonusOf("Slayer of drudges, 2x the fun"), 0.0, "slayer: prose mentioning a slayer is not a bonus line");

        var f = new LootItemFacts { Name = "Shadow Slayer Sword", ObjectClass = (int)AcObjectClass.MeleeWeapon, ItemText = "- Shadow Slayer: 1.5x Damage" };
        Eq(f.Double(SlayerText.SlayerDamageBonusKey), 1.5, "slayer facts: nothing sent, the text's bonus");
        f.Doubles[SlayerText.SlayerDamageBonusKey] = 3.0;
        Eq(f.Double(SlayerText.SlayerDamageBonusKey), 3.0, "slayer facts: a sent value wins");
        f.Doubles.Remove(SlayerText.SlayerDamageBonusKey);
        f.Doubles[62] = 1.2;
        Eq(f.Double(62), 1.2, "slayer facts: other keys unchanged");
        Eq(f.Double(63), 0.0, "slayer facts: an unsent other key is still 0, whatever the text");
        Eq(new LootItemFacts().Double(SlayerText.SlayerDamageBonusKey), 0.0, "slayer facts: no text, no bonus");

        // The Loot Editor's hint.
        var slayerRule = new VTankLootRule { Name = "Any slayer bonus", Action = VTankLootAction.Keep, CustomExpression = string.Empty };
        slayerRule.Conditions.Add(new VTankLootCondition(VTankNodeTypes.ObjectClass, "0", new[] { "1" }));
        slayerRule.Conditions.Add(new VTankLootCondition(VTankNodeTypes.DoubleValKeyGE, "0", new[] { "1.01", "138" }));
        var plain = new VTankLootRule { Name = "Any slayer type", Action = VTankLootAction.Keep, CustomExpression = string.Empty };
        plain.Conditions.Add(new VTankLootCondition(VTankNodeTypes.LongValKeyGE, "0", new[] { "1", "166" }));
        Check(LootRuleText.Hints(slayerRule).Count == 1 && LootRuleText.Hints(slayerRule)[0].Contains("use Slayer type"), "slayer hint: a rule testing the bonus gets it");
        Check(LootRuleText.Hints(plain).Count == 0, "slayer hint: a Slayer type rule doesn't");
        List<string> ph = LootRuleText.ProfileHints(new[] { plain, slayerRule });
        Check(ph.Count == 1 && ph[0].StartsWith("1 rule(s) test Slayer damage bonus (Any slayer bonus)"), "slayer hint: the profile line names the rule: " + string.Join("|", ph));

        var profile = new VTankLootProfile { FileVersion = 1, Rules = { plain, slayerRule } };
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "RynthLootSlayerTests_" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            string path = System.IO.Path.Combine(dir, "slayer-hint.utl");
            System.IO.File.WriteAllText(path, VTankLootWriter.Serialize(profile));
            var s = new LootEditSession();
            Check(s.Open(path), "slayer hint: the profile opens: " + s.Message);
            Check(s.Message.Contains("Slayer damage bonus can only be read on servers that write it in the item text"), "slayer hint: opening it says so: " + s.Message);
            var p2 = new VTankLootProfile { FileVersion = 1, Rules = { plain } };
            string path2 = System.IO.Path.Combine(dir, "slayer-none.utl");
            System.IO.File.WriteAllText(path2, VTankLootWriter.Serialize(p2));
            Check(s.Open(path2) && !s.Message.Contains("Slayer damage bonus"), "slayer hint: not for a profile without the test: " + s.Message);
        }
        finally { try { System.IO.Directory.Delete(dir, recursive: true); } catch { } }
    }
}
