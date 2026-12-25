namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// When the client's animation queue reads stuck busy with nothing of ours to explain it
/// (R-20261211-215549-ea15, R-20261206-042328-4073). Navigation and the hunt read it before they
/// jump, escape or leave a monster out: a character standing still then is not stuck on terrain.
/// </summary>
internal static class AnimStuckRead
{
    public const long StuckReadMs = 3_000;      // busy this long with nothing of ours in flight: reads stuck

    /// <summary>The queue has read busy long enough, with nothing of ours in flight.</summary>
    public static bool ReadsStuck(bool busy, long busyMs, bool oursInFlight) => busy && busyMs >= StuckReadMs && !oursInFlight;

    /// <summary>
    /// The next reading. Once stuck, it stays stuck until the queue reads clear: a use, cast or stance
    /// change of ours sent while the queue is wedged doesn't make the wedge ours. The 2026-12-17 reports
    /// (R-20261217-232733-5ad9, R-20261218-011508-8d24) jumped in exactly that gap: a Peace change of
    /// ours counted as in flight for 2 s, the reading dropped, and navigation took the standing
    /// character for terrain.
    /// </summary>
    public static bool Next(bool wasStuck, bool busy, long busyMs, bool oursInFlight)
        => busy && (wasStuck || ReadsStuck(busy, busyMs, oursInFlight));
}
