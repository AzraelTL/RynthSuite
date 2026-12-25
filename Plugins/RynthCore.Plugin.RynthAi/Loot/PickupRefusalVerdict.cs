using System;

namespace RynthCore.Plugin.RynthAi.Loot;

/// <summary>
/// What a refusal of a loot pickup means (R-20261212-181747-29b0, R-20261212-180805-18f8). The old
/// rule took every refusal that came within <c>PickupAnswerMinMs</c> of the send for "too busy" and
/// resent it free: an item that no longer exists is answered "Source item not found!" plus an
/// InventoryServerSaveFailed with no code within 50-160 ms, so a ghost item was sent 6 times a cycle.
/// ACE's real busy answer is YoureTooBusy (0x1D) followed by the same no-code save-failed, so a quick
/// no-code refusal WITHOUT a 0x1D beside it is ambiguous once, and the same one on the resend, with
/// the character still, is the server refusing the item. Pure.
/// </summary>
internal static class PickupRefusalVerdict
{
    public enum Kind
    {
        /// <summary>A quest refusal: left at once, no pack blamed (existing rule).</summary>
        Quest,
        /// <summary>Too busy: resent free once the character is still.</summary>
        Busy,
        /// <summary>The same immediate no-code refusal twice: the server refuses the item, or it is not there. Left now.</summary>
        Gone,
        /// <summary>Refused after the pickup ran (no room, or a coded refusal): one of the tries.</summary>
        AfterPickup,
    }

    /// <summary>Quick no-code refusals in a row that give an item up.</summary>
    public const int GoneAfter = 2;

    /// <param name="error">The refusal's code (0 = none).</param>
    /// <param name="afterMs">Time from the send to the refusal.</param>
    /// <param name="minAnswerMs">The fastest answer of a pickup that ran (PickupAnswerMinMs).</param>
    /// <param name="isBusyError">The refusal's code is YoureTooBusy (0x1D): busy however late it comes.</param>
    /// <param name="sawBusyCode">0x1D was seen beside a no-code refusal (RefusedAsTooBusy).</param>
    /// <param name="isQuest">The refusal is a quest/pickup-timer one.</param>
    /// <param name="quickNoCodeBefore">Quick no-code refusals of this item's earlier sends.</param>
    /// <param name="quickNoCode">That count including this refusal.</param>
    public static Kind Classify(uint error, long afterMs, long minAnswerMs, bool isBusyError, bool sawBusyCode, bool isQuest,
                                int quickNoCodeBefore, out int quickNoCode)
    {
        quickNoCode = quickNoCodeBefore;
        if (isQuest) return Kind.Quest;
        if (isBusyError) return Kind.Busy;
        if (afterMs >= minAnswerMs) return Kind.AfterPickup;
        if (sawBusyCode || error != 0) return Kind.Busy;   // quick, with the 0x1D beside it or a code: as before
        quickNoCode = quickNoCodeBefore + 1;
        return quickNoCode >= GoneAfter ? Kind.Gone : Kind.Busy;
    }

    /// <summary>
    /// The server's own words for a refusal (transient string or chat), or null. Only the lines a loot
    /// pickup draws; this is not a chat parser.
    /// </summary>
    public static string? ReasonFromText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 200) return null;
        if (text.Contains("Source item not found", StringComparison.OrdinalIgnoreCase))
            return "the server says the item is not there (\"Source item not found!\")";
        if (text.Contains("too encumbered", StringComparison.OrdinalIgnoreCase))
            return "the server says the character is too encumbered to carry it";
        if (text.Contains("cannot pick up more than", StringComparison.OrdinalIgnoreCase))
            return "the server says the character cannot pick up more than it allows";
        return null;
    }
}
