// ============================================================================
//  RynthSuite - Plugins/Shared/SessionStats.cs
//  One hunting session's numbers: experience, luminance (total, last five
//  minutes, allegiance pass-up), kills, XP per kill, deaths and Radiance.
//  Compiled into RynthTracker and RynthAi (linked source), so the Tracker
//  panel and the Mini Remote count every number the same way (2026-10-11).
//
//  Pure logic, no host: SessionStatsTracker feeds it property reads and
//  events with their time, so tests can drive it.
//
//  Luminance, by server:
//    retail ACE   lands on the character: AvailableLuminance (6) rises.
//    Aelrynth     the Bank mod's session totals: auto-banked (9102) adds what
//                 never landed, drawn (9103) takes out what the bank put on
//                 the character; Radiance earned is 9101.
//    ACECustom    every grant goes to the bank, BankedLuminance (9005), which
//                 the server pushes with the XP batch. AvailableLuminance only
//                 rises on a bank withdrawal there, so once 9005 is read its
//                 rises are ignored. "Deposited N luminance" and "Received N
//                 luminance from X" move lum into the bank without earning it:
//                 they are taken out of the next bank rises.
//    Both         a server that sends a bank AND Aelrynth's 9102/9103
//                 (DreamWeave): the bank alone counts; 9102's auto-banked lum
//                 is the same lum as the bank's rise (it counted twice).
//    Server bank  a server that banks earned luminance out of the client's
//                 sight: its server plugin reads the bank (a chat command once
//                 a minute) and publishes it in its profile ("bankLuminance");
//                 SessionStatsTracker passes that in as BankLum when 9005 isn't
//                 readable, so it counts exactly as ACECustom's bank (2026-11-02).
//    Pass-up      ACECustom never sends the allegiance counters (9013/9014).
//                 A vassal's pass-up lands in the bank silently, while your own
//                 kill and quest lum prints "You've banked N Luminance.", so
//                 pass-up = bank income minus that chat. Fellowship and Zone
//                 Share splits are silent too and fall into it.
//    Fallback     "You've banked N Luminance." counts on its own only until a
//                 bank property (9005 or 9102) is read; after that the property
//                 covers every source and the chat line would double-count.
//    Bank source  the bank can come from two places (SessionSample.BankSource): the
//                 property 9005, or the server profile's value. The profile wins when
//                 it has one, since a stale 9005 on Conquest never rose (R-20261212-
//                 034835-5e08, earlier R-20261207-025820-cb9c). A change of source
//                 re-baselines the bank, so the jump between the two numbers isn't
//                 income; the source is saved, so a reload can't count it either.
//    Stale bank   Conquest banks pass-up and fellowship luminance silently and prints
//                 only your own. If the bank hasn't moved for five minutes while
//                 "You've banked" lines added luminance, the bank is dead for the rest
//                 of the session: those lines count as earned (the stall's too), the
//                 bank is ignored, and it never flips back (that would count twice).
//                 A profile bank read once a minute moves inside the five minutes.
//
//  Deaths (2026-10-30), from two readings of the player each tick:
//    health       the engine's own vitals: 0 (with a max) after a reading above
//                 0. The player's health never comes through OnUpdateHealth (that
//                 is a target's health), which is why the count used to stay 0.
//                 0/0 (a login, before the vitals) is no reading.
//    NumDeaths    the server's death counter (PropertyInt 43): a rise counts,
//                 so a death while the plugin was unloaded (a reload) is not lost.
//                 A character that never died has no counter until its first death.
//  ACE sends both in one packet (Player.Die: health 0, then NumDeaths), so one
//  death shows on both: the first to show it counts it, the other is matched to
//  it until the player reads alive again. Kill notices never count a death.
// ============================================================================
using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.Shared;

/// <summary>One poll of the player's properties; null = not readable this poll.</summary>
internal readonly record struct SessionSample(
    long? TotalXp,
    long? AvailableLum,
    long? BankLum,
    long? AelBanked,
    long? AelDrawn,
    long? Radiance,
    int BankSource = 0);   // 0 = unknown; SessionBankSource.* says where BankLum came from

/// <summary>Where a poll's bank reading came from (2026-12-12). A different source is a different number.</summary>
internal static class SessionBankSource
{
    public const int Property = 1;   // the player's BankedLuminance (9005)
    public const int Profile = 2;    // the active server profile's "bankLuminance"
}

/// <summary>A session's numbers, computed once per poll for any thread to read.</summary>
internal sealed record SessionStatsView(
    DateTime SessionStartUtc,
    double SessionSeconds,
    long Xp,
    double XpPerHour,
    long Lum,
    double LumPerHour,
    long LumLast5Min,
    long LumPassUp,
    double PassUpPerHour,
    bool PassUpTracked,
    int Kills,
    double KillsPerHour,
    long XpPerKill,
    int Deaths,
    long Rad,
    double RadPerHour,
    bool MaxLevel,
    double XpPerHour5Min = 0)
{
    public static readonly SessionStatsView Empty =
        new(DateTime.UtcNow, 0, 0, 0, 0, 0, 0, 0, 0, false, 0, 0, 0, 0, 0, 0, false);
}

/// <summary>The server's luminance chat lines that matter to the session.</summary>
internal static class SessionLumChat
{
    /// <summary>"You've banked N Luminance." (ACECustom: your own kill / quest lum).</summary>
    public static bool TryOwn(string? text, out long amount)
        => TryAmount(text, "You've banked ", " Luminance", out amount);

    /// <summary>"Deposited N luminance" (character to bank) or "Received N luminance from X" (a transfer).</summary>
    public static bool TryMovedIntoBank(string? text, out long amount)
        => TryAmount(text, "Deposited ", " luminance", out amount)
        || TryAmount(text, "Received ", " luminance from ", out amount);

    // The line starts with the prefix (a player quoting it in a tell doesn't), then "1,234,567", then the suffix.
    private static bool TryAmount(string? text, string prefix, string suffix, out long amount)
    {
        amount = 0;
        if (string.IsNullOrEmpty(text)) return false;
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        if (string.Compare(text, i, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
        i += prefix.Length;
        int digits = 0;
        long value = 0;
        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ',') continue;
            if (c < '0' || c > '9') break;
            if (value > (long.MaxValue - 9) / 10) return false;
            value = value * 10 + (c - '0');
            digits++;
        }
        if (digits == 0) return false;
        if (string.Compare(text, i, suffix, 0, suffix.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
        amount = value;
        return true;
    }
}

internal sealed class SessionStats
{
    /// <summary>XP rises seen this long after one of your kill notices belong to it.</summary>
    public const double KillWindowSec = 2.5;
    /// <summary>A kill found by its corpse takes the unattributed XP of this many seconds before it.</summary>
    public const double CorpseXpLookbackSec = 8.0;
    /// <summary>Retail's level-275 total. Past it a character may still be earning (awakened caps).</summary>
    public const long MaxLevelXp = 191_226_310_247;
    /// <summary>The "Lum (5 min)" window.</summary>
    public static readonly TimeSpan RecentLumWindow = TimeSpan.FromMinutes(5);
    /// <summary>Recent-lum entries closer together than this share one bucket (bounded memory and save size).</summary>
    private static readonly TimeSpan RecentLumBucket = TimeSpan.FromSeconds(5);
    /// <summary>A deposit / transfer line whose bank rise hasn't arrived by then is forgotten.</summary>
    private static readonly TimeSpan MovedIntoBankLife = TimeSpan.FromSeconds(60);
    /// <summary>A bank that hasn't moved this long while "You've banked" lines added luminance is dead (2026-12-12).</summary>
    public static readonly TimeSpan BankStaleAfter = TimeSpan.FromMinutes(5);

    private readonly KillCounter _killCounter = new();

    private DateTime _sessionStart;
    private long _xpTotal, _lumTotal, _radTotal;
    private int _kills, _deaths;
    private bool _maxLevel;

    // XP per kill counts only XP that lands just after one of YOUR kills (the killer
    // notification goes only to whoever landed the killing blow), plus the XP before a kill
    // found by its corpse (a multi-target spell's extra monsters, KillCounter).
    private long _killXp;
    private int _xpKills;               // kills that closed their window (the per-kill divisor)
    private int _openKills;             // kills whose window is still open
    private DateTime _killWindowUntil;
    private readonly List<(DateTime At, long Xp)> _unattributedXp = new();

    // Luminance.
    // XP total at each poll, for the XP/hour of the last five minutes (in memory only: not saved).
    private readonly List<(DateTime At, long Xp)> _xpSamples = new();
    private TrackerRise _xpRise, _lumRise, _radRise, _bankedRise, _drawnRise, _bankRise;
    private long _lumOwn;               // "You've banked" amounts, all session
    private long _bankIncome;           // bank rises, deposits and transfers taken out
    private long _ownSinceBank;         // "You've banked" amounts since the bank was first read
    private long _movedIntoBank;        // deposit / transfer amounts waiting for their bank rise
    private DateTime _movedIntoBankUntil;
    private int _bankSource;            // SessionBankSource of the bank baseline (0 = unknown)
    private bool _bankDead;             // the bank stalled while chat earned luminance: chat counts, bank doesn't
    private DateTime _bankMovedAt;      // when the bank value last changed (or was first read / re-baselined)
    private long _ownSinceMove;         // "You've banked" amounts since then
    private readonly List<(DateTime At, long Amount)> _recentLum = new();
    private long _recentLumSum;

    // Deaths (see the header): the last health reading, the NumDeaths baseline, and the death
    // each reading has counted that the other one hasn't shown yet.
    private bool? _alive;               // null = no reading yet this session (or since a reload)
    private TrackerRise _deathCountRise;
    private bool _deathOpenByHealth;    // counted from health 0; its NumDeaths rise hasn't come
    private int _deathsOpenByCount;     // counted from NumDeaths; their health 0 hasn't been read

    public SessionStats() => Reset(DateTime.UtcNow);

    public DateTime SessionStartUtc => _sessionStart;
    public long XpTotal => _xpTotal;
    public long LumTotal => _lumTotal;
    public long LumOwn => _lumOwn;
    public long RadTotal => _radTotal;
    public int Kills => _kills;
    public int Deaths => _deaths;
    public bool MaxLevel => _maxLevel;

    /// <summary>True once the ACECustom bank (9005) is read: only then can pass-up be told apart.</summary>
    public bool BankTracked => _bankRise.Baseline.HasValue && !_bankDead;

    /// <summary>True once the bank went stale and the chat lines count instead (2026-12-12).</summary>
    public bool BankDead => _bankDead;

    /// <summary>Silent bank income: allegiance pass-up (and fellowship / Zone Share splits).</summary>
    public long LumPassUp => Math.Max(0, _bankIncome - _ownSinceBank);

    /// <summary>Your kills' average XP (0 before a kill window has closed).</summary>
    public long XpPerKill => _xpKills > 0 ? _killXp / _xpKills : 0;

    /// <summary>A fresh session starting at <paramref name="now"/>; the next read of each property is its baseline.</summary>
    public void Reset(DateTime now)
    {
        _sessionStart = now;
        _xpTotal = _lumTotal = _radTotal = 0;
        _kills = _deaths = 0;
        _maxLevel = false;
        _killXp = 0;
        _xpKills = _openKills = 0;
        _killWindowUntil = DateTime.MinValue;
        _unattributedXp.Clear();
        _xpSamples.Clear();
        _killCounter.Reset();
        _xpRise.Clear(); _lumRise.Clear(); _radRise.Clear(); _bankedRise.Clear(); _drawnRise.Clear(); _bankRise.Clear();
        _lumOwn = _bankIncome = _ownSinceBank = 0;
        _movedIntoBank = 0;
        _movedIntoBankUntil = DateTime.MinValue;
        _bankSource = 0;
        _bankDead = false;
        _bankMovedAt = DateTime.MinValue;
        _ownSinceMove = 0;
        _recentLum.Clear();
        _recentLumSum = 0;
        _alive = null;
        _deathCountRise.Clear();
        _deathOpenByHealth = false;
        _deathsOpenByCount = 0;
    }

    // ── Events ───────────────────────────────────────────────────────────────

    /// <summary>The server's killer notification: you landed the killing blow.</summary>
    public void OnKillNotice(string? deathMessage, DateTime now)
    {
        _kills++;
        _openKills++;
        _killWindowUntil = now.AddSeconds(KillWindowSec);
        _killCounter.OnKillNotice(deathMessage, now);
    }

    /// <summary>A chat line: your damage lines (multi-target hits) and the luminance lines.</summary>
    public void OnChat(string? text, DateTime now)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (CombatText.TryParseOutgoingHit(text, out string victim, out _))
        {
            _killCounter.OnHit(victim, now);
            return;
        }
        if (SessionLumChat.TryOwn(text, out long own))
        {
            _lumOwn += own;
            if (_bankDead) AddLum(own, now);   // the bank is dead: the line is all we have
            else if (BankTracked) { _ownSinceBank += own; _ownSinceMove += own; }
            else if (!_bankedRise.Baseline.HasValue) AddLum(own, now);   // no bank property yet: the line is all we have
            return;
        }
        if (SessionLumChat.TryMovedIntoBank(text, out long moved))
        {
            _movedIntoBank += moved;
            _movedIntoBankUntil = now + MovedIntoBankLife;
        }
    }

    /// <summary>A corpse ("Corpse of X", X = <paramref name="monsterName"/>): counts a multi-target spell's extra kill.</summary>
    public KillCounter.CorpseResult OnCorpse(string monsterName, DateTime now)
    {
        var result = _killCounter.OnCorpse(monsterName, now);
        if (result == KillCounter.CorpseResult.Counted) CountCorpseKill(now);
        return result;
    }

    /// <summary>
    /// The player's health from the engine's vitals. 0 after a reading above 0 is a death, unless
    /// NumDeaths already counted it; max 0 (the 0/0 before a login's vitals) is no reading. Read
    /// before <see cref="OnDeathCount"/> in the same tick: the server sends the health first.
    /// </summary>
    public void OnPlayerHealth(uint current, uint max)
    {
        if (max == 0) return;
        bool alive = current > 0;
        if (alive)
        {
            // Alive again (or still): whatever comes from now on is a new death.
            _deathOpenByHealth = false;
            _deathsOpenByCount = 0;
        }
        else if (_alive == true)
        {
            if (_deathsOpenByCount > 0) _deathsOpenByCount--;
            else { _deaths++; _deathOpenByHealth = true; }
        }
        _alive = alive;
    }

    /// <summary>
    /// The server's death counter (NumDeaths). Its first read is the baseline; a rise is that many
    /// deaths, less the one health 0 has already counted.
    /// </summary>
    public void OnDeathCount(int numDeaths)
    {
        long up = _deathCountRise.Take(numDeaths);
        if (up <= 0) return;
        if (_deathOpenByHealth) { _deathOpenByHealth = false; up--; }
        _deaths += (int)up;
        _deathsOpenByCount += (int)up;
    }

    private void CountCorpseKill(DateTime now)
    {
        _kills++;
        bool inKillWindow = _openKills > 0 && now <= _killWindowUntil;
        if (inKillWindow) _openKills++;   // closes with the window, its XP already in it
        else _xpKills++;
        for (int i = _unattributedXp.Count - 1; i >= 0; i--)
        {
            if ((now - _unattributedXp[i].At).TotalSeconds > CorpseXpLookbackSec) continue;
            _killXp += _unattributedXp[i].Xp;
            _unattributedXp.RemoveAt(i);
        }
    }

    // ── Polling ──────────────────────────────────────────────────────────────

    /// <summary>One read of the player's properties: adds what went up since the last read.</summary>
    public void Sample(in SessionSample s, DateTime now)
    {
        bool inKillWindow = _openKills > 0 && now <= _killWindowUntil;
        if (s.TotalXp is long xp && xp > 0)
        {
            long gained = _xpRise.Take(xp);
            _xpTotal += gained;
            _xpSamples.Add((now, _xpTotal));
            PruneXpSamples(now);
            if (inKillWindow) _killXp += gained;
            else if (gained > 0)
            {
                _unattributedXp.RemoveAll(e => (now - e.At).TotalSeconds > CorpseXpLookbackSec);
                _unattributedXp.Add((now, gained));
            }
            // Capped only when past retail's 275 total AND kills keep bringing nothing: an
            // awakened character's cap is higher (Aelrynth), so the total alone can't say.
            _maxLevel = xp >= MaxLevelXp && _xpKills >= 3 && _xpTotal == 0;
        }
        // Close the window once it has run out: its kills join the per-kill average.
        if (_openKills > 0 && !inKillWindow)
        {
            _xpKills += _openKills;
            _openKills = 0;
        }

        if (now > _movedIntoBankUntil) _movedIntoBank = 0;

        long lumUp = 0;
        // ACECustom's bank first, so the character rise below already knows the bank is tracked.
        if (!_bankDead && s.BankLum is long bank && bank >= 0)
        {
            // A new source is a new number: its first reading is a baseline, not a rise.
            bool rebased = s.BankSource != 0 && _bankSource != 0 && s.BankSource != _bankSource;
            if (rebased) _bankRise.Clear();
            if (s.BankSource != 0) _bankSource = (int)s.BankSource;
            long before = _bankRise.Baseline ?? bank;
            bool first = !_bankRise.Baseline.HasValue;
            long up = _bankRise.Take(bank);
            if (first || bank != before) { _bankMovedAt = now; _ownSinceMove = 0; }
            long moved = Math.Min(up, _movedIntoBank);
            _movedIntoBank -= moved;
            up -= moved;
            _bankIncome += up;
            lumUp += up;
        }
        // A bank that stalls while your own lines add luminance is dead for the session (2026-12-12).
        if (!_bankDead && _bankRise.Baseline.HasValue)
        {
            if (_bankMovedAt == DateTime.MinValue) _bankMovedAt = now;   // an older save: count from now
            if (_ownSinceMove > 0 && now - _bankMovedAt >= BankStaleAfter)
            {
                _bankDead = true;
                lumUp += _ownSinceMove;   // what the stall's lines earned and the bank never showed
                _ownSinceMove = 0;
            }
        }
        // Character luminance: the rise, minus what Aelrynth's bank put there, plus what it took
        // before it landed. On ACECustom a rise is a withdrawal, not income.
        long charUp = 0;
        if (s.AvailableLum is long lum && lum >= 0)
        {
            long up = _lumRise.Take(lum);
            if (!_bankRise.Baseline.HasValue) charUp += up;
        }
        // With a bank read, its rises already hold what was auto-banked (and a draw is a bank drop):
        // DreamWeave sends both the bank and 9102, and counting both doubled Lum/hr (2026-11-12).
        // The baselines still move, so a bank that stops being read doesn't count the gap.
        if (s.AelDrawn is long drawn) { long d = _drawnRise.Take(drawn); if (!_bankRise.Baseline.HasValue) charUp -= d; }
        if (s.AelBanked is long banked) { long b = _bankedRise.Take(banked); if (!_bankRise.Baseline.HasValue) charUp += b; }
        if (charUp > 0) lumUp += charUp;
        if (lumUp > 0) AddLum(lumUp, now);

        if (s.Radiance is long rad) _radTotal += _radRise.Take(rad);
    }

    private void AddLum(long amount, DateTime now)
    {
        _lumTotal += amount;
        _recentLumSum += amount;
        int last = _recentLum.Count - 1;
        if (last >= 0 && now - _recentLum[last].At < RecentLumBucket)
            _recentLum[last] = (_recentLum[last].At, _recentLum[last].Amount + amount);
        else
            _recentLum.Add((now, amount));
        PruneRecent(now);
    }

    /// <summary>Luminance earned in the last five minutes.</summary>
    public long LumLast5Min(DateTime now)
    {
        PruneRecent(now);
        return _recentLumSum;
    }

    private void PruneRecent(DateTime now)
    {
        int drop = 0;
        while (drop < _recentLum.Count && now - _recentLum[drop].At > RecentLumWindow)
        {
            _recentLumSum -= _recentLum[drop].Amount;
            drop++;
        }
        if (drop > 0) _recentLum.RemoveRange(0, drop);
    }

    // ── View ─────────────────────────────────────────────────────────────────

    /// <summary>Totals and per-hour figures at <paramref name="now"/> (the clock floors at one second).</summary>
    public SessionStatsView View(DateTime now)
    {
        double seconds = Math.Max(0, (now - _sessionStart).TotalSeconds);
        double hours = Math.Max(seconds, 1) / 3600.0;
        long passUp = LumPassUp;
        return new SessionStatsView(
            _sessionStart, seconds,
            _xpTotal, _xpTotal / hours,
            _lumTotal, _lumTotal / hours,
            LumLast5Min(now),
            passUp, passUp / hours, BankTracked,
            _kills, _kills / hours,
            XpPerKill,
            _deaths,
            _radTotal, _radTotal / hours,
            _maxLevel,
            XpPerHour5Min(now));
    }

    /// <summary>The window of the XP/hour "5min" figure.</summary>
    public static readonly TimeSpan XpRateWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// XP per hour over the last five minutes. A session younger than that gives its own average;
    /// after a plugin reload the window starts at the first reading since, so it is shorter
    /// until five minutes have passed.
    /// </summary>
    public double XpPerHour5Min(DateTime now)
    {
        DateTime cutoff = now - XpRateWindow;
        DateTime from;
        long fromXp;
        if (_sessionStart >= cutoff) { from = _sessionStart; fromXp = 0; }
        else if (_xpSamples.Count == 0) return 0;
        else
        {
            // The latest reading at or before the cutoff; the oldest one kept when none is that old.
            int i = 0;
            while (i + 1 < _xpSamples.Count && _xpSamples[i + 1].At <= cutoff) i++;
            (from, fromXp) = _xpSamples[i];
        }
        double seconds = Math.Max((now - from).TotalSeconds, 1);
        return Math.Max(0, _xpTotal - fromXp) / (seconds / 3600.0);
    }

    // Keeps one reading at or before the cutoff (the window's start) and everything after it.
    private void PruneXpSamples(DateTime now)
    {
        DateTime cutoff = now - XpRateWindow;
        int drop = 0;
        while (drop + 1 < _xpSamples.Count && _xpSamples[drop + 1].At <= cutoff) drop++;
        if (drop > 0) _xpSamples.RemoveRange(0, drop);
    }

    // ── Persistence (TrackerSessionStore) ────────────────────────────────────

    /// <summary>Copies the session into <paramref name="s"/> (identity fields are the caller's).</summary>
    public void CaptureInto(TrackerSessionState s, DateTime now)
    {
        PruneRecent(now);
        s.SessionStartUtcTicks = _sessionStart.Ticks;
        s.XpTotal = _xpTotal;
        s.LumTotal = _lumTotal;
        s.RadTotal = _radTotal;
        s.KillsTotal = _kills;
        s.DeathsTotal = _deaths;
        s.KillXp = _killXp;
        s.XpKills = _xpKills;
        s.OpenKills = _openKills;
        s.KillWindowUntilUtcTicks = _killWindowUntil.Ticks;
        s.MaxLevel = _maxLevel;
        s.XpBase = _xpRise.Baseline;
        s.LumBase = _lumRise.Baseline;
        s.RadBase = _radRise.Baseline;
        s.BankedBase = _bankedRise.Baseline;
        s.DrawnBase = _drawnRise.Baseline;
        s.BankLumBase = _bankRise.Baseline;
        s.LumOwn = _lumOwn;
        s.BankIncome = _bankIncome;
        s.OwnSinceBank = _ownSinceBank;
        s.BankSource = _bankSource;
        s.BankDead = _bankDead;
        s.BankMovedUtcTicks = _bankMovedAt == DateTime.MinValue ? 0 : _bankMovedAt.Ticks;
        s.OwnSinceMove = _ownSinceMove;
        s.DeathCountBase = _deathCountRise.Baseline;
        s.DeathOpen = _deathOpenByHealth;
        s.RecentLum.Clear();
        foreach (var (at, amount) in _recentLum) s.RecentLum.Add((at.Ticks, amount));
    }

    /// <summary>Carries on a saved session: the next read counts everything above the saved baselines.</summary>
    public void ApplyFrom(TrackerSessionState s)
    {
        Reset(new DateTime(s.SessionStartUtcTicks, DateTimeKind.Utc));
        _xpTotal = s.XpTotal;
        _lumTotal = s.LumTotal;
        _radTotal = s.RadTotal;
        _kills = s.KillsTotal;
        _deaths = s.DeathsTotal;
        _killXp = s.KillXp;
        _xpKills = s.XpKills;
        _openKills = s.OpenKills;   // an expired window closes on the first poll, as usual
        _killWindowUntil = new DateTime(s.KillWindowUntilUtcTicks, DateTimeKind.Utc);
        _maxLevel = s.MaxLevel;
        _xpRise.Restore(s.XpBase);
        _lumRise.Restore(s.LumBase);
        _radRise.Restore(s.RadBase);
        _bankedRise.Restore(s.BankedBase);
        _drawnRise.Restore(s.DrawnBase);
        _bankRise.Restore(s.BankLumBase);
        _lumOwn = s.LumOwn;
        _bankIncome = s.BankIncome;
        _ownSinceBank = s.OwnSinceBank;
        _bankSource = (int)s.BankSource;
        _bankDead = s.BankDead;
        _bankMovedAt = s.BankMovedUtcTicks > 0 ? new DateTime(s.BankMovedUtcTicks, DateTimeKind.Utc) : DateTime.MinValue;
        _ownSinceMove = s.OwnSinceMove;
        // The last health reading is not carried over: after an engine reload the vitals can read
        // 0 with a max for a moment before the health is seeded, and that is no death. A death the
        // reload hid comes in through NumDeaths' saved baseline instead.
        _deathCountRise.Restore(s.DeathCountBase);
        _deathOpenByHealth = s.DeathOpen;
        foreach (var (at, amount) in s.RecentLum)
        {
            _recentLum.Add((new DateTime(at, DateTimeKind.Utc), amount));
            _recentLumSum += amount;
        }
    }
}
