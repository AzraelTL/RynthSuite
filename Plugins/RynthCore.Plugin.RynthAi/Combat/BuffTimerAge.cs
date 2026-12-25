using System;
using System.Globalization;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// The character's Age (int property 125, seconds played) as a clock, and the bufftimers.txt lines
/// that key a timer to it.
///
/// Enchantments on a character do not run down while it is logged out, so a timer saved as wall-clock
/// ticks reads as long expired after a long logout and the buff is cast again (a 2026-12-17 #rynthsuite
/// Discord ask: banes, Impenetrability and the other item spells recast after every logout). Age only
/// advances while the character is in game, so "expires at age N" survives a logout unchanged.
///
/// The server sends Age with the character's properties at login; nothing says it is refreshed after
/// that. The clock therefore anchors on the value it reads and adds the time that has passed since
/// (RynthClock); when a later read returns a different value that value is the new anchor.
/// </summary>
internal sealed class CharacterAgeClock
{
    /// <summary>STypeInt AGE: seconds the character has played.</summary>
    public const int PropAge = 125;

    private bool _have;
    private int _lastRead;
    private double _anchorAge;
    private DateTime _anchorAt;

    /// <summary>Feed a read of the Age property. A value of 0 or less is "not known yet".</summary>
    public void Observe(int ageSeconds, DateTime now)
    {
        if (ageSeconds <= 0) return;
        if (_have && ageSeconds == _lastRead) return;
        _have = true;
        _lastRead = ageSeconds;
        _anchorAge = ageSeconds;
        _anchorAt = now;
    }

    /// <summary>The character's age now, in seconds; false until a read has been seen.</summary>
    public bool TryNow(DateTime now, out double ageSeconds)
    {
        ageSeconds = _have ? _anchorAge + Math.Max(0, (now - _anchorAt).TotalSeconds) : 0;
        return _have;
    }
}

/// <summary>One age-keyed line of bufftimers.txt.</summary>
internal sealed class AgedTimerLine
{
    public string Tag = "";
    public uint Id;           // the shield's id; 0 otherwise
    public int Family;
    public long CastTicks;    // wall-clock fallback (a hot reload, when no logout happened)
    public long ExpiresTicks;
    public int Level;
    public long CastAge;      // character age (seconds)
    public long ExpiresAge;
    public string Name = "";
}

/// <summary>
/// Age arithmetic and the new line format. Lines: "tag|id|family|castTicks|expiresTicks|level|castAge|expiresAge|name"
/// with tag itemage / ramage / shieldage. The wall-clock ticks stay in the line for a hot reload (the
/// character never logged out, the ticks are right and the age clock may be anchored late). Lines
/// without an "age" tag are the older format and load as they always did.
/// </summary>
internal static class BuffTimerAge
{
    public const string ItemTag = "itemage";
    public const string RamTag = "ramage";
    public const string ShieldTag = "shieldage";

    public static bool IsAgeTag(string tag) => tag == ItemTag || tag == RamTag || tag == ShieldTag;

    /// <summary>The character age at which a moment (a wall-clock time) falls, given the age now.</summary>
    public static long ToAge(double ageNow, DateTime now, DateTime at)
        => (long)Math.Round(ageNow + (at - now).TotalSeconds);

    /// <summary>The wall-clock time at which a character age falls, given the age now.</summary>
    public static DateTime FromAge(double ageNow, DateTime now, long ageAt)
        => now.AddSeconds(ageAt - ageNow);

    /// <summary>Seconds left on a timer that expires at <paramref name="expiresAge"/>.</summary>
    public static double RemainingSeconds(double ageNow, long expiresAge) => expiresAge - ageNow;

    public static string Format(string tag, uint id, int family, DateTime cast, DateTime expires, int level,
                                string name, double ageNow, DateTime now)
    {
        long castAge = tag == RamTag ? 0 : ToAge(ageNow, now, cast);
        long expAge = ToAge(ageNow, now, expires);
        long castTicks = tag == RamTag ? 0 : cast.Ticks;
        return string.Join("|", tag, id.ToString(CultureInfo.InvariantCulture), family.ToString(CultureInfo.InvariantCulture),
            castTicks.ToString(CultureInfo.InvariantCulture), expires.Ticks.ToString(CultureInfo.InvariantCulture),
            level.ToString(CultureInfo.InvariantCulture), castAge.ToString(CultureInfo.InvariantCulture),
            expAge.ToString(CultureInfo.InvariantCulture), name);
    }

    /// <summary>False for an older-format line (no age tag) or a line that does not parse.</summary>
    public static bool TryParse(string[] p, out AgedTimerLine line)
    {
        line = new AgedTimerLine();
        if (p.Length < 9 || !IsAgeTag(p[0])) return false;
        var ci = CultureInfo.InvariantCulture;
        if (!uint.TryParse(p[1], NumberStyles.Integer, ci, out uint id)
            || !int.TryParse(p[2], NumberStyles.Integer, ci, out int family)
            || !long.TryParse(p[3], NumberStyles.Integer, ci, out long castTicks)
            || !long.TryParse(p[4], NumberStyles.Integer, ci, out long expTicks)
            || !int.TryParse(p[5], NumberStyles.Integer, ci, out int level)
            || !long.TryParse(p[6], NumberStyles.Integer, ci, out long castAge)
            || !long.TryParse(p[7], NumberStyles.Integer, ci, out long expAge))
            return false;
        line = new AgedTimerLine
        {
            Tag = p[0], Id = id, Family = family, CastTicks = castTicks, ExpiresTicks = expTicks, Level = level,
            CastAge = castAge, ExpiresAge = expAge, Name = string.Join("|", p, 8, p.Length - 8),
        };
        return true;
    }
}
