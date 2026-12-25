using System;
using RynthCore.Plugin.RynthNav;

namespace RynthNav.RouteTests;

// Walks keep to the trip's own path (TripFollow.cs, 2026-11-27): each re-plan aims a few yards along the walk the
// markers draw; off it, back to it; progress never goes back, so a walk that doubles back isn't cut across.
// Spotted by SilentKelpie (Forgejo rynth PR #12); re-implemented here.
internal static partial class Program
{
    private static void RunFollow()
    {
        Run(nameof(FollowAimsAlongTheWalk), FollowAimsAlongTheWalk);
        Run(nameof(FollowRejoinsWhenOff), FollowRejoinsWhenOff);
        Run(nameof(FollowNeverCutsBack), FollowNeverCutsBack);
        Run(nameof(FollowHeights), FollowHeights);
        Run(nameof(FollowRejoinsAhead), FollowRejoinsAhead);
        Run(nameof(FollowStallsWhenGettingNowhere), FollowStallsWhenGettingNowhere);
        Run(nameof(FollowShortWalk), FollowShortWalk);
    }

    // An L: 100 yd east, then 100 yd north.
    private static WorldPt[] LWalk() => new[] { new WorldPt(1000, 1000, 0), new WorldPt(1100, 1000, 0), new WorldPt(1100, 1100, 0) };

    private static void FollowAimsAlongTheWalk()
    {
        var f = new TripFollow(1, 0, LWalk());
        Near(f.Length, 200, 1e-6, "the walk's length");
        WorldPt a = f.Aim(1000, 1000, out double off, out bool atEnd);
        Near(a.X, 1000 + TripFollow.AheadUnits, 1e-6, "from the start: AheadUnits along");
        Check(!atEnd && off < 1e-6, "on the walk, not at its end");
        // At the corner, the aim goes round it (north), not straight on east across the field.
        a = f.Aim(1090, 1000, out off, out atEnd);
        Near(a.X, 1100, 1e-6, "past the corner: on the north leg (x)");
        Near(a.Y, 1000 + (90 + TripFollow.AheadUnits - 100), 1e-6, "past the corner: on the north leg (y)");
        // A little to the side of the walk still counts as on it.
        a = f.Aim(1100 - 5, 1050, out off, out atEnd);
        Near(off, 5, 1e-6, "5 yd to the side");
        Near(a.Y, 1050 + TripFollow.AheadUnits, 1e-6, "aims along from the nearest point");
        // Near the end: the step's own point, and planned to it as before.
        a = f.Aim(1100, 1090, out off, out atEnd);
        Check(atEnd && a.X == 1100 && a.Y == 1100, "near the end: the end itself");
        Near(f.Progress, 190, 1e-6, "progress is where you are on it");
    }

    private static void FollowRejoinsWhenOff()
    {
        var f = new TripFollow(1, 0, LWalk());
        f.Aim(1050, 1000, out _, out _);
        // Knocked 30 yd off the walk: aim back at it, a little past its nearest point, not 28 yd ahead.
        WorldPt a = f.Aim(1060, 970, out double off, out bool atEnd);
        Near(off, 30, 1e-6, "30 yd off");
        Near(a.X, 1060 + TripFollow.RejoinUnits, 1e-6, "back to the walk, just past its nearest point");
        Near(a.Y, 1000, 1e-6, "on the walk");
        Near(f.Progress, 50, 1e-6, "progress doesn't move while off");
        Check(!atEnd, "not the end");
    }

    private static void FollowNeverCutsBack()
    {
        // A hairpin: 100 east, 10 north, 100 back west. From the start of the way back, the first leg is 10 yd away.
        var hairpin = new[] { new WorldPt(0, 0, 0), new WorldPt(100, 0, 0), new WorldPt(100, 10, 0), new WorldPt(0, 10, 0) };
        var f = new TripFollow(1, 0, hairpin);
        for (double x = 0; x <= 100; x += 10) f.Aim(x, 0, out _, out _);
        f.Aim(100, 10, out _, out _);
        f.Aim(80, 10, out _, out _);
        Near(f.Progress, 130, 1e-6, "on the way back, 130 yd along");
        // Standing between the legs, nearer the first: the first leg is behind the window, so it isn't picked.
        WorldPt a = f.Aim(60, 4, out double off, out _);
        Check(Math.Abs(off - 6) < 1e-6, $"measured from the way back (6 yd), not the first leg (4 yd): {off:F2}");
        Check(a.Y == 10 && a.X < 60, $"the aim keeps going west on the way back ({a.X:F1}, {a.Y:F1})");
        Check(f.Progress >= 130, "progress never goes back");
        // Two points are the least a walk is.
        bool threw = false;
        try { _ = new TripFollow(1, 0, new[] { new WorldPt(0, 0, 0) }); } catch (ArgumentException) { threw = true; }
        Check(threw, "one point isn't a walk");
    }

    private static void FollowRejoinsAhead()
    {
        var f = new TripFollow(1, 0, LWalk());
        f.Aim(1050, 1000, out _, out _);
        // Knocked off beside a spot 10 yd behind the progress: never aim back past where you had got to.
        WorldPt a = f.Aim(1040, 970, out double off, out _);
        Near(off, 30, 1e-6, "30 yd off, nearest point behind the progress");
        Near(a.X, 1050 + TripFollow.RejoinUnits, 1e-6, "rejoins just ahead of the progress, not behind it");
    }

    private static void FollowStallsWhenGettingNowhere()
    {
        var f = new TripFollow(1, 0, LWalk());
        bool stalled = false;
        // Walking along it: never stalled, however long.
        for (int i = 0; i <= 20; i++) { f.Aim(1000 + i * 3, 1000, out double off, out _); stalled |= f.Stalled(off, i * 700); }
        Check(!stalled, "headway along the walk: never stalled");
        // Turning on the spot: stalled once NoProgressMs has passed, not before.
        long t = 20 * 700;
        f.Aim(1060, 1000, out double at, out _);
        f.Stalled(at, t + 2000);
        Check(!f.Stalled(at, t + TripFollow.NoProgressMs - 100), "not yet");
        Check(f.Stalled(at, t + TripFollow.NoProgressMs + 700), "no headway for NoProgressMs: stalled");

        // A break (a pause, a portal) starts the clock again.
        var g = new TripFollow(1, 0, LWalk());
        g.Aim(1050, 1000, out double o, out _);
        g.Stalled(o, 0);
        Check(!g.Stalled(o, 60_000), "after a gap the clock starts again");

        // Far off the walk and walking back to it is headway, though the progress stands still.
        var h = new TripFollow(1, 0, LWalk());
        h.Aim(1050, 1000, out o, out _);
        h.Stalled(o, 0);
        stalled = false;
        for (int i = 1; i <= 12; i++) { h.Aim(1050, 900 + i * 6, out o, out _); stalled |= h.Stalled(o, i * 700); }
        Check(!stalled, "getting closer to the walk: not stalled");
        // Stuck out there (no closer): stalled.
        for (int i = 13; i <= 20; i++) { h.Aim(1050, 972, out o, out _); stalled |= h.Stalled(o, i * 700); }
        Check(stalled, "off the walk and getting no closer: stalled");

        // Swinging across the off-the-walk line doesn't keep starting the clock again.
        var k = new TripFollow(1, 0, LWalk());
        k.Aim(1050, 1000, out o, out _);
        k.Stalled(o, 0);
        stalled = false;
        for (int i = 1; i <= 12; i++) { k.Aim(1050, i % 2 == 0 ? 987 : 985, out o, out _); stalled |= k.Stalled(o, i * 700); }
        Check(stalled, "rocking at the edge of the walk: stalled");
    }

    private static void FollowShortWalk()
    {
        Check(TripFollow.Short(0, 0, 36, 0), "36 yd: short");
        Check(!TripFollow.Short(0, 0, TripFollow.ShortUnits + 1, 0), "past ShortUnits: kept to the path");
    }

    private static void FollowHeights()
    {
        var ramp = new[] { new WorldPt(0, 0, 10), new WorldPt(100, 0, 30) };
        var f = new TripFollow(1, 0, ramp);
        Near(f.At(50).H, 20, 1e-6, "the height between the points");
        var flat = new[] { new WorldPt(0, 0, double.NaN), new WorldPt(100, 0, double.NaN) };
        Check(double.IsNaN(new TripFollow(1, 0, flat).At(50).H), "no heights given: none made up (the walker uses its own)");
    }
}
