using System;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace RynthCore.Plugin.RynthAi.Meta;

/// <summary>
/// Process-wide cache of constructed <see cref="Regex"/> instances keyed by
/// (pattern, options). Meta conditions and the expression engine compile the
/// same user pattern every tick / every eval; constructing a Regex parses the
/// pattern each time. Caching the instance removes that per-tick cost.
///
/// Note: deliberately NOT <see cref="RegexOptions.Compiled"/> — that path uses
/// reflection-emit which NativeAOT can't honour (it silently falls back to the
/// interpreter anyway). We cache the interpreter instance instead, which is the
/// real win here. A bad pattern is cached as null so we don't re-throw on it
/// every tick; callers treat a miss/null as "no match".
/// </summary>
internal static class RegexCache
{
    // Sized to hold every distinct pattern in a large VTank loot-snob profile
    // (1600+ rules, many with spell-name / string regexes) so the loot evaluator
    // never thrashes the cache mid-corpse. Interpreter Regex instances are small.
    private const int MaxEntries = 2048;
    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex?> _cache = new();

    /// <summary>
    /// The longest one match may take: a meta or loot rule with a runaway pattern froze the game
    /// thread. Running out of time is "no match".
    /// </summary>
    internal static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);
    /// <summary>After this many time-outs a pattern isn't tried again (a scan of 200 objects would still take 10 s).</summary>
    internal const int MaxTimeouts = 3;
    private static readonly ConcurrentDictionary<Regex, int> _timeouts = new();

    public static Regex? Get(string pattern, RegexOptions options = RegexOptions.None)
    {
        if (string.IsNullOrEmpty(pattern)) return null;
        var key = (pattern, options);
        if (_cache.TryGetValue(key, out var rx)) return rx;

        // Unbounded user patterns: cap the cache so a meta that builds patterns
        // dynamically can't grow it without limit. Coarse reset is fine — the
        // hot patterns just get rebuilt once.
        if (_cache.Count >= MaxEntries) { _cache.Clear(); _timeouts.Clear(); }

        try { rx = new Regex(pattern, options | RegexOptions.CultureInvariant, MatchTimeout); }
        catch { rx = null; }
        _cache[key] = rx;
        return rx;
    }

    public static bool IsMatch(string input, string pattern, RegexOptions options = RegexOptions.None)
    {
        var rx = Get(pattern, options);
        if (rx == null) return false;
        return rx.SafeIsMatch(input);
    }

    /// <summary>IsMatch that answers false when the pattern runs out of time instead of throwing.</summary>
    public static bool SafeIsMatch(this Regex rx, string? input)
    {
        if (TimedOut(rx)) return false;
        try { return rx.IsMatch(input ?? ""); }
        catch (RegexMatchTimeoutException) { NoteTimeout(rx); return false; }
    }

    private static bool TimedOut(Regex rx) => !_timeouts.IsEmpty && _timeouts.TryGetValue(rx, out int n) && n >= MaxTimeouts;
    private static void NoteTimeout(Regex rx) => _timeouts.AddOrUpdate(rx, 1, static (_, n) => n + 1);

    public static Match Match(string input, string pattern, RegexOptions options = RegexOptions.None)
    {
        var rx = Get(pattern, options);
        if (rx == null) return System.Text.RegularExpressions.Match.Empty;
        if (TimedOut(rx)) return System.Text.RegularExpressions.Match.Empty;
        try { return rx.Match(input ?? ""); }
        catch (RegexMatchTimeoutException) { NoteTimeout(rx); return System.Text.RegularExpressions.Match.Empty; }
        catch { return System.Text.RegularExpressions.Match.Empty; }
    }
}
