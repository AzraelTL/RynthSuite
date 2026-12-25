using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using RynthCore.MonsterRules;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// Which Monsters rule covers a monster (Plugins/Shared/MonsterRuleMatch.cs, 2026-12-08): the most
// specific name wins, not the first in list order. A problem report: elements set on rules by a
// "root name" (one rule for every kind of a monster) were ignored, because a rule for one kind, or
// one the Damage panel made for it right after Default, came first. Combat (GetRuleForTarget, in
// WeaponTests), pets, /ra equipfor and the engine's Damage panel (same file) all use it.
internal static class RuleMatchTests
{
    public static void Register(Runner r)
    {
        r.Add("rule match: the longest name the monster's contains wins, whatever the list order", LongestWins);
        r.Add("rule match: an exact name wins; equal lengths go by list order", ExactAndTies);
        r.Add("rule match: a false expression drops a rule; nameless expression rules only when no name matches", Expressions);
        r.Add("rule match (R a041): a labelled expression rule matches by its expression alone, after the names", LabelledExpressions);
        r.Add("rule match: Default, blank names and no evaluator (the engine's view)", DefaultAndBlank);
        r.Add("rule match: RuleForName (pets, /ra equipfor) falls back to the Default row", RuleForNameDefault);
        r.Add("rule match: same file as RynthCore src\\Shared (when the sibling is checked out)", SameAsRynthCore);
    }

    private sealed record R(string Name, string Expr = "");

    private static int Pick(List<R> rules, string monster, Func<string, bool>? eval = null)
        => MonsterRuleMatch.Pick(rules, monster, r => r.Name, r => r.Expr, eval == null ? null : (r, e) => eval(e));

    private static void LongestWins()
    {
        var rootFirst = new List<R> { new("Default"), new("Gloom Shadow"), new("Gloom Shadow Bowyer") };
        Check.Eq(Pick(rootFirst, "Gloom Shadow Bowyer"), 2, "the kind's own rule beats the root rule listed before it");
        Check.Eq(Pick(rootFirst, "Gloom Shadow Battlemage"), 1, "another kind: the root rule");
        Check.Eq(Pick(rootFirst, "Gloom Shadow"), 1, "the root monster itself: the root rule");

        var rootLast = new List<R> { new("Default"), new("Gloom Shadow Bowyer"), new("Gloom Shadow") };
        Check.Eq(Pick(rootLast, "Gloom Shadow Bowyer"), 1, "root listed last: the kind's rule still wins");
        Check.Eq(Pick(rootLast, "Gloom Shadow Battlemage"), 2, "and the root rule still covers the others");
        Check.Eq(Pick(rootLast, "Drudge Skulker"), -1, "nothing matches: -1 (Default)");

        // Case doesn't matter; a longer name that isn't in the monster's doesn't count.
        var mixed = new List<R> { new("gloom"), new("Gloom Shadow Bowyer Captain"), new("SHADOW BOWYER") };
        Check.Eq(Pick(mixed, "Gloom Shadow Bowyer"), 2, "any case; a longer name not contained is no match");
    }

    private static void ExactAndTies()
    {
        var rules = new List<R> { new("Shadow"), new("Gloom Shadow"), new("Gloom") };
        Check.Eq(Pick(rules, "Gloom Shadow"), 1, "the exact name is the longest");
        var ties = new List<R> { new("Shadow A"), new("Shadow B"), new("Gloom") };
        Check.Eq(Pick(ties, "Shadow A Shadow B"), 0, "two names of one length: the first listed");
        var dup = new List<R> { new("Gloom"), new("gloom") };
        Check.Eq(Pick(dup, "Gloom Shadow"), 0, "the same name twice: the first listed");
    }

    private static void Expressions()
    {
        int calls = 0;
        bool Eval(string e) { calls++; return e == "yes"; }
        var rules = new List<R> { new("Gloom Shadow"), new("Gloom Shadow Bowyer", "no"), new("", "yes") };
        Check.Eq(Pick(rules, "Gloom Shadow Bowyer", Eval), 0, "the kind's rule has a false expression: the root rule");
        rules[1] = new("Gloom Shadow Bowyer", "yes");
        Check.Eq(Pick(rules, "Gloom Shadow Bowyer", Eval), 1, "its expression is true: the kind's rule");
        Check.Eq(Pick(rules, "Drudge", Eval), 2, "no named match: the nameless expression rule");

        calls = 0;
        Pick(new List<R> { new("Drudge", "yes"), new("Gloom", "yes") }, "Gloom Shadow", Eval);
        Check.Eq(calls, 1, "an expression is evaluated only for a rule whose name matches");
        calls = 0;
        Pick(new List<R> { new("Gloom"), new("", "yes") }, "Gloom Shadow", Eval);
        Check.Eq(calls, 0, "a nameless rule isn't evaluated once a named one matched");

        var nameless = new List<R> { new("", "no"), new("", "yes"), new("", "yes") };
        Check.Eq(Pick(nameless, "Anything", Eval), 1, "nameless rules: the first true one in list order");
    }

    private static void LabelledExpressions()
    {
        // R a041: 2026.12.22.1 named an expression-only rule "* species==Drudge"; a saved one still works and loses the label on load.
        const string label = "* species==Drudge";
        var s = new LegacyUiSettings();
        s.MonsterRules.Clear();
        s.MonsterRules.Add(new MonsterRule { Name = label, MatchExpression = "species==Drudge", Priority = 7 });
        s.MonsterRules.Add(new MonsterRule { Name = "Drudge Slinker", MatchExpression = "range>5" });
        s.MonsterRules.Add(new MonsterRule { Name = "*odd" });
        s.EnsureDefaultRule();
        Check.Eq(string.Join("|", s.MonsterRules.ConvertAll(m => m.Name)), "Default||Drudge Slinker|*odd", "load: the label goes, other names stay");
        Check.Eq(s.MonsterRules[1].Priority, 7, "load: the rule keeps its settings");
        Check.True(MonsterRuleMatch.IsExpressionOnly(label) && MonsterRuleMatch.IsExpressionOnly("") && !MonsterRuleMatch.IsExpressionOnly("Drudge"), "label: " + label);
        var rules = new List<R> { new("Default"), new(label, "yes"), new("Drudge Slinker") };
        Check.Eq(Pick(rules, "Banderling", e => true), 1, "matches by its expression, whatever the name");
        Check.Eq(Pick(rules, "Drudge Slinker", e => true), 2, "a name rule still wins");
        Check.Eq(Pick(rules, "Banderling", e => false), -1, "a false expression: no match");
        Check.Eq(Pick(new List<R> { new(label) }, label, e => true), -1, "a label with no expression never matches");
    }

    private static void DefaultAndBlank()
    {
        var rules = new List<R> { new("Default"), new(""), new("   "), new("default") };
        Check.Eq(Pick(rules, "Default"), -1, "the Default row is never a match (any case)");
        Check.Eq(Pick(rules, "Gloom Shadow", e => true), -1, "blank names with no expression never match");
        var engine = new List<R> { new("", "yes"), new("Gloom", "no") };
        Check.Eq(Pick(engine, "Gloom Shadow"), 1, "no evaluator: expressions ignored, the name matches alone");
        Check.Eq(Pick(engine, "Drudge"), -1, "no evaluator: a nameless rule never matches");
        Check.Eq(MonsterRuleMatch.Pick(new List<R>(), "Gloom", r => r.Name), -1, "no rules");
        Check.Eq(MonsterRuleMatch.Pick(rules, null, r => r.Name), -1, "no monster name");
    }

    private static void RuleForNameDefault()
    {
        var def = new MonsterRule { Name = "Default" };
        var root = new MonsterRule { Name = "Gloom Shadow", DamageType = "Fire" };
        var kind = new MonsterRule { Name = "Gloom Shadow Bowyer", DamageType = "Cold" };
        var rules = new List<MonsterRule> { def, kind, root };
        Check.True(ReferenceEquals(CombatManager.RuleForName(rules, "Gloom Shadow Bowyer"), kind), "the kind's own rule");
        Check.True(ReferenceEquals(CombatManager.RuleForName(rules, "Gloom Shadow Battlemage"), root), "the root rule");
        Check.True(ReferenceEquals(CombatManager.RuleForName(rules, "Drudge"), def), "nothing else: the Default row");
        Check.True(ReferenceEquals(CombatManager.RuleForName(rules, "default"), def), "the name Default: the Default row");
    }

    private static void SameAsRynthCore()
    {
        string here = Path.GetFullPath(Path.Combine(ThisFile(), "..", "..", "..", "..", "Plugins", "Shared", "MonsterRuleMatch.cs"));
        string sibling = Path.GetFullPath(Path.Combine(ThisFile(), "..", "..", "..", "..", "..", "RynthCore", "src", "Shared", "MonsterRuleMatch.cs"));
        Check.True(File.Exists(here), "RynthSuite copy found at " + here);
        if (!File.Exists(sibling))
        {
            Console.WriteLine($"    (no RynthCore sibling at {sibling}; comparison skipped)");
            return;
        }
        Check.True(Text(here) == Text(sibling),
            "Plugins\\Shared\\MonsterRuleMatch.cs matches RynthCore src\\Shared\\MonsterRuleMatch.cs");
    }

    private static string Text(string path) => File.ReadAllText(path).Replace("\r\n", "\n");

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
