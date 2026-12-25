using System.Linq;
using RynthCore.Plugin.RynthDefective.Appraisal;

namespace RynthDefective.Tests
{
    // The item card (2026-12-21): ACUI's look, with retail's words. The rating ladder is read from
    // acclient.exe (the function at 0x005B6540): Poor up to and including 0.4 ... Unparalleled from 2.0.
    internal static partial class Program
    {
        private static void CardRatingWords()
        {
            (double m, string w)[] cases =
            {
                (0.0, "Poor"), (0.4, "Poor"), (0.41, "Below Average"), (0.8, "Below Average"), (0.81, "Average"), (1.0, "Average"),
                (1.19, "Average"), (1.2, "Above Average"), (1.59, "Above Average"), (1.6, "Excellent"), (1.99, "Excellent"),
                (2.0, "Unparalleled"), (3.5, "Unparalleled"),
            };
            foreach (var (m, w) in cases) Eq(ItemCardBuilder.RatingWord(m), w, "rating word for " + m);
            Eq(AppraisalText.ProtectionName(2.4), "Unparalleled", "the classic window uses the same ladder");
            Eq(ItemCardBuilder.RatingTone("Excellent"), CardTone.Good, "excellent is green");
            Eq(ItemCardBuilder.RatingTone("Average"), CardTone.Text, "average is plain");
            Eq(ItemCardBuilder.RatingTone("Poor"), CardTone.Bad, "poor is red");
        }

        private static void CardArmor()
        {
            var o = Item(0x2, (28, 640), (19, 9000), (5, 450), (105, 7), (131, 21), (114, 1), (171, 2), (307, 3), (323, 10));
            o.Name = "Tempered Steel Breastplate";
            double[] mult = { 1.62, 1.31, 0.95, 1.00, 2.05, 0.60, 0.35, 1.25 };
            for (int i = 0; i < 8; i++) o.Floats[ItemCardBuilder.Protections[i].Key] = mult[i];
            ItemCard? c = ItemCardBuilder.TryBuild(o);
            Check(c != null, "an appraised armor makes a card");
            Eq(c!.Value, "9,000", "value"); Eq(c.Burden, "450", "burden");
            CardSection p = c.Sections.Single(s => s.Kind == CardKind.Protection);
            Eq(p.Protection.Count, 8, "eight protections");
            Eq(p.Protection[0].Name, "Slashing", "retail order starts at Slashing");
            Eq(p.Protection[7].Name, "Nether", "and ends at Nether");
            Eq(p.Protection[0].Number, 1037, "Slashing is Armor Level x multiplier (640 x 1.62)");
            Eq(p.Protection[0].Word, "Excellent", "1.62 is Excellent");
            Eq(p.Protection[4].Word, "Unparalleled", "2.05 is Unparalleled");
            Eq(p.Protection[6].Word, "Poor", "0.35 is Poor");
            Check(p.Summary == "best Fire · worst Electric", "folded, the section says the best and the worst: " + p.Summary);
            CardSection r = c.Sections.Single(s => s.Kind == CardKind.Cells);
            Check(r.Cells.Any(x => x.Value == "+3" && x.Label == "Dmg") && r.Cells.Any(x => x.Value == "+10" && x.Label == "Heal Boost"), "ratings");
            Check(c.Sections.Single(s => s.Kind == CardKind.Tags).Tags.Contains("Attuned"), "attuned tag");
            // ACUI's order: figures, protection, ratings, tags.
            int iFig = c.Sections.FindIndex(s => s.Kind == CardKind.Figures), iProt = c.Sections.FindIndex(s => s.Kind == CardKind.Protection),
                iRate = c.Sections.FindIndex(s => s.Kind == CardKind.Cells), iTag = c.Sections.FindIndex(s => s.Kind == CardKind.Tags);
            Check(iFig < iProt && iProt < iRate && iRate < iTag, "sections in ACUI's order");
        }

        private static void CardShowsAllTheClassicWindowDoes()
        {
            static string All(ItemCard c) => string.Join("\n", c.Sections.Select(s => s.Title + "\n" + s.Text + "\n" + string.Join("\n", s.Rows.Select(r => r.Label + "=" + r.Value))
                + "\n" + string.Join("\n", s.Cells.Select(x => x.Value + " " + x.Label)) + "\n" + string.Join("\n", s.Spells.Select(x => x.Name))));

            var sword = Item(0x1, (44, 40), (45, 1), (48, 44), (49, 30), (19, 240), (5, 450), (179, 4), (92, 3), (91, 10), (158, 3), (159, 1), (160, 200), (370, 5));
            sword.Floats[22] = 0.5; sword.Floats[62] = 1.12; sword.Floats[29] = 1.15; sword.Bools[91] = true;
            sword.Strings[7] = "For my brother";
            sword.Spells.Add(AppraisalText.CastOnItemFlag | 1616);
            ItemCard c = ItemCardBuilder.TryBuild(sword)!;
            CardSection fig = c.Sections[0];
            Check(fig.Rows.Any(r => r.Label == "Damage (Slashing)" && r.Value == "20 - 40") || fig.Rows.Any(r => r.Label.StartsWith("Damage") && r.Value == "20 - 40"), "damage: " + All(c));
            Check(fig.Rows.Any(r => r.Label == "Speed" && r.Value.Contains("(30)")), "speed");
            Check(fig.Rows.Any(r => r.Label == "Attack Skill"), "attack bonus");
            Check(fig.Rows.Any(r => r.Label == "Melee Defense"), "defense bonus");
            string all = All(c);
            foreach (string want in new[] { "Uses: 3 / 10", "Imbued: ", "Retained", "For my brother", "Wield requires Strength 200", "Buffs on it: ", "+5 Dmg" })
                Check(all.Contains(want), "the card keeps '" + want + "': " + all);
            Check(!all.Contains("Damage: "), "no line twice");
            Check(!c.Sections.Any(s => s.Kind == CardKind.Spells), "a buff on it is not its own spell");

            var bow = Item(0x100, (49, 45), (204, 12), (45, 16)); bow.Floats[63] = 2.4;
            string b = All(ItemCardBuilder.TryBuild(bow)!);
            Check(b.Contains("Damage Modifier=+140%") && b.Contains("Elemental Damage") && b.Contains("=+12"), "bow: " + b);

            // An armor piece with a defense bonus and a healing kit: their lines are kept too.
            var shield = Item(0x2, (28, 100)); shield.Floats[29] = 1.05;
            Check(All(ItemCardBuilder.TryBuild(shield)!).Contains("Bonus to Melee Defense: "), "armor with a defense bonus");
            var kit = Item(0x80, (90, 100), (91, 50), (92, 12)); kit.Floats[100] = 1.75;
            string k = All(ItemCardBuilder.TryBuild(kit)!);
            Check(k.Contains("Uses: 12 / 50") && k.Contains("Bonus to Healing Skill: ") && k.Contains("Restores 100 points."), "kit: " + k);
        }

        private static void CardNotForCreatures()
        {
            var unidentified = Item(0x2, (28, 100)); unidentified.Identified = false;
            Check(ItemCardBuilder.TryBuild(unidentified) == null, "not appraised yet: no card (the classic window shows)");
            Check(ItemCardBuilder.TryBuild(Item(0x10)) == null, "a creature has no card");
            var player = Item(0x2); player.IsPlayer = true;
            Check(ItemCardBuilder.TryBuild(player) == null, "a player has no card");
        }

        private static void CardFoldBits()
        {
            Eq((int)CardFold.Protection, 1, "protection bit"); Eq((int)CardFold.Ratings, 2, "ratings bit");
            Eq((int)CardFold.Properties, 4, "properties bit"); Eq((int)CardFold.Spells, 8, "spells bit"); Eq((int)CardFold.Requires, 16, "requires bit");
        }
    }
}
