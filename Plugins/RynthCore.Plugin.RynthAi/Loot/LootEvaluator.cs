using System.Text.RegularExpressions;
using RynthCore.Loot;

namespace RynthCore.Plugin.RynthAi.Loot;

/// <summary>
/// Evaluates SDK LootCondition/LootRule/LootProfile data against live AC WorldObjects.
/// Kept separate from the SDK so the editor has zero AC dependencies.
/// </summary>
public static class LootEvaluator
{
    private static readonly int[] RatingKeys = { 370, 371, 372, 373, 374, 375, 376, 379 };

    public static bool Evaluate(LootCondition condition, WorldObject item, CharacterSkills? skills)
        => condition switch
        {
            ObjectClassCondition c      => ScrollLearner.ClassMatches(item, (int)c.ObjectClass),
            LongValKeyGECondition c     => Comparable(item, c.Key, out int v) && v >= c.Value,
            LongValKeyLECondition c     => Comparable(item, c.Key, out int v) && v <= c.Value,
            LongValKeyECondition c      => item.Values(c.Key, 0) == c.Value,
            LongValKeyNECondition c     => Comparable(item, c.Key, out int v) && v != c.Value,
            LongValKeyFlagCondition c   => (item.Values(c.Key, 0) & c.FlagValue) != 0,
            DoubleValKeyGECondition c   => item.Values((DoubleValueKey)c.Key, 0.0) >= c.Value,
            DoubleValKeyLECondition c   => item.Values((DoubleValueKey)c.Key, 0.0) <= c.Value,
            StringValueCondition c      => EvalString(item, c),
            TotalRatingsGECondition c   => EvalTotalRatings(item) >= c.Value,
            MinDamageGECondition c      => EvalMinDamage(item) >= c.Value,
            DamagePercentGECondition c  => item.Values(DoubleValueKey.DamageMod, 0.0) * 100.0 >= c.Value,
            CharacterSkillGECondition c => skills == null || skills[(AcSkillType)(int)c.Skill].Buffed >= c.Value,
            _                           => true,  // unknown condition type — pass optimistically
        };

    public static bool Matches(LootRule rule, WorldObject item, CharacterSkills? skills)
    {
        if (!rule.Enabled) return false;
        foreach (var cond in rule.Conditions)
            if (!Evaluate(cond, item, skills)) return false;
        return true;
    }

    /// <summary>
    /// Returns the first matching rule's action, or null if nothing matched, except that a Salvage rule
    /// never takes an item a Keep or Keep # rule further down takes (R-20261206-164854-7602); Sell and
    /// the rest keep their list order against Salvage. Callers treat null as "leave on corpse" — do not pick up.
    /// </summary>
    public static (LootAction action, LootRule? rule) Classify(
        LootProfile profile, WorldObject item, CharacterSkills? skills)
    {
        for (int i = 0; i < profile.Rules.Count; i++)
        {
            var rule = profile.Rules[i];
            if (!Matches(rule, item, skills)) continue;
            if (rule.Action == LootAction.Salvage)
                for (int k = i + 1; k < profile.Rules.Count; k++)
                {
                    var keep = profile.Rules[k];
                    if ((keep.Action == LootAction.Keep || keep.Action == LootAction.KeepUpTo) && Matches(keep, item, skills))
                        return (keep.Action, keep);
                }
            return (rule.Action, rule);
        }
        return (LootAction.Sell, null);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    // False for a grade key on an item with no grade (T11Keys.IsNoGrade), as the VTank path judges it.
    private static bool Comparable(WorldObject item, int key, out int value)
    {
        value = item.Values(key, 0);
        return !RynthCore.Loot.T11.T11Keys.IsNoGrade(key, value);
    }

    private static bool EvalString(WorldObject item, StringValueCondition c)
    {
        string value = item.Values((StringValueKey)c.Key, string.Empty);
        // Through the shared cache, like the VTank path: an invalid pattern in a JSON
        // profile threw out of the tick on every pass while a corpse was open (combat
        // and nav skipped until the corpse timed out). A bad pattern now never matches.
        // An empty pattern matched everything before; the cache treats it as no match.
        if (string.IsNullOrEmpty(c.Pattern)) return true;
        return Meta.RegexCache.IsMatch(value, c.Pattern, RegexOptions.IgnoreCase);
    }

    private static int EvalTotalRatings(WorldObject item)
    {
        int total = 0;
        foreach (int k in RatingKeys) total += item.Values(k, 0);
        return total;
    }

    private static double EvalMinDamage(WorldObject item)
    {
        int maxDamage    = item.Values(44, 0); // Damage, the weapon profile's max (was 54, WeaponEncumbrance, until 2026-10-07)
        double variance  = item.Values(DoubleValueKey.DamageVariance, 0.0);
        return maxDamage - variance * maxDamage;
    }
}
