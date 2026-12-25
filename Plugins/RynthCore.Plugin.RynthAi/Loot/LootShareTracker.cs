// ============================================================================
//  RynthAi - Loot/LootShareTracker.cs
//  Whether a fellow's kills are ours to loot (R-20261211-035331-2b70).
//
//  A fellowship made without Share Loot gives no right to loot a fellow's corpse: the server answers
//  the open with "You do not yet have the right to loot the X." and opens nothing. Fellowship Kills
//  used to open them all anyway. ACE tells each member of a Share Loot fellowship with a chat line
//  per fellow ("X has given you permission to loot his or her kills."), and says "You no longer have
//  permission to loot anyone else's kills." on leaving or disbanding. The FellowshipFullUpdate packet
//  is no help: ACE writes the share flag as always on there.
//
//  Per fellow: Yes (their share line came), No (a refusal came for their kill), Unknown (try once).
//  A refusal also marks the whole fellowship No while its member list is unchanged: the flag is the
//  fellowship's, not the fellow's. No game calls here.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RynthCore.Plugin.RynthAi.Loot;

internal sealed class LootShareTracker
{
    public enum Share { Unknown, Yes, No }

    /// <summary>Not in a fellowship this long before the shares are forgotten (a torn read of the
    /// client's fellowship must not clear them, and a share line may beat the client's own update).</summary>
    public const long LeftGraceMs = 3000;

    private static readonly Regex GivenLine = new(
        @"^(?<n>.+?) has given you permission to loot his or her kills\.\s*$", RegexOptions.Compiled);
    private static readonly Regex LostLine = new(
        @"^You have lost permission to loot the kills of (?<n>.+?)\.\s*$", RegexOptions.Compiled);
    private const string EndLine = "You no longer have permission to loot anyone else's kills.";

    private readonly Dictionary<string, Share> _byName = new(StringComparer.OrdinalIgnoreCase);
    private string? _noShareMembers;
    private long _absentSince;
    private long _noteAt;

    /// <summary>A chat line: a share line, an end line or a lost line changes what is known. True when it was one.</summary>
    public bool NoteLine(string? text, long now)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 160) return false;
        text = text.Trim();
        if (text.Equals(EndLine, StringComparison.Ordinal))
        {
            Clear();
            return true;
        }
        Match m = GivenLine.Match(text);
        if (m.Success)
        {
            _byName[Clean(m.Groups["n"].Value)] = Share.Yes;
            _noShareMembers = null;   // the flag is the fellowship's: a share line says it is on
            _noteAt = now;
            _absentSince = 0;
            return true;
        }
        m = LostLine.Match(text);
        if (m.Success)
        {
            _byName.Remove(Clean(m.Groups["n"].Value));
            return true;
        }
        return false;
    }

    /// <summary>The server refused a fellow's kill with "do not yet have the right to loot":
    /// that fellow, and the fellowship as it stands (<paramref name="members"/>), do not share.</summary>
    public void NoteRefused(string? killer, string members)
    {
        if (!string.IsNullOrWhiteSpace(killer))
            _byName[Clean(killer)] = Share.No;
        _noShareMembers = members;
    }

    /// <summary>Every look at a corpse: leaving the fellowship for good forgets what was learned.</summary>
    public void Observe(bool inFellowship, long now)
    {
        if (inFellowship) { _absentSince = 0; return; }
        if (_byName.Count == 0 && _noShareMembers == null) return;
        if (_absentSince == 0) _absentSince = Math.Max(now, _noteAt);
        if (now - _absentSince >= LeftGraceMs) Clear();
    }

    public Share For(string? killer, string members)
    {
        if (string.IsNullOrWhiteSpace(killer)) return Share.Unknown;
        if (_byName.TryGetValue(Clean(killer), out Share s)) return s;
        return _noShareMembers != null && _noShareMembers == members ? Share.No : Share.Unknown;
    }

    public void Clear()
    {
        _byName.Clear();
        _noShareMembers = null;
        _absentSince = 0;
    }

    private static string Clean(string name) => name.Trim().TrimStart('+', '@', '#').Trim();
}
