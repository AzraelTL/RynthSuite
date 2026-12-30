using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// A buff that an item in the hand gives, and the rebuff run that casts nothing (2026-12-30).
///
/// The report: a melee character whose buffing wand has Hermetic Link on it, with "Cast buffs even
/// when an item gives them" off. The wand's Hermetic Link is a permanent enchantment on the player
/// only while the wand is in the hand. Sword out: the family has no entry, so a rebuff is due. The
/// run takes the wand out: the entry is back and counts as on, so the run casts nothing and ends.
/// Combat takes the sword out: due again. Every five seconds, 38 runs in a row, and no attack
/// between them, because Buffing outranks Combat.
///
///   * The cure. A permanent entry seen while an item was in the hand, gone while that item is in a
///     pack: the item gives it, and it is back the moment the item is. It counts as on, at the level
///     it was seen at. Hand slots only (the slots the bot itself swaps): a buff from armor that was
///     taken off is gone until someone puts the armor on, and is cast as before. When every item
///     held then is in the hand again and the buff still isn't there, it wasn't theirs: forgotten.
///     Only with CastBuffsOverItemBuffs off; on, an item's buff never satisfies a family at all.
///   * The backstop. An automatic run that casts nothing, twice in a row for the same family, rests
///     that family for EmptyRunRestSec, whatever the cause, so nothing of this shape can hold
///     Buffing over Combat again. A run that casts anything clears the count.
/// </summary>
public partial class BuffManager
{
    private sealed class HeldGrant
    {
        public int[] Held = Array.Empty<int>();
        public int Level;
        public string Name = "";
    }

    // family -> the permanent entry last seen, and what was in the hands then.
    private readonly Dictionary<int, HeldGrant> _heldGrants = new();
    // The families whose item is put away now (worked out at each live read).
    private readonly Dictionary<int, HeldGrant> _heldGrantAway = new();
    private readonly HashSet<int> _heldGrantLogged = new();

    /// <summary>Automatic runs in a row that cast nothing, per family that started them.</summary>
    private readonly Dictionary<int, int> _emptyRunStrikes = new();
    private readonly List<int> _runStartedBy = new();
    internal const int EmptyRunsToRest = 2;
    internal const double EmptyRunRestSec = 600;

    /// <summary>Tests and /ra buffs: the family is given by a held item that is in a pack now.</summary>
    internal bool GivenByItemPutAway(int family) => _heldGrantAway.ContainsKey(family);

    /// <summary>
    /// <paramref name="spell"/>'s family is given, at the level we'd cast or better, by an item that was
    /// in the hand and is in a pack now: on again as soon as the item is, so nothing to cast.
    /// </summary>
    private bool ComesBackWithHeldItem(SpellInfo spell)
    {
        if (_settings.CastBuffsOverItemBuffs) return false;
        if (!_heldGrantAway.TryGetValue(spell.Family, out HeldGrant? g)) return false;
        return g.Level >= EffectiveTargetLevel(spell);
    }

    /// <summary>
    /// The live read's permanent entries (<paramref name="permanentNow"/>: family -> level, name): which
    /// of them an item in the hand may be giving, and which remembered ones are away with their item.
    /// </summary>
    private void UpdateHeldItemGrants(Dictionary<int, (int Level, string Name)> permanentNow)
    {
        _heldGrantAway.Clear();
        if (_settings.CastBuffsOverItemBuffs) { _heldGrants.Clear(); return; }
        if (!EquippedState.TryGet(_host, out var equipped)) return;   // no tracker: as before

        var held = new List<int>();
        foreach (var kv in equipped)
            if ((kv.Value & HandSwapSequence.HandSlots) != 0) held.Add(kv.Key);

        foreach (var kv in permanentNow)
            _heldGrants[kv.Key] = new HeldGrant { Held = held.ToArray(), Level = kv.Value.Level, Name = kv.Value.Name };

        if (_heldGrants.Count == permanentNow.Count) return;   // every remembered one is on now

        HashSet<int>? owned = null;
        List<int>? forget = null;
        foreach (var kv in _heldGrants)
        {
            if (permanentNow.ContainsKey(kv.Key)) continue;
            // An item held when the buff was on, not held now, still ours: the buff is with it.
            int with = 0;
            foreach (int id in kv.Value.Held)
            {
                if (held.Contains(id)) continue;
                owned ??= OwnedIds();
                if (owned.Contains(id)) { with = id; break; }
            }
            if (with == 0) { (forget ??= new List<int>()).Add(kv.Key); continue; }
            _heldGrantAway[kv.Key] = kv.Value;
            if (_heldGrantLogged.Add(kv.Key))
                _host.Log($"[Buff] '{kv.Value.Name}' (fam={kv.Key}, lvl={kv.Value.Level}) comes from 0x{(uint)with:X8} '{ItemName(with)}', " +
                          "which is in a pack now: it is back when the item is, so it is not cast (Cast buffs even when an item gives them is off)");
        }
        if (forget != null)
            foreach (int family in forget) { _heldGrants.Remove(family); _heldGrantLogged.Remove(family); }
    }

    private HashSet<int> OwnedIds()
    {
        var ids = new HashSet<int>();
        var cache = _worldObjectCache;
        if (cache == null) return ids;
        try { foreach (var wo in cache.GetInventory()) ids.Add(wo.Id); } catch { }
        return ids;
    }

    /// <summary>An automatic run starts: the families under the line now (the ones that started it).</summary>
    private void NoteRunStartedBy(List<string> desiredBuffs, int thresholdSec)
    {
        _runStartedBy.Clear();
        DateTime now = RynthClock.Now;
        foreach (string buffBaseName in desiredBuffs)
        {
            AcSkillType castSkill = SkillFor(buffBaseName);
            if (!IsSkillUsable(castSkill)) continue;
            int spellId = FindBestSpellId(buffBaseName, castSkill);
            if (spellId == 0) continue;
            int family = SpellTableStub.GetById(spellId)?.Family ?? 0;
            if (family == 0 || _runStartedBy.Contains(family)) continue;
            if (_buffFailCooldownUntil.TryGetValue(family, out DateTime coolUntil) && now < coolUntil) continue;
            if (!IsBuffActive(spellId, thresholdSec)) _runStartedBy.Add(family);
        }
    }

    /// <summary>
    /// An automatic run ended having cast <paramref name="castFamilies"/> families. None, for the second
    /// run in a row a family started: that family rests, so Buffing lets go of the slot.
    /// </summary>
    private void NoteRunEnded(bool wasAutoBatch, int castFamilies)
    {
        if (!wasAutoBatch) { _runStartedBy.Clear(); return; }
        if (castFamilies > 0) { _emptyRunStrikes.Clear(); _runStartedBy.Clear(); return; }

        // A family that didn't start this run starts its count again.
        if (_emptyRunStrikes.Count > 0)
        {
            var stale = new List<int>();
            foreach (int family in _emptyRunStrikes.Keys) if (!_runStartedBy.Contains(family)) stale.Add(family);
            foreach (int family in stale) _emptyRunStrikes.Remove(family);
        }

        foreach (int family in _runStartedBy)
        {
            int strikes = _emptyRunStrikes.TryGetValue(family, out int prev) ? prev + 1 : 1;
            if (strikes < EmptyRunsToRest) { _emptyRunStrikes[family] = strikes; continue; }
            _emptyRunStrikes.Remove(family);
            _buffFailCooldownUntil[family] = RynthClock.Now.AddSeconds(EmptyRunRestSec);
            string name = FamilyName(family);
            _host.Log($"[Buff] '{name}' (fam={family}) started {strikes} rebuff runs in a row that cast nothing: resting it {EmptyRunRestSec:0} s so combat can run");
            RoutineChat.Write(_host, _settings.ChatStatus,
                $"[RynthAi] {name} keeps asking for a rebuff that casts nothing: leaving it alone for {EmptyRunRestSec / 60:0} minutes.");
        }
        _runStartedBy.Clear();
    }

    private string FamilyName(int family)
    {
        if (_heldGrants.TryGetValue(family, out HeldGrant? g) && g.Name.Length > 0) return g.Name;
        if (_lastCastSpellIdByFamily.TryGetValue(family, out int id) && SpellTableStub.GetById(id)?.Name is string n) return n;
        foreach (string buffBaseName in BuildDynamicBuffList())
        {
            int spellId = FindBestSpellId(buffBaseName, SkillFor(buffBaseName));
            if (spellId != 0 && SpellTableStub.GetById(spellId) is SpellInfo s && s.Family == family) return s.Name;
        }
        return "family " + family;
    }
}
