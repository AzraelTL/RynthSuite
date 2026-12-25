namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Watches the client's own animation queue (the engine's GetCastBusyState) once the fight is over.
///
/// R-20261206-042328-4073 (and R-20261123-152528-b02d before it): the character hops, swings at
/// nothing and steps back, also after the last kill. In 4073 the queue read busy for 62 s, 40 s of
/// them with no target and RynthAi sending nothing, so the motions came from the client or the
/// server, and the logs can't say which. A busy queue with nothing to fight is the moment to keep
/// the flight recorder's packets: one dump per episode, at most one per DumpEveryMs.
/// Mid-fight busy spells (swing after swing) are normal and are left alone.
/// </summary>
internal sealed class AnimStuckWatch
{
    public const long IdleBusyMs = 10_000;      // busy this long with no target since NoTargetMs
    public const long NoTargetMs = 5_000;
    public const long DumpEveryMs = 15 * 60_000;

    public enum Step { None, Stuck, Cleared }

    private bool _busy, _noTarget;
    private long _busySince;        // valid while _busy
    private long _noTargetSince;    // valid while _noTarget
    private long _lastDumpAt = long.MinValue / 2;
    private bool _flagged;

    /// <summary>Busy time of the current spell (0 when clear).</summary>
    public long BusyMs(long now) => _busy ? now - _busySince : 0;

    /// <summary>
    /// One sample. Stuck: the episode is first seen (dump says whether to save the flight recorder).
    /// Cleared: a flagged episode ended (busyMs is its length).
    /// </summary>
    public Step Sample(long now, bool busy, bool hasTarget, out bool dump, out long busyMs)
    {
        dump = false;
        busyMs = 0;
        if (hasTarget) _noTarget = false;
        else if (!_noTarget) { _noTarget = true; _noTargetSince = now; }

        if (!busy)
        {
            Step s = _flagged ? Step.Cleared : Step.None;
            busyMs = BusyMs(now);
            _busy = false;
            _flagged = false;
            return s;
        }
        if (!_busy) { _busy = true; _busySince = now; }
        if (_flagged || !_noTarget) return Step.None;
        if (now - _busySince < IdleBusyMs || now - _noTargetSince < NoTargetMs) return Step.None;

        _flagged = true;
        busyMs = now - _busySince;
        if (now - _lastDumpAt >= DumpEveryMs)
        {
            _lastDumpAt = now;
            dump = true;
        }
        return Step.Stuck;
    }
}
