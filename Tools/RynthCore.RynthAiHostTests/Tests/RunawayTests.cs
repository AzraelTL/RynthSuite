using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Meta;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

/// <summary>
/// What a player writes must not run away with the game thread: a pattern that never ends, a meta
/// whose calls never return, a ring cast at a target. Reported in rynth PR 32.
/// </summary>
internal static class RunawayTests
{
    public static void Register(Runner r)
    {
        r.Add("runaway: a pattern that never ends gives up, and is not tried for ever", PatternGivesUp);
        r.Add("runaway: ordinary patterns still match", PatternsStillMatch);
        r.Add("runaway: a meta that calls without returning keeps the last 1000 calls", CallsCapped);
        r.Add("/mt cast: rings and walls have no target (by family), bolts and buffs do", UntargetedByFamily);
    }

    private static void PatternGivesUp()
    {
        string bad = "(a+)+$", text = new string('a', 60) + "!";
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 200; i++) Check.False(RegexCache.IsMatch(text, bad), "no match");
        Check.True(RegexCache.Get(bad) is Regex rx && !rx.SafeIsMatch(text), "the shared one gives up too");
        Check.False(RegexCache.Match(text, bad).Success, "and Match");
        Check.True(sw.ElapsedMilliseconds < 2000, $"200 tries in {sw.ElapsedMilliseconds} ms");
    }

    private static void PatternsStillMatch()
    {
        Check.True(RegexCache.IsMatch("Drudge Slinker", "^drudge", RegexOptions.IgnoreCase), "a match");
        Check.False(RegexCache.IsMatch("Mosswart", "^drudge", RegexOptions.IgnoreCase), "no match");
        Check.False(RegexCache.IsMatch("x", "(", RegexOptions.None), "a broken pattern is no match");
    }

    private static void CallsCapped()
    {
        FakeHost.Reset();
        var m = new MetaManager(new LegacyUiSettings(), FakeHost.Create(), new PlayerVitalsCache());
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Instance;
        MethodInfo push = typeof(MetaManager).GetMethod("PushCall", any)!;
        for (int i = 1; i <= 1500; i++) push.Invoke(m, new object[] { "S" + i });
        var stack = (Stack<string>)typeof(MetaManager).GetField("_stateStack", any)!.GetValue(m)!;
        var paused = (Stack<double?>)typeof(MetaManager).GetField("_statePPaused", any)!.GetValue(m)!;
        Check.Eq(stack.Count, MetaManager.MaxCallDepth, "capped");
        Check.Eq(paused.Count, stack.Count, "the P clocks with it");
        Check.Eq(stack.Peek(), "S1500", "the newest is on top");
        string[] all = stack.ToArray();
        Check.Eq(all[^1], "S501", "the oldest went");
        Check.Eq(FakeHost.Chat.FindAll(l => l.Contains("calls without a Return")).Count, 1, "said once");
    }

    private static void UntargetedByFamily()
    {
        Check.True(RynthAiPlugin.IsUntargetedSpell(2673), "Ring of Unspeakable Agony");
        Check.True(RynthAiPlugin.IsUntargetedSpell(1839), "Blistering Creeper");
        Check.False(RynthAiPlugin.IsUntargetedSpell(27), "Flame Bolt I");
        Check.False(RynthAiPlugin.IsUntargetedSpell(2), "Strength Self I");
        Check.False(RynthAiPlugin.IsUntargetedSpell(0), "no spell");
    }
}
