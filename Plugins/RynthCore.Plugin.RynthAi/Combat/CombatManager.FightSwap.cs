using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Fast Weapon Swap, combat's own equip (2026-10-23): a monster to fight with a caster still in hand
/// (it came while healing). Before, combat used the main weapon (the client's own swap): the wand went
/// into the pack after a forced stance change in Magic mode (about 1.2 s), the main weapon landed at
/// about 1.4 s and the off hand at 1.7 s (Drakkon, 10-22 night, about half his swaps back). Now the same
/// hands swap as weapons back after heals (HandSwapSequence): peace, the wand out, the main weapon and
/// the off hand on (one frame when the server is quiet), then the fight's stance at once.
///
/// A weapons-back swap under way when the target comes goes on, pointed at the fight's weapons when they
/// differ; a fight with the wand ends it. A failed fight swap leaves that weapon to the client's own swap
/// for <see cref="FightSwapFallbackSec"/>. Setting off: none of this runs.
///
/// Caster to caster (2026-11-11, WandSwapRules): a fight that wants another caster than the one in hand
/// swaps the same way (peace, the old caster out, the new one into the Held slot, then Magic) instead of
/// the client's own use, which went Magic, peace, bare hands, peace, Magic.
///
/// A melee weapon for a melee weapon and a launcher for a launcher with the same ammo (R-20261227-013656-063a,
/// WandSwapRules.UseSameKindSwap): the same way.
/// </summary>
public partial class CombatManager
{
    // The hands swap (_rearmSwap) is for the fight's weapons, not weapons back after heals.
    private bool _handsSwapForFight;
    private int _handsSwapFightMode;
    private string _handsGateBy = "rearm-after-vitals";
    // The stance owed after the swap is the fight's (asked for with a target, PeaceModeWhenIdle or not).
    private bool _rearmStanceForFight;
    // A fight swap that failed: the client's own swap for that weapon for a while.
    private int _fightSwapFallbackFor;
    private DateTime _fightSwapFallbackUntil = DateTime.MinValue;
    private const double FightSwapFallbackSec = 20;

    private string HandsSwapLabel => _handsSwapForFight ? "weapons for the fight" : "weapons back";

    // A fight's hands swap away from one caster to another (2026-11-11, WandSwapRules): the caster it
    // started from, so the swap tracker records the swap (its no-flip-flop and window cap) as it
    // does for the client's own use. 0 for every other hands swap (as before).
    private int _handsSwapFrom;

    // A weapon for one of its kind (WandSwapRules.UseSameKindSwap): only the main hand changes. The off hand
    // stays on, and its own step (OffhandFollowUp) sees to it afterwards, as after the client's own use.
    private bool _handsSwapMainOnly;

    // The first cast after a wield waits for the stance (WandSwapRules.EquipCastHoldMs).
    private bool _equipGateHeld;            // AttackWithMagic held its cast for it this tick
    private DateTime _equipGateLoggedFor = DateTime.MinValue;   // the wield its line was logged for

    /// <summary>
    /// AttackWithMagic: true (and the cast held this tick, not counted as an attack) while the wield
    /// before it is still settling. One log line per wield.
    /// </summary>
    private bool EquipCastHoldsNow()
    {
        if (_lastEquipTime == DateTime.MinValue) return false;
        DateTime now = RynthClock.Now;
        DateTime changed = _cmModeChangedAt;
        try { if (LastModeChangeAt?.Invoke() is DateTime b && b > changed) changed = b; } catch { }
        static double Since(DateTime now, DateTime at) => at == DateTime.MinValue ? -1 : (now - at).TotalMilliseconds;
        double sinceEquip = Since(now, _lastEquipTime);
        double hold = WandSwapRules.EquipCastHoldMs(sinceEquip, Since(now, changed), Since(now, lastStanceAttempt));
        if (hold <= 0) return false;
        _equipGateHeld = true;
        LastCombatSkipReason = "equip-gate"; // D4 record-only
        if (_equipGateLoggedFor != _lastEquipTime)
        {
            _equipGateLoggedFor = _lastEquipTime;
            _host.Log($"[CombatCast] equip-gate: the first cast waits {hold:0} ms more for the stance to settle ({sinceEquip:0} ms after the wield)");
        }
        return true;
    }

    /// <summary>
    /// The fight's main weapon and the off hand to go with it: the planned one, else what is in the off
    /// hand already when it may stay (a hands swap takes off everything it doesn't want).
    /// </summary>
    private List<(int Id, int Slot)> FightWants(WorldObject target, MonsterRule? rule, int mainId)
    {
        var wants = new List<(int Id, int Slot)> { (mainId, MainSlotFor(mainId)) };
        int off = OffhandPlanFor(target, rule, mainId).Id;
        if (off != 0 && off != mainId && _worldFilter[off] is WorldObject offWo && (_host.HasWieldItem || IsShieldItem(offWo)))
        {
            wants.Add((off, HandSwapSequence.ShieldSlot));
            return wants;
        }
        int inOff = OffhandInSlot(fresh: true);
        if (inOff != 0 && inOff != mainId && _worldFilter[inOff] is WorldObject inOffWo
            && OffhandRules.OffhandAllowed(MainKindOf(_worldFilter[mainId]), IsShieldItem(inOffWo)))
            wants.Add((inOff, HandSwapSequence.ShieldSlot));
        return wants;
    }

    private static bool SameWants(IReadOnlyList<(int Id, int Slot)> a, IReadOnlyList<(int Id, int Slot)> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>
    /// A caster in hand and <paramref name="mainId"/> (melee or a launcher) wanted: start the hands swap.
    /// True = started, or waiting to (the gate, ammo going into the pack); false = the old route this tick.
    /// </summary>
    private bool TryStartFightHandsSwap(WorldObject target, MonsterRule? rule, int mainId, int desiredMode)
    {
        DateTime now = RynthClock.Now;
        if (_fightSwapFallbackFor == mainId && now < _fightSwapFallbackUntil) return false;
        if (!_host.HasMoveItemInternal) return false;
        if (desiredMode == CombatMode.Missile)
        {
            var prep = PrepareAmmoFor(mainId);   // the wrong ammo into the pack first; arms the ammo follow-up
            if (prep == AmmoPrep.Busy) return true;
            if (prep == AmmoPrep.Blocked) return false;
        }
        bool mainOnly = desiredMode != CombatMode.Magic && WeaponKind(InHandWeaponId()) == desiredMode;
        List<(int Id, int Slot)>? mainWants = mainOnly ? MainOnlyWants(mainId) : null;
        if (mainOnly && mainWants == null) return false;   // a shield has to come off for it: that step remembers it
        if (_weaponSwapGate != null && !_weaponSwapGate.TryBeginSwap("combat-hands-swap")) return true;

        // A caster goes in alone: a Held-slot caster needs both hands empty (the off hand comes off too).
        var wants = mainWants != null ? mainWants : desiredMode == CombatMode.Magic
            ? new List<(int Id, int Slot)> { (mainId, HandSwapSequence.HeldSlot) }
            : FightWants(target, rule, mainId);
        StartHandsSwapForFight(now, wants, desiredMode, target);
        _handsSwapMainOnly = mainOnly;
        RearmSwapAdvance(now);
        return true;
    }

    /// <summary>
    /// <paramref name="mainId"/> in the main hand and the off hand as it is; null when what the off hand holds
    /// can't stay beside it (a shield, and a two-hander or launcher wanted).
    /// </summary>
    private List<(int Id, int Slot)>? MainOnlyWants(int mainId)
    {
        var wants = new List<(int Id, int Slot)> { (mainId, MainSlotFor(mainId)) };
        int off = OffhandInSlot(fresh: true);
        if (off == 0) return wants;
        if (off == mainId || _worldFilter[off] is not WorldObject offWo
            || !OffhandRules.OffhandAllowed(MainKindOf(_worldFilter[mainId]), IsShieldItem(offWo)))
            return null;
        wants.Add((off, HandSwapSequence.ShieldSlot));
        return wants;
    }

    /// <summary>
    /// A same-kind swap's wield the server refused, or answered 'too busy': the swap tracker hears of it (tries,
    /// rests, 'skill too low') and the swap ends, so combat puts a weapon back in the empty hand at once.
    /// One it never answers ends too, and that weapon goes the client's own way for a while.
    /// </summary>
    private bool SameKindSwapRefused(DateTime now)
    {
        if (!_handsSwapForFight || !_handsSwapMainOnly || _rearmWants.Count == 0) return false;
        int main = _rearmWants[0].Id;
        if (SwapTracker.PendingId != main || EquippedState.IsWielded(_host, main) == true) return false;
        FoldServerAnswer(SwapTracker, now);
        if (SwapTracker.PendingId == main)
        {
            // No answer for as long as the tracker gives a wield: not another 4 s with an empty hand.
            if (!_rearmSwap.InFlight || (now - _lastEquipTime).TotalMilliseconds < SwapTracker.EffectiveResolveMs) return false;
            FinishRearmSwap(now, done: false, why: $"0x{(uint)main:X8} '{WeaponName(main)}' wasn't answered");
            NoteFightSwapFailed(now);
            return true;
        }
        FinishRearmSwap(now, done: false, why: $"the server refused 0x{(uint)main:X8} '{WeaponName(main)}'");
        return true;
    }

    /// <summary>A bow for a bow, a sword for a sword: the hands swap through peace (WandSwapRules.UseSameKindSwap).</summary>
    private bool SameKindHandsSwap(bool allowWield, int inHand, int chosen, int desiredMode)
        => _host.HasWieldItem && WandSwapRules.UseSameKindSwap(_settings.FastWeaponSwap, allowWield, inHand, chosen, WeaponKind(inHand), desiredMode,
                                         ammoChanges: desiredMode == CombatMode.Missile && !AmmoStaysFor(chosen));

    /// <summary>The ammo on is ammo <paramref name="launcherId"/> takes too: it stays on. False for a thrown weapon or no ammo on.</summary>
    private bool AmmoStaysFor(int launcherId)
    {
        int lt = LauncherTypeOf(_worldFilter[launcherId]);
        return lt != 0 && PackAmmo().FirstOrDefault(a => a.Wielded) is { } on && MissileAmmo.Fits(lt, on.AmmoType);
    }

    private void StartHandsSwapForFight(DateTime now, List<(int Id, int Slot)> wants, int desiredMode, WorldObject target)
    {
        int mode = CurrentCombatMode;
        _rearmWants = wants;
        // A weapon for another of its kind: record where it came from (the swap tracker). The wield step
        // reads the hands after the old one went into the pack, so it would see empty hands.
        int from = InHandWeaponId();
        _handsSwapFrom = from != 0 && WeaponKind(from) == desiredMode ? from : 0;
        _rearmSwap.Start("weapons for the fight", now, wants, peaceFirst: mode != CombatMode.NonCombat);
        _handsSwapForFight = true;
        _handsSwapMainOnly = false;
        _handsSwapFightMode = desiredMode;
        _handsGateBy = "combat-hands-swap";
        _weaponSwapGate?.Hold(_handsGateBy, (long)_rearmSwap.GiveUpMs + 1000);
        _rearmSwapOpen = true;
        _rearmLastMoved = 0;
        _rearmStanceWanted = 0;
        _host.Log($"[EquipDiag] weapons for the fight ('{target.Name}'): " +
                  string.Join(" + ", wants.Select(w => $"0x{(uint)w.Id:X8} '{WeaponName(w.Id)}'{(w.Slot == HandSwapSequence.ShieldSlot ? " (off hand)" : "")}")) +
                  $" (mode {mode}){(_wantedFor.Length == 0 ? "" : $"; wanted for: {_wantedFor}")}");
    }

    /// <summary>
    /// A hands swap is under way and combat has a target: true = wait for it (it goes on, now with the
    /// fight's weapons); false = it ended (the fight wants a caster, or another launcher) and combat's
    /// own equip goes on this tick.
    /// </summary>
    private bool FightJoinsHandsSwap(WorldObject target, MonsterRule? rule, int mainId, WorldObject mainObj)
    {
        DateTime now = RynthClock.Now;
        bool wasFight = _handsSwapForFight;
        if (IsWandObject(mainObj))
        {
            // The fight's own swap to a caster (from another one, WandSwapRules): it goes on for that
            // caster, and a step on its way lands before anything else is decided. Once combat's own
            // read has the caster in hand (the swap's read of the hands can lag), the swap is over and
            // the wielded branch asks for Magic.
            if (wasFight && _handsSwapFightMode == CombatMode.Magic && _rearmSwap.Wants.Count > 0 && _rearmSwap.Wants[0].Id == mainId)
            {
                if (InHandWeaponId(fresh: true) != mainId) return true;
                FinishRearmSwap(now, done: true);
                return false;
            }
            if (wasFight && _handsSwapFightMode == CombatMode.Magic && _rearmSwap.InFlight) return true;
            FinishRearmSwap(now, done: false, why: $"'{target.Name}' is fought with the wand");
            if (!wasFight) _rearmedFor = _rearmVital;
            return false;
        }
        _curOffhandMode = OffhandChoiceFor(target, rule).Mode;
        if (wasFight && _handsSwapMainOnly)
        {
            // A same-kind swap goes on for its weapon; for another one the step on its way lands first,
            // then combat's own equip decides again (the swap tracker's cap and no-flip-flop).
            if (_rearmSwap.Wants.Count > 0 && _rearmSwap.Wants[0].Id == mainId) return true;
            if (_rearmSwap.InFlight) return true;
            FinishRearmSwap(now, done: false, why: $"another weapon for '{target.Name}'");
            return false;
        }
        var wants = FightWants(target, rule, mainId);
        int mode = WeaponKind(mainId);
        if (SameWants(_rearmSwap.Wants, wants))
        {
            if (!wasFight) _host.Log($"[EquipDiag] weapons back: the same weapons for '{target.Name}', going on");
            _handsSwapForFight = true;
            _handsSwapFightMode = mode;
            return true;
        }
        if (_rearmSwap.InFlight) return true;   // the step on its way lands first, then the new weapons
        if (mode == CombatMode.Missile)
        {
            // A launcher needs its ammo seen to first: combat's own launcher swap does that.
            FinishRearmSwap(now, done: false, why: $"a launcher for '{target.Name}'");
            if (!wasFight) _rearmedFor = _rearmVital;
            return false;
        }
        _host.Log($"[EquipDiag] {HandsSwapLabel}: other weapons for '{target.Name}' ({_rearmSwap.Trail})");
        StartHandsSwapForFight(now, wants, mode, target);
        RearmSwapAdvance(now);
        return true;
    }

    /// <summary>Everything the fight wants is in hand: its stance at once (past our own peace request).</summary>
    private void FightSwapDone(DateTime now)
    {
        int main = _rearmWants.Count > 0 ? _rearmWants[0].Id : 0;
        int mode = _handsSwapFightMode;
        if (main != 0) SwapTracker.Confirmed(main, now);
        _inHandReadAt = DateTime.MinValue;   // read the hands fresh next tick
        _offSlotReadAt = DateTime.MinValue;
        // A launcher: only with fitting ammo on; otherwise the wielded branch puts it on, then asks.
        bool ammoReady = mode != CombatMode.Missile || (MissileCanFire() && !LauncherSwapHoldsStance(main));
        // A caster (another caster's swap through peace): Magic at once, as for a melee weapon.
        _rearmStanceWanted = mode != 0 && CurrentCombatMode != mode && ammoReady ? mode : 0;
        _rearmStanceSince = now;
        _rearmStanceForFight = true;
        FinishRearmSwap(now, done: true);
        RearmStanceStep(now);
    }

    /// <summary>The fight swap stopped: the client's own swap for that weapon for a while.</summary>
    private void NoteFightSwapFailed(DateTime now, bool counted = true)
    {
        if (!counted) return;
        int main = _rearmWants.Count > 0 ? _rearmWants[0].Id : 0;
        if (main == 0) return;
        _fightSwapFallbackFor = main;
        _fightSwapFallbackUntil = now.AddSeconds(FightSwapFallbackSec);
        _host.Log($"[EquipDiag] weapons for the fight: the client's own swap for 0x{(uint)main:X8} '{WeaponName(main)}' for {FightSwapFallbackSec:0} s");
    }
}
