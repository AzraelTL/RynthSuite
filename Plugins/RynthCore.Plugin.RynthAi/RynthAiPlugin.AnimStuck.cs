using System;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private readonly AnimStuckWatch _animStuck = new();
    private bool _animReadsStuck;
    private bool _animHuntWaitLogged;

    internal Func<long> AnimClock = static () => Environment.TickCount64;

    /// <summary>
    /// The animation queue has read busy for AnimStuckRead.StuckReadMs with nothing of ours in flight
    /// (R-20261211-215549-ea15), and stays read so until it clears. A character that doesn't move then is
    /// not stuck on terrain: navigation and the hunt read this before they jump, escape or leave a monster out.
    /// </summary>
    internal bool AnimationReadsStuck => _animReadsStuck;

    /// <summary>
    /// A client animation queue still busy well after the fight ended (R-20261206-042328-4073):
    /// log it, save the flight recorder once, and log how long it lasted when it clears.
    /// Nothing is sent to clear it. The Peace-and-back flip that used to run here only reached the
    /// server once the queue had drained by itself, and while it waited it opened the gap that let
    /// navigation jump (R-20261217-232733-5ad9).
    /// </summary>
    private void TickAnimStuck()
    {
        bool busy;
        try { busy = Host.HasGetCastBusyState && Host.GetCastBusyState() != 0; } catch { return; }
        bool hasTarget = _combatManager?.IsActivelyEngaged == true;
        long now = AnimClock();
        long busyFor = _animStuck.BusyMs(now);
        string ours = _combatManager?.OursInFlightNow(withBusyCount: false) ?? "";
        _animReadsStuck = AnimStuckRead.Next(_animReadsStuck, busy, busyFor, ours.Length > 0);
        if (!_animReadsStuck) _animHuntWaitLogged = false;
        switch (_animStuck.Sample(now, busy, hasTarget, out bool dump, out long busyMs))
        {
            case AnimStuckWatch.Step.Stuck:
                Host.Log($"[AnimStuck] the character's animation queue has read busy for {busyMs} ms with nothing to fight " +
                         $"(macro {(_dashboard?.Settings.IsMacroRunning == true ? "on" : "off")})" +
                         (dump ? " - flight recorder saved" : " - flight recorder already saved recently"));
                if (dump) FlightRecorderSignal.Dump(Host, "animation queue busy with nothing to fight");
                break;
            case AnimStuckWatch.Step.Cleared:
                Host.Log($"[AnimStuck] the animation queue reads clear after {busyMs} ms");
                break;
        }
    }
}
