using RynthCore.Plugin.RynthAi;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261206-042603-19ec: Lifestone Recall cast twice and portalled twice.
internal static class RecallRetryTests
{
    public static void Register(Runner r)
    {
        r.Add("recall retry: an unanswered cast waits up to 15 s; a refusal goes again in 1 s; a clean answer waits 5 s for the teleport", Due);
    }

    private static void Due()
    {
        Check.True(RecallRetry.Due(1000, 0, true, 0, 0), "no cast yet: cast");

        // The report: cast at 17.9 s, UseDone at 22.9 s, teleport at 23.8 s. The old 4 s retry fired at 21.9 s.
        Check.True(!RecallRetry.Due(21_946, 17_934, true, 0, 0), "4 s in, unanswered: wait (the old second cast)");
        Check.True(!RecallRetry.Due(17_934 + 15_000, 17_934, true, 0, 0), "15 s unanswered: still the limit");
        Check.True(RecallRetry.Due(17_934 + 15_001, 17_934, true, 0, 0), "past 15 s unanswered: again");
        Check.True(!RecallRetry.Due(23_800, 17_934, true, 22_925, 0), "answered clean, teleport due: wait");
        Check.True(!RecallRetry.Due(27_925, 17_934, true, 22_925, 0), "5 s after a clean answer: still waiting");
        Check.True(RecallRetry.Due(27_926, 17_934, true, 22_925, 0), "past 5 s after a clean answer, no teleport: again");

        Check.True(!RecallRetry.Due(19_000, 17_934, true, 18_500, 0x3E8), "refused 0.5 s ago: wait");
        Check.True(RecallRetry.Due(19_501, 17_934, true, 18_500, 0x3E8), "refused 1 s ago: again");

        Check.True(!RecallRetry.Due(21_934, 17_934, false, 0, 0), "no UseDone count: the plain 4 s timer");
        Check.True(RecallRetry.Due(21_935, 17_934, false, 0, 0), "no UseDone count: again past 4 s");
    }
}
