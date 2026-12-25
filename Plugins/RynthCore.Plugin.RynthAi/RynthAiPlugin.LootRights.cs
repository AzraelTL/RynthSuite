// RynthAiPlugin.LootRights.cs - Corpses the server says are not ours to loot (R-20261211-035331-2b70).
//
// In a fellowship without Share Loot the server refuses a fellow's corpse with a transient string and
// opens nothing: "You do not yet have the right to loot the X.", "You may not loot the X because the X
// has generated a rare item." or "...because the death was caused by a player killer." That is the
// server's rule for that corpse, not a stuck character. The use check counted each one as an open
// answered but not opened, jumped, said a relog fixes it and paused all looting for 30 s.
//
// The string arrives twice: as the server-message transient string (PluginExports.OnServerMessage) and
// as a chat line (OnChatWindowText); either may come first and the second finds the corpse done.
// The corpse the looter last sent an open for is the one: set aside for good, the use check told to
// forget it, one log line. Opens that fail with no such string still trip the use check as before.
using System;
using System.Text.RegularExpressions;
using RynthCore.Plugin.RynthAi.Loot;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private readonly LootShareTracker _lootShares = new();

    private static readonly Regex NoRightLine = new(
        @"^You do not yet have the right to loot the (?<n>.+)\.\s*$", RegexOptions.Compiled);
    private static readonly Regex NoLootRareLine = new(
        @"^You may not loot the (?<n>.+?) because the .+ has generated a rare item\.\s*$", RegexOptions.Compiled);
    private static readonly Regex NoLootPkLine = new(
        @"^You may not loot the (?<n>.+?) because the death was caused by a player killer\.\s*$", RegexOptions.Compiled);

    /// <summary>The fellows in the client's fellowship, as one string: what a learned "nobody shares" is tied to.</summary>
    private string FellowMembersKey()
    {
        var names = _fellowshipTracker?.GetMemberNames();
        if (names == null) return "";
        var list = new System.Collections.Generic.List<string>(names);
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join("|", list);
    }

    // Lines wait here until the loot tick: the transient string comes in on the network thread.
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Text, long At)> _lootRightsLines = new();

    /// <summary>A server line (transient string or chat): the share lines, and the loot-right refusals.
    /// Queued, and read at the next loot tick.</summary>
    internal void NoteLootRightsText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 200) return;
        NotePickupRefusalText(text);   // "Source item not found!" and the like name a pickup refusal
        if (!text.Contains("loot", StringComparison.Ordinal)) return;   // all the lines we read say it
        if (_lootRightsLines.Count < 64) _lootRightsLines.Enqueue((text, CorpseNowMs));
    }

    private void DrainLootRightsLines()
    {
        while (_lootRightsLines.TryDequeue(out var line))
            ReadLootRightsText(line.Text, line.At);
    }

    private void ReadLootRightsText(string text, long now)
    {
        if (_lootShares.NoteLine(text, now))
            return;

        bool noRight = false;
        Match m = NoRightLine.Match(text);
        if (m.Success) noRight = true;
        else if (!(m = NoLootRareLine.Match(text)).Success && !(m = NoLootPkLine.Match(text)).Success)
            return;

        int id = _lastOpenAttemptCorpseId;
        if (id == 0 || now - _lastOpenSentAt >= LateOpenAnswerMs || _completedCorpses.ContainsKey(id))
            return;   // no open of ours to answer (the player's own use), or already settled by the other feed
        if (_openedContainerId == id) return;
        WorldObject? corpse = _objectCache?[id];
        string name = m.Groups["n"].Value.Trim();
        if (corpse != null && !string.IsNullOrEmpty(corpse.Name)
            && !corpse.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            return;   // it names another corpse

        string killer = corpse != null
            ? ExtractCorpseKillerName(corpse.Values(StringValueKey.LongDesc, string.Empty)) ?? string.Empty
            : string.Empty;
        // A pet's name is shared by every summon of its kind, so the refusal of a pet's kill says nothing
        // about any fellow's sharing: it may have been a stranger's pet.
        bool petKill = KillerForLootRights(killer) != killer;
        bool learned = noRight && !petKill && (InFellowshipOverride?.Invoke() ?? _fellowshipTracker?.IsInFellowship == true);
        if (learned)
            _lootShares.NoteRefused(killer, FellowMembersKey());

        _completedCorpses[id] = now;
        _corpseCooldownUntil.Remove(id);
        _useRefusals.Forget(id);   // not the server being stuck: no jump, no clean stop, no pause
        if (_targetCorpseId == id)
            ResetCorpseTarget();
        Log($"[RynthAi] Corpse loot: the server won't let this character loot 0x{(uint)id:X8} ('{text.Trim()}'); giving up on it for good, not counted by the use check (R-20261211-035331-2b70)."
            + (learned && !string.IsNullOrEmpty(killer) ? $" '{killer}' is treated as not sharing loot." : ""));
    }
}
