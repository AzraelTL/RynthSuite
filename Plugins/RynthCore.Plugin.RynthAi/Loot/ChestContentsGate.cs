using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi.Loot;

/// <summary>
/// What a regenerating chest holds on THIS open, and which cached items are ghosts
/// (R-20261212-181747-29b0, R-20261212-180805-18f8). ACE closes a chest with ChestRegenOnClose by
/// destroying every generated item and generating new ones with new ids, but an item inside a
/// container has no landblock, so the client is never told the old ones are gone: it keeps every
/// earlier generation's items inside the chest (the count grew 36, 40, 46, 52, 53, ...).
///
/// Two faults followed. A chest open found the cache full, took the corpse fast path ("contents are
/// already here") and judged the ghosts before the real items had arrived (they come ~0.5 s after the
/// open); the close that followed regenerated the chest and destroyed the real loot. And a ghost the
/// profile wanted was picked again and again: ACE answers "Source item not found!" at once.
///
/// The plugin sees no list of what this open's ViewContents named: the engine's container contents and
/// the object cache both hold the ghosts too. What it does see is that a regenerated chest has NEW ids.
/// So every id seen in a chest is remembered; on the next open those are the candidates for ghosts, and
/// the open is judged only once an id that was never seen before has shown up and the list has stopped
/// growing (<see cref="QuietMs"/>). Then everything seen before is a ghost. A chest that did not
/// regenerate shows no new id before <c>maxWaitMs</c>; its old items are real and are judged as before.
/// Pure: the caller passes the time since the open.
/// </summary>
internal sealed class ChestContentsGate
{
    /// <summary>How long the list of new ids must hold still before the open's contents are taken as complete.</summary>
    public const long QuietMs = 400;

    /// <summary>Most ids remembered per chest; past it the oldest memory is dropped (a long key run).</summary>
    public const int MaxSeenPerChest = 6000;

    public enum Verdict { Wait, Ready }

    // Per chest: every id ever listed in it, and the ids an item was refused for as not existing.
    private readonly Dictionary<int, HashSet<int>> _seen = new();
    private readonly Dictionary<int, HashSet<int>> _gone = new();

    // The open being judged.
    private int _chest;
    private HashSet<int> _before = new();
    private bool _ready;
    private bool _ghostsApply;
    private int _lastFresh = -1;
    private long _changedAt;

    /// <summary>The ids that are ghosts on this open: known before it, and a regeneration seen (set once <see cref="Ready"/>).</summary>
    public bool GhostsApply => _ready && _ghostsApply;
    public bool Ready => _ready;
    public int GhostCount => _ghostsApply ? _before.Count : 0;

    /// <summary>A chest open starts: what the chest held before it is the ghost candidates.</summary>
    public void BeginOpen(int chestId)
    {
        _chest = chestId;
        _before = _seen.TryGetValue(chestId, out var s) ? new HashSet<int>(s) : new HashSet<int>();
        _ready = false;
        _ghostsApply = false;
        _lastFresh = -1;
        _changedAt = 0;
    }

    /// <summary>
    /// Once per tick while the chest is open. <paramref name="listed"/>: every item the cache and the client
    /// list in the chest. <paramref name="unread"/>: listed items that can't be read yet.
    /// <paramref name="openAge"/>: ms since the open. <paramref name="minMs"/>: no verdict before it.
    /// <paramref name="maxMs"/>: the wait for new items ends here (the chest did not regenerate, or is empty).
    /// </summary>
    public Verdict Observe(int chestId, IReadOnlyCollection<int> listed, int unread, long openAge, long minMs, long maxMs)
    {
        if (chestId != _chest) BeginOpen(chestId);
        Note(chestId, listed);
        if (_ready) return Verdict.Ready;

        int fresh = 0;
        foreach (int id in listed)
            if (!_before.Contains(id) && !IsGone(chestId, id)) fresh++;
        if (fresh != _lastFresh)
        {
            _lastFresh = fresh;
            _changedAt = openAge;
        }
        if (openAge < minMs) return Verdict.Wait;

        bool quiet = openAge - _changedAt >= QuietMs;
        if (fresh > 0 && unread == 0 && quiet)
        {
            _ready = true;
            _ghostsApply = _before.Count > 0;   // a new id beside the old ones: the chest regenerated
            return Verdict.Ready;
        }
        if (openAge >= maxMs)
        {
            _ready = true;
            _ghostsApply = fresh > 0 && _before.Count > 0;   // new items still coming at the limit: take them as the regen
            return Verdict.Ready;
        }
        return Verdict.Wait;
    }

    /// <summary>Remembers ids listed in the chest (they are ghosts after its next regeneration).</summary>
    public void Note(int chestId, IEnumerable<int> listed)
    {
        if (!_seen.TryGetValue(chestId, out var s))
            _seen[chestId] = s = new HashSet<int>();
        if (s.Count > MaxSeenPerChest) s.Clear();
        foreach (int id in listed) s.Add(id);
    }

    /// <summary>An item the server refused as not there: never judged or picked in this chest again.</summary>
    public void MarkGone(int chestId, int itemId)
    {
        if (!_gone.TryGetValue(chestId, out var g))
            _gone[chestId] = g = new HashSet<int>();
        g.Add(itemId);
    }

    public bool IsGone(int chestId, int itemId) => _gone.TryGetValue(chestId, out var g) && g.Contains(itemId);

    /// <summary>
    /// The item is not to be judged or looked up in the open chest: it was refused as not there, or it is a
    /// ghost (after <see cref="Observe"/> said Ready with a regeneration; before that, anything seen before
    /// the open is held back too, so it can't make the list look unfinished).
    /// </summary>
    public bool IsStale(int chestId, int itemId)
    {
        if (IsGone(chestId, itemId)) return true;
        if (chestId != _chest) return false;
        return (!_ready || _ghostsApply) && _before.Contains(itemId);
    }

    /// <summary>The ids to set aside once the open is judged (ghosts and gone items); empty before that.</summary>
    public IEnumerable<int> StaleIds(int chestId)
    {
        if (_gone.TryGetValue(chestId, out var g))
            foreach (int id in g) yield return id;
        if (chestId == _chest && GhostsApply)
            foreach (int id in _before) yield return id;
    }
}
