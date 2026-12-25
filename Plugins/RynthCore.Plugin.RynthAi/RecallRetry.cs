namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// When a nav recall point casts its recall again.
///
/// R-20261206-042603-19ec: Lifestone Recall cast twice, portalled, then portalled again. Nav
/// re-cast every 4 s until the teleport; on DreamWeave the recall's UseDone came 5 s after the cast
/// and the teleport 1 s after that, so the second cast went out while the first was still the
/// server's, and the server ran both. Now a cast the server hasn't answered gets up to
/// UnansweredMaxMs; a refusal (UseDone with an error) is re-cast soon; a clean answer gets
/// AnsweredGraceMs for the teleport to arrive. An engine without UseDone keeps the plain timer.
/// </summary>
internal static class RecallRetry
{
    public const long PlainRetryMs = 4_000;
    public const long UnansweredMaxMs = 15_000;
    public const long RefusedRetryMs = 1_000;
    public const long AnsweredGraceMs = 5_000;

    /// <param name="castAt">when the last cast went out (0: none yet)</param>
    /// <param name="hasSeq">the engine counts UseDones</param>
    /// <param name="answeredAt">when its UseDone was first seen (0: not yet)</param>
    /// <param name="answerErr">that UseDone's error (0: the cast went through)</param>
    public static bool Due(long now, long castAt, bool hasSeq, long answeredAt, uint answerErr)
    {
        if (castAt == 0) return true;
        if (!hasSeq) return now - castAt > PlainRetryMs;
        if (answeredAt == 0) return now - castAt > UnansweredMaxMs;
        return now - answeredAt > (answerErr != 0 ? RefusedRetryMs : AnsweredGraceMs);
    }
}
