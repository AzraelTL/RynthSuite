// ============================================================================
//  RynthAi - Editors/LootRuleNumber.cs (from RynthCore's Engine/UI/LootRuleNumber.cs, 2026-12-10)
//
//  The Loot Editor's rule numbers (2026-12-01: a numbered list where
//  a rule's number can be retyped, so rule 478 can move up to 1 or 5 in one
//  step): the number typed, as the 0-based place
//  RynthAi's "move" takes. Pure, so tools\LootPatternTextTests compiles it.
// ============================================================================

namespace RynthCore.Plugin.RynthAi.Editors;

internal static class LootRuleNumber
{
    /// <summary>
    /// Where a rule typed as number <paramref name="typed"/> goes (0-based) in a profile of
    /// <paramref name="count"/> rules: 1 is the top, past the end is the end; -1 for 0 or less, or no rules.
    /// </summary>
    public static int MoveTarget(int typed, int count)
    {
        if (count <= 0 || typed <= 0) return -1;
        return (typed > count ? count : typed) - 1;
    }
}
