using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// The order the Items list's casters are chosen in when one has to come out (buffing's wand, the
/// debuff wand of "Swap to a wand for debuffs"). Pure; WeaponList.FindWand builds the candidates
/// (listed, carried, wieldable casters, the one in hand never among them: it is used as it is).
///
/// Keys, best first:
///   1. <see cref="Candidate.RolePreference"/>: what the wand is for. Every wand is 0 for now. A later
///      "Use for" picker on the Items rows plugs in at <see cref="RolePreference"/> (a wand set for this
///      use ranks ahead of the rest), without touching the keys below.
///   2. With "Buff with the best melee-defense wand" (BuffWandPrefersDefense): the highest melee
///      defense bonus (PropertyFloat 29, WeaponDefense: 1.15 = +15%). An item whose bonus isn't known
///      (not appraised yet) counts as none. Setting off: this key is left out.
///   3. The caller's rank (buffing: 0 for a caster with no wield requirement, 1 for one with a
///      requirement the character meets).
///   4. List order (the Items list: up/down only move a row inside its group, see the report).
/// With the setting off the order is exactly the old one (rank, then list order).
/// </summary>
internal static class WandRanking
{
    /// <summary>What the wand is wanted for.</summary>
    public enum Use { Any, Buff, Debuff }

    public readonly record struct Candidate(int Id, int ListIndex, int Rank, double DefenseBonus, int RolePreference);

    /// <summary>A candidate; <paramref name="weaponDefense"/> is PropertyFloat 29 as read (1.0 or less = no bonus).</summary>
    public static Candidate Make(int id, int listIndex, int rank, double weaponDefense, int rolePreference)
        => new(id, listIndex, rank, DefenseBonus(weaponDefense), rolePreference);

    /// <summary>The melee defense bonus of a WeaponDefense multiplier: 1.15 -> 0.15; unknown, 1.0 or less -> 0.</summary>
    public static double DefenseBonus(double weaponDefense)
    {
        if (double.IsNaN(weaponDefense) || double.IsInfinity(weaponDefense) || weaponDefense <= 1.0) return 0;
        // Rounded to a tenth of a percent: two wands the client shows as the same % are a tie.
        return Math.Round(weaponDefense - 1.0, 3);
    }

    /// <summary>
    /// How much <paramref name="rule"/>'s item is preferred for <paramref name="use"/>: lower first.
    /// 0 for every item until the Items rows get their "Use for" picker.
    /// </summary>
    public static int RolePreference(ItemRule? rule, Use use) => 0;

    /// <summary>Negative when <paramref name="a"/> is the better wand.</summary>
    public static int Compare(in Candidate a, in Candidate b, bool preferDefense)
    {
        int c = a.RolePreference.CompareTo(b.RolePreference);
        if (c != 0) return c;
        if (preferDefense)
        {
            c = b.DefenseBonus.CompareTo(a.DefenseBonus);
            if (c != 0) return c;
        }
        c = a.Rank.CompareTo(b.Rank);
        if (c != 0) return c;
        return a.ListIndex.CompareTo(b.ListIndex);
    }

    /// <summary>The best of <paramref name="cands"/>, or 0 when there are none.</summary>
    public static int Best(IReadOnlyList<Candidate> cands, bool preferDefense)
    {
        if (cands.Count == 0) return 0;
        Candidate best = cands[0];
        for (int i = 1; i < cands.Count; i++)
            if (Compare(cands[i], best, preferDefense) < 0) best = cands[i];
        return best.Id;
    }

    /// <summary>PropertyFloat 29 (WeaponDefense) of <paramref name="wo"/>; 1.0 when not known.</summary>
    public static double WeaponDefenseOf(WorldObject wo) => wo.Values(DoubleValueKey.WeaponDefense, 1.0);
}
