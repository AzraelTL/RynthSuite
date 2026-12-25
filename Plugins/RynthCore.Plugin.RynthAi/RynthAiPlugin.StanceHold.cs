using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// The manual stance hold (2026-12-09, see StanceHold): Peace Mode When Idle doesn't send
/// the character to peace after the player put it into a combat stance themselves, until the looter
/// next goes to open a corpse.
///
/// Who changed the stance: the client only reports the mode it reads. A change into a combat stance
/// that ActionPacer.IsOurModeChange doesn't explain (our request or its echo, the client following a
/// wield of ours) is taken as the player's. A drop to Peace we didn't ask for is never a start: the
/// player's own Peace and a server drop (the ammo running out, an error) look the same, and either
/// ends a hold (the character is in peace already, so the hold has nothing left to keep).
/// </summary>
public sealed partial class RynthAiPlugin
{
    private readonly StanceHold _stanceHold = new();
    private int _stanceHoldForgets = ActionPacer.Forgets;
    private bool _stanceHoldMacro;
    // ActionPacer.NowMs from which a change counts (0 = no tick yet). The first notices after a load
    // or an engine hot reload report the mode the character already had, not a change by anyone.
    private long _stanceHoldArmedAt;
    private const long StanceHoldSettleMs = 5000;

    private static string StanceName(int mode) => mode switch
    {
        CombatMode.Melee => "Melee",
        CombatMode.Missile => "Missile",
        CombatMode.Magic => "Magic",
        CombatMode.NonCombat => "Peace",
        _ => mode.ToString(),
    };

    /// <summary>OnCombatModeChange: a stance change the player made starts or ends the hold.</summary>
    private void NoteStanceForHold(int mode)
    {
        if (mode == CombatMode.NonCombat)
        {
            if (_stanceHold.Active && !ActionPacer.IsOurModeChange(mode, out _))
                EndStanceHold("you went to Peace yourself (or the server put the character in peace)");
            return;
        }
        if (mode is not (CombatMode.Melee or CombatMode.Missile or CombatMode.Magic)) return;
        if (_stanceHoldArmedAt == 0 || ActionPacer.NowMs() < _stanceHoldArmedAt) return;   // just loaded
        if (ActionPacer.IsOurModeChange(mode, out _)) return;   // ours, or the client following ours
        // Only while the macro runs: a macro start ends a hold anyway.
        if (_dashboard?.Settings is not { IsMacroRunning: true }) return;
        if (_stanceHold.Start(mode))
            Host.Log($"[RynthAi] You switched to {StanceName(mode)} yourself: Peace Mode When Idle waits until the next corpse open.");
    }

    /// <summary>Every tick (the pacing step): a macro start or stop, or a Forget, ends the hold.</summary>
    private void TickStanceHold(bool macroRunning)
    {
        if (_stanceHoldArmedAt == 0) _stanceHoldArmedAt = ActionPacer.NowMs() + StanceHoldSettleMs;
        if (macroRunning != _stanceHoldMacro)
        {
            _stanceHoldMacro = macroRunning;
            EndStanceHold(macroRunning ? "the macro started" : "the macro stopped");
        }
        int forgets = ActionPacer.Forgets;
        if (forgets != _stanceHoldForgets)
        {
            _stanceHoldForgets = forgets;
            EndStanceHold($"a reset ({ActionPacer.LastForgetWhy})");
        }
    }

    /// <summary>The looter goes to open a corpse: the hold's end point; peace before the open may follow.</summary>
    private void EndStanceHoldForOpen() => EndStanceHold("the looter goes to open a corpse");

    private void EndStanceHold(string why)
    {
        int mode = _stanceHold.Mode;
        if (_stanceHold.End())
            Host.Log($"[RynthAi] Your {StanceName(mode)} stance hold ended: {why}; Peace Mode When Idle applies again.");
    }
}
