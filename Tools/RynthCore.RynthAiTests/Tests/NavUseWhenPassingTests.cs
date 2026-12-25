using System.Collections.Generic;
using RynthCore.Plugin.RynthAi;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiTests.Tests;

// Use When Passing (NavUseWhenPassing.cs, 2026-12-09): which listed object a running route uses as it
// passes (the nearest within reach and about the same height, whole name, any case), the one-minute
// cooldown per object, an empty list as off, and the wait after the use (the server's answer, the
// object leaving, or 4 s).
internal static class NavUseWhenPassingTests
{
    public static void Register(Runner r)
    {
        r.Add("use when passing: the nearest listed object within reach is picked", PicksNearest);
        r.Add("use when passing: out of reach, another floor and other names are left alone", IgnoresOthers);
        r.Add("use when passing: whole names, any case, spaces round the commas", NameMatching);
        r.Add("use when passing: the same object is used again only after 60 s, others meanwhile", Cooldown);
        r.Add("use when passing: an empty or blank list is off", EmptyIsOff);
        r.Add("use when passing: the route waits for the answer, the object leaving, or 4 s", WaitEnds);
        r.Add("use when passing: a use that can't go out is let go and still cools down", NotSent);
        r.Add("use when passing: the reach is clamped to 1-20 yd, NaN to the default", ReachClamp);
    }

    // Reach 5 yd = 4.572 m.
    private const float Reach = 5f;

    private static PassingObject Obj(int id, string name, double x, double y, double z = 0) => new(id, name, x, y, z);

    private static void PicksNearest()
    {
        var u = new NavUseWhenPassing();
        var objs = new List<PassingObject>
        {
            Obj(1, "Crystal", 4.0, 0),
            Obj(2, "Crystal", 0, 2.0),
            Obj(3, "Crystal", 3.0, 3.0),
        };
        var pick = u.Pick(objs, "Crystal", Reach, 0, 0, 0, 0, out double d);
        Check.Eq(pick?.Id, 2, "the nearest of three crystals in reach");
        Check.Near(d, 2.0, 1e-9, "its flat distance");

        var edge = u.Pick(new[] { Obj(4, "Lever", 4.5, 0) }, "Lever", Reach, 0, 0, 0, 0, out _);
        Check.Eq(edge?.Id, 4, "4.5 m is inside 5 yd (4.57 m)");
    }

    private static void IgnoresOthers()
    {
        var u = new NavUseWhenPassing();
        var objs = new List<PassingObject>
        {
            Obj(1, "Crystal", 4.7, 0),          // just past 5 yd
            Obj(2, "Crystal", 1.0, 0, 3.5),     // the floor above
            Obj(3, "Crystal", 1.0, 0, -3.0),    // 3 m below: not the same floor
            Obj(4, "Crystal Shard", 1.0, 0),    // another name
            Obj(5, "Drudge", 0.5, 0),
            Obj(6, "Crystal", double.NaN, 0),   // a bad position read
        };
        Check.Null(u.Pick(objs, "Crystal", Reach, 0, 0, 0, 0, out _), "nothing listed is in reach on this floor");

        var slope = u.Pick(new[] { Obj(7, "Crystal", 2.0, 0, 2.5) }, "Crystal", Reach, 0, 0, 0, 0, out double d);
        Check.Eq(slope?.Id, 7, "2.5 m higher (a slope, a step) still counts");
        Check.Near(d, 2.0, 1e-9, "the distance is flat, not 3D");

        var far = u.Pick(new[] { Obj(8, "Crystal", 9.0, 0) }, "Crystal", 10f, 0, 0, 0, 0, out _);
        Check.Eq(far?.Id, 8, "a longer reach takes it");
    }

    private static void NameMatching()
    {
        var names = NavUseWhenPassing.ParseNames(" Crystal ,lever,, Switch ");
        Check.Eq(names.Count, 3, "three names, the empty one dropped");
        Check.True(NavUseWhenPassing.IsListed("crystal", names), "any case");
        Check.True(NavUseWhenPassing.IsListed("LEVER", names), "any case (upper)");
        Check.True(NavUseWhenPassing.IsListed("Switch", names), "trimmed");
        Check.False(NavUseWhenPassing.IsListed("Crystalline Wisp", names), "a longer name isn't a match");
        Check.False(NavUseWhenPassing.IsListed("Lev", names), "a part of a name isn't a match");
        Check.False(NavUseWhenPassing.IsListed("", names), "no name");

        var u = new NavUseWhenPassing();
        var pick = u.Pick(new[] { Obj(1, "Crystalline Wisp", 1, 0), Obj(2, "LEVER", 2, 0) }, "crystal, lever", Reach, 0, 0, 0, 0, out _);
        Check.Eq(pick?.Id, 2, "the lever, not the wisp");
    }

    private static void Cooldown()
    {
        var u = new NavUseWhenPassing();
        var a = Obj(1, "Crystal", 1, 0);
        var b = Obj(2, "Crystal", 3, 0);
        var both = new[] { a, b };

        long t = 1_000_000;
        var first = u.Pick(both, "Crystal", Reach, 0, 0, 0, t, out _);
        Check.Eq(first?.Id, 1, "the nearer first");
        u.Begin(first!.Value, t);
        Check.True(u.UsedRecently(1, t), "counts as used from the pick");

        var next = u.Pick(both, "Crystal", Reach, 0, 0, 0, t + 1_000, out _);
        Check.Eq(next?.Id, 2, "the other one while the first cools down");
        u.Begin(next!.Value, t + 1_000);

        Check.Null(u.Pick(both, "Crystal", Reach, 0, 0, 0, t + 59_999, out _), "neither again within 60 s");
        var again = u.Pick(both, "Crystal", Reach, 0, 0, 0, t + 60_000, out _);
        Check.Eq(again?.Id, 1, "the first again at 60 s");
        Check.True(u.UsedRecently(2, t + 60_000), "the second still cools down (used 1 s later)");
    }

    private static void EmptyIsOff()
    {
        var u = new NavUseWhenPassing();
        var objs = new[] { Obj(1, "Crystal", 1, 0) };
        Check.Null(u.Pick(objs, "", Reach, 0, 0, 0, 0, out _), "empty");
        Check.Null(u.Pick(objs, null, Reach, 0, 0, 0, 0, out _), "null (an old profile)");
        Check.Null(u.Pick(objs, " , ,", Reach, 0, 0, 0, 0, out _), "only commas and spaces");
        Check.Eq(NavUseWhenPassing.ParseNames("  ").Count, 0, "blank parses to nothing");
        Check.Eq(u.Step(0, gone: false, answered: false), PassingUseStep.None, "nothing under way");
    }

    private static void WaitEnds()
    {
        var o = Obj(1, "Crystal", 1, 0);

        var u = new NavUseWhenPassing();
        u.Begin(o, 0);
        Check.Eq(u.UsingId, 1, "using it");
        Check.Eq(u.Step(100, false, true), PassingUseStep.Send, "before the use goes out an answer means nothing");
        u.Sent(300);
        Check.Eq(u.Step(1_000, false, false), PassingUseStep.Wait, "waiting");
        Check.Eq(u.Step(1_200, false, true), PassingUseStep.Done, "the server answered");
        Check.Eq(u.DoneWhy, "used", "why");
        Check.Eq(u.UsingId, 0, "free again");
        Check.Eq(u.Step(1_300, false, false), PassingUseStep.None, "Done only once");

        u = new NavUseWhenPassing();
        u.Begin(o, 0);
        u.Sent(500);
        Check.Eq(u.Step(4_499, false, false), PassingUseStep.Wait, "still waiting just under 4 s after the use");
        Check.Eq(u.Step(4_500, false, false), PassingUseStep.Done, "4 s after the use, nav goes on");

        u = new NavUseWhenPassing();
        u.Begin(o, 0);
        u.Sent(0);
        Check.Eq(u.Step(200, gone: true, answered: false), PassingUseStep.Done, "the object left");
        Check.Eq(u.DoneWhy, "it's gone", "why");
    }

    private static void NotSent()
    {
        var o = Obj(1, "Lever", 1, 0);
        var u = new NavUseWhenPassing();
        u.Begin(o, 0);
        Check.Eq(u.Step(NavUseWhenPassing.SendWaitMaxMs - 1, false, false), PassingUseStep.Send, "still trying to send");
        Check.Eq(u.Step(NavUseWhenPassing.SendWaitMaxMs, false, false), PassingUseStep.Done, "gave up");
        Check.Eq(u.DoneWhy, NavUseWhenPassing.NotSentWhy, "why");
        Check.Null(u.Pick(new[] { o }, "Lever", Reach, 0, 0, 0, 5_000, out _), "not picked again at once (no loop on a stuck use)");
    }

    private static void ReachClamp()
    {
        Check.Eq(NavUseWhenPassing.ClampReach(0f), 1f, "at least 1 yd");
        Check.Eq(NavUseWhenPassing.ClampReach(50f), 20f, "at most 20 yd");
        Check.Eq(NavUseWhenPassing.ClampReach(float.NaN), NavUseWhenPassing.ReachYardsDefault, "NaN to the default");
        Check.Eq(NavUseWhenPassing.ClampReach(7.5f), 7.5f, "in range kept");
    }
}
