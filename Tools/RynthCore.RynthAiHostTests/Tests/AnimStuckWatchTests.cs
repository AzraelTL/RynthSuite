using RynthCore.Plugin.RynthAi;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261206-042328-4073: the animation queue busy with nothing to fight keeps the flight recorder.
internal static class AnimStuckWatchTests
{
    public static void Register(Runner r)
    {
        r.Add("anim stuck: busy mid-fight is left alone; busy 10 s with no target for 5 s flags once and dumps", Flags);
        r.Add("anim stuck: one dump per 15 min; a clear ends the episode and says how long it was", DumpLimit);
    }

    private static AnimStuckWatch.Step S(AnimStuckWatch w, long t, bool busy, bool target, out bool dump, out long ms)
        => w.Sample(t, busy, target, out dump, out ms);

    private static void Flags()
    {
        var w = new AnimStuckWatch();
        // A long fight: busy for 60 s with a target the whole time.
        for (long t = 0; t <= 60_000; t += 100)
            Check.Eq(S(w, t, true, true, out _, out _), AnimStuckWatch.Step.None, $"mid-fight busy at {t} ms");
        // The kill at 60 s: still busy, no target. Not before 5 s without a target.
        Check.Eq(S(w, 64_900, true, false, out _, out _), AnimStuckWatch.Step.None, "4.9 s after the kill: not yet");
        Check.Eq(S(w, 69_900, true, false, out bool dump, out long ms), AnimStuckWatch.Step.Stuck, "5 s after the kill, busy 70 s: flagged");
        Check.True(dump, "the first one dumps");
        Check.Eq(ms, 69_900L, "busy length reported");
        Check.Eq(S(w, 80_000, true, false, out dump, out _), AnimStuckWatch.Step.None, "flagged once per episode");
        Check.Eq(S(w, 90_000, false, false, out _, out ms), AnimStuckWatch.Step.Cleared, "a clear ends it");
        Check.Eq(ms, 90_000L, "the cleared length");
        Check.Eq(S(w, 90_100, false, false, out _, out _), AnimStuckWatch.Step.None, "clear again: nothing");

        // Idle with a short busy spell (one gesture): never flagged.
        var w2 = new AnimStuckWatch();
        S(w2, 0, false, false, out _, out _);
        for (long t = 10_000; t <= 19_000; t += 100)
            Check.Eq(S(w2, t, true, false, out _, out _), AnimStuckWatch.Step.None, $"9 s busy while idle at {t}");
        Check.Eq(S(w2, 19_100, false, false, out _, out _), AnimStuckWatch.Step.None, "an unflagged clear says nothing");
    }

    private static void DumpLimit()
    {
        var w = new AnimStuckWatch();
        S(w, 0, true, false, out _, out _);
        Check.Eq(S(w, 10_000, true, false, out bool dump, out _), AnimStuckWatch.Step.Stuck, "first episode");
        Check.True(dump, "dumps");
        S(w, 11_000, false, false, out _, out _);
        S(w, 12_000, true, false, out _, out _);
        Check.Eq(S(w, 22_000, true, false, out dump, out _), AnimStuckWatch.Step.Stuck, "second episode 22 s in");
        Check.True(!dump, "no second dump within 15 min");
        S(w, 23_000, false, false, out _, out _);
        long later = 10_000 + AnimStuckWatch.DumpEveryMs;
        S(w, later, true, false, out _, out _);
        Check.Eq(S(w, later + 10_000, true, false, out dump, out _), AnimStuckWatch.Step.Stuck, "an episode 15 min on");
        Check.True(dump, "dumps again");
    }
}
