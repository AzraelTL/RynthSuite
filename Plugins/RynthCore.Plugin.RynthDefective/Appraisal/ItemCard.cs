// ============================================================================
//  RynthDefective - Appraisal/ItemCard.cs
//  The item card (2026-12-21): the Appraisal window's ACUI-look body for an item,
//  as data. Its sections follow ACUI's hover card (head, figures, protection,
//  ratings, properties, tags, spells, requires, text, foot); AcuiCard.cs draws it.
//
//  Look and layout: gvbz's ACUI (MIT, (c) 2026 gvbz, https://github.com/gvbz/ACUI);
//  see THIRD-PARTY-NOTICES.md. No ACUI code is used; the words below are retail's.
//
//  Rating words (Slashing: Excellent ...): read from acclient.exe, the function at
//  0x005B6540 that prints "Slashing: Above Average (359)". It compares the
//  resistance multiplier with six constants stored in the exe: 0.4, 0.8, 1.2, 1.6,
//  2.0 (and 0.0002, "none"). Six words exist: Poor, Below Average, Average, Above
//  Average, Excellent, Unparalleled. The edge at exactly 0.4 is open: the code says
//  Poor, one capture in the AcClientReborn notes says Below Average.
//
//  Pure (no ImGui): AppraisalInput in, ItemCard out; the tests run it.
//  Property ids are ACE's (ACE.Entity/Enum/Properties, and aelrynth.com/properties.html).
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using RynthCore.Plugin.RynthAi.ItemInfo;

namespace RynthCore.Plugin.RynthDefective.Appraisal;

/// <summary>How a card text is coloured (the window maps these to ACUI's colours).</summary>
internal enum CardTone { Text, Muted, Gold, Good, Bad, Spell }

/// <summary>The sections a player can fold. A bit each, saved with the settings (DefSettings.AppraisalFolded).</summary>
[Flags]
internal enum CardFold { None = 0, Protection = 1, Ratings = 2, Properties = 4, Spells = 8, Requires = 16 }

internal enum CardKind { Figures, Protection, Cells, Tags, Spells, Text }

internal readonly record struct CardRow(string Label, string Value, CardTone LabelTone = CardTone.Muted, CardTone ValueTone = CardTone.Text);
internal readonly record struct CardCell(string Value, string Label);
internal readonly record struct CardProtection(int Type, string Name, string Word, CardTone Tone, int Number);
internal readonly record struct CardSpell(string Name, string Note);

internal sealed class CardSection
{
    public CardKind Kind { get; init; }
    /// <summary>The title row ("" = none).</summary>
    public string Title { get; init; } = string.Empty;
    public string Right { get; init; } = string.Empty;
    /// <summary>Foldable sections have a marker; None = always shown.</summary>
    public CardFold Fold { get; init; } = CardFold.None;
    /// <summary>What a folded section shows at the right of its title.</summary>
    public string Summary { get; init; } = string.Empty;
    public CardTone SummaryTone { get; init; } = CardTone.Muted;

    public List<CardRow> Rows { get; } = new();
    public List<CardCell> Cells { get; } = new();
    public List<CardProtection> Protection { get; } = new();
    public List<string> Tags { get; } = new();
    public List<CardSpell> Spells { get; } = new();
    /// <summary>A mana bar under the spells (Max 0 = none).</summary>
    public uint ManaCur, ManaMax;
    public string ManaNote { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

internal sealed class ItemCard
{
    public uint Id { get; init; }
    public string Name { get; init; } = string.Empty;
    /// <summary>The muted line under the name: kind, material, workmanship.</summary>
    public string Kind { get; init; } = string.Empty;
    public List<CardSection> Sections { get; } = new();
    public string Value { get; init; } = "?";
    public string Burden { get; init; } = "?";
}

internal static class ItemCardBuilder
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ── ACE property ids (see AppraisalText.cs) ──
    private const uint IValue = 19, IBurden = 5, IArmorLevel = 28, IBonded = 33, IWorkmanship = 105, ISpellcraft = 106,
        ICurMana = 107, IMaxMana = 108, IArcaneLore = 109, IAttuned = 114, IMaterial = 131, ISlayerType = 166,
        ITinkered = 171, IGemCount = 177, IGemType = 178, IImbued = 179, ISet = 265, IResistType = 263,
        IClothingPriority = 4, IWieldSkillType = 159, INumItemsInMaterial = 170;
    private const uint FManaRate = 5, FWeaponDefense = 29, FCritMultiplier = 136, FSlayerBonus = 138, FManaConversion = 144,
        FCritFrequency = 147, FMissileDefense = 149, FMagicDefense = 150, FElementalMod = 152, FResistMod = 157;
    private const uint SCraftsman = 25;
    private const uint TypeArmor = 0x2, TypeClothing = 0x4, TypeCreature = 0x10, TypeCaster = 0x8000;

    private static readonly uint[] WieldReq = { 158, 270, 273, 276 }, WieldSkill = { 159, 271, 274, 277 }, WieldDiff = { 160, 272, 275, 278 };
    private static readonly uint[] MoreImbues = { 303, 304, 305, 306 };

    /// <summary>The eight damage types in retail's order and spelling, with the property that holds each multiplier.</summary>
    internal static readonly (uint Key, string Name)[] Protections =
    {
        (13, "Slashing"), (14, "Piercing"), (15, "Bludgeoning"), (16, "Cold"), (17, "Fire"), (18, "Acid"), (19, "Electric"), (165, "Nether"),
    };

    /// <summary>Gear ratings with ACUI's short labels, in ACUI's order.</summary>
    private static readonly (uint Key, string Label)[] Ratings =
    {
        (307, "Dmg"), (308, "Dmg Res"), (313, "Crit"), (314, "Crit Dmg"), (315, "Crit Resist"), (316, "CDR"),
        (323, "Heal Boost"), (331, "Nether Res"), (351, "Life Resist"),
        // What a piece of gear itself carries (ACE's Gear... ratings).
        (370, "Dmg"), (371, "Dmg Res"), (372, "Crit"), (374, "Crit Dmg"), (373, "Crit Resist"), (375, "CDR"),
        (376, "Heal Boost"), (377, "Nether Res"), (378, "Life Resist"), (379, "Vitality"),
        (383, "PK Dmg"), (384, "PK Dmg Res"), (388, "Overpower"), (389, "Overpower Res"),
    };

    /// <summary>
    /// The word retail prints for a resistance multiplier (acclient.exe 0x005B6540). Poor up to and including 0.4,
    /// Below Average above 0.4 to 0.8, Average above 0.8 to under 1.2, Above Average from 1.2 to under 1.6,
    /// Excellent from 1.6 to under 2.0, Unparalleled from 2.0.
    /// </summary>
    internal static string RatingWord(double m)
    {
        if (m >= 2.0) return "Unparalleled";
        if (m >= 1.6) return "Excellent";
        if (m >= 1.2) return "Above Average";
        if (m > 0.8) return "Average";
        if (m > 0.4) return "Below Average";
        return "Poor";
    }

    /// <summary>Above Average and better green, Below Average and worse red (ACUI's hover card).</summary>
    internal static CardTone RatingTone(string word) => word switch
    {
        "Unparalleled" or "Excellent" or "Above Average" => CardTone.Good,
        "Average" => CardTone.Text,
        _ => CardTone.Bad,
    };

    private static int I(AppraisalInput o, uint k, int d = 0) => o.Ints.TryGetValue(k, out int v) ? v : d;
    private static double F(AppraisalInput o, uint k, double d = 0) => o.Floats.TryGetValue(k, out double v) ? v : d;
    private static bool HasF(AppraisalInput o, uint k) => o.Floats.ContainsKey(k);
    private static string N0(double v) => Math.Round(v).ToString("N0", Inv);

    /// <summary>The card for an appraised item; null for a creature or player, or before the appraisal came.</summary>
    internal static ItemCard? TryBuild(AppraisalInput o)
    {
        if (!o.Identified || o.IsPlayer || (o.ItemType & TypeCreature) != 0) return null;
        uint t = o.ItemType;
        bool armor = (t & (TypeArmor | TypeClothing)) != 0 || o.Ints.ContainsKey(IArmorLevel);
        bool caster = (t & TypeCaster) != 0;

        int work = I(o, IWorkmanship), items = I(o, INumItemsInMaterial);
        string material = MagItemInfoTables.Materials.TryGetValue(I(o, IMaterial), out string? mat) ? mat : "";
        var kind = new List<string>(3);
        string first = armor ? AppraisalText.Coverage(I(o, IClothingPriority)) : AppraisalText.Build(o).Kind;
        if (first.Length > 0) kind.Add(first);
        if (material.Length > 0) kind.Add(material);
        if (work > 0 && items <= 0 && AppraisalText.WorkmanshipName(work) is { Length: > 0 } wn)
            kind.Add(char.ToUpperInvariant(wn[0]) + wn[1..] + " (" + work.ToString(Inv) + ")");

        var card = new ItemCard
        {
            Id = o.Id, Name = o.Name, Kind = string.Join(" · ", kind),
            Value = o.Ints.ContainsKey(IValue) ? N0(I(o, IValue)) : "?",
            Burden = o.Ints.ContainsKey(IBurden) ? N0(I(o, IBurden)) : "?",
        };

        if (armor) ArmorSections(o, card);
        else if (caster) CasterSections(o, card);
        else WeaponSections(o, card);

        Ratings_(o, card);
        Props(o, card, caster);
        Tags(o, card);
        SpellsSection(o, card, caster);
        Requires(o, card);
        Details(o, card, armor, caster);

        string text = AppraisalText.Build(o).Description;
        if (text.Length > 0 && !string.Equals(text, o.Name, StringComparison.OrdinalIgnoreCase))
            card.Sections.Add(new CardSection { Kind = CardKind.Text, Text = text });

        // Order of ACUI: figures, protection, ratings, properties, tags, spells, requires, text.
        card.Sections.Sort((a, b) => Order(a).CompareTo(Order(b)));
        return card;
    }

    private static int Order(CardSection s) => s.Kind switch
    {
        CardKind.Figures when s.Fold == CardFold.None && s.Title.Length == 0 => 0,
        CardKind.Figures when s.Fold == CardFold.None => 1,     // "Nether Spell Damage": figures with a title
        CardKind.Protection => 2,
        CardKind.Cells when s.Fold == CardFold.Ratings => 3,
        CardKind.Figures when s.Fold == CardFold.Properties => 4,
        CardKind.Tags => 5,
        CardKind.Spells => 6,
        CardKind.Figures when s.Fold == CardFold.Requires => 7,
        CardKind.Text when s.Title.Length > 0 => 8,             // Details
        _ => 9,
    };

    // ── armor: Armor Level, then the eight protections ──
    private static void ArmorSections(AppraisalInput o, ItemCard card)
    {
        int al = I(o, IArmorLevel);
        if (al > 0)
        {
            var big = new CardSection { Kind = CardKind.Figures };
            big.Rows.Add(new CardRow("Armor Level", N0(al), CardTone.Muted, CardTone.Text));
            card.Sections.Add(big);
        }
        var prot = new List<CardProtection>();
        for (int i = 0; i < Protections.Length; i++)
        {
            if (!HasF(o, Protections[i].Key)) continue;
            double m = F(o, Protections[i].Key, 1);
            string w = RatingWord(m);
            prot.Add(new CardProtection(i, Protections[i].Name, w, RatingTone(w), (int)Math.Round(al * m)));
        }
        if (prot.Count == 0) return;
        CardProtection best = prot[0], worst = prot[0];
        foreach (var p in prot) { if (p.Number > best.Number) best = p; if (p.Number < worst.Number) worst = p; }
        var s = new CardSection
        {
            Kind = CardKind.Protection, Title = "Protection", Right = "Armor Level × multiplier", Fold = CardFold.Protection,
            Summary = prot.Count > 1 ? $"best {best.Name} · worst {worst.Name}" : $"{best.Name} {best.Word}",
        };
        s.Protection.AddRange(prot);
        card.Sections.Add(s);
    }

    // ── a caster: damage bonus in two cells, the defences, mana conversion ──
    private static void CasterSections(AppraisalInput o, ItemCard card)
    {
        var s = new CardSection { Kind = CardKind.Figures, Title = SpellDamageTitle(I(o, IWieldSkillType)) };
        if (HasF(o, FElementalMod) && F(o, FElementalMod, 1) is var mod && Math.Abs(mod - 1) > 0.0004)
        {
            // Against players the bonus counts half (ACE: casters' elemental bonus is halved in PvP).
            s.Cells.Add(new CardCell(AppraisalText.Pct(mod - 1), "vs. Monsters"));
            s.Cells.Add(new CardCell(AppraisalText.Pct((mod - 1) / 2), "vs. Players"));
        }
        Defences(o, s);
        if (s.Cells.Count > 0 || s.Rows.Count > 0) card.Sections.Add(s);
    }

    private static string SpellDamageTitle(int skill) => skill switch
    {
        34 => "War Spell Damage", 43 => "Nether Spell Damage", 16 => "Life Spell Damage", _ => "Spell Damage",
    };

    // ── anything else with defence bonuses (a weapon, a shield) ──
    private static void WeaponSections(AppraisalInput o, ItemCard card)
    {
        var s = new CardSection { Kind = CardKind.Figures };
        AppraisalText.WeaponFigures(o, (label, value) => s.Rows.Add(new CardRow(label, value)));
        Defences(o, s);
        if (s.Rows.Count > 0) card.Sections.Add(s);
    }

    // ── Details: every line of the classic window the card has no place for ──
    // The card shows less than the classic window does (what it is imbued with, uses left, Retained, restrictions,
    // an inscription ...): those lines are kept, in its words, so the card never says less.
    private static readonly string[] Covered =
    {
        "Spells: ", "Mana: ", "Mana Cost: ", "Material: ", "Set: ", "Ratings: ", "Slayer: ", "This item has been tinkered ", "Created by ",
        "Activation requires Arcane Lore: ",
    };
    private static readonly string[] CoveredWeapon =
        { "Skill: ", "Damage: ", "Damage Modifier: ", "Elemental Damage Bonus: ", "Speed: ", "Bonus to Attack Skill: ", "Bonus to Melee Defense: ", "Bonus to Missile Defense: ", "Bonus to Magic Defense: " };
    private static readonly string[] CoveredCaster =
        { "Damage bonus for ", "Bonus to Mana Conversion: ", "Bonus to Melee Defense: ", "Bonus to Missile Defense: ", "Bonus to Magic Defense: " };

    private static void Details(AppraisalInput o, ItemCard card, bool armor, bool caster)
    {
        AppraisalDoc doc = AppraisalText.Build(o);
        var lines = new List<string>();
        foreach (var (label, value) in doc.Facts)
            if (label is "Uses" or "Stack") lines.Add(label + ": " + value);
        bool spells = card.Sections.Exists(s => s.Kind == CardKind.Spells);
        var wields = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < WieldReq.Length; i++)
            if (WieldShown(I(o, WieldReq[i])) && I(o, WieldDiff[i]) > 0) wields.Add(AppraisalText.WieldLine(I(o, WieldReq[i]), I(o, WieldSkill[i]), I(o, WieldDiff[i])));
        foreach (AppraiseSection section in doc.Sections)
        {
            if (armor && section.Title == "Armor") continue;
            foreach (AppraiseLine line in section.Lines)
            {
                string t = line.Text;
                if (Starts(t, Covered) || wields.Contains(t)) continue;
                if (!armor && Starts(t, caster ? CoveredCaster : CoveredWeapon)) continue;
                if (t.StartsWith("Workmanship: ", StringComparison.Ordinal) && I(o, INumItemsInMaterial) <= 0) continue;
                if (t.StartsWith("Spellcraft: ", StringComparison.Ordinal) && spells) continue;
                lines.Add(t);
            }
        }
        if (lines.Count > 0) card.Sections.Add(new CardSection { Kind = CardKind.Text, Title = "Details", Text = string.Join("\n", lines) });
    }

    private static bool Starts(string t, string[] prefixes)
    {
        foreach (string p in prefixes) if (t.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>The wield requirements the Requires section words: a skill, a base skill, a level. The rest are Details lines.</summary>
    private static bool WieldShown(int req) => req is 1 or 2 or 7;

    private static void Defences(AppraisalInput o, CardSection s)
    {
        void Bonus(uint key, string label)
        {
            if (!HasF(o, key)) return;
            double v = F(o, key, 1) - 1;
            if (Math.Abs(v) < 0.0004) return;
            s.Rows.Add(new CardRow(label, AppraisalText.Pct(v), CardTone.Muted, v > 0 ? CardTone.Text : CardTone.Bad));
        }
        Bonus(FWeaponDefense, "Melee Defense");
        Bonus(FMissileDefense, "Missile Defense");
        Bonus(FMagicDefense, "Magic Defense");
        if (HasF(o, FManaConversion) && F(o, FManaConversion) > 0.0004)
            s.Rows.Add(new CardRow("Mana Conversion", AppraisalText.Pct(F(o, FManaConversion)), CardTone.Muted, CardTone.Good));
    }

    // ── gear ratings, four across ──
    private static void Ratings_(AppraisalInput o, ItemCard card)
    {
        var s = new CardSection { Kind = CardKind.Cells, Title = "Ratings", Fold = CardFold.Ratings };
        foreach (var (key, label) in Ratings)
            if (I(o, key) is not 0 and var r) s.Cells.Add(new CardCell((r > 0 ? "+" : "") + r.ToString(Inv), label));
        if (s.Cells.Count == 0) return;
        // The summary is the cells' own words, short.
        var parts = new List<string>(2);
        for (int i = 0; i < Math.Min(2, s.Cells.Count); i++) parts.Add(s.Cells[i].Value + " " + s.Cells[i].Label);
        card.Sections.Add(new CardSection { Kind = CardKind.Cells, Title = "Ratings", Fold = CardFold.Ratings,
            Summary = s.Cells.Count > 2 ? string.Join(" · ", parts) + " …" : string.Join(" · ", parts) }.WithCells(s.Cells));
    }

    private static CardSection WithCells(this CardSection s, List<CardCell> cells) { s.Cells.AddRange(cells); return s; }

    // ── the properties a weapon or caster carries: slayer, rending, crushing blow, biting strike ──
    private static void Props(AppraisalInput o, ItemCard card, bool caster)
    {
        var s = new CardSection { Kind = CardKind.Figures, Title = "Properties", Fold = CardFold.Properties };
        if (MagItemInfoTables.CreatureTypeName(I(o, ISlayerType)) is { } slayer)
            s.Rows.Add(new CardRow(slayer + " slayer", HasF(o, FSlayerBonus) ? F(o, FSlayerBonus).ToString("0.##", Inv) + "x Damage" : "damage bonus", CardTone.Text, CardTone.Text));
        if (I(o, IResistType) > 0 && HasF(o, FResistMod) && AppraisalText.DamageTypes(I(o, IResistType)) is { Length: > 0 } rt)
            s.Rows.Add(new CardRow(rt + " Rending", $"up to {AppraisalText.Pct(F(o, FResistMod) - 1)} {rt} Damage", CardTone.Text, CardTone.Text));
        if (F(o, FCritMultiplier) > 0.0004)
            s.Rows.Add(new CardRow("Crushing Blow", F(o, FCritMultiplier).ToString("0.##", Inv) + "x Critical Damage", CardTone.Text, CardTone.Text));
        if (F(o, FCritFrequency) > 0.0004 && Math.Abs(F(o, FCritFrequency) - 0.1) > 0.0004)
            s.Rows.Add(new CardRow("Biting Strike", Math.Round(F(o, FCritFrequency) * 100).ToString("0", Inv) + "% Critical Chance", CardTone.Text, CardTone.Text));
        if (s.Rows.Count == 0) return;
        card.Sections.Add(new CardSection { Kind = CardKind.Figures, Title = "Properties", Fold = CardFold.Properties,
            Summary = s.Rows.Count == 1 ? "1 property" : s.Rows.Count.ToString(Inv) + " properties" }.WithRows(s.Rows));
    }

    private static CardSection WithRows(this CardSection s, List<CardRow> rows) { s.Rows.AddRange(rows); return s; }

    private static void Tags(AppraisalInput o, ItemCard card)
    {
        var s = new CardSection { Kind = CardKind.Tags };
        if (I(o, IAttuned) > 0) s.Tags.Add("Attuned");
        if (I(o, IBonded) != 0) s.Tags.Add("Bonded");
        int imbue = I(o, IImbued);
        foreach (uint k in MoreImbues) imbue |= I(o, k);
        if (imbue != 0) s.Tags.Add("Imbued");
        if (I(o, ITinkered) is > 0 and var tk) s.Tags.Add("Tinkered: " + tk.ToString(Inv));
        if (o.Strings.TryGetValue(SCraftsman, out string? by) && by.Length > 0) s.Tags.Add("Crafted by " + by);
        if (I(o, IGemCount) is > 0 and var gems)
            s.Tags.Add((MagItemInfoTables.Materials.TryGetValue(I(o, IGemType), out string? gem) ? gem : "Gems") + ": " + gems.ToString(Inv));
        if (MagItemInfoTables.EquipmentSets.TryGetValue(I(o, ISet), out string? set)) s.Tags.Add(set.StartsWith("Set", StringComparison.Ordinal) ? set : "Set: " + set);
        if (s.Tags.Count > 0) card.Sections.Add(s);
    }

    private static void SpellsSection(AppraisalInput o, ItemCard card, bool caster)
    {
        uint cur = (uint)Math.Max(0, I(o, ICurMana)), max = (uint)Math.Max(0, I(o, IMaxMana));
        if (o.Spells.Count == 0 && max == 0) return;
        int sc = I(o, ISpellcraft);
        var s = new CardSection { Kind = CardKind.Spells, Title = "Spells", Right = sc > 0 ? "Spellcraft " + sc.ToString(Inv) : "", Fold = CardFold.Spells,
            ManaCur = cur, ManaMax = max };
        for (int i = 0; i < o.Spells.Count; i++)
        {
            // An enchantment cast on the item isn't its own spell (AppraisalText.Magic): a Details line, "Buffs on it".
            if ((o.Spells[i] & AppraisalText.CastOnItemFlag) != 0) continue;
            s.Spells.Add(new CardSpell(o.SpellName(o.Spells[i]), caster && i == 0 ? "cast on use" : ""));
        }
        if (s.Spells.Count == 0 && max == 0) return;
        double rate = Math.Abs(F(o, FManaRate));
        if (max > 0 && rate > 0.00001)
            s.ManaNote = $"1 point per {Math.Max(1, (int)Math.Round(1.0 / rate)).ToString(Inv)} seconds";
        card.Sections.Add(new CardSection { Kind = CardKind.Spells, Title = "Spells", Right = s.Right, Fold = CardFold.Spells,
            Summary = (s.Spells.Count == 1 ? "1 spell" : s.Spells.Count.ToString(Inv) + " spells") + (max > 0 ? $" · {N0(cur)} / {N0(max)} mana" : ""),
            ManaCur = cur, ManaMax = max, ManaNote = s.ManaNote }.WithSpells(s.Spells));
    }

    private static CardSection WithSpells(this CardSection s, List<CardSpell> spells) { s.Spells.AddRange(spells); return s; }

    /// <summary>"Base Heavy Weapons to wield 400", "Level to wield 180", "Arcane Lore to activate 371". Not coloured: the window doesn't know the player's skills.</summary>
    private static void Requires(AppraisalInput o, ItemCard card)
    {
        var s = new CardSection { Kind = CardKind.Figures, Title = "Requires", Fold = CardFold.Requires };
        for (int i = 0; i < WieldReq.Length; i++)
        {
            int what = I(o, WieldReq[i]), diff = I(o, WieldDiff[i]);
            if (what <= 0 || diff <= 0) continue;
            int skill = I(o, WieldSkill[i]);
            string name = MagItemInfoTables.Skills.TryGetValue(skill, out string? sk) ? sk : "skill " + skill.ToString(Inv);
            string label = what switch { 1 => name + " to wield", 2 => "Base " + name + " to wield", 7 => "Level to wield", _ => "" };
            if (label.Length > 0) s.Rows.Add(new CardRow(label, diff.ToString(Inv), CardTone.Text, CardTone.Text));
        }
        if (I(o, IArcaneLore) is > 0 and var lore) s.Rows.Add(new CardRow("Arcane Lore to activate", lore.ToString(Inv), CardTone.Text, CardTone.Text));
        if (s.Rows.Count == 0) return;
        card.Sections.Add(new CardSection { Kind = CardKind.Figures, Title = "Requires", Fold = CardFold.Requires,
            Summary = s.Rows.Count == 1 ? "1 requirement" : s.Rows.Count.ToString(Inv) + " requirements" }.WithRows(s.Rows));
    }
}
