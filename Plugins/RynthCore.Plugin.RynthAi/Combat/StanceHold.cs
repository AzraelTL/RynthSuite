using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// The manual stance hold (2026-12-09): the player put the character into a combat stance
/// (Melee, Missile or Magic) themselves, so Peace Mode When Idle leaves it there. It ends when the
/// looter next goes to open a corpse (its peace before the open then applies as usual), when the
/// player goes to Peace, at a macro start or stop, and at an ActionPacer.Forget (death, portal space,
/// logout). RynthAi's own stance changes during the hold (a fight wanting Magic) neither end it nor
/// start a new one. Always on, no setting. Owned by RynthAiPlugin (RynthAiPlugin.StanceHold.cs);
/// CombatManager reads it (IdlePeaceWanted).
/// </summary>
public sealed class StanceHold
{
    /// <summary>The combat stance the player chose (0 = no hold).</summary>
    public int Mode { get; private set; }

    public bool Active => Mode != 0;

    /// <summary>ActionPacer.NowMs when the hold started (0 = none).</summary>
    public long SinceMs { get; private set; }

    /// <summary>Starts (or, already on, moves to) the player's stance. True when a hold started.</summary>
    public bool Start(int mode)
    {
        bool started = Mode == 0;
        Mode = mode;
        if (started) SinceMs = ActionPacer.NowMs();
        return started;
    }

    /// <summary>Ends the hold. True when one was on.</summary>
    public bool End()
    {
        if (Mode == 0) return false;
        Mode = 0;
        SinceMs = 0;
        return true;
    }
}
