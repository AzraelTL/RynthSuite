using System.Collections.Generic;

namespace RynthCore.Plugin.RynthNav;

// Which wand in the pack a recall wields next. One the server refuses (your skill is too low, and
// the like), or that never reaches your hand after MaxTries, is left out for a while so the next
// one gets its turn (12-28 20:31: the first wand was asked for again and again until 15 s ran out).
internal sealed class WandChoice
{
    internal const int MaxTries = 3;
    internal const long SkipMs = 5 * 60 * 1000;
    private const uint TooBusy = 0x1D;                 // "you're too busy": not a refusal of the wand

    private readonly Dictionary<uint, long> _skipUntil = new();
    private uint _asked;
    private int _tries, _seqAtAsk;

    /// <summary>A new recall: count tries afresh. Wands already left out stay left out.</summary>
    internal void Reset() { _asked = 0; _tries = 0; }

    /// <summary>A wield of <paramref name="id"/> was sent; <paramref name="errorSeq"/> is the server's error count then.</summary>
    internal void Asked(uint id, int errorSeq)
    {
        if (id != _asked) { _asked = id; _tries = 0; }
        _tries++;
        _seqAtAsk = errorSeq;
    }

    /// <summary>
    /// Looked at a step after a wield, with the server's last error: the wand now given up on
    /// (refused, or asked for MaxTries times), or 0 to carry on with it.
    /// </summary>
    internal uint Judge(int errorSeq, uint error, uint errorObject, long now)
    {
        if (_asked == 0) return 0;
        bool refused = errorSeq != _seqAtAsk && errorObject == _asked && error != 0 && error != TooBusy;
        if (!refused && _tries < MaxTries) return 0;
        uint dropped = _asked;
        _skipUntil[dropped] = now + SkipMs;
        Reset();
        return dropped;
    }

    /// <summary>The first of <paramref name="casters"/> not left out; 0 when every one is.</summary>
    internal uint Pick(IReadOnlyList<uint> casters, long now)
    {
        foreach (uint id in casters)
            if (!_skipUntil.TryGetValue(id, out long until) || now >= until) return id;
        return 0;
    }
}
