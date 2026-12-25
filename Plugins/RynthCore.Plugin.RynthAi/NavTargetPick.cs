// ============================================================================
//  RynthSuite - NavTargetPick.cs
//  Which of several same-named objects a Portal or NPC nav step means (2026-12-14).
//
//  A player report (12-14): a route that talks to NPCs one at a time in Tou-Tou talked to the
//  first, then the second, then the second again, then the first, sometimes running a few yards
//  off first. Tou-Tou has four NPCs named "Royal Guard" (two of them 2.4 m apart) and two named
//  "Umbral Guard". The step looked its NPC up by name and used whichever match stood nearest the
//  character, so a step recorded at one guard often used another, and AC walked over to it.
//
//  Every Portal/NPC step already keeps the object's own location (PortalExitNS/EW: the Nav
//  panel's NPC button, VTank's NPC and Portal points, the breadcrumb recorder, the dungeon route
//  maker all write it), "to tell same-named objects apart", but nothing read it. Now:
//    1. an object named exactly as the step beats one whose name only contains it;
//    2. with the step's spot known, the match nearest that spot wins (a match whose position
//       can't be read comes after any that can);
//    3. otherwise, or between equals, the match nearest the character, as before.
//  A step with one match uses it, as before.
// ============================================================================

using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi;

internal static class NavTargetPick
{
    internal readonly struct Candidate
    {
        public Candidate(int id, bool exactName, double playerYd, double spotYd)
        {
            Id = id;
            ExactName = exactName;
            PlayerYd = playerYd;
            SpotYd = spotYd;
        }

        public int Id { get; }

        /// <summary>The object's name is the step's name (case ignored), not just a name containing it.</summary>
        public bool ExactName { get; }

        /// <summary>Distance from the character; double.MaxValue when unknown.</summary>
        public double PlayerYd { get; }

        /// <summary>Distance from the step's recorded object spot; NaN when the step has none or the object's position can't be read.</summary>
        public double SpotYd { get; }
    }

    /// <summary>True when a name matches the step's target: the same name, or a name containing it (case ignored).</summary>
    internal static bool NameMatches(string name, string target, out bool exact)
    {
        exact = name.Equals(target, StringComparison.OrdinalIgnoreCase);
        return exact || name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>True when the step recorded where its object stands (an all-zero spot means none).</summary>
    internal static bool HasSpot(double spotNs, double spotEw) =>
        double.IsFinite(spotNs) && double.IsFinite(spotEw) && (spotNs != 0 || spotEw != 0);

    /// <summary>Index of the candidate the step means, or -1 for an empty list.</summary>
    internal static int Pick(IReadOnlyList<Candidate> candidates)
    {
        int best = -1;
        for (int i = 0; i < candidates.Count; i++)
            if (best < 0 || Better(candidates[i], candidates[best])) best = i;
        return best;
    }

    private static bool Better(in Candidate a, in Candidate b)
    {
        if (a.ExactName != b.ExactName) return a.ExactName;
        bool aSpot = !double.IsNaN(a.SpotYd), bSpot = !double.IsNaN(b.SpotYd);
        if (aSpot != bSpot) return aSpot;
        if (aSpot && a.SpotYd != b.SpotYd) return a.SpotYd < b.SpotYd;
        return a.PlayerYd < b.PlayerYd;
    }
}
