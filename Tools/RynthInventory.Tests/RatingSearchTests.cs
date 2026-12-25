using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthInventory.Data;

namespace RynthInventory.Tests
{
    // Rating words in the Global Inventory search (a 2026-12-11 Discord question: "how should I
    // phrase the ratings on an item? Like CDR1"). Tags are Item Info's: D, DR, C, CD, CR, CDR, HB, V...
    internal static partial class Program
    {
        private static ItemRecord Rated(uint id, string name, params (int Stype, int Value)[] ratings)
        {
            ItemRecord it = Item(id, name, ItemCategory.Armor);
            it.Identified = true;
            it.Ratings = ratings.Select(r => new ItemRating(r.Stype, r.Value)).ToArray();
            return it;
        }

        private static void RatingSearchTests()
        {
            // Parser.
            Check(RatingSearch.TryParse("cd3", out var t) && t.Stype == 374 && t.Value == 3 && t.Op == RatingSearch.Op.AtLeast && !t.Bare, "cd3: crit damage, at least 3");
            Check(RatingSearch.TryParse("CDR1", out t) && t.Stype == 375 && t.Value == 1, "CDR1: crit damage resist (upper case)");
            Check(RatingSearch.TryParse("cd>=3", out t) && t.Stype == 374 && t.Op == RatingSearch.Op.AtLeast && t.Value == 3, "cd>=3");
            Check(RatingSearch.TryParse("cd>2", out t) && t.Op == RatingSearch.Op.More && t.Value == 2, "cd>2");
            Check(RatingSearch.TryParse("cd=3", out t) && t.Op == RatingSearch.Op.Equal, "cd=3");
            Check(RatingSearch.TryParse("cd<=2", out t) && t.Op == RatingSearch.Op.AtMost, "cd<=2");
            Check(RatingSearch.TryParse("cd<2", out t) && t.Op == RatingSearch.Op.Less, "cd<2");
            Check(RatingSearch.TryParse("cd3+", out t) && t.Op == RatingSearch.Op.AtLeast && t.Value == 3, "cd3+");
            Check(RatingSearch.TryParse("cd", out t) && t.Bare && t.Stype == 374, "a bare tag");
            Check(RatingSearch.TryParse("vit2", out t) && t.Stype == 379 && t.Value == 2, "vit = V (vitality)");
            Check(RatingSearch.TryParse("v1", out t) && t.Stype == 379, "V");
            Check(RatingSearch.TryParse("d", out t) && t.Stype == 370, "D");
            Check(RatingSearch.TryParse("dr2", out t) && t.Stype == 371, "DR");
            Check(RatingSearch.TryParse("c1", out t) && t.Stype == 372, "C");
            Check(RatingSearch.TryParse("cr1", out t) && t.Stype == 373, "CR = crit resist, as Item Info prints it");
            Check(RatingSearch.TryParse("hb1", out t) && t.Stype == 376, "HB");
            Check(!RatingSearch.TryParse("coat", out _), "a word is not a rating");
            Check(!RatingSearch.TryParse("cdx", out _), "letters after a tag are not a rating");
            Check(!RatingSearch.TryParse("cd3x", out _), "junk after the number");
            Check(!RatingSearch.TryParse("w7", out _), "not a tag");
            Check(!RatingSearch.TryParse("cd>", out _), "an operator without a number");

            var text = new List<string>();
            var ratings = new List<RatingSearch.Term>();
            RatingSearch.Split(InventoryIndex.Terms("Amuli Coat CDR 2 cd >=3 d>= 1 7"), text, ratings);
            Eq(string.Join(",", text), "amuli,coat,7", "plain words stay text (a lone number too)");
            Eq(string.Join(",", ratings.Select(r => $"{r.Tag}{r.Op}{r.Value}")), "CDRAtLeast2,CDAtLeast3,DAtLeast1", "tag and number written apart join");

            // Search.
            var snap = Snap("Aelrynth", "acct", "Rater", Now,
                Rated(1, "Amuli Coat", (374, 3), (375, 1)),
                Rated(2, "Amuli Leggings", (374, 1)),
                Rated(3, "Celdon Breastplate", (370, 2), (379, 4)),
                Item(4, "Pyreal", ItemCategory.Money, 100),
                Item(5, "Cd Player", ItemCategory.Misc));
            InventoryIndex index = InventoryIndex.Build(new[] { snap }, null, "Aelrynth", "Rater");
            string Names(string q) => string.Join(",", index.Query(new InventoryQuery { Text = q }).Rows.Select(r => r.Item.Name).OrderBy(x => x));

            Eq(Names("cd3"), "Amuli Coat", "cd3: crit damage 3 or more");
            Eq(Names("CD1"), "Amuli Coat,Amuli Leggings", "CD1: at least 1");
            Eq(Names("cd 2"), "Amuli Coat", "cd 2 (space)");
            Eq(Names("cd=1"), "Amuli Leggings", "cd=1 exactly");
            Eq(Names("cd<3"), "Amuli Leggings", "cd<3: has it, below 3");
            Eq(Names("cdr1"), "Amuli Coat", "CDR1: crit damage resist");
            Eq(Names("coat cd3"), "Amuli Coat", "words and ratings together");
            Eq(Names("leggings cd3"), "", "every word must match");
            Eq(Names("d2 vit4"), "Celdon Breastplate", "two ratings");
            Eq(Names("vit5"), "", "not enough vitality");
            Eq(Names("cd"), "Amuli Coat,Amuli Leggings,Cd Player", "a bare tag: has the rating, or the word in the name");
            Eq(Names("cd9"), "", "with a number it is a rating only");

            // Unidentified items have no ratings; ratings survive the file and change the hash.
            Eq(RatingSearch.Describe(snap.Items[0]), "CD 3, CDR 1", "Item Info's order and tags");
            Eq(RatingSearch.Describe(snap.Items[3]), "", "no ratings");
            CharacterSnapshot? back = InventoryJson.Read(InventoryJson.Write(snap), out string? err);
            Check(back != null, "rated snapshot round trips: " + err);
            if (back != null)
            {
                Eq(back.ContentHash(), snap.ContentHash(), "hash survives the round trip");
                Eq(RatingSearch.Describe(back.Items[2]), "D 2, V 4", "ratings read back");
            }
            ulong before = snap.ContentHash();
            snap.Items[1].Ratings = new[] { new ItemRating(374, 2) };
            Check(snap.ContentHash() != before, "hash sees a rating change");
        }
    }
}
