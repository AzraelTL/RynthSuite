using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Dispel items. One on the Consumables list (type "Dispel": Infinite Leaftide's Rune of Dispel), used on
/// yourself when a debuff is on you (R-20261219-222925-24de; the owner, 12-20: "We can accept the rune
/// of dispel as a consumable").
///
///   * A debuff is a spell on the player the spell catalog calls one (Vulnerability, Imperil, the Void
///     damage-over-time spells...). Mire Foot is never one (a rune doesn't help against it). Vitae is
///     no debuff in the catalog.
///   * One use, then <see cref="DispelVerifyMs"/> to see it work. A debuff still on after a use is
///     one the item doesn't take off: it isn't counted again this session, so the rune is never used
///     over and over on it.
///   * <see cref="DispelGapMs"/> between two uses. Nothing is used with no dispel item carried.
///   * A listed one is always used. With Use Dispel Items on (it did nothing before,
///     R-20261228-020426-83c2), so is any other in the pack: see <see cref="IsPackDispelItem"/>.
/// </summary>
public partial class BuffManager
{
    internal const double DispelGapMs = 10_000;
    internal const double DispelVerifyMs = 2_500;
    private const double DispelReadMs = 1_000;

    private DateTime _dispelReadAt = DateTime.MinValue;
    private DateTime _dispelUsedAt = DateTime.MinValue;
    private uint[] _dispelUsedOn = Array.Empty<uint>();
    private readonly HashSet<uint> _dispelStays = new();

    /// <summary>A Rune of Dispel, or any rune named for a dispel.</summary>
    internal static bool IsDispelItemName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Contains("Dispel", StringComparison.OrdinalIgnoreCase)
        && name.Contains("Rune", StringComparison.OrdinalIgnoreCase);

    /// <summary>The debuffs on you now a dispel item may take off (see the class notes).</summary>
    internal static List<uint> DispellableDebuffs(IEnumerable<uint> active, ICollection<uint> stays)
    {
        SpellCatalog.EnsureLoaded();
        var list = new List<uint>();
        foreach (uint id in active)
        {
            if (stays.Contains(id)) continue;
            SpellCatalogEntry? c = SpellCatalog.Get(unchecked((int)id));
            if (c == null || !c.IsDebuff) continue;
            if (c.Name.Contains("Mire Foot", StringComparison.OrdinalIgnoreCase)) continue;
            if (!list.Contains(id)) list.Add(id);
        }
        return list;
    }

    /// <summary>Uses a listed dispel item when a debuff is on you. True when one was used this tick.</summary>
    internal bool TryDispelItem()   // internal for the host tests (DispelItemTests)
    {
        if (_worldObjectCache == null || !_host.HasReadPlayerEnchantments) return false;
        var rules = _settings.ConsumableRules.Where(r => r.Type.Equals("Dispel", StringComparison.OrdinalIgnoreCase)).ToList();
        if (rules.Count == 0 && !_settings.UseDispelItems) return false;
        var now = RynthClock.Now;
        if ((now - _dispelReadAt).TotalMilliseconds < DispelReadMs) return false;
        _dispelReadAt = now;

        var active = ReadActiveSpellIds();
        if (_dispelUsedOn.Length > 0 && (now - _dispelUsedAt).TotalMilliseconds >= DispelVerifyMs)
        {
            foreach (uint id in _dispelUsedOn)
                if (active.Contains(id) && _dispelStays.Add(id))
                    _host.Log($"[RynthAi] Dispel: {SpellName(id)} stayed on after the dispel item; not counted again this session.");
            _dispelUsedOn = Array.Empty<uint>();
        }
        if (_dispelUsedOn.Length > 0) return false;   // the last use hasn't been looked at yet
        if ((now - _dispelUsedAt).TotalMilliseconds < DispelGapMs) return false;

        var debuffs = DispellableDebuffs(active, _dispelStays);
        if (debuffs.Count == 0) return false;

        foreach (var item in DispelItems(rules))
        {
            if (_fastVitalTick) return false;
            if (HeldCastBlocksItemUse(out _)) return false;
            string names = string.Join(", ", debuffs.Take(4).Select(SpellName)) + (debuffs.Count > 4 ? $" and {debuffs.Count - 4} more" : "");
            _host.Log($"[RynthAi] Dispel: using {item.Name} on {names}.");
            if (!_host.UseFor(unchecked((uint)item.Id), "Buff", $"dispel: {item.Name} on {names}")) return false;
            _dispelUsedAt = now;
            _dispelUsedOn = debuffs.ToArray();
            _lastCastAttempt = now;
            return true;
        }
        return false;
    }

    /// <summary>The dispel items to use, in order: the listed ones, then (Use Dispel Items) any other in the pack.</summary>
    private IEnumerable<WorldObject> DispelItems(List<ConsumableRule> rules)
    {
        foreach (var rule in rules)
            if (ConsumableLookup.Resolve(_worldObjectCache!, rule) is WorldObject listed) yield return listed;
        if (!_settings.UseDispelItems) yield break;
        foreach (var wo in _worldObjectCache!.GetDirectInventory(forceRefresh: false))
            if (IsPackDispelItem(wo)) yield return wo;
    }

    /// <summary>
    /// A dispel item by its name (a Rune of Dispel) or by the spell its use casts, when that one takes only
    /// harmful spells off (<see cref="IsHarmfulDispel"/>). Never a scroll (using it reads it), nor
    /// anything worn or wielded, whose spell isn't cast by using it.
    /// </summary>
    internal bool IsPackDispelItem(WorldObject wo)
    {
        if (wo.ObjectClass is AcObjectClass.Scroll or AcObjectClass.Book or AcObjectClass.WandStaffOrb or AcObjectClass.MeleeWeapon
            or AcObjectClass.MissileWeapon or AcObjectClass.Armor or AcObjectClass.Clothing or AcObjectClass.Jewelry
            or AcObjectClass.SpellComponent or AcObjectClass.Container) return false;
        if (wo.Name != null && wo.Name.StartsWith("Scroll", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsDispelItemName(wo.Name)) return true;
        return _host.HasGetObjectDataIdProperty
            && _host.TryGetObjectDataIdProperty(unchecked((uint)wo.Id), STypeDidSpell, out uint spell)
            && spell != 0 && spell < 0x10000 && SpellCatalog.Get((int)spell) is { } c && IsHarmfulDispel(c);
    }

    /// <summary>
    /// A dispel that takes only harmful ("negative") spells off a character. Three dispels share each name
    /// ("Nullify All Magic Self": harmful, helpful, or both), so it goes by the catalog's text, never the name:
    /// the other two would strip the player's own buffs.
    /// </summary>
    internal static bool IsHarmfulDispel(SpellCatalogEntry c) =>
        c.FamilyName == "Dispel" && (c.Target is "Self" or "Other")
        && c.Description.Contains(" negative ", StringComparison.OrdinalIgnoreCase);

    private static string SpellName(uint id) =>
        SpellCatalog.Get(unchecked((int)id))?.Name ?? SpellTableStub.GetById(unchecked((int)id))?.Name ?? $"spell {id}";
}
