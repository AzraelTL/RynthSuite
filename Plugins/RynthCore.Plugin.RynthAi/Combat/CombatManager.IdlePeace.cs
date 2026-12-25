using System;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Peace Mode When Idle in danger, and the Magic stance the server won't cast in
/// (R-20261208-193115-1a80).
///
/// The idle swap to peace (ThinkCore, no target) and the looter's peace before a corpse open
/// (RynthAiPlugin.WantsPeaceBeforeOpen) only looked for monsters in sight. In a dungeon with
/// monsters behind walls the character went to peace every 10-20 s while those monsters hit it,
/// and each swap back to Magic was one more chance for the server to wedge the stance. Now neither
/// goes to peace while a monster is in range behind a wall or something hit us (or swung at us) in
/// the last <see cref="PeaceAfterHitMs"/>: the stance stays as it is and the corpse opens in it.
/// One log line per reason (again after <see cref="PeaceSkipRelogMs"/>).
///
/// The recovery: after our change into Magic the client read Magic, but the server answered every
/// cast 'too busy' while the character kept its peace pose; a change to Peace and back cleared it.
/// <see cref="TickMagicBusyRecovery"/> does that once when two 'too busy' answers come within
/// ActionPacer.MagicBusyWindowMs of our change into Magic and nothing of ours is in flight; and
/// (R-20261217-183359-1a9e) when Magic has answered nothing but 'too busy' for
/// <see cref="MagicBusyRunMs"/>, however the stance got that way, at most once a minute.
/// </summary>
public partial class CombatManager
{
    /// <summary>A hit (or a swing that missed) on us this recent holds the swap to peace.</summary>
    internal const double PeaceAfterHitMs = 5000;

    /// <summary>The same skip reason is logged again after this long.</summary>
    internal const double PeaceSkipRelogMs = 30_000;

    /// <summary>The manual stance hold (2026-12-09), set by RynthAiPlugin; null = never held.</summary>
    public StanceHold? StanceHold { get; set; }

    /// <summary>
    /// Peace Mode When Idle applies now: the setting is on and the player hasn't put the character
    /// into a combat stance themselves since the looter last went to open a corpse (StanceHold).
    /// Every idle-peace path reads this: the idle swap, Boost Nav Priority's idle peace, the rearm
    /// after a weapons-back swap and the Magic recovery's way back.
    /// </summary>
    internal bool IdlePeaceWanted => _settings.PeaceModeWhenIdle && StanceHold?.Active != true;

    private DateTime _lastHitTakenAt = DateTime.MinValue;   // NoteHitTaken, any monster (TargetClock)

    /// <summary>
    /// Why a swap to peace must not go out now ("" = it may): a monster in range behind a wall
    /// (the scan's out-of-sight count; one in sight is HasTargets, which the callers test first), or
    /// a hit or a swing at us within <see cref="PeaceAfterHitMs"/>.
    /// </summary>
    public string PeaceBlockedBy()
    {
        if (HasTargets) return "a monster in range";
        if (_nearbyNoLos > 0) return _nearbyNoLos == 1 ? "a monster in range behind a wall" : $"{_nearbyNoLos} monsters in range behind walls";
        if (_lastHitTakenAt != DateTime.MinValue)
        {
            double ago = (TargetClock() - _lastHitTakenAt).TotalMilliseconds;
            if (ago >= 0 && ago <= PeaceAfterHitMs) return $"a monster attacked us {ago / 1000:0.0} s ago";
        }
        return "";
    }

    private readonly PeaceSkipLog _idlePeaceSkipLog = new();

    /// <summary>One line per skip reason, the same one again after PeaceSkipRelogMs.</summary>
    internal sealed class PeaceSkipLog
    {
        private string _last = "";
        private DateTime _at = DateTime.MinValue;

        public bool ShouldLog(string reason, DateTime now)
        {
            if (reason.Length == 0) return false;
            // "attacked us 1.2 s ago" and "2.4 s ago" are one reason: the key leaves the numbers out.
            string key = KeyOf(reason);
            if (key == _last && (now - _at).TotalMilliseconds < PeaceSkipRelogMs) return false;
            _last = key;
            _at = now;
            return true;
        }

        private static string KeyOf(string reason)
        {
            var sb = new System.Text.StringBuilder(reason.Length);
            foreach (char c in reason) if (!char.IsDigit(c) && c != '.') sb.Append(c);
            return sb.ToString();
        }
    }

    /// <summary>The idle swap's danger check (ThinkCore): true = skip it this tick (logged).</summary>
    private bool IdlePeaceBlocked()
    {
        string why = PeaceBlockedBy();
        if (why.Length == 0) return false;
        if (_idlePeaceSkipLog.ShouldLog(why, RynthClock.Now))
            _host.Log($"[EquipDiag] idle peace-mode swap skipped: {why}; the stance stays {CombatModeName(CurrentCombatMode)} (R-20261208-193115-1a80).");
        return true;
    }

    // ── Magic answers 'too busy' after our change into it ─────────────────────────────────────

    /// <summary>At most one Peace-and-back this often: a stance that wedges again is left to the
    /// other recoveries rather than flipped every few seconds.</summary>
    internal const double MagicBusyRecoverCooldownMs = 60_000;

    /// <summary>The Peace step waits this long at most for the client to read Peace before Magic is asked back.</summary>
    internal const double MagicBusyPeaceWaitMs = 3000;

    /// <summary>Two 'too busy' answers after our change into Magic start the recovery.</summary>
    internal const int MagicBusyAnswersToRecover = 2;

    /// <summary>A run of 'too busy' answers this long, with at least <see cref="MagicBusyRunAnswers"/>
    /// of them and nothing else answered, starts it too (R-20261217-183359-1a9e): no real gesture
    /// keeps the server busy for 20 s.</summary>
    internal const double MagicBusyRunMs = 20_000;
    internal const int MagicBusyRunAnswers = 5;

    private DateTime _magicBusyPeaceSentAt = DateTime.MinValue;   // the recovery's Peace went out (MinValue = not under way)
    private DateTime _magicBusyLastRecovery = DateTime.MinValue;
    private bool _magicBusyWaitLogged;

    /// <summary>
    /// Something of ours the change to Peace would cancel on the server ("" = none): a corpse use, a
    /// loot item move. Set by RynthAiPlugin; null = none known.
    /// </summary>
    public Func<string>? OursInFlight { get; set; }

    /// <summary>
    /// Something of ours the change to Peace would cancel on the server, or that is still answering
    /// ("" = none): a paced action, a cast, a weapon swap, a loot move or use. The busy count is
    /// left out when asked, for the animation-stuck watch (R-20261211-215549-ea15).
    /// </summary>
    internal string OursInFlightNow(bool withBusyCount)
    {
        if (ActionPacer.Outstanding(_host, out var open) && open != null) return $"{open.Kind} '{open.Label}' ({open.Who})";
        if (IsCastInFlight()) return "a cast of ours";
        if (withBusyCount && BusyCount != 0) return $"the busy count ({BusyCount})";
        if (_weaponSwapGate != null && (_weaponSwapGate.HeldBy.Length > 0 || (_weaponSwapGate.Claims > 0 && _weaponSwapGate.MsSinceLastSwap < 3000)))
            return "a weapon swap";
        try { return OursInFlight?.Invoke() ?? ""; } catch { return ""; }
    }

    /// <summary>Recovery state for tests and diagnostics.</summary>
    internal bool MagicBusyRecoveryRunning => _magicBusyPeaceSentAt != DateTime.MinValue;

    /// <summary>
    /// Every combat tick (after the scan). True = the tick is taken (the recovery's Peace step is
    /// under way, nothing else is sent until Magic is asked back).
    /// </summary>
    private bool TickMagicBusyRecovery()
    {
        DateTime now = RynthClock.Now;
        int mode = CurrentCombatMode;

        if (_magicBusyPeaceSentAt != DateTime.MinValue)
        {
            double waited = (now - _magicBusyPeaceSentAt).TotalMilliseconds;
            if (mode != CombatMode.NonCombat && waited < MagicBusyPeaceWaitMs) return true;   // the Peace step settles
            _magicBusyPeaceSentAt = DateTime.MinValue;
            bool wantMagic = activeTargetId != 0 || _lockedTargetId != 0 || !IdlePeaceWanted;
            if (mode == CombatMode.Magic)
                _host.Log("[EquipDiag] Magic 'too busy' recovery: the client reads Magic again; done.");
            else if (wantMagic && _host.ChangeCombatModeFor(CombatMode.Magic, "Combat", "recovery: back to Magic after Peace (R-20261208-193115-1a80)"))
                _host.Log($"[EquipDiag] Magic 'too busy' recovery: back to Magic (Peace read after {waited:0} ms).");
            else
                _host.Log(wantMagic
                    ? "[EquipDiag] Magic 'too busy' recovery: back to Magic is held; the stance logic asks for it."
                    : "[EquipDiag] Magic 'too busy' recovery: no target, so the stance stays Peace.");
            // The change back is ours too: it must not open a second episode at once.
            ActionPacer.EndMagicBusyEpisode();
            return false;
        }

        if (mode != CombatMode.Magic || !_settings.IsMacroRunning) { _magicBusyWaitLogged = false; return false; }
        int answers = ActionPacer.MagicBusyAnswersAfterOurChange(out long changeAgeMs);
        int runAnswers = ActionPacer.TooBusyRun(out long runMs);
        bool longRun = runAnswers >= MagicBusyRunAnswers && runMs >= MagicBusyRunMs;
        if (answers < MagicBusyAnswersToRecover && !longRun) { _magicBusyWaitLogged = false; return false; }

        bool cooling = _magicBusyLastRecovery != DateTime.MinValue
                       && (now - _magicBusyLastRecovery).TotalMilliseconds < MagicBusyRecoverCooldownMs;
        if (cooling && answers < MagicBusyAnswersToRecover)
            return false;   // the long run waits out the cooldown quietly, then goes again
        if (cooling)
        {
            ActionPacer.EndMagicBusyEpisode();
            _host.Log($"[EquipDiag] Magic 'too busy' after our change into Magic again ({answers} answers), but the last Peace-and-back was " +
                      $"{(now - _magicBusyLastRecovery).TotalSeconds:0} s ago: not again so soon.");
            return false;
        }

        // Nothing of ours that the change would cancel on the server, and no swap of the hands.
        string inFlight = OursInFlightNow(withBusyCount: true);
        string what = answers >= MagicBusyAnswersToRecover
            ? $"{answers}x after our change into Magic"
            : $"{runAnswers}x in a row over {runMs / 1000} s";
        if (inFlight.Length > 0)
        {
            if (!_magicBusyWaitLogged)
            {
                _magicBusyWaitLogged = true;
                _host.Log($"[EquipDiag] Magic 'too busy' {what}: the Peace-and-back waits for {inFlight}.");
            }
            // Past the window the episode would still count; end it when the change is long gone.
            if (changeAgeMs > ActionPacer.MagicBusyWindowMs * 3) ActionPacer.EndMagicBusyEpisode();
            return false;
        }

        if (!_host.ChangeCombatModeFor(CombatMode.NonCombat, "Combat",
                $"recovery: Magic answered 'too busy' {what} (R-20261208-193115-1a80, R-20261217-183359-1a9e)"))
            return false;   // held or refused: asked again next tick
        _magicBusyPeaceSentAt = now;
        _magicBusyLastRecovery = now;
        _magicBusyWaitLogged = false;
        ActionPacer.EndMagicBusyEpisode();
        ActionPacer.EndTooBusyRun();
        _host.Log(answers >= MagicBusyAnswersToRecover
            ? $"[EquipDiag] Magic 'too busy' recovery: {answers} 'too busy' answers within {changeAgeMs} ms of our change into Magic " +
              "and nothing of ours in flight: Peace, then Magic again (R-20261208-193115-1a80)."
            : $"[EquipDiag] Magic 'too busy' recovery: nothing but 'too busy' for {runMs / 1000} s ({runAnswers} answers), the stance is wedged " +
              "and nothing of ours is in flight: Peace, then Magic again (R-20261217-183359-1a9e).");
        return true;
    }
}
