// ============================================================================
//  RynthSuite - PetEssenceName.cs
//  The " Essence" ending of a pet essence's name, in every spelling servers use (2026-12-17).
//
//  R-20261214-015452-8a02 (Conquest): "it's not summoning my Coal Fist". Conquest names it
//  "Coal Fist Essense". Add Selected / Fill From Pack typed it General (the name test wanted
//  " Essence"), so it was never summoned, and once typed Pet by hand the pet it summoned
//  ("<name>'s Coal Fist") wasn't matched back to it ("Coal Fist Essense" kept whole).
// ============================================================================

using System;

namespace RynthCore.Plugin.RynthAi;

internal static class PetEssenceName
{
    private static readonly string[] Endings = { " Essence", " Essense" };

    /// <summary>True when the name ends in " Essence" (or a server's " Essense").</summary>
    internal static bool EndsWithEssence(string name)
    {
        foreach (string e in Endings)
            if (name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>"Fire Banshee Essence (250)" or "Coal Fist Essense" → the part the summoned pet is named after.</summary>
    internal static string BaseName(string essenceName)
    {
        foreach (string e in Endings)
        {
            int i = essenceName.IndexOf(e, StringComparison.OrdinalIgnoreCase);
            if (i > 0) return essenceName[..i].Trim();
        }
        return essenceName.Trim();
    }
}
