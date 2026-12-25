using System;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;
using T = RynthCore.Plugin.RynthAi.LegacyUi.NavPointType;
using RT = RynthCore.Plugin.RynthAi.LegacyUi.NavRouteType;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261211-215549-ea15 (and R-20261206-042328-4073): the client's gesture state stuck busy after the last kill.
// The character ran in place; navigation took it for terrain (jumps, escape bursts), the hunt left monsters out.
//   - Stuck animation and no movement: no jump, no escape, no stuck count, no snag, one line saying why.
//   - The same without the stuck animation: the jump and escapes as before.
//   - Once stuck, the reading holds until the queue clears, whatever of ours is sent meanwhile; nothing is sent
//     to clear it (no Peace-and-back flip: R-20261217-232733-5ad9 and R-20261218-011508-8d24 jumped in its gap).
internal static class AnimStuckNavTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private const double NS0 = 42.0, EW0 = 33.0;
    private static long _now;

    public static void Register(Runner r)
    {
        r.Add("anim stuck nav (R-20261211-215549-ea15): standing still with the animation stuck, no jump, no escape, no stuck count; one line says why", NavWaits);
        r.Add("anim stuck nav (R-20261211-215549-ea15): standing still without the stuck animation, the jump and escapes run as before", NavStuckAsBefore);
        r.Add("anim stuck nav (R-20261211-215549-ea15): the hunt records no snag and leaves nothing out while the animation reads stuck", HuntNoSnag);
        r.Add("anim stuck: reads stuck after 3 s busy with nothing of ours in flight, not before, not with a use or cast open", ReadsStuck);
        r.Add("anim stuck (R-20261217-232733-5ad9): once stuck, the reading holds with ours in flight and drops only when the queue clears", ReadingHolds);
        r.Add("anim stuck (R-20261217-232733-5ad9): 15 s stuck with nothing to fight sends no stance change and keeps reading stuck", NoFlipSent);
        r.Add("anim stuck nav (R-20261217-232733-5ad9): stuck, then a stance change of ours in flight at the watchdog's 5 s: still no jump", NavNoJumpWithOursInFlight);
    }

    private static void At(double north, double east, float z = 0f) => FakeHost.SetNavPosition(NS0 + north / 240.0, EW0 + east / 240.0, z);

    private static NavPoint Pt(double north, double east) => new() { Type = T.Point, NS = NS0 + north / 240.0, EW = EW0 + east / 240.0, Z = 0 };

    private static NavigationEngine Engine(bool animStuck, NavRouteParser route, out LegacyUiSettings s)
    {
        _now = 1_000_000;
        NavigationEngine.Clock = static () => _now;
        var host = FakeHost.Create();
        s = new LegacyUiSettings { IsMacroRunning = true, EnableNavigation = true, CurrentRoute = route, ActiveNavIndex = 0 };
        return new NavigationEngine(host, s) { AnimationStuck = () => animStuck };
    }

    private static NavRouteParser Walk(bool hunt, double north)
    {
        var r = new NavRouteParser { RouteType = hunt ? RT.Once : RT.Circular, OutdoorHuntWalk = hunt };
        r.Points.Add(Pt(north, 0));
        return r;
    }

    private static void NavWaits()
    {
        FakeHost.Reset();
        At(0, 0);
        var e = Engine(true, Walk(false, 30), out _);
        for (int i = 0; i < 160; i++) { _now += 100; e.Tick(); }   // 16 s frozen, autorun on
        Check.Eq(FakeHost.Logs.Count(l => l.StartsWith("Nav: stuck x", StringComparison.Ordinal)), 0, "no stuck line: " + string.Join(" || ", FakeHost.Logs.TakeLast(6)));
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("escape burst") || l.Contains("recovery #")), 0, "no escape burst or detour");
        Check.Eq(e.StuckSpotHits, 0, "no stuck spot recorded");
        Check.Eq(e.GetStateSnapshot().StuckCount, 0, "the stuck count did not grow");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("waiting on the animation, not terrain") && l.Contains("R-20261211-215549-ea15")), 1, "one line, citing the report");
    }

    private static void NavStuckAsBefore()
    {
        FakeHost.Reset();
        At(0, 0);
        var e = Engine(false, Walk(false, 30), out _);
        for (int i = 0; i < 160; i++) { _now += 100; e.Tick(); }
        var lines = FakeHost.Logs.Where(l => l.StartsWith("Nav: stuck x", StringComparison.Ordinal)).ToList();
        Check.True(lines.Count >= 3, "stuck lines as before: " + string.Join(" || ", lines));
        Check.True(lines[0].Contains(" jump"), "the jump first");
        Check.True(lines.Any(l => l.Contains("escape burst")), "then the escapes");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("waiting on the animation")), 0, "no animation line");
    }

    private static void HuntNoSnag()
    {
        FakeHost.Reset();
        _now = 1_000_000;
        NavigationEngine.Clock = static () => _now;
        var host = FakeHost.Create();
        var p = new RynthAiPlugin();
        typeof(RynthCore.PluginCore.RynthPluginBase).GetMethod("Attach", Any)!.Invoke(p, new object[] { FakeHost.LastApi });
        var dash = new LegacyDashboardRenderer(host);
        var e = new NavigationEngine(host, dash.Settings) { AnimationStuck = () => (bool)typeof(RynthAiPlugin).GetField("_animReadsStuck", Any)!.GetValue(p)! };
        void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(p, v);
        Set("_dashboard", dash);
        Set("_navigationEngine", e);
        Set("_animReadsStuck", true);
        At(0, 0, 30f);
        dash.Settings.IsMacroRunning = true;
        var hunt = (OutdoorHunt)typeof(RynthAiPlugin).GetField("_hunt", Any)!.GetValue(p)!;
        var me = FakeHost.PlayerPose;
        hunt.Start(DateTime.UtcNow, new OutdoorHunt.Vec(((me.Cell >> 24) & 0xFF) * 192.0 + me.X, ((me.Cell >> 16) & 0xFF) * 192.0 + me.Y, 30));
        var walk = Walk(true, 40);
        Set("_huntRoute", walk);
        dash.Settings.CurrentNavPath = string.Empty;
        dash.Settings.CurrentRoute = walk;
        dash.Settings.ActiveNavIndex = 0;
        dash.Settings.EnableNavigation = true;
        for (int i = 0; i < 160; i++) { _now += 100; e.Tick(); }
        typeof(RynthAiPlugin).GetMethod("TickOutdoorHunt", Any)!.Invoke(p, null);
        Check.Eq(hunt.SnagCount, 0, "no snag recorded");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("Hunt: snag")), 0, "no snag line");
        Check.True(!hunt.Note.Contains("left out"), "nothing left out: " + hunt.Note);
    }

    // ── The reading ───────────────────────────────────────────────────────────────────────────

    private static void ReadsStuck()
    {
        Check.False(AnimStuckRead.ReadsStuck(true, 2_900, false), "2.9 s busy: not yet");
        Check.True(AnimStuckRead.ReadsStuck(true, 3_000, false), "3 s busy, nothing of ours: stuck");
        Check.False(AnimStuckRead.ReadsStuck(true, 60_000, true), "a use, cast or attack of ours in flight: not stuck");
        Check.False(AnimStuckRead.ReadsStuck(false, 60_000, false), "a clear queue: not stuck");
    }

    private static void ReadingHolds()
    {
        Check.False(AnimStuckRead.Next(false, true, 8_000, true), "ours in flight before it read stuck: not stuck (the busy may be ours)");
        bool s = AnimStuckRead.Next(false, true, 3_000, false);
        Check.True(s, "3 s with nothing of ours: stuck");
        s = AnimStuckRead.Next(s, true, 3_500, true);
        Check.True(s, "a stance change of ours sent while stuck: still stuck");
        s = AnimStuckRead.Next(s, true, 20_000, true);
        Check.True(s, "and still while it waits on the server");
        s = AnimStuckRead.Next(s, false, 0, true);
        Check.False(s, "the queue reads clear: not stuck");
        Check.False(AnimStuckRead.Next(s, true, 100, false), "a fresh busy starts over (3 s again)");
    }

    private static void NoFlipSent()
    {
        FakeHost.Reset();
        FakeHost.ServerGates = true;
        FakeHost.CombatModeCalls = true;
        FakeHost.CombatModeValue = CombatMode.Melee;
        FakeHost.Create();
        var p = new RynthAiPlugin();
        typeof(RynthCore.PluginCore.RynthPluginBase).GetMethod("Attach", Any)!.Invoke(p, new object[] { FakeHost.LastApi });
        long now = 1_000_000;
        p.AnimClock = () => now;
        var tick = typeof(RynthAiPlugin).GetMethod("TickAnimStuck", Any)!;
        FakeHost.CastBusy = 1;
        bool readStuckAt4s = false;
        for (int i = 0; i < 150; i++)
        {
            now += 100;
            tick.Invoke(p, null);
            if (i == 40) readStuckAt4s = p.AnimationReadsStuck;
        }
        Check.True(readStuckAt4s, "reads stuck 4 s in");
        Check.True(p.AnimationReadsStuck, "still reads stuck 15 s in");
        Check.Eq(FakeHost.CombatModeRequests.Count, 0, "no stance change sent: " + string.Join(",", FakeHost.CombatModeRequests));
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("Peace, then back")), 0, "no flip line");
        FakeHost.CastBusy = 0;
        now += 100;
        tick.Invoke(p, null);
        Check.False(p.AnimationReadsStuck, "clear: not stuck");
    }

    // The 12-17 sequence: the queue wedged after a kill, then a stance change of ours went out and held
    // the reading off for 2 s right as navigation's 5 s watchdog came round. With the reading held, the
    // watchdog sees the animation, not terrain.
    private static void NavNoJumpWithOursInFlight()
    {
        FakeHost.Reset();
        At(0, 0);
        bool stuck = false;
        long busyFor = 0;
        var e = Engine(false, Walk(false, 30), out _);
        e.AnimationStuck = () => stuck;
        for (int i = 0; i < 160; i++)
        {
            _now += 100;
            busyFor += 100;
            bool oursInFlight = busyFor >= 4_000 && busyFor < 6_500;   // a stance change of ours waiting on the server
            stuck = AnimStuckRead.Next(stuck, true, busyFor, oursInFlight);
            e.Tick();
        }
        Check.Eq(FakeHost.Logs.Count(l => l.StartsWith("Nav: stuck x", StringComparison.Ordinal)), 0, "no stuck jump: " + string.Join(" || ", FakeHost.Logs.TakeLast(6)));
        Check.Eq(e.GetStateSnapshot().StuckCount, 0, "the stuck count did not grow");
    }
}
