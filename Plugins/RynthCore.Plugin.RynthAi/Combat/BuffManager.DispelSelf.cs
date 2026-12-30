using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Cast Dispel Self (R-20261228-020426-83c2: the setting was saved and did nothing). A debuff on you
/// (<see cref="DispellableDebuffs"/>, as for the dispel items): the best known dispel on yourself.
///
///   * Only a dispel that takes harmful spells off (<see cref="IsHarmfulDispel"/>), by spell id: the two others
///     of the same name take your own buffs off.
///   * The one that reaches the most of the debuffs (its school, and their level) and costs the least mana,
///     among those the skill, the components and the mana allow.
///   * After your own heals, before Heal Others and the buffs. In a fight only in Magic stance: no weapon is
///     put away for it, it goes when the fight is over.
///   * <see cref="DispelGapMs"/> between two casts. A debuff still on after <see cref="DispelSelfTriesMax"/>
///     casts (fizzles count) is left alone until it goes off by itself.
/// </summary>
public partial class BuffManager
{
    public const string LabelDispel = "Dispelling";
    internal const int DispelSelfTriesMax = 3;
    private const double DispelSelfBackoffMs = 5_000;

    private DateTime _dispelSelfReadAt = DateTime.MinValue;
    private DateTime _dispelSelfCastAt = DateTime.MinValue;
    private DateTime _dispelSelfBackoffUntil = DateTime.MinValue;
    private (int Spell, uint[] On)? _dispelSelfPick;
    private readonly Dictionary<uint, int> _dispelSelfTries = new();
    private string _dispelSelfLastNo = "";

    /// <summary>A debuff on you that a known dispel can take off now (part of WantsVitalRecharge). Read once a second.</summary>
    internal bool WantsDispelSelfNow()
    {
        if (!_settings.CastDispelSelf || !_settings.IsMacroRunning || !_host.HasReadPlayerEnchantments) return false;
        var now = RynthClock.Now;
        if (now < _dispelSelfBackoffUntil || (now - _dispelSelfCastAt).TotalMilliseconds < DispelGapMs) return false;
        if (_dispelUsedOn.Length > 0) return false;   // a dispel item was just used: see what it took off first
        if (CurrentCombatMode != CombatMode.Magic && InCombatNow()) return false;
        if ((now - _dispelSelfReadAt).TotalMilliseconds >= DispelReadMs)
        {
            _dispelSelfReadAt = now;
            try { _dispelSelfPick = PickDispelSelf(); }
            catch (Exception ex) { _dispelSelfPick = null; DispelSelfNo("couldn't be worked out: " + ex.Message); }
        }
        return _dispelSelfPick != null;
    }

    /// <summary>The dispel step (HeartbeatCore). True when it cast or is mid-step (a wand swap): the tick is used.</summary>
    internal bool CheckDispelSelf()
    {
        if (!WantsDispelSelfNow() || _dispelSelfPick is not { } pick) return false;
        string spell = SpellName((uint)pick.Spell);
        string on = string.Join(", ", pick.On.Take(4).Select(SpellName)) + (pick.On.Length > 4 ? $" and {pick.On.Length - 4} more" : "");
        bool handled = CastVital(pick.Spell, (uint)_host.GetPlayerId(), LabelDispel, spell, out bool sent);
        if (sent)
        {
            _dispelSelfCastAt = RynthClock.Now;
            _dispelSelfReadAt = DateTime.MinValue;
            _dispelSelfPick = null;
            _dispelSelfLastNo = "";
            foreach (uint id in pick.On) _dispelSelfTries[id] = _dispelSelfTries.GetValueOrDefault(id) + 1;
            _host.Log($"[RynthAi] Dispel: casting {spell} (id {pick.Spell}) on {on}.");
            return true;
        }
        if (handled) return true;
        _dispelSelfPick = null;
        _dispelSelfBackoffUntil = RynthClock.Now.AddMilliseconds(DispelSelfBackoffMs);
        DispelSelfNo($"{spell} not cast on {on}: {_vitalWhy}");
        return false;
    }

    private (int Spell, uint[] On)? PickDispelSelf()
    {
        var active = ReadActiveSpellIds();
        foreach (uint gone in _dispelSelfTries.Keys.Where(k => !active.Contains(k)).ToList()) _dispelSelfTries.Remove(gone);
        var debuffs = DispellableDebuffs(active, _dispelSelfTries.Where(t => t.Value >= DispelSelfTriesMax).Select(t => t.Key).ToHashSet());
        if (debuffs.Count == 0) return null;

        _spellManager.RefreshKnownSpells();
        (int Spell, uint[] On)? best = null;
        int bestMana = 0;
        foreach (var c in SpellCatalog.All)
        {
            if (c.Target != "Self" || !IsHarmfulDispel(c) || !_spellManager.IsKnownSpellId(c.Id)) continue;
            var skill = SpellCatalog.SkillForSchool(c.School);
            if (!IsSkillUsable(skill) || c.Level > _spellManager.GetHighestBuffSpellTier(skill) || LevelLacksComponents(c.Id)) continue;
            if (_vitals.MaxMana > 0 && c.Mana > _vitals.CurrentMana) continue;
            uint[] on = debuffs.Where(d => Reaches(c, SpellCatalog.Get((int)d))).ToArray();
            if (on.Length == 0 || best is { } b && (on.Length < b.On.Length || on.Length == b.On.Length && c.Mana >= bestMana)) continue;
            best = (c.Id, on);
            bestMana = c.Mana;
        }
        if (best == null)
            DispelSelfNo($"{string.Join(", ", debuffs.Take(4).Select(SpellName))} on you, but no dispel you know reaches it and can be cast now (skill, components, mana)");
        return best;
    }

    /// <summary>The dispel's school and level take this debuff in ("... of level 6 or lower": its power, 50 a level).</summary>
    internal static bool Reaches(SpellCatalogEntry dispel, SpellCatalogEntry? debuff) =>
        debuff != null && debuff.Level <= dispel.Power / 50
        && (dispel.Name.Contains("All Magic", StringComparison.OrdinalIgnoreCase) || dispel.School == debuff.School);

    /// <summary>Why nothing is cast, logged once per reason.</summary>
    private void DispelSelfNo(string why)
    {
        if (why == _dispelSelfLastNo) return;
        _dispelSelfLastNo = why;
        _host.Log("[RynthAi] Dispel: " + why + ".");
    }
}
