// ============================================================================
//  RynthSuite - Plugins/Shared/XpReport.cs
//  The XP report line (/ra xp, /ub xp), like Virindi's:
//    You've made 5,166,609,103 XP in 00:06:21 for 48,772,677,387 XP/hour
//    (5min 53,367,141,336 XP/hour). 8,528,830,047,196 XP to reach level 566, ETA 06:52:08.
//  Pure logic (no host), so the session tests compile it in.
//
//  LevelXp: the retail chart (total XP to reach each level) ends at 275. Past it the
//  DreamWeave server grows each step by the chart's last growth (step 275 / step 274), cut off to a
//  whole number each step (ACE-DreamWeave EnlightenmentXpCurve); checked against a level-344 character with
//  600,303,541,190 XP, who needs 2,512,986,244 more. A server with no level past 275 never asks.
// ============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;

namespace RynthCore.Plugin.Shared;

internal static class LevelXp
{
    public const int RetailMaxLevel = 275;
    /// <summary>Past this the cumulative total stops growing (the server's own cap, long.MaxValue / 2).</summary>
    private const long Cap = long.MaxValue / 2;
    /// <summary>Levels asked for beyond this are refused (a typo shouldn't build a huge table).</summary>
    public const int MaxLevel = 2000;

    // Index = level (0 and 1 need nothing).
    private static readonly long[] Retail =
    {
        0, 0, 1000, 2777, 5697, 10248, 17031, 26784, 40391, 58895, 83511,
        115645, 156898, 209088, 274259, 354692, 452925, 571762, 714286, 883872, 1084206,
        1319289, 1593459, 1911400, 2278153, 2699136, 3180153, 3727407, 4347513, 5047517, 5834900,
        6717600, 7704021, 8803044, 10024047, 11376914, 12872048, 14520384, 16333408, 18323161, 20502261,
        22883912, 25481915, 28310688, 31385275, 34721359, 38335275, 42244029, 46465302, 51017472, 55919623,
        61191556, 66853809, 72927666, 79435170, 86399136, 93843170, 101791673, 110269863, 119303784, 128920317,
        139147200, 150013037, 161547311, 173780397, 186743581, 200469064, 214989984, 230340425, 246555428, 263671011,
        281724178, 300752932, 320796288, 341894292, 364088025, 387419625, 411932296, 437670319, 464679072, 493005039,
        522695823, 553800159, 586367933, 620450186, 656099136, 693368187, 732311940, 772986213, 815448050, 859755734,
        905968800, 954148054, 1004355577, 1056654747, 1111110248, 1167788081, 1226755584, 1288081441, 1351835695, 1418089761,
        1486916445, 1558389948, 1632585888, 1709581309, 1789454692, 1872285975, 1958156562, 2047149336, 2139348672, 2234840456,
        2333712089, 2436052509, 2541952200, 2651503203, 2764799136, 2881935203, 3003008207, 3128116563, 3257360317, 3390841150,
        3528662400, 3670929071, 3817747844, 3969227097, 4125476914, 4286609098, 4452737184, 4623976457, 4800443961, 4982258511,
        5169540711, 5362412965, 5560999488, 5765426325, 5975821358, 6192314325, 6415036828, 6644122352, 6879706272, 7121925872,
        7370920356, 7626830859, 7889800466, 8159974219, 8437499136, 8722524219, 9015200473, 9315680913, 9624120583, 9940676567,
        10265508000, 10598776087, 10940644110, 11291277447, 11650843580, 12019512114, 12397454784, 12784845474, 13181860228, 13588677261,
        14005476978, 14432441981, 14869757088, 15317609341, 15776188025, 16245684675, 16726293095, 17218209369, 17721631872, 18236761289,
        18763800622, 19302955209, 19854432732, 20418443236, 20995199136, 21584915236, 22187808740, 22804099263, 23434008850, 24077761983,
        24735585600, 25407709103, 26094364377, 26795785797, 27512210247, 28243877131, 28991028384, 29753908491, 30532764494, 31327846011,
        32139405244, 32967696998, 33812978688, 34675510358, 35555554692, 36453377025, 37369245362, 38303430385, 39256205472, 40227846705,
        41218632889, 42228845559, 43258768999, 44308690253, 45378899136, 46469688253, 47581353006, 48714191613, 49868505116, 51044597400,
        52242775200, 53463348120, 54706628644, 55972932147, 57262576914, 58575884147, 59913177984, 61274785507, 62661036761, 64072264761,
        65508805511, 66970998015, 68459184288, 69973709375, 71514921358, 73083171375, 74678813628, 76302205402, 77953707072, 79633682122,
        81342497156, 83080521909, 84848129266, 86645695269, 88473599136, 90332223269, 92221953273, 94143177963, 96096289383, 98081682817,
        100099756800, 102150913137, 104235556910, 106354096497, 108506943580, 110694513164, 112917223584, 115175496524, 117469757028, 119800433511,
        122167957778, 124572765031, 127015293888, 129495986391, 132015288025, 134573647725, 137171517895, 139809354419, 142487616672, 145206767539,
        147967273422, 150769604259, 153614233532, 156501638286, 159432299136, 162406700286, 165425329540, 168488678313, 171597241650, 174751518233,
        177952010400, 181199224153, 184493669177, 187835858847, 191226310247,
    };

    private static readonly List<long> Total = new(Retail);
    private static readonly object Gate = new();

    /// <summary>The total XP that reaches <paramref name="level"/> (0 for level 1 and below).</summary>
    public static long ToReach(int level)
    {
        if (level <= 1) return 0;
        if (level > MaxLevel) level = MaxLevel;
        lock (Gate)
        {
            while (Total.Count <= level) Total.Add(NextTotal());
            return Total[level];
        }
    }

    // One more level past the chart: the last step times the chart's own last growth, the step of
    // 275 over the step of 274 (a constant), cut to a whole number (checked in the tests).
    private static long NextTotal()
    {
        int n = Total.Count;                 // the level being added
        long prev = Total[n - 1];
        if (prev >= Cap) return Cap;
        long last = prev - Total[n - 2];
        long step275 = Retail[275] - Retail[274], step274 = Retail[274] - Retail[273];
        Int128 next = (Int128)prev + (Int128)last * step275 / step274;
        return next >= Cap ? Cap : (long)next;
    }
}

internal static class XpReport
{
    private static readonly CultureInfo Ic = CultureInfo.InvariantCulture;

    /// <summary>1,234,567 (never culture-dependent).</summary>
    public static string Num(long v) => v.ToString("N0", Ic);

    /// <summary>HH:MM:SS, hours not wrapped at 24.</summary>
    public static string Clock(double seconds)
    {
        long s = double.IsFinite(seconds) && seconds > 0 ? (long)seconds : 0;
        return $"{s / 3600:00}:{s / 60 % 60:00}:{s % 60:00}";
    }

    /// <summary>
    /// The report. <paramref name="level"/> is the character's level (0 = unknown) and
    /// <paramref name="totalXp"/> its total experience; <paramref name="targetLevel"/> 0 means the next level.
    /// The "to reach level" half is left out when the level isn't known or the target is out of range.
    /// </summary>
    public static string Format(SessionStatsView v, int level, long totalXp, int targetLevel = 0)
    {
        string text = $"You've made {Num(v.Xp)} XP in {Clock(v.SessionSeconds)} for {Num(PerHour(v.XpPerHour))} XP/hour "
                    + $"(5min {Num(PerHour(v.XpPerHour5Min))} XP/hour).";
        if (level < 1) return text;

        int target = targetLevel > 0 ? targetLevel : level + 1;
        if (target > LevelXp.MaxLevel) return text + $" Level {target} is out of range (the most is {LevelXp.MaxLevel}).";
        long remaining = LevelXp.ToReach(target) - totalXp;
        if (remaining <= 0) return text + $" Level {target} is already reached.";

        // The ETA runs at this session's rate (the session average, as Virindi's does).
        string eta = v.XpPerHour > 0 && double.IsFinite(v.XpPerHour)
            ? Clock(remaining / v.XpPerHour * 3600.0) : "--:--:--";
        return text + $" {Num(remaining)} XP to reach level {target}, ETA {eta}.";
    }

    /// <summary>
    /// The time to the next level at this session's XP rate, short for a HUD row: "45m", "3h 20m", "2d 5h".
    /// "max level" when the session says the character is at its cap (<paramref name="v"/>.MaxLevel),
    /// "0m" when the level is already due, and "--" when the level or
    /// XP isn't known yet or the session has no rate to go by.
    /// </summary>
    public static string NextLevelEta(SessionStatsView v, int level, long totalXp)
    {
        if (v.MaxLevel) return "max level";
        if (level < 1 || totalXp <= 0 || level >= LevelXp.MaxLevel) return "--";
        long remaining = LevelXp.ToReach(level + 1) - totalXp;
        if (remaining <= 0) return "0m";
        if (!(v.XpPerHour >= 1) || !double.IsFinite(v.XpPerHour)) return "--";
        double minutes = Math.Ceiling(remaining / v.XpPerHour * 60.0);
        if (!double.IsFinite(minutes) || minutes > 99.0 * 24 * 60) return "99d+";
        long m = (long)minutes;
        if (m < 60) return m + "m";
        long h = m / 60;
        if (h < 24) return m % 60 == 0 ? h + "h" : h + "h " + m % 60 + "m";
        long d = h / 24;
        return h % 24 == 0 ? d + "d" : d + "d " + h % 24 + "h";
    }

    private static long PerHour(double v) => double.IsFinite(v) && v > 0 ? (long)Math.Round(v, MidpointRounding.AwayFromZero) : 0;
}
