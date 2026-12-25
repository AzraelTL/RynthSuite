// ════════════════════════════════════════════════════════════════════════════
//  SearchPick — keyboard picking in a dropdown that has a search box (pure)
// ════════════════════════════════════════════════════════════════════════════
//
//  A 2026-12 Discord request: in the Nav panel's nav file list (and every other
//  dropdown with a search box: FaceKit.Picker's long lists, the Settings
//  dropdowns of 8+ entries) Up / Down move a highlight through the matches,
//  Enter picks the highlighted one (the first match when nothing is
//  highlighted) and Escape closes the list. This is the index part, with no
//  ImGui in it, so tools/SearchPickTests can check it; the keys are read by
//  FaceKit.ReadSearchKey right after the search box is drawn.
//
//  Indices are the caller's item indices (into its full list); "matches" is the
//  ascending list of the ones the search shows.

using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi.Editors;

/// <summary>A key pressed in a dropdown's search box that the list acts on.</summary>
internal enum SearchKey { None, Up, Down, Enter, Escape }

internal static class SearchPick
{
    /// <summary>The search: <paramref name="item"/> contains <paramref name="query"/> (trimmed), ignoring case; an empty query matches all.</summary>
    public static bool Matches(string item, string query)
    {
        string q = query.Trim();
        return q.Length == 0 || item.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Fills <paramref name="matches"/> with the indices of the <paramref name="items"/> the query shows, in order.</summary>
    public static void Filter(IReadOnlyList<string> items, string query, List<int> matches)
    {
        matches.Clear();
        for (int i = 0; i < items.Count; i++)
            if (Matches(items[i], query)) matches.Add(i);
    }

    /// <summary>
    /// The highlight after the search text changed: kept while it is still a match, else the first match
    /// (what Enter would pick), or -1 when nothing matches.
    /// </summary>
    public static int Keep(IReadOnlyList<int> matches, int highlight)
    {
        if (matches.Count == 0) return -1;
        return IndexOf(matches, highlight) >= 0 ? highlight : matches[0];
    }

    /// <summary>
    /// Up (<paramref name="delta"/> -1) / Down (+1) through the matches, stopping at the ends. With no highlight
    /// (or one the search hides) Down goes to the first match and Up to the last. -1 when nothing matches.
    /// </summary>
    public static int Move(IReadOnlyList<int> matches, int highlight, int delta)
    {
        if (matches.Count == 0) return -1;
        int pos = IndexOf(matches, highlight);
        if (pos < 0) return delta < 0 ? matches[^1] : matches[0];
        pos = Math.Clamp(pos + Math.Sign(delta), 0, matches.Count - 1);
        return matches[pos];
    }

    /// <summary>What Enter picks: the highlight if the search shows it, else the first match, else -1 (nothing).</summary>
    public static int EnterPick(IReadOnlyList<int> matches, int highlight)
    {
        if (matches.Count == 0) return -1;
        return IndexOf(matches, highlight) >= 0 ? highlight : matches[0];
    }

    /// <summary>
    /// One key for a list: the new highlight, and the item to pick (-1 for none) or close (Escape). Up / Down move,
    /// Enter picks, Escape closes without picking.
    /// </summary>
    public static (int Highlight, int Pick, bool Close) Apply(SearchKey key, IReadOnlyList<int> matches, int highlight) => key switch
    {
        SearchKey.Up => (Move(matches, highlight, -1), -1, false),
        SearchKey.Down => (Move(matches, highlight, +1), -1, false),
        SearchKey.Enter => (highlight, EnterPick(matches, highlight), false),
        SearchKey.Escape => (highlight, -1, true),
        _ => (highlight, -1, false),
    };

    private static int IndexOf(IReadOnlyList<int> matches, int item)
    {
        if (item < 0) return -1;
        for (int i = 0; i < matches.Count; i++)
            if (matches[i] == item) return i;
        return -1;
    }
}
