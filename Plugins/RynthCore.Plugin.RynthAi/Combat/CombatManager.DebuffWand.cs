// ============================================================================
//  RynthSuite - Combat/CombatManager.DebuffWand.cs
//  "Swap to a wand for debuffs" (2026-11-29, setting DebuffWithWandInMelee, on by
//  default; /ra debuffwand [on|off]). With a melee weapon or a launcher in hand,
//  combat used to skip a monster's Monsters-rule debuffs on purpose: the quick swap
//  (the wand's use plus Magic) can't work over a weapon on ACE. Now, with the setting
//  on, the fight makes a detour: weapon -> peace -> the debuff wand -> Magic, the due
//  debuffs (the target's own, and the pass's with "Debuff every monster in range before
//  attacking"), then peace -> the weapons -> Melee or Missile, and the fight goes on.
//
//  Both legs are the hands swap combat already uses for its weapons (HandSwapSequence,
//  CombatManager.FightSwap.cs), Fast Weapon Swap on or off. The stages, caps and
//  timeouts are DebuffWandDetour's (pure, tested); this file feeds it what combat sees,
//  makes the weapon choice return the wand while it wants it (ChooseWeapon), exempts the
//  two legs from the swap tracker's holds (WeaponSwapTracker exempt) and keeps attack
//  spells from going out while the wand is in hand (AttackWithMagic).
//
//  The wand: WeaponList.FindWand's choice among the listed, carried, wieldable casters,
//  ranked as buffing ranks them (WandRanking: with "Buff with the best melee-defense wand"
//  the best melee defense bonus first; then no wield requirement first; then list order).
//
//  Setting off: nothing here runs (the detour is never started, every hook reads Idle).
// ============================================================================

using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

public partial class CombatManager
{
    private DebuffWandDetour? _detourState;
    private DateTime _detourLastTickAt = DateTime.MinValue;
    private bool _detourFromMelee;   // the weapon put away was a melee one: it may reach where a spell doesn't
    private readonly HashSet<string> _detourRefusedNoted = new();

    /// <summary>The detour's state (tests and /ra debuffwand status read it).</summary>
    internal DebuffWandDetour DebuffDetour => _detourState ??= new DebuffWandDetour { Log = s => _host.Log(s) };

    /// <summary>A detour is under way (its swaps are exempt; no attack spell is cast).</summary>
    private bool DetourActive => _detourState?.Active == true;

    /// <summary>The wand the weapon choice returns now, or null (the usual choice).</summary>
    private int? DetourWandChoice(WorldObject target)
    {
        var d = _detourState;
        if (d == null || !d.WantsWand || d.WandId == 0) return null;
        if (_worldFilter[d.WandId] == null) return null;   // gone: the usual choice (the stage times out)
        return d.WandId;
    }

    /// <summary>A detour's leg goes through the hands swap (both directions).</summary>
    private bool DetourHandsSwap(bool allowWield, int inHand, int chosen)
        => DetourActive && allowWield && inHand != 0 && chosen != 0 && inHand != chosen && _host.HasMoveItemInternal;

    /// <summary>
    /// The debuff wand: the listed, carried caster buffing would take out (WandRanking, with "Buff with the
    /// best melee-defense wand" the best melee defense first), skipping one the character can't wield
    /// (a requirement it doesn't meet, a skill refusal, resting after failed wields). 0 = none.
    /// </summary>
    internal int FindDebuffWand()
    {
        int inHand = InHandWeaponId();
        DateTime now = RynthClock.Now;
        return WeaponList.FindWand(_settings.ItemRules, i => _worldFilter[i], wo => wo.Id == inHand,
            _worldFilter.GetInventory(), _settings.WieldUnlistedWandWhenNoneListed, out _,
            skip: wo => SkillTooLowFor(wo.Id) || SwapTracker.Resting(wo.Id, now)
                        || WieldRequirements.Unmet(_host, _charSkills, unchecked((uint)wo.Id)) != null,
            rank: wo => WieldRequirements.Has(_host, unchecked((uint)wo.Id)) ? 1 : 0,
            meleeDefense: _settings.BuffWandPrefersDefense ? WandRanking.WeaponDefenseOf : null,
            use: WandRanking.Use.Debuff);
    }

    /// <summary>
    /// Think's melee/missile branch, a weapon in hand and debuffs on the rule: start the detour when one
    /// of them is due and castable (the target's own, else the pass's next monster) and DebuffWandDetour
    /// allows it. True = started (this tick's attack waits).
    /// </summary>
    private bool TryStartDebuffDetour(WorldObject target, MonsterRule rule, string element)
    {
        if (_spellManager == null) return false;
        DateTime now = RynthClock.Now;
        bool own = NextDebuffFor(activeTargetId, rule, element, now, out string ownKey, out _, out _, out _);
        int key = own ? activeTargetId : (DebuffPassOn ? PassPick() : 0);
        if (key == 0) return false;   // nothing castable is due

        int wand = FindDebuffWand();
        string? why = DebuffDetour.WhyNot(key, wand, MonsterOnYou(), _settings.DebuffWandSkipWhenHit, now);
        if (why == null && OffhandBlocksMain(wand, OffhandChoiceFor(target, rule).Mode))
            why = "the off hand may not come off (Offhand None), and the server won't wield a wand beside it";
        if (why == null && !_host.HasMoveItemInternal)
            why = "this engine can't move items into a pack (the swap needs it)";
        // Melee hits it through the wall it stands behind; a debuff doesn't.
        if (why == null && WallBetween(key, Raycasting.TargetingFSM.AttackType.Linear, out _))
            why = "a wall stands between, which no spell passes";
        if (why != null)
        {
            NoteDetourRefused(key, why);
            return false;
        }

        int main = InHandWeaponId();
        int off = OffhandInSlot();
        if (off != 0) _stowedOffhandId = off;   // the shield comes back with the weapons (OffhandPlanFor)
        _detourFromMelee = WeaponKind(main) == CombatMode.Melee;
        DebuffDetour.Start(key, activeTargetId, wand, now);
        _detourLastTickAt = now;
        var wandObj = _worldFilter[wand];
        double def = wandObj != null ? WandRanking.DefenseBonus(WandRanking.WeaponDefenseOf(wandObj)) : 0;
        _host.Log($"[DebuffWand] start for 0x{(uint)key:X8} '{_worldFilter[key]?.Name}' ({(own ? $"its own debuffs, {ownKey} first" : "the debuff pass")}): " +
                  $"0x{(uint)main:X8} '{WeaponName(main)}'" + (off != 0 ? $" + off hand 0x{(uint)off:X8} '{WeaponName(off)}'" : "") +
                  $" -> peace -> 0x{(uint)wand:X8} '{WeaponName(wand)}' (melee defense +{def * 100:0.#}%) -> Magic; mode {CombatModeName(CurrentCombatMode)}");
        LastCombatSkipReason = "debuff-wand-detour"; // D4 record-only
        return true;
    }

    /// <summary>A refusal to start, logged once per monster and reason.</summary>
    private void NoteDetourRefused(int key, string why)
    {
        if (_detourRefusedNoted.Count > 256) _detourRefusedNoted.Clear();
        if (_detourRefusedNoted.Add($"{key}:{why}"))
            _host.Log($"[DebuffWand] no detour for 0x{(uint)key:X8} '{_worldFilter[key]?.Name}': {why}");
    }

    /// <summary>
    /// Every combat tick (Think, before the equip): tell the detour what combat sees. Never started:
    /// nothing at all (the setting off costs nothing).
    /// </summary>
    private void TickDebuffDetour(WorldObject? target)
    {
        var d = _detourState;
        if (d == null) return;
        DateTime now = RynthClock.Now;
        int fight = target != null ? activeTargetId : 0;
        if (!d.Active)
        {
            d.Observe(fight, false, false, false, now);   // the fight's end clears who had a detour
            _detourLastTickAt = now;
            return;
        }
        // The setting went off, or combat didn't run for a while (the macro stopped, buffing held the
        // tick): the wand isn't wanted any more; the weapons go back with the next equip.
        if (!_settings.DebuffWithWandInMelee) d.Abort(now, "Swap to a wand for debuffs was turned off");
        else if (_detourLastTickAt != DateTime.MinValue && (now - _detourLastTickAt).TotalSeconds > 5)
            d.Abort(now, $"combat didn't run for {(now - _detourLastTickAt).TotalSeconds:0} s");
        _detourLastTickAt = now;

        int hand = InHandWeaponId();
        int mode = CurrentCombatMode;
        bool casterInHand = hand != 0 && WeaponKind(hand) == CombatMode.Magic;
        bool wandReady = casterInHand && mode == CombatMode.Magic && !_rearmSwap.Active;
        bool weaponsReady = !casterInHand && (mode == CombatMode.Melee || mode == CombatMode.Missile) && !_rearmSwap.Active;
        bool work = target != null && DetourDebuffWork(target);
        d.Observe(fight, wandReady, weaponsReady, work, now);
    }

    /// <summary>A debuff is due at the target (castable) or from the pass, or one is still on its way.</summary>
    private bool DetourDebuffWork(WorldObject target)
    {
        if (_waitingForDebuffResult) return true;
        if (_spellManager == null) return false;
        var rule = GetRuleForTarget(target);
        if (rule != null && NextDebuffFor(activeTargetId, rule, GetPreferredElement(target, rule), RynthClock.Now, out _, out _, out _, out _))
            return true;
        return DebuffPassOn && PassWantsDebuff();
    }

    /// <summary>A portal or recall: a detour under way puts the weapons back with the next equip.</summary>
    private void NoteDetourPortal() => _detourState?.Abort(RynthClock.Now, "a portal or recall");

    /// <summary>/ra debuffwand status: the detour's state in one line.</summary>
    internal string DebuffDetourStatus() => _detourState?.Describe(RynthClock.Now) ?? "idle; no detour yet";
}
