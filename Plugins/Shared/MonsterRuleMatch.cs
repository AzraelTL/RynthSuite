// ============================================================================
//  MonsterRuleMatch.cs - which Monsters rule covers a monster.
//
//  ONE FILE, TWO COPIES: RynthSuite Plugins\Shared\MonsterRuleMatch.cs (RynthAi:
//  combat, pets, /ra equipfor) and RynthCore src\Shared\MonsterRuleMatch.cs (the
//  engine's Damage panel, which shows which rule a monster follows). Keep them
//  byte-identical; RynthSuite's RynthAi host tests compare the two when the
//  RynthCore sibling is checked out.
//
//  The most specific rule wins (2026-12-08, a problem report: elements set on
//  rules by root name were ignored). It used to be the first rule in list order whose name the monster's
//  name contains, so a "root name" rule ("Gloom Shadow", meant for every Gloom
//  Shadow kind) and a rule for one kind ("Gloom Shadow Bowyer") took turns
//  winning by where each sat in the list: the Damage panel inserts a monster's own
//  rule right after Default and adds name rules at the end.
//
//  Order:
//    1. Named rules whose name the monster's name contains (any case), and whose
//       match expression, if it has one, is true. The longest name wins: an exact
//       name is the longest a rule can be. Equal lengths: list order.
//    2. Only when no named rule matches: the first rule with no name whose match
//       expression is true (list order).
//    3. Nothing: the caller's Default (-1).
//  A rule by species alone (species==Drudge) has no name; the panels tell such rules
//  apart by their expression (R-20261221-173558-a041). Release 2026.12.22.1 saved them
//  named "* <expression>" instead: those still match by their expression alone, and
//  RynthAi drops the label when it loads them (NameWithoutLabel).
//  The Default row (named "Default") is never a match here. A rule with no name
//  and no expression never matches. Names are matched as typed (not trimmed).
// ============================================================================

using System;
using System.Collections.Generic;

namespace RynthCore.MonsterRules;

internal static class MonsterRuleMatch
{
    /// <summary>The Default row's name (the catch-all rule).</summary>
    public const string DefaultName = "Default";

    /// <summary>True for the Default row's name (any case).</summary>
    public static bool IsDefault(string? name) => string.Equals(name, DefaultName, StringComparison.OrdinalIgnoreCase);

    /// <summary>What the label of an expression-only rule saved by 2026.12.22.1 starts with.</summary>
    public const string ExpressionOnlyPrefix = "*";

    /// <summary>True for a rule matched by its expression alone: no name, or a "* label" one.</summary>
    public static bool IsExpressionOnly(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.StartsWith(ExpressionOnlyPrefix, StringComparison.Ordinal);

    /// <summary>A saved rule's name without 2026.12.22.1's label: "* species==Drudge" with an expression is a rule with no name.</summary>
    public static string NameWithoutLabel(string? name, string? expression) =>
        name != null && name.StartsWith(ExpressionOnlyPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(expression) ? "" : name ?? "";

    /// <summary>
    /// The index of the rule that covers <paramref name="monsterName"/>, or -1 (the Default row
    /// applies). <paramref name="expressionOf"/> gives a rule's match expression ("" or null =
    /// none); <paramref name="evaluate"/> says whether an expression is true for this monster.
    /// With no <paramref name="evaluate"/>, expressions are ignored: a named rule matches by name
    /// alone and a rule with no name never matches (the engine's view, which can't evaluate them).
    /// An expression is only evaluated for a rule whose name already matches, or for a nameless
    /// rule once no named rule has.
    /// </summary>
    public static int Pick<T>(IReadOnlyList<T> rules, string? monsterName, Func<T, string?> nameOf,
        Func<T, string?>? expressionOf = null, Func<T, string, bool>? evaluate = null)
    {
        if (rules == null || rules.Count == 0) return -1;
        string monster = monsterName ?? "";
        int best = -1, bestLen = -1;
        for (int i = 0; i < rules.Count; i++)
        {
            T r = rules[i];
            string name = nameOf(r) ?? "";
            if (IsExpressionOnly(name) || IsDefault(name)) continue;
            if (name.Length <= bestLen) continue;   // a longer (or earlier, equal) one already won
            if (monster.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (evaluate != null && expressionOf != null)
            {
                string expr = expressionOf(r) ?? "";
                if (!string.IsNullOrWhiteSpace(expr) && !evaluate(r, expr)) continue;
            }
            best = i;
            bestLen = name.Length;
        }
        if (best >= 0 || evaluate == null || expressionOf == null) return best;

        for (int i = 0; i < rules.Count; i++)
        {
            T r = rules[i];
            string name = nameOf(r) ?? "";
            if (!IsExpressionOnly(name)) continue;
            string expr = expressionOf(r) ?? "";
            if (string.IsNullOrWhiteSpace(expr)) continue;
            if (evaluate(r, expr)) return i;
        }
        return -1;
    }

    /// <summary><see cref="Pick{T}"/>'s rule, or <c>default</c> when none covers the monster.</summary>
    public static T? Find<T>(IReadOnlyList<T> rules, string? monsterName, Func<T, string?> nameOf,
        Func<T, string?>? expressionOf = null, Func<T, string, bool>? evaluate = null) where T : class
    {
        int i = Pick(rules, monsterName, nameOf, expressionOf, evaluate);
        return i >= 0 ? rules[i] : null;
    }
}
