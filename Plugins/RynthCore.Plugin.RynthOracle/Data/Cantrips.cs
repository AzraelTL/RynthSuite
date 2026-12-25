using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthOracle.Data;

/// <summary>One attribute, vital or skill and the cantrips that raise it (Cantrips tab).</summary>
internal sealed class CantripRow
{
    public string Group = "";
    /// <summary>The attribute, vital or skill ("Strength", "Melee Defense").</summary>
    public string Stat = "";
    /// <summary>The cantrip's name without its level ("Strength", "Invulnerability").</summary>
    public string Cantrip = "";
    /// <summary>The cantrip at each level the spell table has, in level order: ("Minor", "Minor Strength", id).</summary>
    public List<(string Level, string Name, uint Id)> Levels = new();

    /// <summary>"Minor, Moderate, Major, Epic, Legendary" (the levels the table has).</summary>
    public string LevelList => string.Join(", ", Levels.ConvertAll(l => l.Level));
}

/// <summary>
/// A reference of which cantrip raises each attribute, vital and skill, at each level (a 2026-12-11
/// problem report, R-20261211-011643-6f8b, asked for the list). The pairing of a stat with its cantrip's
/// name is RynthOracle's own; the names and the levels that exist come from the spell table
/// (<see cref="SpellTable"/>, the client's spells), so a cantrip the table doesn't have is not listed.
/// </summary>
internal static class CantripList
{
    /// <summary>Cantrip levels, weakest first: the first word of a cantrip's name.</summary>
    public static readonly string[] LevelWords = { "Minor", "Moderate", "Major", "Epic", "Legendary" };

    public const string GroupAttributes = "Attributes", GroupVitals = "Vitals", GroupSkills = "Skills";

    // (group, stat, cantrip names without the level word; the first is the usual one, any other
    // is the name a level goes by instead, e.g. Moderate Creature Magic Aptitude).
    private static readonly (string Group, string Stat, string[] Names)[] Map =
    {
        (GroupAttributes, "Strength", new[] { "Strength" }),
        (GroupAttributes, "Endurance", new[] { "Endurance" }),
        (GroupAttributes, "Coordination", new[] { "Coordination" }),
        (GroupAttributes, "Quickness", new[] { "Quickness" }),
        (GroupAttributes, "Focus", new[] { "Focus" }),
        (GroupAttributes, "Self", new[] { "Willpower" }),

        (GroupVitals, "Health regeneration", new[] { "Health Gain" }),
        (GroupVitals, "Stamina regeneration", new[] { "Stamina Gain" }),
        (GroupVitals, "Mana regeneration", new[] { "Mana Gain" }),

        (GroupSkills, "Alchemy", new[] { "Alchemical Prowess" }),
        (GroupSkills, "Arcane Lore", new[] { "Arcane Prowess" }),
        (GroupSkills, "Armor Tinkering", new[] { "Armor Tinkering Expertise" }),
        (GroupSkills, "Assess Creature", new[] { "Monster Attunement" }),
        (GroupSkills, "Assess Person", new[] { "Person Attunement" }),
        (GroupSkills, "Cooking", new[] { "Cooking Prowess" }),
        (GroupSkills, "Creature Enchantment", new[] { "Creature Enchantment Aptitude", "Creature Magic Aptitude" }),
        (GroupSkills, "Deception", new[] { "Deception Prowess" }),
        (GroupSkills, "Dirty Fighting", new[] { "Dirty Fighting Prowess" }),
        (GroupSkills, "Dual Wield", new[] { "Dual Wield Aptitude" }),
        (GroupSkills, "Finesse Weapons", new[] { "Finesse Weapon Aptitude" }),
        (GroupSkills, "Fletching", new[] { "Fletching Prowess" }),
        (GroupSkills, "Healing", new[] { "Healing Prowess" }),
        (GroupSkills, "Heavy Weapons", new[] { "Heavy Weapon Aptitude" }),
        (GroupSkills, "Item Enchantment", new[] { "Item Enchantment Aptitude" }),
        (GroupSkills, "Item Tinkering", new[] { "Item Tinkering Expertise" }),
        (GroupSkills, "Jump", new[] { "Jumping Prowess" }),
        (GroupSkills, "Leadership", new[] { "Leadership" }),
        (GroupSkills, "Life Magic", new[] { "Life Magic Aptitude" }),
        (GroupSkills, "Light Weapons", new[] { "Light Weapon Aptitude" }),
        (GroupSkills, "Lockpick", new[] { "Lockpick Prowess" }),
        (GroupSkills, "Loyalty", new[] { "Fealty" }),
        (GroupSkills, "Magic Defense", new[] { "Magic Resistance" }),
        (GroupSkills, "Magic Item Tinkering", new[] { "Magic Item Tinkering Expertise" }),
        (GroupSkills, "Mana Conversion", new[] { "Mana Conversion Prowess" }),
        (GroupSkills, "Melee Defense", new[] { "Invulnerability" }),
        (GroupSkills, "Missile Defense", new[] { "Impregnability" }),
        (GroupSkills, "Missile Weapons", new[] { "Missile Weapon Aptitude" }),
        (GroupSkills, "Recklessness", new[] { "Recklessness Prowess" }),
        (GroupSkills, "Run", new[] { "Sprint" }),
        (GroupSkills, "Salvaging", new[] { "Salvaging Aptitude" }),
        (GroupSkills, "Shield", new[] { "Shield Aptitude" }),
        (GroupSkills, "Sneak Attack", new[] { "Sneak Attack Prowess" }),
        (GroupSkills, "Summoning", new[] { "Summoning Prowess" }),
        (GroupSkills, "Two Handed Combat", new[] { "Two Handed Combat Aptitude" }),
        (GroupSkills, "Void Magic", new[] { "Void Magic Aptitude" }),
        (GroupSkills, "War Magic", new[] { "War Magic Aptitude" }),
        (GroupSkills, "Weapon Tinkering", new[] { "Weapon Tinkering Expertise" }),
    };

    private static List<CantripRow>? _all;

    /// <summary>Every row with at least one cantrip in the spell table, in the order above.</summary>
    public static List<CantripRow> All => _all ??= Build(SpellTable.All);

    /// <summary>The stats the list pairs with a cantrip (tests).</summary>
    internal static int MappedCount => Map.Length;

    /// <summary>Builds the rows from a spell table (id -> spell). The lowest id of a name stands for it.</summary>
    internal static List<CantripRow> Build(IReadOnlyDictionary<uint, SpellInfo> spells)
    {
        var byName = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<uint, SpellInfo> kv in spells)
        {
            string name = kv.Value.Name;
            if (name.Length == 0) continue;
            if (!byName.TryGetValue(name, out uint have) || kv.Key < have) byName[name] = kv.Key;
        }

        var rows = new List<CantripRow>(Map.Length);
        foreach ((string group, string stat, string[] names) in Map)
        {
            var row = new CantripRow { Group = group, Stat = stat, Cantrip = names[0] };
            foreach (string level in LevelWords)
            {
                foreach (string n in names)
                {
                    string full = level + " " + n;
                    if (byName.TryGetValue(full, out uint id)) { row.Levels.Add((level, full, id)); break; }
                }
            }
            if (row.Levels.Count > 0) rows.Add(row);
        }
        return rows;
    }
}
