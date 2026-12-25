using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Which items the armor and weapon spell timers stand for. A self-cast of Impenetrability or a
/// Bane prints one "You cast X on &lt;item&gt;" line per worn piece, and one timer per spell family is
/// what buffing reads (_itemSpellTimers, saved in bufftimers.txt). Each line is now also kept by
/// item name, and the family's timer is the earliest of them, so:
///
///   * a spell cast by hand on one piece no longer marks the rest of the armor fresh;
///   * a spell cast on something that isn't worn (another player's gear, a piece in a pack) is not
///     counted as your armor, when the worn items can be read;
///   * "..., but it is surpassed by Y" records nothing.
///
/// The per-item records are for this session only: a restored timer stands for "the rest".
/// </summary>
public partial class BuffManager
{
    /// <summary>spell family -> item name ("" = a timer restored or recorded before the names) -> record.</summary>
    private readonly Dictionary<int, Dictionary<string, ItemSpellRecord>> _itemTargets = new();
    // When our own self-cast of a family first answered: its other items' lines follow at once.
    private readonly Dictionary<int, DateTime> _ownItemCastAt = new();
    private const double OwnItemLinesWindowSec = 5;
    /// <summary>A family with a stronger spell already on the item rests this long before another try.</summary>
    private const double SurpassedRestSec = 600;

    private bool OwnItemLinesArriving(int family) =>
        _ownItemCastAt.TryGetValue(family, out DateTime at)
        && (RynthClock.Now - at).TotalSeconds is >= 0 and < OwnItemLinesWindowSec;

    /// <summary>The first line of our own self-cast: it replaces what every item had.</summary>
    private void BeginOwnItemCast(int family)
    {
        if (!OwnItemLinesArriving(family)) _itemTargets.Remove(family);
        _ownItemCastAt[family] = RynthClock.Now;
    }

    private void ForgetItemTargets()
    {
        _itemTargets.Clear();
        _ownItemCastAt.Clear();
    }

    /// <summary>The names of what the player wears and wields; empty when they can't be read.</summary>
    private HashSet<string> WornItemNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cache = _worldObjectCache;
        if (cache == null) return names;
        foreach (var wo in cache.GetDirectInventory())
            if (wo.Name.Length > 0 && WorldObjectCache.IsWieldedByPlayer(_host, wo))
                names.Add(wo.Name);
        return names;
    }

    private bool IsOwnName(string target)
    {
        if (target.Equals("yourself", StringComparison.OrdinalIgnoreCase)) return true;
        int me = unchecked((int)_host.GetPlayerId());
        string? name = me != 0 ? _worldObjectCache?[me]?.Name : null;
        return name != null && target.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One "You cast X on &lt;target&gt;" line for an armor or weapon spell. <paramref name="own"/>: it
    /// answers the self-cast buffing is waiting on. False when it is not on your gear.
    /// </summary>
    private bool RecordItemTarget(SpellInfo spell, string target, ItemSpellRecord record, bool own,
                                  out ItemSpellRecord familyRecord)
    {
        familyRecord = record;
        int family = spell.Family;
        if (own) BeginOwnItemCast(family);

        if (target.Length == 0 || IsOwnName(target))
        {
            _itemTargets.Remove(family);   // no item named: the whole family
            return true;
        }

        var worn = WornItemNames();
        bool ourCast = own || OwnItemLinesArriving(family);
        if (!ourCast && worn.Count > 0 && !worn.Contains(target))
        {
            _host.Log($"[BuffDiag] '{spell.Name}' on '{target}' is not on anything you wear: your armor and weapon timers are unchanged.");
            return false;
        }

        if (!_itemTargets.TryGetValue(family, out var items))
        {
            items = new Dictionary<string, ItemSpellRecord>(StringComparer.OrdinalIgnoreCase);
            _itemTargets[family] = items;
            // A cast that isn't ours says nothing of the other items: they keep the timer held.
            if (!ourCast && _itemSpellTimers.TryGetValue(family, out ItemSpellRecord? held) && held.ExpiresAt > RynthClock.Now)
                items[""] = held;
        }
        items[target] = record;

        ItemSpellRecord earliest = record;
        int level = record.SpellLevel;
        foreach (var kvp in items)
        {
            if (kvp.Key.Length > 0 && worn.Count > 0 && !worn.Contains(kvp.Key)) continue;   // taken off
            level = Math.Min(level, kvp.Value.SpellLevel);
            if (kvp.Value.ExpiresAt < earliest.ExpiresAt) earliest = kvp.Value;
        }
        familyRecord = new ItemSpellRecord
        {
            CastAt = earliest.CastAt, ExpiresAt = earliest.ExpiresAt,
            SpellName = earliest.SpellName, SpellLevel = level,
        };
        return true;
    }

    /// <summary>
    /// "You cast X on Y, but it is surpassed by Z": nothing of ours is on Y. With no timer left that
    /// would keep buffing off the family, it rests, or it would be cast again and again. A line of
    /// the same cast that does land on another item ends the rest.
    /// </summary>
    private void NoteItemSurpassed(SpellInfo spell, string target, bool own)
    {
        int family = spell.Family;
        if (own) BeginOwnItemCast(family);
        int window = Math.Max(_settings.RebuffSecondsRemaining, _settings.RebuffTopOffSecondsRemaining);
        if (_itemSpellTimers.TryGetValue(family, out ItemSpellRecord? held)
            && (held.ExpiresAt - RynthClock.Now).TotalSeconds > window)
            return;
        _buffFailCooldownUntil[family] = RynthClock.Now.AddSeconds(SurpassedRestSec);
        _host.Log($"[BuffDiag] '{spell.Name}' on '{target}' is surpassed by a stronger spell: not recorded, rests {SurpassedRestSec / 60:0} min.");
    }
}
