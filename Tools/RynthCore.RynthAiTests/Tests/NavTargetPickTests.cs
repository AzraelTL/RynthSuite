using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiTests.Tests;

// Which of several same-named NPCs or portals a nav step means (NavTargetPick). The positions are
// Tou-Tou's four "Royal Guard"s (landblock F559, metres), where a route that talks to NPCs one at a
// time used whichever guard stood nearest the character instead of the one the step was made at.
internal static class NavTargetPickTests
{
    private static readonly (int Id, double X, double Y)[] Guards =
    {
        (0x7F5590A8, 184.9, 115.5),
        (0x7F5590A9, 189.4, 108.8),
        (0x7F5590AA, 183.9, 117.7),
        (0x7F5590AB, 182.0, 121.6),
    };

    public static void Register(Runner r)
    {
        r.Add("nav target: the guard at the step's spot, not the one nearest the character", SpotBeatsNearest);
        r.Add("nav target: each step of a two-guard route keeps its own guard", TwoStepsTwoGuards);
        r.Add("nav target: no recorded spot picks the nearest, as before", NoSpotNearest);
        r.Add("nav target: the exact name beats a name that only contains it", ExactNameFirst);
        r.Add("nav target: an object whose position can't be read comes after one that can", UnreadAfterRead);
        r.Add("nav target: one match or none", OneOrNone);
        r.Add("nav target: a spot of 0,0 or NaN is no spot", HasSpot);
        r.Add("nav target: name matching", NameMatching);
    }

    private static double Dist(double x1, double y1, double x2, double y2) => Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

    /// <summary>The four guards as candidates, seen from (px, py), for a step made at guard <paramref name="spotIdx"/> (-1: no spot).</summary>
    private static List<NavTargetPick.Candidate> GuardsFrom(double px, double py, int spotIdx)
    {
        var list = new List<NavTargetPick.Candidate>();
        foreach (var g in Guards)
        {
            double spot = spotIdx < 0 ? double.NaN : Dist(g.X, g.Y, Guards[spotIdx].X, Guards[spotIdx].Y);
            list.Add(new NavTargetPick.Candidate(g.Id, exactName: true, Dist(g.X, g.Y, px, py), spot));
        }
        return list;
    }

    private static void SpotBeatsNearest()
    {
        // Standing at (186.0, 116.5): 0x..A8 is 1.5 m away, 0x..AA (the step's guard) 2.4 m.
        var c = GuardsFrom(186.0, 116.5, spotIdx: 2);
        int nearest = 0;
        for (int i = 1; i < c.Count; i++) if (c[i].PlayerYd < c[nearest].PlayerYd) nearest = i;
        Check.Eq(c[nearest].Id, 0x7F5590A8, "the guard nearest the character is 0x7F5590A8 (the old pick)");
        int pick = NavTargetPick.Pick(c);
        Check.Eq(pick >= 0 ? c[pick].Id : 0, 0x7F5590AA, "the step's own guard 0x7F5590AA is used");
    }

    private static void TwoStepsTwoGuards()
    {
        // Step 1 made at 0x..AA, step 2 at 0x..A8; the character stands between them both times.
        var s1 = GuardsFrom(184.4, 116.6, spotIdx: 2);
        var s2 = GuardsFrom(184.4, 116.6, spotIdx: 0);
        int p1 = NavTargetPick.Pick(s1), p2 = NavTargetPick.Pick(s2);
        Check.Eq(p1 >= 0 ? s1[p1].Id : 0, 0x7F5590AA, "step 1 uses its guard");
        Check.Eq(p2 >= 0 ? s2[p2].Id : 0, 0x7F5590A8, "step 2 uses its guard");
    }

    private static void NoSpotNearest()
    {
        var c = GuardsFrom(186.0, 116.5, spotIdx: -1);
        int pick = NavTargetPick.Pick(c);
        Check.Eq(pick >= 0 ? c[pick].Id : 0, 0x7F5590A8, "nearest the character");
    }

    private static void ExactNameFirst()
    {
        var c = new List<NavTargetPick.Candidate>
        {
            new(1, exactName: false, playerYd: 1.0, spotYd: 0.2),   // "Royal Guard Captain" for a "Royal Guard" step
            new(2, exactName: true,  playerYd: 6.0, spotYd: 3.0),
        };
        int pick = NavTargetPick.Pick(c);
        Check.Eq(pick >= 0 ? c[pick].Id : 0, 2, "the exact name");
    }

    private static void UnreadAfterRead()
    {
        var c = new List<NavTargetPick.Candidate>
        {
            new(1, exactName: true, playerYd: 1.0, spotYd: double.NaN),
            new(2, exactName: true, playerYd: 5.0, spotYd: 4.0),
        };
        int pick = NavTargetPick.Pick(c);
        Check.Eq(pick >= 0 ? c[pick].Id : 0, 2, "the one whose spot distance is known");

        var tie = new List<NavTargetPick.Candidate>
        {
            new(1, exactName: true, playerYd: 3.0, spotYd: 0.5),
            new(2, exactName: true, playerYd: 1.0, spotYd: 0.5),
        };
        pick = NavTargetPick.Pick(tie);
        Check.Eq(pick >= 0 ? tie[pick].Id : 0, 2, "same spot distance: the nearer to the character");
    }

    private static void OneOrNone()
    {
        Check.Eq(NavTargetPick.Pick(new List<NavTargetPick.Candidate>()), -1, "none: -1");
        var one = new List<NavTargetPick.Candidate> { new(7, exactName: false, playerYd: double.MaxValue, spotYd: double.NaN) };
        Check.Eq(NavTargetPick.Pick(one), 0, "one match is used, even with nothing known about it");
    }

    private static void HasSpot()
    {
        Check.False(NavTargetPick.HasSpot(0, 0), "0,0 is no spot (a step written without one)");
        Check.False(NavTargetPick.HasSpot(double.NaN, 95.8), "NaN is no spot");
        Check.True(NavTargetPick.HasSpot(-33.6, 95.8), "Tou-Tou's coordinates are a spot");
        Check.True(NavTargetPick.HasSpot(0, 12.5), "on the equator still counts");
    }

    private static void NameMatching()
    {
        Check.True(NavTargetPick.NameMatches("Royal Guard", "royal guard", out bool e1) && e1, "same name, case ignored: exact");
        Check.True(NavTargetPick.NameMatches("Royal Guard Captain", "Royal Guard", out bool e2) && !e2, "containing the name: a match, not exact");
        Check.False(NavTargetPick.NameMatches("Umbral Guard", "Royal Guard", out _), "another name: no match");
    }
}
