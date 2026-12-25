using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RynthCore.Plugin.RynthInventory.Data;

/// <summary>One gear rating an item carries: the PropertyInt id (370-389) and its value.</summary>
internal readonly record struct ItemRating(int Stype, int Value);

/// <summary>
/// Rating words in the Global Inventory search (a 2026-12-11 Discord question: "how should I
/// phrase the ratings on an item? Like CDR1"). The tags are the ones RynthAi's Item Info lines
/// print ("[D 3, CD 2]", MagItemInfoSettings' gear rating table), so what you read in chat is
/// what you type here:
///   cd3, cd 3, cd>=3, cd3+   an item with Crit Damage 3 or more
///   cd>2, cd=3, cd&lt;=2, cd&lt;3 other comparisons
///   cd                       any Crit Damage, or "cd" in the name (a bare tag is also text,
///                            so typing a name that starts with one still finds it)
/// Numbers are compared as "at least" unless an operator says otherwise. Ratings are known only
/// for items the client had identified when the character was scanned. Pure: no game, no UI.
/// </summary>
internal static class RatingSearch
{
    internal enum Op { AtLeast, More, Equal, AtMost, Less }

    /// <summary>A gear rating: property id, the Item Info tag, a readable name, extra words that mean it.</summary>
    internal readonly record struct Gear(int Stype, string Tag, string Name, string[] Aliases);

    /// <summary>ACE gear ratings, in Item Info's print order (same tags as MagItemInfoSettings).</summary>
    internal static readonly Gear[] Ratings =
    {
        new(370, "D",    "Damage",             Array.Empty<string>()),
        new(371, "DR",   "Damage Resist",      Array.Empty<string>()),
        new(372, "C",    "Crit",               Array.Empty<string>()),
        new(374, "CD",   "Crit Damage",        Array.Empty<string>()),
        new(373, "CR",   "Crit Resist",        Array.Empty<string>()),
        new(375, "CDR",  "Crit Damage Resist", Array.Empty<string>()),
        new(376, "HB",   "Healing Boost",      Array.Empty<string>()),
        new(379, "V",    "Vitality",           new[] { "vit" }),
        new(377, "NR",   "Nether Resist",      Array.Empty<string>()),
        new(378, "LR",   "Life Resist",        Array.Empty<string>()),
        new(383, "PKD",  "PK Damage",          Array.Empty<string>()),
        new(384, "PKDR", "PK Damage Resist",   Array.Empty<string>()),
        new(388, "OP",   "Overpower",          Array.Empty<string>()),
        new(389, "OPR",  "Overpower Resist",   Array.Empty<string>()),
    };

    /// <summary>A rating word from the search. <see cref="Bare"/>: no number was given.</summary>
    internal readonly record struct Term(int Stype, string Tag, Op Op, int Value, bool Bare, string Text);

    /// <summary>The help line for the search box's tooltip.</summary>
    public const string Help =
        "Ratings: type the tag Item Info prints, with a number for \"at least\": cd3, cdr 2, d>=2, vit1.\n"
        + "Tags: D, DR, C, CD, CR, CDR, HB, V (vit), NR, LR, PKD, PKDR, OP, OPR. Also >, =, <=, <.\n"
        + "Ratings are only known for items that were identified when the character was scanned.";

    /// <summary>The gear rating a word names ("cd", "vit"), or null.</summary>
    public static Gear? Find(string word)
    {
        if (string.IsNullOrEmpty(word)) return null;
        foreach (Gear g in Ratings)
        {
            if (string.Equals(g.Tag, word, StringComparison.OrdinalIgnoreCase)) return g;
            foreach (string a in g.Aliases)
                if (string.Equals(a, word, StringComparison.OrdinalIgnoreCase)) return g;
        }
        return null;
    }

    /// <summary>Reads one search term ("cd3", "cd>=3", "cdr", "vit2+") as a rating word.</summary>
    public static bool TryParse(string term, out Term result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(term)) return false;
        string t = term.Trim();
        int i = 0;
        while (i < t.Length && char.IsAsciiLetter(t[i])) i++;
        if (i == 0) return false;
        Gear? g = Find(t.Substring(0, i));
        if (g == null) return false;
        string rest = t.Substring(i).Replace(" ", "", StringComparison.Ordinal);
        if (rest.Length == 0)
        {
            result = new Term(g.Value.Stype, g.Value.Tag, Op.AtLeast, 1, Bare: true, Text: t.ToLowerInvariant());
            return true;
        }
        Op op = Op.AtLeast;
        if (rest.StartsWith(">=", StringComparison.Ordinal)) { op = Op.AtLeast; rest = rest.Substring(2); }
        else if (rest.StartsWith("<=", StringComparison.Ordinal)) { op = Op.AtMost; rest = rest.Substring(2); }
        else if (rest.StartsWith(">", StringComparison.Ordinal)) { op = Op.More; rest = rest.Substring(1); }
        else if (rest.StartsWith("<", StringComparison.Ordinal)) { op = Op.Less; rest = rest.Substring(1); }
        else if (rest.StartsWith("=", StringComparison.Ordinal)) { op = Op.Equal; rest = rest.Substring(1); }
        if (rest.EndsWith('+') && op == Op.AtLeast) rest = rest.Substring(0, rest.Length - 1);
        if (rest.Length == 0 || rest.Length > 4) return false;
        foreach (char c in rest) if (!char.IsAsciiDigit(c)) return false;
        int value = int.Parse(rest, NumberStyles.None, CultureInfo.InvariantCulture);
        result = new Term(g.Value.Stype, g.Value.Tag, op, value, Bare: false, Text: t.ToLowerInvariant());
        return true;
    }

    /// <summary>
    /// Splits search terms into plain text and rating words. A rating tag followed by a number
    /// ("cdr 2", "cd >=3", "cd>= 3") is read as one word.
    /// </summary>
    public static void Split(List<string> terms, List<string> text, List<Term> ratings)
    {
        for (int i = 0; i < terms.Count; i++)
        {
            string term = terms[i];
            // Join a tag (maybe with an operator) and the number after it.
            if (i + 1 < terms.Count && IsTagWithOptionalOp(term) && IsNumberPart(terms[i + 1])
                && TryParse(term + terms[i + 1], out Term joined))
            {
                ratings.Add(joined);
                i++;
                continue;
            }
            if (TryParse(term, out Term r)) ratings.Add(r);
            else text.Add(term);
        }
    }

    /// <summary>True when the item passes the rating word (a bare tag: the item has that rating).</summary>
    public static bool Matches(Term t, ItemRecord item)
    {
        int v = ValueOf(item, t.Stype);
        if (t.Bare) return v > 0;
        return t.Op switch
        {
            Op.More => v > t.Value,
            Op.Equal => v == t.Value,
            Op.AtMost => v > 0 && v <= t.Value,
            Op.Less => v > 0 && v < t.Value,
            _ => v >= t.Value && v > 0,
        };
    }

    /// <summary>The item's value for a rating (0 when it has none or wasn't identified).</summary>
    public static int ValueOf(ItemRecord item, int stype)
    {
        foreach (ItemRating r in item.Ratings)
            if (r.Stype == stype) return r.Value;
        return 0;
    }

    /// <summary>"D 3, CD 2" for an item's ratings in Item Info's order; "" when none.</summary>
    public static string Describe(ItemRecord item)
    {
        if (item.Ratings.Length == 0) return string.Empty;
        var sb = new StringBuilder();
        foreach (Gear g in Ratings)
        {
            int v = ValueOf(item, g.Stype);
            if (v == 0) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(g.Tag).Append(' ').Append(v.ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static bool IsTagWithOptionalOp(string term)
    {
        string s = term.TrimEnd('>', '<', '=');
        if (s.Length == 0) return false;
        foreach (char c in s) if (!char.IsAsciiLetter(c)) return false;
        return Find(s) != null;
    }

    private static bool IsNumberPart(string term)
    {
        string s = term.TrimStart('>', '<', '=').TrimEnd('+');
        if (s.Length == 0 || term.Length - s.Length > 3) return false;
        foreach (char c in s) if (!char.IsAsciiDigit(c)) return false;
        return true;
    }
}
