// AcStubs.cs — Minimal stub types for AC client interop.
// TODO: Replace each stub with a proper RynthCore implementation, one at a time.
using System;
using System.Collections.Generic;
using RynthCore.Loot; // AcObjectClass, AcSkillType live in the shared SDK

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// STypeInt keys used with TryGetObjectIntProperty / WorldObjectCache.GetIntProperty.
/// Values match Chorizite STypes.cs STypeInt sequential enum.
/// </summary>
public enum LongValueKey
{
    TemplateType           = 2,   // WeenieType / creature template type ID
    ItemsCapacity          = 6,   // max items a container can hold
    ContainersCapacity     = 7,   // max sub-containers a container can hold
    Locations              = 9,   // equipment slot bitmask (valid equip locations)
    CurrentWieldedLocation = 10,  // slot item is currently wielded in (0 = not wielded)
    MaxStackSize           = 11,  // max stack size (StackMax)
    StackCount             = 12,  // current stack size (StackSize)
    DamageType             = 45,  // DAMAGE_TYPE flags
    MaximumHealth          = 39,  // creature base max HP (STypeInt 39)
    CreatureType           = 62,  // creature type / species ID

    // AUGMENTATION_INCREASED_SPELL_DURATION — Archmage's Endurance, stacks 5x.
    // Each rank adds +20% enchantment duration. Verified against Chorizite
    // AcClient/STypes.cs STypeInt ordinal 238.
    AugmentationIncreasedSpellDuration = 238,

    // Legacy alias kept for call-site compatibility
    EquippedSlots          = 10,
}

/// <summary>
/// STypeString keys used with TryGetObjectStringProperty / WorldObjectCache.GetStringProperty.
/// Values match Chorizite's STypeString sequential enum.
/// </summary>
public enum StringValueKey
{
    Name = 1,
    // ACECustom puts the T11 "Modifiers:" block of armor, clothing and jewelry here.
    Use = 14,
    ShortDesc = 15,
    LongDesc = 16,
    PluralName = 20,
    DisplayName = 42,
}

/// <summary>
/// STypeFloat keys used with TryGetObjectDoubleProperty / WorldObjectCache.GetDoubleProperty.
/// Values match ACE's PropertyFloat and Chorizite's STypeFloat (UNDEF = 0). WeaponOffense and
/// DamageMod were 61/62 until 2026-10-05 (61 is EconRecoveryInterval), so a native "damage
/// percent" loot rule read the weapon's attack mod; PowerLevel/AccuracyLevel were 86/87.
/// </summary>
public enum DoubleValueKey
{
    DamageVariance = 22,
    CurrentPowerMod = 23,
    AccuracyMod = 24,
    MaximumVelocity = 26,   // missile launcher launch speed (m/s); known once appraised
    WeaponDefense = 29,
    UseRadius = 54,
    WeaponOffense = 62,
    DamageMod = 63,
    PowerLevel = 92,
    AccuracyLevel = 93,
}

// ── Combat mode int constants (matches acclient.exe CM_Combat enum) ────────

public static class CombatMode
{
    public const int NonCombat = 1;
    public const int Melee = 2;
    public const int Missile = 4;
    public const int Magic = 8;
}

// ── WorldObject stub ───────────────────────────────────────────────────────
// TODO: Populate from OnCreateObject + TryGetObjectName/Position events

public class WorldObject
{
    public int Id { get; }
    public string Name { get; }
    public AcObjectClass ObjectClass { get; }
    public int Container => Cache?.GetContainerId(Id) ?? 0;
    public int Wielder => Cache?.GetWielderId(Id) ?? 0;
    public int WieldedLocation => _wieldedLocationDirect >= 0 ? _wieldedLocationDirect : (Cache?.GetWieldedLocation(Id) ?? 0);

    // Direct override for items discovered by lightweight scan (bypasses cache)
    internal int _wieldedLocationDirect = -1;

    // Remote full-inventory capture (P1): stashed by WorldObjectCache during the direct-inventory
    // BFS walk so the snapshot is self-contained. _directContainerId/_directSlot come from the BFS
    // structure (the container we just enumerated + the item's index in its contents array) — more
    // reliable than a live Container read, which AutoCram showed can return 0/stale off-thread.
    internal int _directContainerId;        // parent container GUID (player or a side-pack), 0 if unset
    internal int _directSlot = -1;          // 0-based position in GetContainerContents(), -1 if unset
    public int DirectContainerId => _directContainerId;
    public int DirectSlot => _directSlot;

    public WorldObject(int id, string name, AcObjectClass objectClass = AcObjectClass.Unknown)
    {
        Id = id;
        Name = name ?? "";
        ObjectClass = objectClass;
    }

    // Set by WorldObjectCache when it creates/updates this object
    internal WorldObjectCache? Cache { get; set; }

    /// <summary>
    /// Values that answer Values() before any live read (AutoVendor: a vendor-list item
    /// built from the engine's vendor snapshot, or an item's known name). Null = live only.
    /// </summary>
    internal ItemPropertyOverlay? Overlay { get; set; }

    public int Values(LongValueKey key, int defaultValue) => Values((int)key, defaultValue);

    public int Values(int key, int defaultValue)
    {
        // T11 virtual keys are computed from the item's text, never stored on the object.
        if (RynthCore.Loot.T11.T11Keys.IsVirtual(key))
            return Loot.T11ItemSupport.VirtualValue(this, key, defaultValue);

        // Decal's synthetic keys that are a plain int property (MaxDamage = Damage 44, Coverage =
        // ClothingPriority 4, ...) read as that property, from the overlay or live. The icon and
        // spell ones are data ids: WorldObjectCache.GetIntProperty answers them.
        uint decalStype = WorldObjectCache.DecalIntStype(unchecked((uint)key));
        if (decalStype != 0)
            return Values(unchecked((int)decalStype), defaultValue);

        var o = Overlay;
        if (o != null)
        {
            if (o.Ints.TryGetValue(unchecked((uint)key), out int v)) return v;
            if (!o.LiveFallback) return Loot.T11ItemSupport.StrippedValue(this, key, defaultValue);
        }
        if (Cache == null) return Loot.T11ItemSupport.StrippedValue(this, key, defaultValue);

        // T11 appraisals omit the item-aug wield gate (158-160) and modifier-carried ratings
        // (370-379); an absent or zero value there falls back to what the item's text says.
        if (RynthCore.Loot.T11.T11Keys.IsStrippedKey(key))
        {
            int live = Cache.GetIntProperty(Id, (uint)key, int.MinValue);
            if (live != int.MinValue && live != 0) return live;
            return Loot.T11ItemSupport.StrippedValue(this, key, live == int.MinValue ? defaultValue : 0);
        }
        return Cache.GetIntProperty(Id, (uint)key, defaultValue);
    }

    public string Values(StringValueKey key, string defaultValue)
    {
        var o = Overlay;
        if (o != null)
        {
            if (o.Strings.TryGetValue((uint)key, out string? v)) return v;
            if (!o.LiveFallback) return NameOr(key, defaultValue);
        }
        string s = Cache?.GetStringProperty(Id, (uint)key, defaultValue) ?? defaultValue;
        return string.IsNullOrEmpty(s) ? NameOr(key, defaultValue) : s;
    }

    // The server doesn't put the name in the appraisal's string properties, so a
    // StringValue(Name) loot condition compared against "" and every name rule failed
    // (healing-kit Keep # rules never looted; 2026-09-28). Fall back to the object's name.
    private string NameOr(StringValueKey key, string defaultValue)
        => key == StringValueKey.Name && !string.IsNullOrEmpty(Name) ? Name : defaultValue;

    public double Values(DoubleValueKey key, double defaultValue)
    {
        var o = Overlay;
        if (o != null)
        {
            if (o.Doubles.TryGetValue((uint)key, out double v)) return v;
            if (!o.LiveFallback) return SlayerBonusOr(key, defaultValue);
        }
        double live = Cache?.GetDoubleProperty(Id, (uint)key, defaultValue) ?? defaultValue;
        return SlayerBonusOr(key, live);
    }

    /// <summary>
    /// SlayerDamageBonus (float 138) from the weapon's text when the server sent none: ACE never sends it, servers
    /// built on ACECustom write "- Shadow Slayer: 1.5x Damage" (2026-11-27, RynthCore.Loot.SlayerText). A sent value
    /// wins; any other key reads <paramref name="value"/>.
    /// </summary>
    private double SlayerBonusOr(DoubleValueKey key, double value)
    {
        if ((int)key != RynthCore.Loot.SlayerText.SlayerDamageBonusKey) return value;
        try
        {
            return RynthCore.Loot.SlayerText.Resolve((int)key, value,
                () => new string?[] { Values(StringValueKey.LongDesc, string.Empty), Values(StringValueKey.Use, string.Empty) });
        }
        catch { return value; }
    }
}

/// <summary>
/// Fixed property values for a <see cref="WorldObject"/>. With LiveFallback off, a key
/// that isn't here reads as the caller's default instead of the client object's value
/// (a vendor-list item carries only what the vendor snapshot holds).
/// </summary>
internal sealed class ItemPropertyOverlay
{
    public Dictionary<uint, int> Ints { get; } = new();
    public Dictionary<uint, string> Strings { get; } = new();
    public Dictionary<uint, double> Doubles { get; } = new();
    public bool LiveFallback { get; init; }
}

// ── SpellInfo stub ────────────────────────────────────────────────────────

public class SpellInfo
{
    public int Id { get; }
    public string Name { get; }

    /// <summary>
    /// Spell family — groups all tiers of the same spell (e.g. Strength Self I–VIII).
    /// Derived by stripping tier suffixes from the spell name.
    /// </summary>
    public int Family { get; }

    /// <summary>Spell LEVEL 1-8 (the roman-numeral tier of THIS spell), or 0 if not derivable.
    /// Roman suffix (e.g. "... VII"=7) first; else "Incantation of ..."=8 and tier-7 lore names=7.
    /// This is the spell's own level — distinct from the caster's highest castable tier.</summary>
    public int Level { get; }

    public SpellInfo(int id, string name)
    {
        Id = id;
        Name = name ?? "";
        Family = ComputeFamily(Name);
        Level = ComputeLevel(Name);
    }

    private static readonly string[] TierSuffixes =
    {
        " Self VIII", " Self VII", " Self VI", " Self V", " Self IV", " Self III", " Self II", " Self I",
        " Other VIII", " Other VII", " Other VI", " Other V", " Other IV", " Other III", " Other II", " Other I",
        " VIII", " VII", " VI", " V", " IV", " III", " II", " I",
    };

    /// <summary>
    /// Maps tier 7 lore names back to their base spell names so all tiers
    /// of the same spell produce the same family hash. Without this,
    /// "Inferno's Bane" (tier 7) and "Incantation of Flame Bane" (tier 8)
    /// would hash to different families, breaking timer lookups.
    /// </summary>
    private static readonly Dictionary<string, string> LoreToBase = new(StringComparer.OrdinalIgnoreCase)
    {
        // Creature buffs
        { "Might of the Lugians", "Strength" },
        { "Preservance", "Endurance" }, { "Perseverance", "Endurance" },
        { "Honed Control", "Coordination" },
        { "Hastening", "Quickness" },
        { "Inner Calm", "Focus" },
        { "Mind Blossom", "Willpower" },
        { "Aura of Defense", "Invulnerability" },
        { "Aura of Deflection", "Impregnability" },
        { "Aura of Resistance", "Magic Resistance" },
        // Life protections
        { "Executor's Blessing", "Armor" },
        { "Caustic Blessing", "Acid Protection" },
        { "Blessing of the Blade Turner", "Blade Protection" },
        { "Blessing of the Mace Turner", "Bludgeoning Protection" },
        { "Icy Blessing", "Cold Protection" },
        { "Fiery Blessing", "Fire Protection" },
        { "Storm's Blessing", "Lightning Protection" },
        { "Blessing of the Arrow Turner", "Piercing Protection" },
        { "Battlemage's Blessing", "Mana Renewal" },
        { "Robustify", "Regeneration" },
        { "Unflinching Persistence", "Rejuvenation" }, { "Unfinching Persistance", "Rejuvenation" },
        { "Adja's Intervention", "Heal" },
        { "Robustification", "Revitalize" },
        { "Meditative Trance", "Stamina to Mana" },
        { "Rushed Recovery", "Stamina to Health" },
        // Skill masteries
        { "Topheron's Blessing", "Monster Attunement" },
        { "Kaluhc's Blessing", "Person Attunement" },
        { "Aliester's Blessing", "Arcane Enlightenment" },
        { "Jibril's Blessing", "Armor Tinkering Expertise" },
        { "Yoshi's Blessing", "Item Tinkering Expertise" },
        { "Koga's Blessing", "Weapon Tinkering Expertise" },
        { "Nuhmudira's Blessing", "Mana Conversion Mastery" },
        { "Blessing of T'ing", "Two Handed Combat Mastery" },
        { "Celdiseth's Blessing", "Magic Item Tinkering Expertise" },
        { "Saladur's Blessing", "Sprint" },
        { "Jahannan's Blessing", "Jumping Mastery" },
        { "Odif's Blessing", "Fealty" }, { "Odif's Boon", "Fealty" },
        { "Ar-Pei's Blessing", "Leadership Mastery" },
        { "Ketnan's Blessing", "Deception Mastery" },
        { "Avalenne's Blessing", "Healing Mastery" },
        { "Oswald's Blessing", "Lockpick Mastery" },
        { "Morimoto's Blessing", "Cooking Mastery" },
        { "Lilitha's Blessing", "Fletching Mastery" },
        { "Silencia's Blessing", "Alchemy Mastery" },
        { "Adja's Blessing", "Creature Enchantment Mastery" },
        { "Celcynd's Blessing", "Item Enchantment Mastery" },
        { "Harlune's Blessing", "Life Magic Mastery" },
        { "Hieromancer's Blessing", "War Magic Mastery" },
        // Weapon auras
        { "Aura of Infected Caress", "Blood Drinker" },
        { "Aura of Mystic's Blessing", "Hermetic Link" },
        { "Aura of Elysa's Sight", "Heart Seeker" },
        { "Aura of Infected Spirit Carress", "Spirit Drinker" },
        { "Aura of Infected Spirit Caress", "Spirit Drinker" },
        { "Aura of Atlan's Alacrity", "Swift Killer" },
        { "Aura of Cragstone's Will", "Defender" },
        // Armor banes
        { "Brogard's Defiance", "Impenetrability" },
        { "Olthoi's Bane", "Acid Bane" },
        { "Swordsman's Bane", "Blade Bane" }, { "Swordman's Bane", "Blade Bane" },
        { "Tusker's Bane", "Bludgeoning Bane" },
        { "Inferno's Bane", "Flame Bane" },
        { "Gelidite's Bane", "Frost Bane" },
        { "Astyrrian's Bane", "Lightning Bane" },
        { "Archer's Bane", "Piercing Bane" },
    };

    // Derive the spell's own level (1-8). Roman suffix wins; else an "Incantation of ..."
    // form is level 8 and a recognized tier-7 lore name is level 7. 0 = not derivable.
    private static int ComputeLevel(string spellName)
    {
        if (string.IsNullOrEmpty(spellName)) return 0;
        int sp = spellName.TrimEnd().LastIndexOf(' ');
        if (sp >= 0)
        {
            switch (spellName.Trim()[(sp + 1)..].ToUpperInvariant())
            {
                case "I":    return 1;
                case "II":   return 2;
                case "III":  return 3;
                case "IV":   return 4;
                case "V":    return 5;
                case "VI":   return 6;
                case "VII":  return 7;
                case "VIII": return 8;
            }
        }
        if (spellName.StartsWith("Incantation of ", StringComparison.OrdinalIgnoreCase)) return 8;
        if (LoreToBase.ContainsKey(spellName.Trim())) return 7;
        return 0;
    }

    private static int ComputeFamily(string spellName)
    {
        string n = spellName;

        // 1. Strip tier suffixes (e.g. " Self VII", " VIII")
        foreach (var s in TierSuffixes)
        {
            if (n.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            { n = n[..^s.Length].Trim(); break; }
        }

        // 2. Map tier 7 lore names to base names BEFORE stripping prefixes,
        //    since lore names like "Aura of Infected Caress" include the prefix.
        if (LoreToBase.TryGetValue(n, out string? baseName))
            n = baseName;

        // 3. Strip "Incantation of " and "Aura of " prefixes (handles
        //    "Aura of Incantation of X Self" layered prefix forms)
        bool changed = true;
        while (changed)
        {
            changed = false;
            if (n.StartsWith("Incantation of ", StringComparison.OrdinalIgnoreCase))
            { n = n[15..].Trim(); changed = true; }
            if (n.StartsWith("Aura of ", StringComparison.OrdinalIgnoreCase))
            { n = n[8..].Trim(); changed = true; }
        }

        // 3b. The spell data spells tiers 1-6 and 8 of the bludgeon bane "Bludgeon Bane";
        //     tier 7 (Tusker's Bane) maps to "Bludgeoning Bane". One family for all.
        if (n.Equals("Bludgeon Bane", StringComparison.OrdinalIgnoreCase))
            n = "Bludgeoning Bane";

        // 4. Strip " Self" / " Other" target suffixes, then lowercase
        n = n.Replace(" Self", "").Replace(" Other", "").Trim().ToLowerInvariant();

        // FNV-1a — deterministic across sessions (String.GetHashCode is randomized in .NET 5+)
        unchecked
        {
            int hash = (int)2166136261u;
            foreach (char c in n)
                hash = (hash ^ c) * 16777619;
            return (int)((uint)hash & 0x7FFFFFFF); // strip sign bit, keep positive
        }
    }
}

// ── SpellTable stub ────────────────────────────────────────────────────────
// Backed by SpellDatabase (embedded SpellData.txt)

public static class SpellTableStub
{
    public static SpellInfo? GetById(int spellId)
    {
        string name = SpellDatabase.GetSpellNameOrId(spellId);
        // GetSpellNameOrId returns the id as a string if not found
        if (name == spellId.ToString()) return null;
        return new SpellInfo(spellId, name);
    }
}

// ── Character skills ───────────────────────────────────────────────────────
// Reads live skill data via CACQualities::InqSkillLevel / InqSkillAdvancementClass.
// SKILL_ADVANCEMENT_CLASS: UNDEF=0, UNTRAINED=1, TRAINED=2, SPECIALIZED=3.

public class CharacterSkillInfo
{
    public int Training { get; }
    public int Buffed { get; }

    public CharacterSkillInfo(int training, int buffed)
    {
        Training = training;
        Buffed   = buffed;
    }
}

public class CharacterSkills
{
    private readonly RynthCore.PluginSdk.RynthCoreHost _host;
    private uint _playerId;

    // Last successful (training, buffed) read per skill. The host call can
    // transiently fail before the engine seeds the player qualities ptr; a
    // failed read is NOT the same as "skill untrained" and must not be
    // reported as (0,0) (that pins ComputeTier to tier 1 and trips
    // IsSkillUsable false → bot casts level-1 spells and runs unbuffed).
    private readonly Dictionary<AcSkillType, CharacterSkillInfo> _lastGood = new();
    private bool _loggedReadFailure;

    public CharacterSkills(RynthCore.PluginSdk.RynthCoreHost host)
    {
        _host = host;
    }

    public void SetPlayerId(uint playerId) => _playerId = playerId;

    public CharacterSkillInfo this[AcSkillType skill]
    {
        get
        {
            if (_playerId == 0 || !_host.HasGetObjectSkill)
                return new CharacterSkillInfo(2, 250); // fallback stubs

            uint stype = AcSkillTypeToSTypeSkill(skill);
            if (stype == 0)
                return new CharacterSkillInfo(2, 250);

            if (_host.TryGetObjectSkill(_playerId, stype, out int buffed, out int training))
            {
                bool hadGood = _lastGood.TryGetValue(skill, out var prev);

                // A "successful" read of buffed <= 0 for a skill that is
                // trained, or that previously read a real value, is an engine
                // qualities artifact — not a legitimate skill level. A live,
                // trained, in-world skill's buffed value (base + attributes +
                // augs + enchantments) is never literally 0; the engine can
                // momentarily return success+0 when InqSkill transiently
                // fails during a state transition, or the off-thread snapshot
                // serves a briefly-zeroed entry. Trusting it here would poison
                // _lastGood with (training, 0) permanently → ComputeTier pins
                // to tier 1 → war magic collapses to level-1 streaks for the
                // rest of the session. Reject it: keep last-good (self-heals
                // the instant a real value returns), else the capable stub.
                // A genuinely untrained skill (training < 2, never any good
                // read) still flows through with its real value as before —
                // the training-based gates exclude it, not this.
                bool zeroArtifact = buffed <= 0 &&
                    (training >= 2 || (hadGood && prev.Buffed > 0));

                if (!zeroArtifact)
                {
                    var info = new CharacterSkillInfo(training, buffed);
                    _lastGood[skill] = info;
                    return info;
                }

                if (hadGood)
                    return prev;

                if (!_loggedReadFailure)
                {
                    _loggedReadFailure = true;
                    _host.Log($"[RynthAi] CharacterSkills: host returned success+buffed=0 for trained skill {skill} (player=0x{_playerId:X8}, stype={stype}, training={training}) — engine qualities artifact, not a real level. Using capable-stub fallback until a real read lands (NOT collapsing tier).");
                }
                return new CharacterSkillInfo(2, 250);
            }

            // Host read failed. Prefer the last good read; if we never had
            // one, fall back to the same "assume capable" stub the other
            // unknown-state branches use so the bot stays functional rather
            // than silently dropping to tier-1/unbuffed. Surface it once.
            if (_lastGood.TryGetValue(skill, out var cached))
                return cached;

            if (!_loggedReadFailure)
            {
                _loggedReadFailure = true;
                _host.Log($"[RynthAi] CharacterSkills: host skill read failed (player=0x{_playerId:X8}, skill={skill}, stype={stype}) — engine player-qualities ptr likely not seeded. Using capable-stub fallback until a real read lands.");
            }
            return new CharacterSkillInfo(2, 250);
        }
    }

    /// <summary>
    /// Maps AcSkillType to AC's internal STypeSkill sequential enum values
    /// (from Chorizite STypes.cs STypeSkill enum, 0-based sequential).
    /// </summary>
    public static uint AcSkillTypeToSTypeSkill(AcSkillType skill) => skill switch
    {
        AcSkillType.MeleeDefense         => 6,
        AcSkillType.MissileDefense       => 7,
        AcSkillType.MagicDefense         => 15,
        AcSkillType.ItemEnchantment      => 32,
        AcSkillType.LifeMagic            => 33,
        AcSkillType.CreatureEnchantment  => 31,
        AcSkillType.WarMagic             => 34,
        AcSkillType.VoidMagic            => 43,
        AcSkillType.HeavyWeapons         => 44,
        AcSkillType.LightWeapons         => 45,
        AcSkillType.FinesseWeapons       => 46,
        AcSkillType.MissileWeapons       => 47,
        AcSkillType.TwoHandedCombat      => 41,
        AcSkillType.Shield               => 48,
        AcSkillType.DualWield            => 49,
        AcSkillType.Recklessness         => 50,
        AcSkillType.SneakAttack          => 51,
        AcSkillType.DirtyFighting        => 52,
        AcSkillType.ArcaneLore           => 14,
        AcSkillType.ArmorTinkering       => 29,
        AcSkillType.ItemTinkering        => 18,
        AcSkillType.MagicItemTinkering   => 30,
        AcSkillType.WeaponTinkering      => 28,
        AcSkillType.Salvaging            => 40,
        AcSkillType.Run                  => 24,
        AcSkillType.Jump                 => 22,
        AcSkillType.Loyalty              => 36,
        AcSkillType.Leadership           => 35,
        AcSkillType.Deception            => 20,
        AcSkillType.Healing              => 21,
        AcSkillType.Lockpick             => 23,
        AcSkillType.Cooking              => 39,
        AcSkillType.Fletching            => 37,
        AcSkillType.Alchemy              => 38,
        AcSkillType.ManaConversion       => 16,
        AcSkillType.AssessCreature       => 27,
        AcSkillType.AssessPerson         => 19,
        AcSkillType.Summoning            => 54,
        _                                => 0,
    };
}

// ── Enchantment stub ───────────────────────────────────────────────────────

public class EnchantmentInfo
{
    public int SpellId { get; }
    public double TimeRemaining { get; }
    public EnchantmentInfo(int spellId, double timeRemaining) { SpellId = spellId; TimeRemaining = timeRemaining; }
}

// ── Player vitals cache ────────────────────────────────────────────────────
// Updated from OnUpdateHealth + periodic TryGetPlayerVitals polls

public class PlayerVitalsCache
{
    private uint _maxHealth, _currentHealth;

    public uint MaxHealth
    {
        get => _maxHealth;
        set { if (value != _maxHealth) ServerFullHealth = 0; _maxHealth = value; }
    }

    public uint CurrentHealth
    {
        get => _currentHealth;
        set { if (ServerFullHealth != 0 && value > ServerFullHealth) ServerFullHealth = 0; _currentHealth = value; }
    }

    public uint MaxMana { get; set; }
    public uint CurrentMana { get; set; }
    public uint MaxStamina { get; set; }
    public uint CurrentStamina { get; set; }

    /// <summary>
    /// The health a heal spell found full ("... and restore 0 points of your health") while the max
    /// reading was higher: the server's own max. 0 = none. Dropped when the max reading changes or
    /// health reads above it (then it wasn't the max). R-20261210-201829-8231: health read 92% of a
    /// max the server never healed to, Top Off HP 95% cast Heal Self V for 0 points 20 times in a row.
    /// </summary>
    public uint ServerFullHealth { get; private set; }

    /// <summary>A heal spell restored 0 points of health: health as read now is full. False when the reading already says so.</summary>
    public bool NoteHealthFull()
    {
        if (_maxHealth == 0 || _currentHealth == 0 || _currentHealth >= _maxHealth) return false;
        ServerFullHealth = _currentHealth;
        return true;
    }

    /// <summary>The max health percentages are read against: the server's own when a 0-point heal showed it.</summary>
    public uint EffectiveMaxHealth => ServerFullHealth != 0 ? ServerFullHealth : _maxHealth;

    public int HealthPct
    {
        get
        {
            uint max = EffectiveMaxHealth;
            return max > 0 ? (int)(Math.Min(_currentHealth, max) * 100u / max) : 100;
        }
    }
    public int ManaPct => MaxMana > 0 ? (int)(CurrentMana * 100u / MaxMana) : 100;
    public int StaminaPct => MaxStamina > 0 ? (int)(CurrentStamina * 100u / MaxStamina) : 100;
}
