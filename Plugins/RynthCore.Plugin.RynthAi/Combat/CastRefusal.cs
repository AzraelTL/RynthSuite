using System;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// The server's "&lt;spell&gt; cannot be cast on &lt;target&gt;." for a combat cast.
///
/// R-20261206-211001-26f2: combat picked an Allegiance Avatar as a monster and cast Incantation of
/// Lightning Arc at it 247 times in 20 s; the server refused every one with this line, and nothing
/// read it. When the refusal names the target the cast went at, that target can't be fought with
/// spells: it is set aside for <see cref="SkipSeconds"/>.
/// </summary>
internal static class CastRefusal
{
    public const int SkipSeconds = 30 * 60;
    private const string Marker = " cannot be cast on ";

    /// <summary>The target named by a "... cannot be cast on X." line, or null.</summary>
    public static string? RefusedTarget(string? line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        string s = line.Trim();
        int at = s.IndexOf(Marker, StringComparison.Ordinal);
        if (at <= 0) return null;
        string name = s.Substring(at + Marker.Length).TrimEnd('.', '!', ' ');
        return name.Length == 0 ? null : name;
    }

    /// <summary>The line refuses a cast at the monster named <paramref name="targetName"/>.</summary>
    public static bool RefusesTarget(string? line, string? targetName) =>
        !string.IsNullOrWhiteSpace(targetName)
        && string.Equals(RefusedTarget(line), targetName.Trim(), StringComparison.OrdinalIgnoreCase);
}
