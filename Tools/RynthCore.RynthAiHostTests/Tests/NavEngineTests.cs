using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Raycasting;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;
using T = RynthCore.Plugin.RynthAi.LegacyUi.NavPointType;
using RT = RynthCore.Plugin.RynthAi.LegacyUi.NavRouteType;

namespace RynthCore.RynthAiHostTests.Tests;

// Route walking (NavigationEngine.Tick) on a fake clock and a fake character: advancing
// through Circular, Linear and Once routes, pause / chat / jump / recall points, the
// closest-point start, the off-track rule (never under 160 yd, which covers a meta's 159 yd),
// where a recovery rejoins the route, and the different-area hold. The recovery planner is
// faked; the area decision itself (NavRecoveryPlanner.ClassifyArea) is tested with fake dat
// lookups. The fake character never moves by itself: each test puts it where it should be.
internal static class NavEngineTests
{
    // Positions are in yards north/east of an origin on the landscape near Holtburg.
    private const double NS0 = 42.0, EW0 = 33.0;
    private static double _n, _e;

    public static void Register(Runner r)
    {
        r.Add("nav engine: walks to each waypoint, a Circular route wraps", CircularWraps);
        r.Add("nav engine: a Linear route turns round at both ends", LinearBounces);
        r.Add("nav engine: a Linear route keeps its direction through a pause", LinearDirectionSurvivesStop);
        r.Add("nav engine: a Once route ends, turns nav off, stays finished, and the player can re-run it from [0]", OnceCompletes);
        r.Add("nav engine: closest approach counts as arriving; a pause forgets it", SweepPass);
        r.Add("nav engine: a pause point waits its time on the clock", PausePoint);
        r.Add("nav engine: standing still through a pause, the stop is sent once and then once a second (not every tick)", PauseStopsOnce);
        r.Add("nav engine: a chat point sends its text once and moves on", ChatPoint);
        r.Add("nav engine: a jump point jumps on arrival (heading and power clamped)", JumpPoint);
        r.Add("nav engine: a recall that teleports moves on after the settle", RecallTeleports);
        r.Add("nav engine: a recall that never fires, next waypoint close: moves on after 60 s", RecallTimeoutNear);
        r.Add("nav engine: macro start picks the nearest plain waypoint", ResumeNearest);
        r.Add("nav engine: indoors, macro start picks the nearest waypoint on foot, not through a wall", ResumeNearestByWalk);
        r.Add("nav engine (11-27): indoors, macro start keeps the waypoint in your own room (no plan, a clear walk) over one a floor below", ResumeNearestOwnRoom);
        r.Add("nav engine: macro start skips a nearest waypoint already walked past, not one still ahead", ResumeNearestPassed);
        r.Add("nav engine: back from a pause that moved 10+ yd, nav heads for the closest waypoint", ResumeAfterPauseMoved);
        r.Add("nav engine: back from a pause that moved under 10 yd, nav keeps its waypoint", ResumeAfterPauseStill);
        r.Add("nav engine: the dungeon patrol keeps its waypoint after a pause that moved it (no closest-waypoint pick)", ResumeAfterPausePatrol);
        r.Add("nav engine (11-28): back from a fight in a side room, the patrol's waypoint behind a wall: walks to the route in sight first, then on to it", InSightSideRoom);
        r.Add("nav engine (11-28): back from a fight, a clear walk to the waypoint (or a map that can't say): nothing changes", InSightClearOrUnknown);
        r.Add("nav engine (11-28): back from a fight, only the leg out of the waypoint in sight: goes on from there, passing over it", InSightAhead);
        r.Add("nav engine (11-28): back from a fight, nothing of the route near in sight: the map's way to the waypoint", InSightNoneFallsBack);
        r.Add("nav engine (12-15): no straight walk to the next waypoint on the same level: the map's way there at once", NoStraightWalkSameLevel);
        r.Add("nav engine (11-28): a fight during the walk to the route in sight: looked at again from where it ends", InSightInterrupted);
        r.Add("nav engine (11-28): Lugian Excavations 0x02E7 on the real dats: the patrol's legs are clear walks, the 18:56 wall stuck isn't, and the route in sight is found from there and from the rooms off the route (if the dats are here)", InSightLugianRealDats);
        r.Add("use when passing (12-09): Lugian Excavations 0x02E7 on the real dats: an object along a patrol leg is in sight, one behind the 18:56 stuck's wall isn't (if the dats are here)", UseWhenPassingSightLugianRealDats);
        r.Add("nav engine (11-29): the map's long way back through fight after fight: planned again after each while it gets nearer; three that bring it no nearer end it", LongWalkThroughFights);
        r.Add("nav engine (11-29): the nearest waypoint on foot (the patrol's start with nothing in sight): the shortest walk of the nearest few and the old start", NearestOnFootPick);
        r.Add("nav engine: Go To Closest Waypoint off keeps the last waypoint (hazard/corpse still rejoin)", ResumeNearestOff);
        r.Add("nav engine: a loaded route starts at [0] for Once/Follow, or for any route with the option off", StartsAtFirstPoint);
        r.Add("nav engine: nearest waypoint lookup", FindNearest);
        r.Add("nav engine: off track only beyond 160 yd (159 yd never), after 5 s, once per trip", OffTrack159);
        r.Add("nav engine: coming back from a pause far off the route is not off track", OffTrackDisarmedByStop);
        r.Add("nav engine: a stuck detour rejoins the nearest waypoint ahead", RejoinAhead);
        r.Add("nav engine: a rejoin never goes back, past a chat point, beyond 20 yd or 8 points", RejoinLimits);
        r.Add("nav engine: a rejoin on a Linear route heading back follows the route backwards", RejoinLinearReverse);
        r.Add("nav engine: stuck for good belongs to the route it was found on: a route put in since is not stuck yet", StuckForGoodBelongsToItsRoute);
        r.Add("nav engine: a waypoint in a different area holds nav with one chat line", AreaHold);
        r.Add("nav engine: an undecided area check walks on and asks again every 2 s", AreaUnknownRetry);
        r.Add("nav engine: the hold ends when the areas match again", AreaResumes);
        r.Add("nav engine: a hold is checked again every 3 s, so a wrong answer doesn't hold for good", AreaRecheck);
        r.Add("nav engine: at the last waypoint before the area change it walks on through for 6 s", AreaGraceWalk);
        r.Add("nav engine: with recovery off the area is never checked", AreaRecoveryOff);
        r.Add("nav area after a portal: a later waypoint in this area (a recall cast here, the loop's start) is carried on from", AreaCarryOnRecallHere);
        r.Add("nav area after a portal: a route that walks into the dungeon carries on at its first waypoint inside", AreaCarryOnIntoDungeon);
        r.Add("nav area after a portal: a Linear route looks to its end and back, and turns round for a point behind", AreaCarryOnLinearBack);
        r.Add("nav area: at the route's own way out it still walks through, it doesn't go back to an earlier point here", AreaBoundaryNotCarried);
        r.Add("nav area: nothing of the route here, in a dungeon: says once to load a route or press Patrol, offers Patrol", AreaNoneHereDungeon);
        r.Add("nav area: nothing of the route here, on the landscape: says to load a route for here, no Patrol", AreaNoneHereLandscape);
        r.Add("nav area: loading the route again over a hold says so again; a route for here (the Patrol) runs at once", AreaReloadAndPatrol);
        r.Add("nav area: the decision (same dungeon, other dungeon, landscape, off the map)", ClassifyArea);
        r.Add("nav recovery: a waypoint behind a wall is in the room whose floor holds it, not the nearest centre", ContainingCellByFloor);

        r.Add("nav point reach: values under 1.5 yd work (it used to be floored at 1.5)", ReachBelowOneAndAHalf);
        r.Add("nav point reach: a doorway point is reached within 1 yd, its sweep pass within 1.5 yd", DoorwayPointTight);
        r.Add("nav point reach: no lookahead corner cut at a doorway point (or at a small reach)", DoorwayNoLookahead);
        r.Add("nav point reach: Follow stops within it + 1.5 yd of a standing leader, goes again 3 yd farther out, never stops behind a moving one", FollowUsesReach);
        r.Add("follow: the leader jumps away beside a portal: walked to and used", () => FollowPortal(known: true));
        r.Add("follow: the portal comes into view only after they are gone: on to where they were, then used", () => FollowPortal(known: false));
        r.Add("follow: two portals close together: the one on the way they were running, and the choice stands", FollowPortalChoice);
        r.Add("follow: a sharp turn into the portal beside: the one that leads where they came out", FollowPortalByPlace);
        r.Add("follow: the portal they clicked is the one, also for no town; called off by their own step, or by landing elsewhere", FollowClickedPortal);
        r.Add("follow: they let go of the run key: stops at once, not 1.5 s later past them", FollowStopsWithThem);
        r.Add("follow: brakes short of a portal the leader only runs past, goes on when the way is clear", FollowBrakesForPortal);
        r.Add("follow: out of sight beside a portal (a logout) isn't through it; far away a moment later is", FollowOutOfSight);
        r.Add("follow: a leader who recalled (no portal there) isn't run after; back in sight: followed again", FollowRecalled);
        r.Add("nav point reach: metas set it as FollowNavMin (yd) or VTank's NavCloseStopRange (x240)", ReachFromMetas);

        r.Add("nav engine: a one-point Circular camp route holds on the spot", CampCircularHolds);   // was a known failure; fixed by 91178c1
        r.Add("nav engine: a one-point Linear camp route walks back to its point", CampLinearWalksBack);   // was a known failure; fixed by 91178c1
        r.Add("nav engine: two waypoints on one spot don't bounce thousands of times", TwoPointsOneSpot);   // was a known failure; fixed by 91178c1
        r.Add("nav engine: a Once route ending in dense waypoints finishes cleanly", OnceDenseEnd);   // was a known failure; fixed by 91178c1
        r.Add("nav engine: a Linear index past the end carries on from that end", LinearIndexOffEnd);   // was a known failure; fixed by 91178c1
        r.Add("nav engine: a chat point that loads another route hands over to it", ChatLoadsRoute);   // was a known failure; fixed by a8e5de0
        r.Add("nav engine: a recall that never fires, next waypoint far: stops instead of walking off", RecallTimeoutFar);   // was a known failure; fixed by 5cfbcea
        r.Add("nav engine: a portal/NPC use the engine did not send is not logged as sent and is asked again", PortalNpcUseNotSent);
        r.Add("nav engine (12-21): a portal use that gets nothing: steps back up the route and uses it again, twice at most", PortalUnansweredRetried);
        r.Add("nav engine (12-21): a use of something that isn't a portal is never retried", PortalRetryNotForNpc);
        r.Add("nav engine: an NPC point (VTank type 7) uses its NPC on arrival, once, waits for the answer, then goes on", NpcPointUsesTheNpc);
        r.Add("nav engine: an NPC point waits while the client is busy with the use, 20 s at most", NpcPointWaitsWhileBusy);
        r.Add("nav engine: an NPC point whose NPC can't be found says so once and goes on after 15 s", NpcPointNotFound);
        r.Add("nav engine (11-29): a Vendor point (VTank type 5) opens its vendor on arrival, once, waits for the window, then goes on", VendorPointOpensTheVendor);
        r.Add("nav engine (11-29): a Vendor point whose window never opens says so once and goes on after 20 s", VendorPointNeverOpens);
        r.Add("nav engine (11-29): a Vendor point whose vendor can't be found says so once and goes on after 15 s", VendorPointNotFound);
        r.Add("nav engine (11-29): a vendor opened by hand away from a Vendor point changes nothing", VendorOpenedElsewhere);
    }

    // ── Rig ───────────────────────────────────────────────────────────────────

    private static long _now;

    private sealed class Nav
    {
        public readonly LegacyUiSettings S;
        public readonly NavigationEngine E;
        public readonly FakePlanner? P;

        /// <summary>Call FakeHost.Reset() and At(...) first.</summary>
        public Nav(NavRouteParser route, int idx = 0, FakePlanner? planner = null, INavRecoveryPlanner? other = null)
        {
            _now = 1_000_000;
            NavigationEngine.Clock = static () => _now;
            var host = FakeHost.Create();
            S = new LegacyUiSettings { IsMacroRunning = true, EnableNavigation = true, CurrentRoute = route, ActiveNavIndex = idx };
            E = new NavigationEngine(host, S);
            P = planner;
            if (planner != null) E.SetRecoveryPlanner(planner);
            else if (other != null) E.SetRecoveryPlanner(other);
        }

        public void Tick(int ms = 40) { _now += ms; E.Tick(); }

        /// <summary>Ticks for <paramref name="seconds"/> (100 ms apart), running <paramref name="each"/> first each time.</summary>
        public void Run(double seconds, Action? each = null)
        {
            int n = (int)Math.Round(seconds * 10);
            for (int i = 0; i < n; i++) { each?.Invoke(); Tick(100); }
        }

        public int Idx => S.ActiveNavIndex;
        public string Recovery => E.GetStateSnapshot().Recovery;
    }

    private sealed class FakePlanner : INavRecoveryPlanner
    {
        public NavAreaCheck Area = NavAreaCheck.Match;
        /// <summary>Per-point answer (nav coordinates); used instead of <see cref="Area"/> when set.</summary>
        public Func<double, double, NavAreaCheck>? AreaAt;
        public string RouteArea = "dungeon 0x01D9", PlayerArea = "on the landscape";
        public int AreaCalls;
        public bool GivePlan;
        /// <summary>Per-target walk length (yd); null = no path. Used instead of GivePlan when set.</summary>
        public Func<NavPoint, double?>? WalkYd;
        public readonly List<NavPoint> PlanTargets = new();
        /// <summary>
        /// Per-target walk for a waypoint in your own room with a clear walk (TryPlan has no plan for it): what the real
        /// planner's WalkLengthYd answers there. Null = not in your room.
        /// </summary>
        public Func<NavPoint, double?>? InRoomYd;
        /// <summary>The dungeon map's straight walk from where the fake character stands (null: the map can't say).</summary>
        public Func<NavPoint, bool?>? InSight;
        /// <summary>Every StraightWalkInSight asked, with its answer.</summary>
        public readonly List<(NavPoint Target, bool? Answer)> SightAsks = new();

        public double? WalkLengthYd(NavPoint target) => TryPlan(target, out _)?.LengthYd ?? InRoomYd?.Invoke(target);

        public bool? StraightWalkInSight(NavPoint target)
        {
            bool? a = InSight?.Invoke(target);
            SightAsks.Add((target, a));
            return a;
        }

        public NavRecoveryPlan? TryPlan(NavPoint target, out string why)
        {
            PlanTargets.Add(target);
            double? walk = WalkYd != null ? WalkYd(target) : (GivePlan ? 5 : null);
            if (walk == null) { why = "fake planner: no plan"; return null; }
            why = string.Empty;
            var plan = new NavRecoveryPlan { Planner = "fake planner", LengthYd = walk.Value };
            plan.Points.Add(new NavPoint { Type = T.Point, NS = target.NS + 1 / 240.0, EW = target.EW });
            return plan;
        }

        public NavAreaCheck CheckArea(uint playerCell, double tNs, double tEw, out string routeArea, out string playerArea)
        {
            AreaCalls++;
            var a = AreaAt != null ? AreaAt(tNs, tEw) : Area;
            bool mis = a == NavAreaCheck.Mismatch;
            routeArea = mis ? RouteArea : string.Empty;
            playerArea = mis ? PlayerArea : string.Empty;
            return a;
        }
    }

    private static void At(double north, double east)
    {
        _n = north; _e = east;
        FakeHost.SetNavPosition(NS0 + north / 240.0, EW0 + east / 240.0);
    }

    /// <summary>Turns the fake character to face (north, east) from where it stands.</summary>
    private static void Face(double north, double east)
    {
        double deg = Math.Atan2(east - _e, north - _n) * 180.0 / Math.PI;
        FakeHost.HeadingDeg = deg < 0 ? deg + 360.0 : deg;
    }

    private static NavPoint Pt(double north, double east, T type = T.Point)
        => new() { Type = type, NS = NS0 + north / 240.0, EW = EW0 + east / 240.0 };

    private static NavRouteParser Route(RT type, params NavPoint[] pts)
    {
        var r = new NavRouteParser { RouteType = type };
        r.Points.AddRange(pts);
        return r;
    }

    /// <summary>Points every <paramref name="step"/> yd due north of the origin.</summary>
    private static NavRouteParser Line(RT type, int count, double step)
        => Route(type, Enumerable.Range(0, count).Select(i => Pt(i * step, 0)).ToArray());

    private static int LogCount(string contains) => FakeHost.Logs.Count(l => l.Contains(contains));

    // ── Advancing ─────────────────────────────────────────────────────────────

    private static void CircularWraps()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Circular, Pt(10, 0), Pt(20, 0), Pt(30, 0)));
        nav.Tick();
        Check.True(FakeHost.AutoRun, "runs toward [0]");
        Check.Eq(nav.Idx, 0, "still on [0] while walking");
        At(9.5, 0); nav.Tick();
        Check.Eq(nav.Idx, 1, "within 1.5 yd of [0]: on to [1]");
        At(19.2, 0); nav.Tick();
        Check.Eq(nav.Idx, 2, "on to [2]");
        At(29.4, 0); nav.Tick();
        Check.Eq(nav.Idx, 0, "past the last point a Circular route wraps to [0]");
        Check.True(nav.S.EnableNavigation, "nav stays on");
        Check.Eq(LogCount("arrived at"), 3, "one arrival logged per waypoint");
    }

    private static void LinearBounces()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Linear, Pt(0.5, 0), Pt(20, 0), Pt(40, 0)));
        var seen = new List<int>();
        double[] stops = { 0, 20, 40, 20, 0, 20 };
        foreach (double n in stops) { At(n, 0); nav.Tick(); seen.Add(nav.Idx); }
        Check.Eq(string.Join(",", seen), "1,2,1,0,1,2", "0 -> 1 -> 2, back 1 -> 0, out again");
        Check.Eq(nav.E.GetStateSnapshot().LinearDir, 1, "heading out again");
    }

    private static void LinearDirectionSurvivesStop()
    {
        FakeHost.Reset(); At(40, 0);
        var nav = new Nav(Route(RT.Linear, Pt(0, 0), Pt(20, 0), Pt(40, 0)), idx: 2);
        nav.Tick();
        Check.Eq(nav.Idx, 1, "turned round at the end");
        nav.E.Stop();   // a fight, loot or buff pause
        At(20, 0); nav.Tick();
        Check.Eq(nav.Idx, 0, "after the pause it carries on back toward [0], not out to [2] again");
    }

    private static void OnceCompletes()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Once, Pt(10, 0), Pt(20, 0)));
        At(10, 0); nav.Tick();
        Check.Eq(nav.Idx, 1, "on to [1]");
        At(20, 0); nav.Tick();
        Check.False(nav.S.EnableNavigation, "the end of a Once route turns nav off");
        Check.Eq(nav.S.CurrentRoute.Points.Count, 2, "the points are kept");
        Check.Eq(nav.Idx, 2, "the index is left past the end");
        Check.False(FakeHost.AutoRun, "stopped");

        // A meta or expression switching nav on (a macro start replays "/vt opt set enablenav true"):
        // the route stays finished, as a finished VTank Once route does (2026-10-28; it re-ran from [0]).
        nav.S.EnableNavigation = true;
        nav.Tick();
        Check.Eq(nav.Idx, 2, "nav switched on: still finished");
        Check.False(nav.S.EnableNavigation, "and nav off again");
        Check.Eq(LogCount("the Once route is finished"), 1, "logged");

        // The player's Nav switch / Start Navigation (RearmFinishedNavRoute) re-runs it from [0].
        Check.True(nav.S.RearmFinishedNavRoute(), "the player re-runs it");
        nav.S.EnableNavigation = true;
        nav.Tick();
        Check.Eq(nav.Idx, 0, "re-run from [0]");
        Check.True(nav.S.EnableNavigation, "nav on");
        Check.False(nav.S.RearmFinishedNavRoute(), "a route that isn't finished is left alone");
    }

    private static void SweepPass()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Circular, Pt(10, 0), Pt(40, 0)));
        nav.Tick();
        At(7, 0); nav.Tick();          // 3 yd short: inside the 3.75 yd sweep radius
        At(6.5, 0); nav.Tick();        // moving away again (3.5 > 3.0 + 0.3)
        Check.Eq(nav.Idx, 1, "the closest approach counted as arriving");
        Check.Eq(LogCount("sweep-pass"), 1, "logged as a sweep pass");

        FakeHost.Reset(); At(0, 0);
        var paused = new Nav(Route(RT.Circular, Pt(10, 0), Pt(40, 0)));
        paused.Tick();
        At(7, 0); paused.Tick();
        paused.E.Stop();               // a fight moved us
        At(6.5, 0); paused.Tick();
        Check.Eq(paused.Idx, 0, "after a pause the old closest approach is forgotten");
        At(6.7, 0); paused.Tick();
        Check.Eq(paused.Idx, 0, "3.3 yd is not 0.3 past the fresh reading of 3.5");
    }

    private static void PausePoint()
    {
        FakeHost.Reset(); At(0, 0);
        var pause = Pt(0, 0, T.Pause); pause.PauseTimeMs = 3000;
        var nav = new Nav(Route(RT.Circular, pause, Pt(20, 0)));
        nav.Tick(100);
        Check.True(nav.E.GetStateSnapshot().InPause, "pausing");
        Check.False(FakeHost.AutoRun, "standing still");
        nav.Run(2.8);
        Check.Eq(nav.Idx, 0, "2.9 s: still pausing");
        nav.Run(0.2);
        Check.Eq(nav.Idx, 1, "3.1 s: on to [1]");
    }

    /// <summary>
    /// Standing still through a pause, nav sends its stop once and then a reminder a second, not every
    /// tick: in portal space the game thread takes none of them and 137 ran 12.7 s late, against the
    /// next leg (Dargoth Hera, 2026-10-19).
    /// </summary>
    private static void PauseStopsOnce()
    {
        FakeHost.Reset(); At(0, 0);
        var pause = Pt(0, 0, T.Pause); pause.PauseTimeMs = 5000;
        var nav = new Nav(Route(RT.Circular, pause, Pt(20, 0)));
        nav.Tick(100);
        int before = FakeHost.AutoRunCalls.Count(on => !on);
        nav.Run(4.5);
        int during = FakeHost.AutoRunCalls.Count(on => !on) - before;
        Check.True(nav.E.GetStateSnapshot().InPause, "still pausing");
        Check.True(during <= 5, $"4.5 s of pause: {during} autorun-off sends (a reminder a second at most)");
        Check.True(during >= 3, $"but the reminders keep coming ({during})");
        Check.False(FakeHost.AutoRun, "standing still");
    }

    private static void ChatPoint()
    {
        FakeHost.Reset(); At(0, 0);
        var chat = Pt(0, 0, T.Chat); chat.ChatCommand = "/vt opt set EnableLooting true";
        var sent = new List<string>();
        var nav = new Nav(Route(RT.Circular, chat, Pt(20, 0)));
        nav.E.ChatSubmit = sent.Add;
        nav.Tick(); nav.Tick(); nav.Tick();
        Check.Eq(string.Join("|", sent), "/vt opt set EnableLooting true", "sent once, as typed");
        Check.Eq(nav.Idx, 1, "moved on");

        // Without the plugin's chat path: commands go to the chat parser, text to the chat window.
        FakeHost.Reset(); At(0, 0);
        var cmd = Pt(0, 0, T.Chat); cmd.ChatCommand = "/ra echo hi";
        var text = Pt(0, 0, T.Chat); text.ChatCommand = "hello there";
        var raw = new Nav(Route(RT.Circular, cmd, text, Pt(20, 0)));
        raw.Tick(); raw.Tick();
        Check.True(FakeHost.ChatCommands.Contains("/ra echo hi"), "a / command goes to the chat parser");
        Check.True(FakeHost.Chat.Contains("hello there"), "plain text is written to the chat window");
        Check.Eq(raw.Idx, 2, "both moved on");

        FakeHost.Reset(); At(0, 0);
        var empty = Pt(0, 0, T.Chat);
        var blank = new Nav(Route(RT.Circular, empty, Pt(20, 0)));
        var none = new List<string>();
        blank.E.ChatSubmit = none.Add;
        blank.Tick();
        Check.Eq(none.Count, 0, "an empty chat point sends nothing");
        Check.Eq(blank.Idx, 1, "and moves on");
    }

    private static void JumpPoint()
    {
        FakeHost.Reset(); At(0, 0);
        var jump = Pt(10, 0, T.Jump); jump.JumpHeading = -90; jump.JumpMs = 1500; jump.JumpShift = true;
        var nav = new Nav(Route(RT.Circular, jump, Pt(30, 0)));
        var jumps = new List<(float, bool, int)>();
        nav.E.Jump = (h, s, ms) => jumps.Add((h, s, ms));
        nav.Tick();
        Check.Eq(jumps.Count, 0, "no jump on the way");
        At(9.6, 0); nav.Tick();
        Check.Eq(jumps.Count, 1, "one jump on arrival");
        if (jumps.Count == 1)
        {
            Check.Near(jumps[0].Item1, 270, 1e-3, "heading -90 is faced as 270");
            Check.True(jumps[0].Item2, "shift jump");
            Check.Eq(jumps[0].Item3, 1000, "1500 ms of power is capped at 1000");
        }
        Check.Eq(nav.Idx, 1, "moved on");

        FakeHost.Reset(); FakeHost.TapJumpCalls = true; At(9.6, 0);
        var plain = Pt(10, 0, T.Jump); plain.JumpMs = 500;
        var bare = new Nav(Route(RT.Circular, plain, Pt(30, 0)));
        bare.Tick();
        Check.Eq(FakeHost.TapJumps, 1, "without the plugin's jump, the keyboard jump is used");
        Check.Eq(FakeHost.Jumps, 0, "never JumpNonAutonomous (ACE ignores it)");
    }

    // ── Recalls ───────────────────────────────────────────────────────────────

    private static Nav RecallRoute(double nextNorth)
    {
        FakeHost.Reset(); At(0, 0);
        var recall = Pt(0, 0, T.Recall); recall.SpellId = 1635;
        return new Nav(Route(RT.Once, recall, Pt(nextNorth, 0)));
    }

    private static void RecallTeleports()
    {
        var nav = RecallRoute(1000);
        nav.Run(1.0);   // settle, then waiting for the cast
        Check.Eq(nav.E.GetStateSnapshot().PortalState, "FiringAction", "past the settle, waiting for the teleport");
        At(995, 0);     // teleported
        nav.Tick(100);
        Check.Eq(nav.E.GetStateSnapshot().PortalState, "PostTeleportSettle", "teleport seen");
        nav.Run(3.8);
        Check.Eq(nav.Idx, 0, "3.8 s into the 4 s post-portal settle: still on the recall");
        nav.Run(0.4);
        Check.Eq(nav.Idx, 1, "after the settle: on to [1]");
        Check.True(nav.S.EnableNavigation, "nav still on");
    }

    private static void PortalNpcUseNotSent()
    {
        FakeHost.Reset(); At(0, 0);
        FakeHost.WeaponCalls = true;   // UseObject
        const uint Npc = 0x7A000001, Me = 0x50000F01;
        var pose = FakeHost.PlayerPose;
        FakeHost.Names[Me] = "Tester";
        FakeHost.Positions[Me] = pose;
        FakeHost.Names[Npc] = "Gateway";
        FakeHost.Positions[Npc] = (pose.Cell, pose.X + 1f, pose.Y, pose.Z);
        var host = FakeHost.Create(Me);
        var cache = FakeHost.MakeCache(host, Me, new[] { Npc });
        var nav = new Nav(Route(RT.Once, Pt(10, 0), Pt(20, 0)));
        nav.E.SetWorldObjectCache(cache);
        nav.E.SetPlayerId(Me);
        var fire = typeof(NavigationEngine).GetMethod("FirePortalNpcUse", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var point = new NavPoint { Type = T.PortalNPC, TargetName = "Gateway" };

        FakeHost.UseObjectAccepts = false;
        Check.False((bool)fire.Invoke(nav.E, new object[] { point, "portal" })!, "the engine did not send the use: not fired, the caller asks again");
        Check.Eq(LogCount("UseObject portal 'Gateway' (dist="), 0, "and no 'used' line is logged");
        Check.Eq(LogCount("was not sent - will retry"), 1, "the refusal is logged");

        FakeHost.UseObjectAccepts = true;
        Check.True((bool)fire.Invoke(nav.E, new object[] { point, "portal" })!, "once the engine sends it the portal counts as fired");
        Check.Eq(LogCount("UseObject portal 'Gateway' (dist="), 1, "and the 'used' line is logged");
    }

    private static Nav PortalRig(bool isPortal)
    {
        FakeHost.Reset(); At(16, 0); Face(20, 0);
        FakeHost.WeaponCalls = true;   // UseObject
        var me = FakeHost.PlayerPose;
        FakeHost.Names[NpcMe] = "Tester";
        FakeHost.Positions[NpcMe] = me;
        var cache = FakeHost.MakeCache(FakeHost.Create(NpcMe), NpcMe, new List<uint>());
        uint cell = FakeHost.NavCell(NS0 + 20 / 240.0, EW0, out float x, out float y);
        FakeHost.Names[FlPortal] = "Portal to Holtburg";
        FakeHost.ItemTypes[FlPortal] = isPortal ? 0x10000u : 0x10u;
        FakeHost.Positions[FlPortal] = (cell, x, y, 0f);
        cache.OnCreateObject(FlPortal);
        for (int i = 0; i < 5; i++) cache.Tick();
        var portal = Pt(16, 0, T.PortalNPC); portal.TargetName = "Portal to Holtburg";
        var nav = new Nav(Route(RT.Once, Pt(0, 0), Pt(8, 0), Pt(16, 0), portal), idx: 3);
        nav.E.SetWorldObjectCache(cache);
        nav.E.SetPlayerId(NpcMe);
        return nav;
    }

    private static int PortalUses() => FakeHost.Uses.Count(u => u == FlPortal);

    private static void PortalUnansweredRetried()
    {
        var nav = PortalRig(isPortal: true);
        nav.Run(5);
        Check.Eq(PortalUses(), 1, "used once, waiting for it");
        Check.False(FakeHost.AutoRun, "standing while it waits");
        nav.Run(6);
        Check.Eq(LogCount("use it again (retry 1/2)"), 1, "8 s with nothing: a retry");
        Check.True(FakeHost.AutoRun && FakeHost.HeadingDeg > 160 && FakeHost.HeadingDeg < 200, $"walks back south to [1] ({FakeHost.HeadingDeg:F0})");
        At(8.5, 0); nav.Run(3);
        Check.False(FakeHost.AutoRun, "there: stops");
        Check.Eq(PortalUses(), 2, "and uses the portal again");
        nav.Run(12);
        At(8.5, 0); nav.Run(3);
        Check.Eq(LogCount("use it again (retry 2/2)"), 1, "a second retry");
        nav.Run(12);
        Check.Eq(PortalUses(), 3, "no more than two retries");
    }

    private static void PortalRetryNotForNpc()
    {
        var nav = PortalRig(isPortal: false);
        nav.Run(30);
        Check.Eq(PortalUses(), 1, "used once");
        Check.Eq(LogCount("use it again"), 0, "no retry");
    }

    // ── NPC points (VTank type 7, #rynth-meta-and-expression-issues 11-23: "NPC 'talk' nav nodes do nothing") ──

    private const uint NpcId = 0x7A000002, NpcMe = 0x50000F01;

    private static Nav NpcRoute(bool npcThere, bool busyCalls = false)
    {
        FakeHost.Reset(); At(0, 0);
        FakeHost.WeaponCalls = true;   // UseObject
        FakeHost.BusyCalls = busyCalls;
        var pose = FakeHost.PlayerPose;
        FakeHost.Names[NpcMe] = "Tester";
        FakeHost.Positions[NpcMe] = pose;
        if (npcThere)
        {
            FakeHost.Names[NpcId] = "Royal Guard";
            FakeHost.Positions[NpcId] = (pose.Cell, pose.X + 2f, pose.Y, pose.Z);
        }
        var host = FakeHost.Create(NpcMe);
        var cache = FakeHost.MakeCache(host, NpcMe, npcThere ? new[] { NpcId } : Array.Empty<uint>());
        var npc = Pt(0, 0, T.Npc); npc.TargetName = "Royal Guard";
        var nav = new Nav(Route(RT.Once, npc, Pt(20, 0), Pt(40, 0)));
        nav.E.SetWorldObjectCache(cache);
        nav.E.SetPlayerId(NpcMe);
        return nav;
    }

    private static void NpcPointUsesTheNpc()
    {
        var nav = NpcRoute(npcThere: true);
        nav.Tick();
        Check.Eq(nav.Idx, 0, "arrived at the NPC point: it doesn't go on yet (it used to advance at once)");
        Check.False(FakeHost.AutoRun, "it stops there");
        nav.Run(1.0);
        Check.Eq(FakeHost.Uses.Count(u => u == NpcId), 1, $"the NPC is used, once (uses: {string.Join(",", FakeHost.Uses.Select(u => u.ToString("X8")))})");
        Check.Eq(LogCount("UseObject NPC 'Royal Guard'"), 1, "logged as an NPC use");
        nav.Run(2.0);
        Check.Eq(nav.Idx, 0, "under 3 s after the use: still waiting for the NPC's answer");
        nav.Run(1.5);
        Check.Eq(nav.Idx, 1, "then on to [1]");
        Check.Eq(FakeHost.Uses.Count(u => u == NpcId), 1, "never used twice");
        At(19.5, 0); nav.Tick();
        Check.Eq(nav.Idx, 2, "the next plain waypoint is walked as before");
    }

    private static void NpcPointWaitsWhileBusy()
    {
        var nav = NpcRoute(npcThere: true, busyCalls: true);
        nav.Tick();
        nav.Run(1.0);
        Check.Eq(FakeHost.Uses.Count(u => u == NpcId), 1, "used");
        FakeHost.BusyStateValue = 1;   // the walk over and the use still running
        nav.Run(8.0);
        Check.Eq(nav.Idx, 0, "busy 8 s after the use: still waiting");
        FakeHost.BusyStateValue = 0;
        nav.Run(0.3);
        Check.Eq(nav.Idx, 1, "the use done: on to [1]");

        var stuck = NpcRoute(npcThere: true, busyCalls: true);
        stuck.Tick();
        stuck.Run(1.0);
        FakeHost.BusyStateValue = 1;
        stuck.Run(18.0);
        Check.Eq(stuck.Idx, 0, "busy 18 s: still waiting");
        stuck.Run(2.5);
        Check.Eq(stuck.Idx, 1, "busy past 20 s: goes on anyway");
    }

    private static void NpcPointNotFound()
    {
        var nav = NpcRoute(npcThere: false);
        nav.Tick();
        nav.Run(14.0);
        Check.Eq(nav.Idx, 0, "14 s looking for the NPC: still there");
        Check.Eq(FakeHost.Uses.Count, 0, "nothing used");
        nav.Run(1.5);
        Check.Eq(nav.Idx, 1, "15 s: goes on without it");
        Check.Eq(FakeHost.Chat.Count(l => l.Contains("NPC 'Royal Guard'") && l.Contains("wasn't found")), 1, "one chat line says so");
        Check.True(nav.S.EnableNavigation, "nav stays on");
    }

    // ── Vendor points (OpenVendor, type 5) ────────────────────────────────────

    private const uint VendorId = 0x7A000003;

    private static Nav VendorRoute(bool vendorThere)
    {
        FakeHost.Reset(); At(0, 0);
        FakeHost.WeaponCalls = true;   // UseObject
        var pose = FakeHost.PlayerPose;
        FakeHost.Names[NpcMe] = "Tester";
        FakeHost.Positions[NpcMe] = pose;
        if (vendorThere)
        {
            FakeHost.Names[VendorId] = "Renald the Grocer";
            FakeHost.Positions[VendorId] = (pose.Cell, pose.X + 2f, pose.Y, pose.Z);
        }
        var host = FakeHost.Create(NpcMe);
        var cache = FakeHost.MakeCache(host, NpcMe, vendorThere ? new[] { VendorId } : Array.Empty<uint>());
        var vendor = Pt(0, 0, T.OpenVendor); vendor.TargetName = "Renald the Grocer"; vendor.VendorId = VendorId;
        var nav = new Nav(Route(RT.Once, vendor, Pt(20, 0), Pt(40, 0)));
        nav.E.SetWorldObjectCache(cache);
        nav.E.SetPlayerId(NpcMe);
        return nav;
    }

    private static void VendorPointOpensTheVendor()
    {
        var nav = VendorRoute(vendorThere: true);
        nav.Tick();
        Check.Eq(nav.Idx, 0, "arrived at the Vendor point: it doesn't go on yet (it used to walk straight past)");
        Check.False(FakeHost.AutoRun, "it stops there");
        nav.Run(1.0);
        Check.Eq(FakeHost.Uses.Count(u => u == VendorId), 1, $"the vendor is used, once (uses: {string.Join(",", FakeHost.Uses.Select(u => u.ToString("X8")))})");
        Check.Eq(LogCount("UseObject vendor 'Renald the Grocer'"), 1, "logged as a vendor use");
        nav.Run(10.0);
        Check.Eq(nav.Idx, 0, "10 s after the use and no window yet: still waiting for it");
        Check.Eq(FakeHost.Uses.Count(u => u == VendorId), 1, "and not used again while it waits");
        nav.E.NoteVendorOpened(VendorId);   // AutoVendor would hold the bot here; the fake doesn't
        nav.Run(1.5);
        Check.Eq(nav.Idx, 0, "under 2 s after the window opened: still at the vendor");
        nav.Run(1.0);
        Check.Eq(nav.Idx, 1, "then on to [1]");
        Check.Eq(FakeHost.Uses.Count(u => u == VendorId), 1, "never used twice");
        Check.Eq(FakeHost.Chat.Count(l => l.Contains("vendor 'Renald the Grocer'")), 0, "nothing said in chat when it worked");
        At(19.5, 0); nav.Tick();
        Check.Eq(nav.Idx, 2, "the next plain waypoint is walked as before");
    }

    private static void VendorPointNeverOpens()
    {
        var nav = VendorRoute(vendorThere: true);
        nav.Tick();
        nav.Run(1.0);
        Check.Eq(FakeHost.Uses.Count(u => u == VendorId), 1, "used");
        nav.Run(18.0);
        Check.Eq(nav.Idx, 0, "18 s after the use, no window: still waiting");
        nav.Run(2.5);
        Check.Eq(nav.Idx, 1, "past 20 s: goes on without it");
        Check.Eq(FakeHost.Chat.Count(l => l.Contains("vendor 'Renald the Grocer'") && l.Contains("didn't open")), 1, "one chat line says so");
        Check.True(nav.S.EnableNavigation, "nav stays on");
    }

    private static void VendorPointNotFound()
    {
        var nav = VendorRoute(vendorThere: false);
        nav.Tick();
        nav.Run(14.0);
        Check.Eq(nav.Idx, 0, "14 s looking for the vendor: still there");
        Check.Eq(FakeHost.Uses.Count, 0, "nothing used");
        nav.Run(1.5);
        Check.Eq(nav.Idx, 1, "15 s: goes on without it");
        Check.Eq(FakeHost.Chat.Count(l => l.Contains("vendor 'Renald the Grocer'") && l.Contains("wasn't found")), 1, "one chat line says so");
        Check.True(nav.S.EnableNavigation, "nav stays on");
    }

    private static void VendorOpenedElsewhere()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Line(RT.Once, 3, 20));
        nav.E.NoteVendorOpened(VendorId);
        nav.Tick();
        Check.Eq(nav.Idx, 1, "a plain route arrives at [0] and goes on as before");
        Check.Eq(LogCount("opened for Vendor point"), 0, "the open isn't taken for a Vendor point's");
    }

    private static void RecallTimeoutNear()
    {
        var nav = RecallRoute(30);
        nav.Run(64.0);
        Check.Eq(nav.Idx, 0, "64 s: still waiting");
        nav.Run(1.5);
        Check.Eq(nav.Idx, 1, "after 60 s + the settle: moves on to the close waypoint");
        Check.True(nav.S.EnableNavigation, "nav still on");
        Check.Eq(LogCount("global timeout"), 1, "the timeout is logged");
    }

    private static void RecallTimeoutFar()
    {
        var nav = RecallRoute(1000);
        nav.Run(66.0);
        Check.False(nav.S.EnableNavigation, "nav turned off: the next waypoint is 1000 yd away");
        Check.Eq(nav.Idx, 0, "the index stays on the recall, so re-enabling tries it again");
        Check.True(FakeHost.Chat.Exists(c => c.Contains("didn't teleport")), "the player is told why");
    }

    // ── Where a route starts ──────────────────────────────────────────────────

    private static void ResumeNearest()
    {
        FakeHost.Reset(); At(99, 0);
        var chatHere = Pt(99, 0, T.Chat); chatHere.ChatCommand = "/say hi";
        var circ = new Nav(Route(RT.Circular, Pt(0, 0), Pt(50, 0), chatHere, Pt(100, 1), Pt(150, 0)));
        circ.E.ResumeFromNearestWaypoint();
        Check.Eq(circ.Idx, 3, "Circular: nearest plain waypoint anywhere on the route (the chat point on the spot is not a candidate)");

        FakeHost.Reset(); At(99, 0);
        var lin = new Nav(Route(RT.Linear, Pt(0, 0), Pt(50, 0), Pt(100, 1)), idx: 0);
        lin.E.ResumeFromNearestWaypoint();
        Check.Eq(lin.Idx, 2, "Linear: nearest anywhere");

        FakeHost.Reset(); At(0, 0);
        var once = new Nav(Route(RT.Once, Pt(0, 0), Pt(50, 0), Pt(100, 0), Pt(60, 0)), idx: 1);
        once.E.ResumeFromNearestWaypoint();
        Check.Eq(once.Idx, 1, "Once: only from the current waypoint on ([0] is nearer but done)");
        once.S.ActiveNavIndex = 2;
        once.E.ResumeFromNearestWaypoint();
        Check.Eq(once.Idx, 3, "Once from [2]: [3] is nearer than [2]");

        FakeHost.Reset(); At(0, 0);
        var recall = Pt(500, 0, T.Recall); recall.SpellId = 1635;
        var onRecall = new Nav(Route(RT.Circular, Pt(0, 0), recall, Pt(50, 0)), idx: 1);
        onRecall.E.ResumeFromNearestWaypoint();
        Check.Eq(onRecall.Idx, 1, "standing on a recall step: kept");

        FakeHost.Reset(); At(0, 0);
        var follow = new Nav(new NavRouteParser { RouteType = RT.Follow, FollowTargetName = "Leader" }, idx: 0);
        follow.E.ResumeFromNearestWaypoint();
        Check.Eq(follow.Idx, 0, "Follow: untouched");

        FakeHost.Reset(); FakeHost.HasPose = false;
        var blind = new Nav(Route(RT.Circular, Pt(0, 0), Pt(50, 0)), idx: 1);
        blind.E.ResumeFromNearestWaypoint();
        Check.Eq(blind.Idx, 1, "no position: untouched");
    }

    private static void ResumeNearestOwnRoom()
    {
        // Desert Mine 0x0182, 2026-11-27: [0] is beside you in your own room, where the planner has no plan (nothing
        // to walk round); [2] is nearer on the map but a floor below, a 99 yd walk. The walk pick left [0] out and took
        // [2] (reached at once from above, the bot then ran at the wall toward [3]).
        FakeHost.Reset(); At(0, 0);
        var pose = FakeHost.PlayerPose;
        FakeHost.PlayerPose = ((pose.Cell & 0xFFFF0000) | 0x017B, pose.X, pose.Y, pose.Z);
        var route = Route(RT.Circular, Pt(3, 0), Pt(200, 0), Pt(1, 0), Pt(8, 0), Pt(300, 0));
        Func<NavPoint, double?> walk = t => t.NS == route.Points[2].NS ? 99 : t.NS == route.Points[3].NS ? 110 : null;
        Func<NavPoint, double?> room = t => t.NS == route.Points[0].NS ? 3 : null;
        var nav = new Nav(route, idx: 0, planner: new FakePlanner { WalkYd = walk, InRoomYd = room });
        nav.E.ResumeFromNearestWaypoint();
        Check.Eq(nav.Idx, 0, "loaded at [0]: the waypoint in your own room (3 yd) stays over [2] a floor below (99 yd walk)");

        // Old Mine 0x0190, 2026-11-26: the load's map pick put it a floor below ([2]); the macro start takes [0].
        FakeHost.Reset(); At(0, 0);
        FakeHost.PlayerPose = ((pose.Cell & 0xFFFF0000) | 0x017B, pose.X, pose.Y, pose.Z);
        var nav2 = new Nav(route, idx: 2, planner: new FakePlanner { WalkYd = walk, InRoomYd = room });
        nav2.E.ResumeFromNearestWaypoint();
        Check.Eq(nav2.Idx, 0, "loaded at [2] a floor below: the macro start moves it to [0] in your room");

        // With nothing in your room the walks decide, as before.
        FakeHost.Reset(); At(0, 0);
        FakeHost.PlayerPose = ((pose.Cell & 0xFFFF0000) | 0x017B, pose.X, pose.Y, pose.Z);
        var nav3 = new Nav(route, idx: 0, planner: new FakePlanner { WalkYd = walk });
        nav3.E.ResumeFromNearestWaypoint();
        Check.Eq(nav3.Idx, 2, "no waypoint in your room: the shortest walk ([2], 99 yd)");
    }

    private static void ResumeNearestByWalk()
    {
        // In a dungeon cell: [2] is 5 yd away through a wall (a 300 yd walk), [1] (current) is
        // 20 yd away and a 25 yd walk.
        FakeHost.Reset(); At(0, 0);
        var pose = FakeHost.PlayerPose;
        FakeHost.PlayerPose = ((pose.Cell & 0xFFFF0000) | 0x0105, pose.X, pose.Y, pose.Z);
        var route = Route(RT.Circular, Pt(-200, 0), Pt(20, 0), Pt(5, 0), Pt(200, 0));
        var p = new FakePlanner { WalkYd = t => t.NS == route.Points[2].NS ? 300 : t.NS == route.Points[1].NS ? 25 : 400 };
        var nav = new Nav(route, idx: 1, planner: p);
        nav.E.ResumeFromNearestWaypoint();
        Check.Eq(nav.Idx, 1, "the current waypoint is the shortest walk: kept");

        // No path to any: the straight-line nearest, as before.
        FakeHost.Reset(); At(0, 0);
        pose = FakeHost.PlayerPose;
        FakeHost.PlayerPose = ((pose.Cell & 0xFFFF0000) | 0x0105, pose.X, pose.Y, pose.Z);
        var p2 = new FakePlanner { WalkYd = _ => null };
        var nav2 = new Nav(Route(RT.Circular, Pt(-200, 0), Pt(20, 0), Pt(5, 0), Pt(200, 0)), idx: 1, planner: p2);
        nav2.E.ResumeFromNearestWaypoint();
        Check.Eq(nav2.Idx, 2, "no paths: straight-line nearest");

        // Outdoors the planner isn't asked.
        FakeHost.Reset(); At(0, 0);
        var p3 = new FakePlanner { WalkYd = _ => 1 };
        var nav3 = new Nav(Route(RT.Circular, Pt(-200, 0), Pt(20, 0), Pt(5, 0), Pt(200, 0)), idx: 1, planner: p3);
        nav3.E.ResumeFromNearestWaypoint();
        Check.Eq(nav3.Idx, 2, "outdoors: straight-line nearest");
        Check.Eq(p3.PlanTargets.Count, 0, "outdoors: no plans asked for");
    }

    /// <summary>A 40 yd square, run clockwise: [0] origin, [1] 40 east, [2] 40 north-east, [3] 40 north.</summary>
    private static NavRouteParser Square()
        => Route(RT.Circular, Pt(0, 0), Pt(0, 40), Pt(40, 40), Pt(40, 0));

    private static void ResumeNearestPassed()
    {
        // Just beyond [2] on the leg toward [3]: the closest spot on the route is on that leg.
        FakeHost.Reset(); At(42, 30);
        var past = new Nav(Square(), idx: 0);
        past.E.ResumeFromNearestWaypoint();
        Check.Eq(past.Idx, 3, "walked past [2]: on to [3] instead of turning back");

        // Still short of [1], a little off the leg into it: [1] stays the target.
        FakeHost.Reset(); At(2, 30);
        var shy = new Nav(Square(), idx: 0);
        shy.E.ResumeFromNearestWaypoint();
        Check.Eq(shy.Idx, 1, "still on the leg into [1]: [1]");
    }

    private static void ResumeAfterPauseMoved()
    {
        FakeHost.Reset(); At(0, 10);
        var nav = new Nav(Square(), idx: 1);
        nav.Tick();
        nav.E.Stop();                  // a fight starts
        At(38, 42);                    // ... and the chase ends near [2]
        nav.Run(6.0);                  // past any teleport settle
        Check.Eq(nav.Idx, 2, "the closest waypoint, not the one it was heading for");
        Check.True(LogCount("back from a pause") == 1, "logged once");
    }

    private static void ResumeAfterPausePatrol()
    {
        FakeHost.Reset(); At(0, 10);
        var nav = new Nav(Square(), idx: 1);
        nav.E.KeepWaypointAfterPause = () => true;   // the plugin: _dunPatrolActive
        nav.Tick();
        nav.E.Stop();
        At(38, 42);                    // the same chase as ResumeAfterPauseMoved
        nav.Run(6.0);
        Check.Eq(nav.Idx, 1, "patrol: carries on to the waypoint it was heading for");
        Check.Eq(LogCount("back from a pause"), 0, "nothing re-picked");

        nav.E.ResumeFromNearestWaypoint(always: true);
        Check.Eq(nav.Idx, 2, "hazard escape / corpse run: still rejoins at the closest waypoint");
    }

    private static void ResumeAfterPauseStill()
    {
        FakeHost.Reset(); At(2, 38);
        var nav = new Nav(Square(), idx: 2);
        nav.Tick();
        nav.E.Stop();
        At(-3, 36);                    // 5 yd: [1] is now nearer, but the pause barely moved us
        nav.Run(1.0);
        Check.Eq(nav.Idx, 2, "kept: moved under 10 yd");
        Check.Eq(LogCount("back from a pause"), 0, "nothing re-picked");
    }

    // ── Back to the route in sight (11-28) ───────────────────────────────────
    // Lugian Excavations, a melee patrol with Monster Range 20 m: after the fights nav steered straight at the patrol's
    // waypoint behind a wall and ran into it. The dungeon map's straight-walk answer is faked here by walls on the plan.

    /// <summary>A fake dungeon map: the straight walk from the fake character to a point is clear unless it crosses one of
    /// these walls ((north, east) yd, end to end).</summary>
    private static Func<NavPoint, bool?> Walls(params (double N0, double E0, double N1, double E1)[] walls)
        => t =>
        {
            var (tn, te) = NE(t);
            foreach (var w in walls)
                if (Crosses(_n, _e, tn, te, w.N0, w.E0, w.N1, w.E1)) return false;
            return true;
        };

    private static bool Crosses(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        static double O(double ax, double ay, double bx, double by, double px, double py) => (bx - ax) * (py - ay) - (by - ay) * (px - ax);
        return O(cx, cy, dx, dy, ax, ay) * O(cx, cy, dx, dy, bx, by) < 0 && O(ax, ay, bx, by, cx, cy) * O(ax, ay, bx, by, dx, dy) < 0;
    }

    private static (double N, double E) NE(NavPoint p) => ((p.NS - NS0) * 240.0, (p.EW - EW0) * 240.0);

    /// <summary>A side room east of the Square's leg [1]→[2] (east 40, north 0..40): its west wall at east 44 with an
    /// opening from north 18 to 22, its other walls at north 10, north 30 and east 60.</summary>
    private static readonly (double, double, double, double)[] SideRoom =
        { (10, 44, 18, 44), (22, 44, 30, 44), (30, 44, 30, 60), (10, 44, 10, 60), (10, 60, 30, 60) };

    private static void InSightSideRoom()
    {
        FakeHost.Reset(); At(14, 40);                   // on the leg [1]->[2], heading for [2]
        var p = new FakePlanner { InSight = Walls(SideRoom) };
        var nav = new Nav(Square(), idx: 2, planner: p);
        nav.E.KeepWaypointAfterPause = () => true;      // the dungeon patrol
        nav.Tick();
        nav.E.Stop();                                   // a rock thrower in the side room
        At(14, 52);                                     // the fight ends in there: [2] is behind its north wall
        nav.Run(1.0);
        Check.Eq(LogCount("walking to the route in sight first"), 1, "one walk to the route in sight, said once");
        Check.True(nav.Recovery.Contains("via the route in sight") && nav.Recovery.Contains("-> [2]"), $"walking it, then [2] ({nav.Recovery})");
        Check.Eq(nav.Idx, 2, "the patrol's waypoint is kept meanwhile");
        Check.False(nav.S.NavIsStuck, "not shown as stuck");
        var spot = p.SightAsks.Last(a => a.Answer == true).Target;
        var (sn, se) = NE(spot);
        Check.True(Math.Abs(se - 40) < 0.01 && sn > 20 && sn < 26, $"the spot is on the leg into [2], seen through the opening ({sn:F1}, {se:F1})");
        Check.True(p.SightAsks.Count <= 41, $"at most 40 spots tried after the waypoint ({p.SightAsks.Count - 1})");

        At(sn, se);                                     // walked out through the opening
        nav.Tick();
        Check.Eq(LogCount("rejoined the route at [2]"), 1, "back on the route, going on to [2]");
        Check.Eq(nav.Idx, 2, "on to [2]");
        Check.Eq(nav.Recovery, "none", "no recovery counted against [2]");
    }

    private static void InSightClearOrUnknown()
    {
        foreach (bool? answer in new bool?[] { true, null })
        {
            FakeHost.Reset(); At(14, 40);
            var p = new FakePlanner { InSight = _ => answer };
            var nav = new Nav(Square(), idx: 2, planner: p);
            nav.E.KeepWaypointAfterPause = () => true;
            nav.Tick();
            p.SightAsks.Clear();   // the walk to [2] from the start, asked once on its first tick (12-15)
            nav.E.Stop();
            At(14, 52);
            nav.Run(1.0);
            string what = answer == true ? "a clear walk" : "the map can't say";
            Check.Eq(p.SightAsks.Count, 1, $"{what}: only the waypoint asked about");
            Check.Eq(LogCount("back from a pause"), 0, $"{what}: nothing said");
            Check.Eq(nav.Recovery, "none", $"{what}: no walk");
            Check.Eq(nav.Idx, 2, $"{what}: on to [2] as before");
        }

        // A pause that hardly moved the character (half a yard): nothing between, nothing asked.
        FakeHost.Reset(); At(14, 40);
        var q = new FakePlanner { InSight = ClearFromStart };
        var still = new Nav(Square(), idx: 2, planner: q);
        still.Tick();
        q.SightAsks.Clear();
        still.E.Stop();
        At(14.5, 40);
        still.Run(1.0);
        Check.True(q.SightAsks.TrueForAll(a => ReferenceEquals(a.Target, still.S.CurrentRoute.Points[2])), "a pause that moved under 1 yd: no other spot of the route asked about");
    }

    // The walk to the waypoint is clear from where the character starts (14, 40), behind a wall from anywhere else.
    private static bool? ClearFromStart(NavPoint _) => _n == 14 && _e == 40;

    // 2026-12-15 (Tusker Cave, the sunken ramp at the portal-in spot): no straight walk to the next waypoint, on the
    // same level: the map's way there at once (it ran at the ramp's side wall, turning); a clear walk: nothing asked again.
    private static void NoStraightWalkSameLevel()
    {
        FakeHost.Reset(); At(14, 40);
        var p = new FakePlanner { InSight = _ => false, GivePlan = true };
        var nav = new Nav(Square(), idx: 2, planner: p);
        nav.Tick();
        Check.Eq(LogCount("(no straight walk to [2])"), 1, "the map's way to [2] at once");
        Check.True(nav.Recovery.Contains("via fake planner"), $"walking it ({nav.Recovery})");

        FakeHost.Reset(); At(14, 40);
        var q = new FakePlanner { InSight = _ => true, GivePlan = true };
        var nav2 = new Nav(Square(), idx: 2, planner: q);
        nav2.Run(1.0);
        Check.True(q.SightAsks.Count >= 1, "a clear walk: looked at on the way to [2]");
        Check.Eq(nav2.Recovery, "none", "a clear walk: straight on");
    }

    private static void InSightAhead()
    {
        // The chase went on past [2] to the north-west: only the leg [2]->[3] (north 40, east 40 down to 0) is in sight.
        FakeHost.Reset(); At(30, 40);
        var p = new FakePlanner { InSight = t => { var (n, e) = NE(t); return Math.Abs(n - 40) < 0.01 && e < 39.99; } };
        var nav = new Nav(Square(), idx: 2, planner: p);
        nav.E.KeepWaypointAfterPause = () => true;
        nav.Tick();
        nav.E.Stop();
        At(46, 20);
        nav.Run(1.0);
        Check.Eq(LogCount("passing over [2]"), 1, "said: it passes over [2]");
        Check.True(nav.Recovery.Contains("-> [3]"), $"then [3] ({nav.Recovery})");
        var (sn, se) = NE(p.SightAsks.Last(a => a.Answer == true).Target);
        // Nearest is (40, 20), 6 yd; (40, 25) is 7.8 yd but passes over 5 yd less of the route (half of it counts).
        Check.True(Math.Abs(sn - 40) < 0.01 && se >= 20 && se <= 30, $"a spot on that leg near the character, passing over little ({sn:F1}, {se:F1})");
        At(sn, se);
        nav.Tick();
        Check.Eq(nav.Idx, 3, "goes on from [3]");
    }

    private static void InSightNoneFallsBack()
    {
        FakeHost.Reset(); At(14, 40);
        var p = new FakePlanner { InSight = ClearFromStart, GivePlan = true };
        var nav = new Nav(Square(), idx: 2, planner: p);
        nav.E.KeepWaypointAfterPause = () => true;
        nav.Tick();
        nav.E.Stop();
        At(14, 52);
        nav.Run(1.0);
        Check.Eq(LogCount("no spot of the route near it in sight"), 1, "said: nothing in sight");
        Check.Eq(LogCount("started (back from a pause, [2] is behind a wall"), 1, "the map's way to [2] instead");
        Check.True(nav.Recovery.Contains("via fake planner"), $"walking it ({nav.Recovery})");

        // And no way on the map either: as before (straight on, the stuck escapes if it sticks).
        FakeHost.Reset(); At(14, 40);
        var q = new FakePlanner { InSight = ClearFromStart };
        var nav2 = new Nav(Square(), idx: 2, planner: q);
        nav2.E.KeepWaypointAfterPause = () => true;
        nav2.Tick();
        nav2.E.Stop();
        At(14, 52);
        nav2.Run(1.0);
        Check.Eq(LogCount("result: no plan"), 1, "no plan: said so");
        Check.Eq(nav2.Idx, 2, "still on to [2]");
    }

    private static void InSightInterrupted()
    {
        FakeHost.Reset(); At(14, 40);
        var p = new FakePlanner { InSight = Walls(SideRoom) };
        var nav = new Nav(Square(), idx: 2, planner: p);
        nav.E.KeepWaypointAfterPause = () => true;
        nav.Tick();
        nav.E.Stop();
        At(14, 52);
        nav.Run(1.0);
        Check.Eq(LogCount("walking to the route in sight first"), 1, "the walk started");

        // Another rock thrower before it gets out, fought where it stands: looked at again (still in the side room).
        nav.E.Stop();
        nav.Run(1.0);
        Check.Eq(LogCount("cancelled, another pause"), 1, "the walk was dropped for the fight");
        Check.Eq(LogCount("walking to the route in sight first"), 2, "and laid again from where the fight ended");

        // A third fight that ends out on the leg: [2] is in sight from there, so no walk at all.
        nav.E.Stop();
        At(30, 40);
        nav.Run(1.0);
        Check.Eq(LogCount("cancelled, another pause"), 2, "dropped again");
        Check.Eq(LogCount("walking to the route in sight first"), 2, "nothing new laid: [2] is in sight");
        Check.Eq(nav.Recovery, "none", "straight on to [2]");
        Check.Eq(nav.Idx, 2, "on to [2]");
    }

    // ── Long walks through fights, and the start on foot (11-29) ─────────────
    // Lugian Excavations again: the patrol laid again mid-dungeon started at [0] 425 yd off, and the map's way there was
    // broken into by a fight every 10-30 s. Every re-plan was nearer, but the third ended the walk ("out of re-plans") and
    // nav steered straight at [0] through the cave walls until the next fight.

    private static void LongWalkThroughFights()
    {
        FakeHost.Reset(); At(14, 40);
        double walk = 530;
        var p = new FakePlanner { InSight = ClearFromStart, WalkYd = _ => walk };
        var nav = new Nav(Square(), idx: 2, planner: p);
        nav.E.KeepWaypointAfterPause = () => true;
        nav.Tick();
        nav.E.Stop();
        At(14, 52);
        nav.Run(1.0);
        Check.Eq(LogCount("started (back from a pause, [2] is behind a wall"), 1, "the map's way to [2]");

        // Five fights on the way, each ending 10 yd from where it began, the walk 40 yd shorter each time.
        for (int k = 0; k < 5; k++)
        {
            nav.E.Stop();
            At(14, k % 2 == 0 ? 62 : 52);
            walk -= 40;
            nav.Run(1.0);
        }
        Check.Eq(LogCount("re-planned after a pause"), 5, "planned again after each fight");
        Check.Eq(LogCount("out of re-plans"), 0, "never out of re-plans while each is nearer");
        Check.Eq(LogCount("(no nearer"), 0, "none said to be no nearer");
        Check.True(nav.Recovery.Contains("via fake planner"), $"still walking it ({nav.Recovery})");
        Check.Eq(LogCount("attempt 2/"), 0, "no second recovery counted against [2]");
        Check.Eq(LogCount("FAILED"), 0, "nothing failed");

        // Fights that pull it back as far each time: three bring it no nearer, the fourth ends the walk as before.
        for (int k = 0; k < 4; k++)
        {
            nav.E.Stop();
            At(14, k % 2 == 0 ? 52 : 62);
            nav.Run(1.0);
        }
        Check.Eq(LogCount("(no nearer: 1/3)") + LogCount("(no nearer: 2/3)") + LogCount("(no nearer: 3/3)"), 3, "three said to be no nearer");
        Check.Eq(LogCount("out of re-plans (3 brought it no nearer than 330yd)"), 1, "then out of re-plans, saying why");
        Check.False(nav.Recovery.Contains("via fake planner"), $"that walk is over ({nav.Recovery})");
    }

    private static void NearestOnFootPick()
    {
        // The lap's [0] across the dungeon; the lap crosses the character's cave later. [7] is nearest but behind a wall,
        // [8] has no way there on the map, [9] is a short walk.
        var route = Route(RT.Circular,
            Pt(425, 0), Pt(300, 0), Pt(200, 0), Pt(120, 0), Pt(80, 0), Pt(60, 0), Pt(40, 0),
            Pt(20, 0), Pt(0, 25), Pt(0, 30), Pt(-60, 0), Pt(-140, 0));
        var walks = new Dictionary<int, double?> { [0] = 520, [7] = 300, [8] = null, [9] = 35 };
        var asked = new List<int>();
        double? Walk(NavPoint p)
        {
            int i = route.Points.IndexOf(p);
            asked.Add(i);
            if (walks.TryGetValue(i, out var w)) return w;
            var (n, e) = NE(p);
            return Math.Sqrt(n * n + e * e) * 1.2;
        }
        int best = NavigationEngine.NearestOnFoot(route, 0, false, 0, NS0, EW0, Walk, out double yd, candidatesNearest: 6);
        Check.Eq(best, 9, "the short walk, not the nearer one behind the wall, the one with no way, or [0]");
        Check.True(Math.Abs(yd - 35) < 1e-9, $"its walk ({yd:F1} yd)");
        Check.Eq(string.Join(",", asked.OrderBy(i => i)), "0,5,6,7,8,9,10", "the six nearest and the old start asked, no more");

        Check.Eq(NavigationEngine.NearestOnFoot(route, 0, false, 0, NS0, EW0, _ => null, out _, candidatesNearest: 6), -1,
                 "no walk to any: -1 (the patrol keeps its start)");
        walks[0] = 10;
        Check.Eq(NavigationEngine.NearestOnFoot(route, 0, false, 0, NS0, EW0, Walk, out _, candidatesNearest: 6), 0,
                 "the old start the shortest walk: kept");

        // Steps are never picked (a portal or a chat point between).
        var steps = Route(RT.Circular, Pt(300, 0), Pt(5, 0, T.Chat), Pt(20, 0));
        Check.Eq(NavigationEngine.NearestOnFoot(steps, 0, false, 0, NS0, EW0, p => 1.0, out _), 2, "a tie goes to the nearer; never the chat point");
    }

    // ── The same on the real map: Lugian Excavations (0x02E7) ───────────────

    /// <summary>The dungeon patrol laid 2026-11-28 18:50:47 from cell 02E70285 (71 points; world x, y, z).</summary>
    private static readonly (double X, double Y, double Z)[] LugianPatrol =
    {
        (401.5, 43802.0, 18.0), (404.0, 43804.5, 18.0), (404.0, 43849.5, 18.0), (406.5, 43852.0, 18.0), (513.0, 43852.0, 18.0), (524.0, 43863.0, 18.0),
        (524.0, 43899.5, 18.0), (526.5, 43902.0, 18.0), (631.5, 43902.0, 12.0), (634.0, 43904.5, 12.0), (634.0, 43922.0, 12.0), (634.0, 43904.5, 12.0),
        (636.5, 43902.0, 12.0), (703.0, 43902.0, 0.0), (724.0, 43907.0, 0.0), (744.0, 43927.0, 0.0), (734.0, 43957.0, 0.0), (739.0, 44012.0, 0.0),
        (754.0, 44017.0, 0.0), (774.0, 44047.0, 0.0), (784.0, 44057.0, 0.0), (774.0, 44087.0, 0.0), (784.0, 44117.0, 0.0), (774.0, 44147.0, 0.0),
        (784.0, 44177.0, 0.0), (814.0, 44187.0, 0.0), (824.0, 44197.0, 0.0), (824.0, 44217.0, 0.0), (844.0, 44237.0, 0.0), (834.0, 44267.0, 0.0),
        (845.0, 44312.0, 0.0), (854.0, 44312.0, 0.0), (845.0, 44312.0, 0.0), (834.0, 44267.0, 0.0), (844.0, 44237.0, 0.0), (824.0, 44217.0, 0.0),
        (824.0, 44197.0, 0.0), (784.0, 44167.0, 0.0), (774.0, 44157.0, 0.0), (774.0, 44137.0, 0.0), (784.0, 44127.0, 0.0), (784.0, 44107.0, 0.0),
        (774.0, 44097.0, 0.0), (774.0, 44077.0, 0.0), (784.0, 44067.0, 0.0), (779.0, 44052.0, 0.0), (749.0, 44012.0, 0.0), (734.0, 43997.0, 0.0),
        (734.0, 43947.0, 0.0), (744.0, 43937.0, 0.0), (739.0, 43922.0, 0.0), (719.0, 43902.0, 0.0), (656.5, 43902.0, 12.0), (654.0, 43899.5, 12.0),
        (654.0, 43872.0, 12.0), (654.0, 43899.5, 12.0), (651.5, 43902.0, 12.0), (616.5, 43902.0, 12.0), (614.0, 43899.5, 12.0), (614.0, 43872.0, 12.0),
        (614.0, 43899.5, 12.0), (611.5, 43902.0, 12.0), (526.5, 43902.0, 18.0), (524.0, 43899.5, 18.0), (524.0, 43863.0, 18.0), (513.0, 43852.0, 18.0),
        (406.5, 43852.0, 18.0), (404.0, 43849.5, 18.0), (404.0, 43804.5, 18.0), (401.5, 43802.0, 18.0), (394.0, 43802.0, 18.0),
    };

    private static NavPoint World(double x, double y, double z)
        => new() { Type = T.Point, NS = DungeonGeometry.WorldToNav(y), EW = DungeonGeometry.WorldToNav(x), Z = z / 240.0 };

    /// <summary>Puts the fake character at a route point's nav coordinates.</summary>
    private static void AtNav(NavPoint p)
    {
        _n = (p.NS - NS0) * 240.0; _e = (p.EW - EW0) * 240.0;
        FakeHost.SetNavPosition(p.NS, p.EW);
    }

    /// <summary>The real planner's straight-walk answer (NavRecoveryPlanner.WalkInSightOn) on a real dungeon map, from the
    /// fake character at height Z. No plans: a fallback shows as "no plan".</summary>
    private sealed class GeoPlanner : INavRecoveryPlanner
    {
        public DungeonGeometry Geo = null!;
        public double Z;
        public NavPoint? LastClear;
        public NavRecoveryPlan? TryPlan(NavPoint target, out string why) { why = "test planner: no plans"; return null; }
        public NavAreaCheck CheckArea(uint playerCell, double tNs, double tEw, out string routeArea, out string playerArea)
        { routeArea = playerArea = string.Empty; return NavAreaCheck.Match; }
        public bool? StraightWalkInSight(NavPoint target)
        {
            bool? a = NavRecoveryPlanner.WalkInSightOn(Geo, NS0 + _n / 240.0, EW0 + _e / 240.0, Z, target);
            if (a == true) LastClear = target;
            return a;
        }
    }

    private static void UseWhenPassingSightLugianRealDats()
    {
        string acDir = DunRouteTests.AcDir;
        if (!Directory.Exists(acDir)) { Console.WriteLine("    (no dats on this PC: skipped)"); return; }
        var loader = new GeometryLoader();
        if (!loader.Initialize(acDir)) { Console.WriteLine("    (geometry loader failed: " + loader.StatusMessage + ")"); return; }
        try
        {
            var geo = DungeonPathfinder.GetGeometry(0x02E7, loader.CellDat, loader.DungeonLOS);
            Check.True(geo != null, "Lugian Excavations loaded");
            if (geo == null) return;
            var pts = LugianPatrol.Select(p => World(p.X, p.Y, p.Z)).ToList();
            int n = pts.Count, seen = 0;
            for (int i = 0; i < n; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % n];
                if (NavRecoveryPlanner.WalkInSightOn(geo, a.NS, a.EW, a.Z * 240.0, b) != true) continue;
                // A clear walk: an object at the leg's end is in sight from its start.
                if (RynthAiPlugin.UseWhenPassingInSightOn(geo, a.NS, a.EW, a.Z * 240.0, b.NS, b.EW, b.Z * 240.0)) seen++;
                else Console.WriteLine($"    [{i}]->[{(i + 1) % n}] a clear walk but the object not in sight");
            }
            Check.True(seen >= n - 4, $"objects at the ends of the clear patrol legs are in sight ({seen}/{n})");

            var stuck = World(2 * 192 + 332.13, 0xE7 * 192 - 397.02, 0);
            var behind = pts[15];
            Check.False(RynthAiPlugin.UseWhenPassingInSightOn(geo, stuck.NS, stuck.EW, 0, behind.NS, behind.EW, behind.Z * 240.0),
                "from the 18:56 stuck, an object at [15] (behind the wall) is not in sight");
            Check.True(RynthAiPlugin.UseWhenPassingInSightOn(geo, stuck.NS, stuck.EW, 0, stuck.NS, stuck.EW, 0),
                "an object where the character stands is in sight");
        }
        finally { DungeonPathfinder.InvalidateCache(); }
    }

    private static void InSightLugianRealDats()
    {
        string acDir = DunRouteTests.AcDir;
        if (!Directory.Exists(acDir)) { Console.WriteLine("    (no dats on this PC: skipped)"); return; }
        var loader = new GeometryLoader();
        if (!loader.Initialize(acDir)) { Console.WriteLine("    (geometry loader failed: " + loader.StatusMessage + ")"); return; }
        try
        {
            const uint lb = 0x02E7;
            var graph = DungeonPathfinder.GetGraph(lb, loader.CellDat);
            var geo = DungeonPathfinder.GetGeometry(lb, loader.CellDat, loader.DungeonLOS);
            Check.True(geo != null && graph.Count > 250, $"Lugian Excavations loaded ({graph.Count} cells)");
            if (geo == null) return;
            var pts = LugianPatrol.Select(p => World(p.X, p.Y, p.Z)).ToList();
            int n = pts.Count;

            // The patrol's own legs: walked straight, so the map should call (nearly) all of them clear.
            int clear = 0;
            var notClear = new List<string>();
            for (int i = 0; i < n; i++)
            {
                var a = pts[i];
                bool? w = NavRecoveryPlanner.WalkInSightOn(geo, a.NS, a.EW, a.Z * 240.0, pts[(i + 1) % n]);
                if (w == true) clear++; else notClear.Add($"[{i}]->[{(i + 1) % n}]={(w == null ? "?" : "no")}");
            }
            Console.WriteLine($"    patrol legs: {clear}/{n} clear walks{(notClear.Count > 0 ? "; not: " + string.Join(" ", notClear) : "")}");
            Check.True(clear >= n - 3, $"the patrol's legs are clear walks on the map ({clear}/{n})");

            // The 18:56:31 stuck: cell 02E70125 at local (332.13, -397.02, 0), heading for [15] 39.5 m off, standing at a wall.
            var stuck = World(2 * 192 + 332.13, 0xE7 * 192 - 397.02, 0);
            Check.Eq(NavRecoveryPlanner.WalkInSightOn(geo, stuck.NS, stuck.EW, 0, pts[15]), (bool?)false, "from where it stuck, no clear walk to [15]");

            var route = new NavRouteParser { RouteType = RT.Circular };
            route.Points.AddRange(pts);
            FakeHost.Reset();
            AtNav(World(734, 43917, 0));                 // on the leg [14]->[15] when the fight began
            var gp = new GeoPlanner { Geo = geo, Z = 0 };
            var nav = new Nav(route, idx: 15, other: gp);
            nav.E.KeepWaypointAfterPause = () => true;
            nav.Tick();
            gp.LastClear = null;   // the walk to [15] from the leg, asked on its first tick (12-15)
            nav.E.Stop();
            AtNav(stuck);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            nav.Run(0.3);
            sw.Stop();
            // The route in sight from here ([16]->[17]) is outside the narrow window (12-14: the legs next to the
            // waypoint only), so it takes the map's way to [15].
            string line = FakeHost.Logs.FirstOrDefault(l => l.Contains("no spot of the route near it in sight")) ?? "(none)";
            if (line == "(none)") foreach (var l in FakeHost.Logs.Where(l => l.Contains("Nav:"))) Console.WriteLine("      " + l);
            Check.True(line.Contains("[15]") && line.Contains("the map's way there"), "from there the map's way to [15]: " + line);
            Console.WriteLine($"    from the 18:56 stuck: {line.Replace("Nav: ", "")} [{sw.ElapsedMilliseconds} ms for the ticks]");

            // Every room off the route on the patrol's levels: the patrol heading for the waypoint nearest it, but no clear walk
            // there. How often is a route spot in sight found (the rest go to the map's way, through the doorways)?
            int rooms = 0, blocked = 0, found = 0, none = 0;
            long worstMs = 0;
            foreach (uint cell in graph.Keys)
            {
                if (!geo.TryCellFloorCentre(cell, out double cx, out double cy, out double cz)) continue;
                var c = World(cx, cy, cz);
                int best = -1;
                double bestD = double.MaxValue, onRoute = double.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    var p = pts[i];
                    if (Math.Abs(p.Z * 240.0 - cz) > 3.0) continue;
                    double d = Math.Sqrt(Math.Pow(DungeonGeometry.NavToWorld(p.EW) - cx, 2) + Math.Pow(DungeonGeometry.NavToWorld(p.NS) - cy, 2));
                    if (d < bestD) { bestD = d; best = i; }
                    var q = pts[(i + 1) % n];
                    onRoute = Math.Min(onRoute, SegmentDistance(DungeonGeometry.NavToWorld(p.EW), DungeonGeometry.NavToWorld(p.NS),
                                                                DungeonGeometry.NavToWorld(q.EW), DungeonGeometry.NavToWorld(q.NS), cx, cy));
                }
                if (best < 0 || bestD > 50 || onRoute < 3.0) continue;
                rooms++;
                if (NavRecoveryPlanner.WalkInSightOn(geo, c.NS, c.EW, cz, pts[best]) != false) continue;
                blocked++;

                FakeHost.Reset();
                AtNav(World(cx + 2, cy, cz));
                var g = new GeoPlanner { Geo = geo, Z = cz };
                var nv = new Nav(route, idx: best, other: g);
                nv.E.KeepWaypointAfterPause = () => true;
                nv.Tick();
                nv.E.Stop();
                AtNav(c);
                var t0 = System.Diagnostics.Stopwatch.StartNew();
                nv.Tick();
                worstMs = Math.Max(worstMs, t0.ElapsedMilliseconds);
                if (FakeHost.Logs.Any(l => l.Contains("walking to the route in sight first"))) found++;
                else if (FakeHost.Logs.Any(l => l.Contains("no spot of the route near it in sight"))) none++;
            }
            Console.WriteLine($"    rooms off the route: {rooms}; no clear walk to the nearest waypoint from {blocked}; the route in sight found from {found}, "
                              + $"nothing in sight (the map's way) from {none}; slowest resume {worstMs} ms");
            Check.Eq(found + none, blocked, "every blocked case ends in a walk to the route in sight or the map's way");
            Check.True(blocked == 0 || found * 2 >= blocked, $"the route in sight is found from most of them ({found}/{blocked})");
            Check.True(worstMs < 100, $"a resume's search takes under 100 ms ({worstMs} ms)");
        }
        finally { DungeonPathfinder.InvalidateCache(); }
    }

    private static double SegmentDistance(double ax, double ay, double bx, double by, double x, double y)
    {
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        double t = l2 < 1e-12 ? 0 : Math.Clamp(((x - ax) * dx + (y - ay) * dy) / l2, 0, 1);
        return Math.Sqrt(Math.Pow(ax + dx * t - x, 2) + Math.Pow(ay + dy * t - y, 2));
    }

    private static void ResumeNearestOff()
    {
        FakeHost.Reset(); At(0, 10);
        var nav = new Nav(Square(), idx: 1);
        nav.S.NavResumeNearest = false;
        nav.Tick();
        nav.E.Stop();
        At(38, 42);
        nav.Run(6.0);
        Check.Eq(nav.Idx, 1, "pause: carries on to the waypoint it was heading for");

        nav.E.ResumeFromNearestWaypoint();
        Check.Eq(nav.Idx, 1, "macro start: keeps the last waypoint");

        nav.E.ResumeFromNearestWaypoint(always: true);
        Check.Eq(nav.Idx, 2, "hazard escape / corpse run: rejoins at the closest waypoint anyway");
    }

    private static void StartsAtFirstPoint()
    {
        Check.False(NavRouteParser.StartsAtFirstPoint(RT.Circular, true), "Circular, option on: nearest");
        Check.False(NavRouteParser.StartsAtFirstPoint(RT.Linear, true), "Linear, option on: nearest");
        Check.True(NavRouteParser.StartsAtFirstPoint(RT.Once, true), "Once: always [0]");
        Check.True(NavRouteParser.StartsAtFirstPoint(RT.Follow, true), "Follow: always [0]");
        Check.True(NavRouteParser.StartsAtFirstPoint(RT.Circular, false), "Circular, option off: [0]");
        Check.True(NavRouteParser.StartsAtFirstPoint(RT.Linear, false), "Linear, option off: [0]");
    }

    private static void FindNearest()
    {
        FakeHost.Reset(); At(48, 0);
        var nav = new Nav(Route(RT.Circular));
        var route = Route(RT.Circular, Pt(0, 0), Pt(50, 0, T.Recall), Pt(45, 0), Pt(100, 0));
        Check.Eq(nav.E.FindNearestWaypoint(route), 2, "nearest plain waypoint (the recall on the spot is skipped)");
        Check.Eq(nav.E.FindNearestWaypoint(Route(RT.Circular, Pt(50, 0, T.Recall), Pt(49, 0, T.Chat))), 0, "no plain waypoint: 0");
        Check.Eq(nav.E.FindNearestWaypoint(Route(RT.Circular)), 0, "empty route: 0");
        FakeHost.HasPose = false;
        Check.Eq(nav.E.FindNearestWaypoint(route), 0, "no position: 0");
    }

    // ── Off track and rejoin ──────────────────────────────────────────────────

    /// <summary>A 240 yd leg due north; nav heads for its far end.</summary>
    private static Nav LongLeg(FakePlanner p, float offTrackYards)
    {
        FakeHost.Reset(); At(10, 0);
        var nav = new Nav(Route(RT.Circular, Pt(0, 0), Pt(240, 0)), idx: 1, planner: p);
        nav.S.NavOffTrackYards = offTrackYards;
        return nav;
    }

    /// <summary>Walks east to <paramref name="east"/> yd off the leg in steps under 50 yd (a bigger
    /// jump reads as a teleport), drifting north so the stuck watchdog sees movement.</summary>
    private static void Drift(Nav nav, double east)
    {
        while (Math.Abs(_e - east) > 0.01)
        {
            double step = Math.Clamp(east - _e, -30, 30);
            At(_n + 0.2, _e + step);
            nav.Tick(100);
        }
    }

    private static void Hold(Nav nav, double seconds) => nav.Run(seconds, () => At(_n + 0.2, _e));

    private static void OffTrack159()
    {
        var p = new FakePlanner();
        var nav = LongLeg(p, offTrackYards: 100);   // below the floor: 160 applies
        nav.Tick();
        Drift(nav, 159);
        Hold(nav, 8);
        Check.Eq(p.PlanTargets.Count, 0, "159 yd off the route for 8 s: no recovery");

        Drift(nav, 161);
        Hold(nav, 4.8);
        Check.Eq(p.PlanTargets.Count, 0, "161 yd for under 5 s: not yet");
        Hold(nav, 0.5);
        Check.Eq(p.PlanTargets.Count, 1, "161 yd for 5 s: one recovery");
        Check.True(FakeHost.Logs.Exists(l => l.Contains("off track, 161yd from the route for 5s")), "logged with the distance");
        Hold(nav, 10);
        Check.Eq(p.PlanTargets.Count, 1, "only one recovery per trip off the route");

        Drift(nav, 150);
        nav.Tick(100);
        Drift(nav, 161);
        Hold(nav, 5.3);
        Check.Eq(p.PlanTargets.Count, 2, "back within the limit re-arms it: a second trip gets a second recovery");

        var p2 = new FakePlanner();
        var dflt = LongLeg(p2, offTrackYards: 170);  // the default setting
        dflt.Tick();
        Drift(dflt, 165);
        Hold(dflt, 8);
        Check.Eq(p2.PlanTargets.Count, 0, "the default limit is 170 yd: 165 yd is not off track");
    }

    private static void OffTrackDisarmedByStop()
    {
        var p = new FakePlanner();
        var nav = LongLeg(p, offTrackYards: 160);
        nav.Tick();
        nav.E.Stop();              // a fight takes over (combat owns the tick) ...
        nav.S.BotAction = "Combat";
        Drift(nav, 175);           // ... and ends 175 yd off the route
        nav.S.BotAction = "Default";
        Hold(nav, 8);
        Check.Eq(p.PlanTargets.Count, 0, "far off after a pause: it just heads back, no recovery");
        Drift(nav, 100);           // back within the limit: armed again
        Drift(nav, 170);
        Hold(nav, 5.3);
        Check.Eq(p.PlanTargets.Count, 1, "once back within the limit, a later trip out counts again");
    }

    /// <summary>Stands still (facing the target so nav runs) until the stuck ladder asks for a
    /// detour: the second 5 s watchdog window without movement, so at most 20 s.</summary>
    private static void StuckUntilDetour(Nav nav)
    {
        var tgt = nav.S.CurrentRoute.Points[nav.Idx];
        Face((tgt.NS - NS0) * 240.0, (tgt.EW - EW0) * 240.0);
        for (int i = 0; i < 200 && nav.P!.PlanTargets.Count == 0; i++) nav.Tick(100);
    }

    private static int IndexOf(Nav nav, NavPoint? p) => p == null ? -1 : nav.S.CurrentRoute.Points.IndexOf(p);

    private static int RejoinFrom(NavRouteParser route, int idx, double north, double east)
    {
        FakeHost.Reset(); At(north, east);
        var p = new FakePlanner { GivePlan = true };
        var nav = new Nav(route, idx, p);
        StuckUntilDetour(nav);
        return p.PlanTargets.Count == 0 ? -99 : IndexOf(nav, p.PlanTargets[0]);
    }

    private static void RejoinAhead()
    {
        FakeHost.Reset(); FakeHost.TapJumpCalls = true; At(10.5, 2);
        var p = new FakePlanner { GivePlan = true };
        var nav = new Nav(Line(RT.Circular, 16, 3), idx: 1, planner: p);   // points every 3 yd
        StuckUntilDetour(nav);
        Check.Eq(FakeHost.TapJumps, 1, "first stuck: the jump rung");
        Check.Eq(p.PlanTargets.Count, 1, "second stuck: a detour is planned");
        Check.Eq(IndexOf(nav, p.PlanTargets.FirstOrDefault()), 3, "rejoins at [3], the nearest point ahead (passing [2])");
        Check.True(nav.Recovery.Contains("-> [3]"), $"the detour heads for [3] ({nav.Recovery})");
        Check.True(FakeHost.Logs.Exists(l => l.Contains("passes over 2 waypoint(s)")), "logged as passing over 2 waypoints");
    }

    private static void RejoinLimits()
    {
        Check.Eq(RejoinFrom(Line(RT.Circular, 16, 3), 1, 0.5, 2), 1, "nearer to [0], behind the target: stays on [1]");

        var chat = Line(RT.Circular, 16, 3);
        chat.Points[3] = Pt(9, 0, T.Chat);
        Check.Eq(RejoinFrom(chat, 1, 11.5, 1), 2, "a chat point at [3]: never past it");

        Check.Eq(RejoinFrom(Line(RT.Circular, 8, 8), 1, 31, 2), 3,
            "points 8 yd apart, nearest [4]: only 20 yd of route ahead may be passed, so [3]");

        Check.Eq(RejoinFrom(Line(RT.Circular, 21, 2), 1, 30, 1), 9,
            "points 2 yd apart, nearest [15]: at most 8 points ahead, so [9]");

        Check.Eq(RejoinFrom(Line(RT.Circular, 16, 3), 1, 4.8, 12), 1,
            "12 yd to the side, [2] nearer than [1] by under 0.5 yd: stays on [1]");
    }

    private static void RejoinLinearReverse()
    {
        FakeHost.Reset(); At(45, 0);
        var p = new FakePlanner { GivePlan = true };
        var nav = new Nav(Line(RT.Linear, 16, 3), idx: 15, planner: p);
        nav.Tick();
        Check.Eq(nav.Idx, 14, "turned round at the far end");
        At(34.5, 2);
        StuckUntilDetour(nav);
        Check.Eq(IndexOf(nav, p.PlanTargets.FirstOrDefault()), 12, "heading back, it rejoins at [12] (the route backwards), not [11] or [14]");
    }

    // 2026-11-17, a DreamWeave Thread in 0x0278: stuck for good, the explore laid its walk again round that way, but a
    // rebuff had started (navigation doesn't run then) and the engine still said stuck for good: the explore laid it
    // again five times in 2.4 s, closing a real opening each time, until the walk reached nothing and it ended.
    private static void StuckForGoodBelongsToItsRoute()
    {
        FakeHost.Reset(); At(10.5, 2);
        var p = new FakePlanner();   // no plans: each detour attempt fails at once
        var nav = new Nav(Line(RT.Circular, 16, 3), idx: 1, planner: p);
        var tgt = nav.S.CurrentRoute.Points[nav.Idx];
        Face((tgt.NS - NS0) * 240.0, (tgt.EW - EW0) * 240.0);
        for (int i = 0; i < 3000 && !nav.E.DetoursUsedUpAndStuck; i++) nav.Tick(100);
        Check.True(nav.E.DetoursUsedUpAndStuck, $"standing still: every detour tried, stuck for good ({p.PlanTargets.Count} tried)");
        nav.S.CurrentRoute = Line(RT.Circular, 16, 3);   // laid again; no tick (a rebuff)
        Check.False(nav.E.DetoursUsedUpAndStuck, "a route put in since: not stuck on it before navigation has walked it");
        nav.Tick(100);
        Check.False(nav.E.DetoursUsedUpAndStuck, "and navigation running it starts the count again");
    }

    // ── Different area ────────────────────────────────────────────────────────

    private static void AreaHold()
    {
        FakeHost.Reset(); FakeHost.TapJumpCalls = true; At(30, 0);
        var p = new FakePlanner { Area = NavAreaCheck.Mismatch };
        var nav = new Nav(Route(RT.Circular, Pt(0, 0), Pt(50, 0)), idx: 1, planner: p);
        nav.Tick();
        Check.False(FakeHost.AutoRun, "standing still");
        var lines = FakeHost.Chat.Where(c => c.Contains("different area")).ToList();
        Check.Eq(lines.Count, 1, "one chat line");
        Check.True(lines.Count == 1 && lines[0].Contains("dungeon 0x01D9") && lines[0].Contains("on the landscape"), "it names both places");
        Check.True(nav.S.NavIsStuck, "flagged stuck");
        Check.True(nav.Recovery.StartsWith("area hold"), $"snapshot shows the hold ({nav.Recovery})");

        nav.Run(12);
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("different area")), 1, "still one chat line after 12 s");
        // 1 for the waypoint, 1 for the one look along the route for a waypoint here (not repeated), 4 rechecks.
        Check.True(p.AreaCalls >= 5 && p.AreaCalls <= 6, $"asked again every 3 s while held ({p.AreaCalls} calls in 12 s)");
        Check.Eq(p.PlanTargets.Count, 0, "no detour is tried");
        Check.Eq(FakeHost.TapJumps, 0, "no escape jumps");
        Check.Eq(nav.Idx, 1, "the waypoint is kept");
    }

    private static void AreaUnknownRetry()
    {
        FakeHost.Reset(); At(30, 0);
        var p = new FakePlanner { Area = NavAreaCheck.Unknown };
        var nav = new Nav(Route(RT.Circular, Pt(0, 0), Pt(50, 0)), idx: 1, planner: p);
        nav.Tick();
        Check.True(FakeHost.AutoRun, "undecided: walks on");
        Check.Eq(p.AreaCalls, 1, "asked once");
        nav.Run(1.8, () => At(_n + 0.1, _e));
        Check.Eq(p.AreaCalls, 1, "not again within 2 s");
        nav.Run(0.4, () => At(_n + 0.1, _e));
        Check.Eq(p.AreaCalls, 2, "asked again after 2 s");
    }

    private static void AreaResumes()
    {
        // Origin is 12 yd south of a landblock edge: 5 yd north is one landblock, 15 yd the next.
        FakeHost.Reset(); At(5, 0);
        var p = new FakePlanner { Area = NavAreaCheck.Mismatch };
        var nav = new Nav(Route(RT.Circular, Pt(-40, 0), Pt(60, 0)), idx: 1, planner: p);
        nav.Tick();
        Check.False(FakeHost.AutoRun, "held");
        p.Area = NavAreaCheck.Match;
        nav.Run(2);
        Check.False(FakeHost.AutoRun, "nothing changed and under 3 s: still held");
        At(15, 0);   // crossed into the next landblock
        nav.Tick(100);
        nav.Tick(100);
        Check.True(FakeHost.Logs.Exists(l => l.Contains("matches again")), "the landblock change re-checked it: resumes");
        Check.True(FakeHost.AutoRun, "walking again");
        Check.Eq(nav.Recovery, "none", "no hold");
    }

    private static void AreaRecheck()
    {
        FakeHost.Reset(); At(30, 0);
        var p = new FakePlanner { Area = NavAreaCheck.Mismatch };
        var nav = new Nav(Route(RT.Circular, Pt(0, 0), Pt(50, 0)), idx: 1, planner: p);
        nav.Tick();
        Check.False(FakeHost.AutoRun, "held");
        p.Area = NavAreaCheck.Match;   // e.g. the first answer came from a pose read mid-teleport
        nav.Run(3.5);
        Check.True(FakeHost.Logs.Exists(l => l.Contains("matches again")), "re-checked without moving: resumes");
        Check.True(FakeHost.AutoRun, "walking again");
        Check.Eq(nav.Recovery, "none", "no hold");
    }

    private static void AreaGraceWalk()
    {
        FakeHost.Reset(); FakeHost.TapJumpCalls = true; At(0.5, 0);
        var p = new FakePlanner { Area = NavAreaCheck.Mismatch };
        var nav = new Nav(Route(RT.Circular, Pt(-20, 0), Pt(0, 0), Pt(900, 0)), idx: 2, planner: p);
        nav.Tick();
        Check.True(FakeHost.AutoRun, "walks on through [1] toward a spot 4 yd past it");
        Check.True(nav.S.NavStatusLine.Contains("walking on through"), "status says so");
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("different area")), 0, "no chat line yet");
        nav.Run(5.8);
        Check.Eq(FakeHost.TapJumps, 0, "the stuck watchdog does not jump during the hold");
        nav.Run(0.4);
        Check.False(FakeHost.AutoRun, "after 6 s: holds");
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("different area")), 1, "and says so once");

        // Too far from the last waypoint: no grace, straight to the hold.
        FakeHost.Reset(); At(11, 0);
        var far = new Nav(Route(RT.Circular, Pt(-20, 0), Pt(0, 0), Pt(900, 0)), idx: 2, planner: new FakePlanner { Area = NavAreaCheck.Mismatch });
        far.Tick();
        Check.False(FakeHost.AutoRun, "11 yd from the last waypoint: held at once");
    }

    private static void AreaRecoveryOff()
    {
        FakeHost.Reset(); At(30, 0);
        var p = new FakePlanner { Area = NavAreaCheck.Mismatch };
        var nav = new Nav(Route(RT.Circular, Pt(0, 0), Pt(50, 0)), idx: 1, planner: p);
        nav.S.NavRecoveryEnabled = false;
        nav.Run(1);
        Check.Eq(p.AreaCalls, 0, "never asked");
        Check.True(FakeHost.AutoRun, "walks toward the waypoint");
    }

    // ── Different area after a portal / a load (2026-11-01) ──────────────────

    /// <summary>A planner that says Match where <paramref name="here"/> holds (yards north, east of the origin), Mismatch elsewhere.</summary>
    private static FakePlanner AreaWhere(Func<double, double, bool> here, string routeArea = "the landscape", string playerArea = "in dungeon 0x5756")
        => new() { AreaAt = (ns, ew) => here((ns - NS0) * 240.0, (ew - EW0) * 240.0) ? NavAreaCheck.Match : NavAreaCheck.Mismatch,
                   RouteArea = routeArea, PlayerArea = playerArea };

    /// <summary>Puts the fake character in an indoor cell of the landblock it stands in.</summary>
    private static void Indoors() => FakeHost.PlayerPose = ((FakeHost.PlayerPose.Cell & 0xFFFF0000u) | 0x0124, FakeHost.PlayerPose.X, FakeHost.PlayerPose.Y, FakeHost.PlayerPose.Z);

    private static void AreaCarryOnRecallHere()
    {
        // The logged case: a Circular route that starts with a recall cast in the home dungeon, then walks
        // the landscape to a portal. Loaded (or the macro started) in the dungeon, nav was on [2] out on the
        // landscape (the "nearest" point by map distance) and held for good.
        FakeHost.Reset(); At(-500, -500); Indoors();
        var recall = Pt(-500, -500, T.Recall); recall.SpellId = 4198;
        var route = Route(RT.Circular, recall, Pt(100, 0), Pt(110, 0), Pt(120, 0));
        var p = AreaWhere((n, e) => n < -400);
        var nav = new Nav(route, idx: 2, planner: p);
        nav.Tick();
        Check.Eq(nav.Idx, 0, "carries on from [0], the recall cast here (the loop goes on to it)");
        Check.True(FakeHost.Chat.Exists(c => c.Contains("carrying on from [0]") && c.Contains("Recall")), "says so in chat, naming the step");
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("different area")), 0, "no hold line");
        Check.False(nav.S.NavIsStuck, "not flagged stuck");
        Check.Eq(nav.Recovery, "none", "no area hold");
        nav.Run(1.0);
        Check.Eq(nav.E.GetStateSnapshot().PortalState, "FiringAction", "and casts the recall");
    }

    private static void AreaCarryOnIntoDungeon()
    {
        // A Once route: landscape [0]-[1], the portal at [2] (used out there), then the dungeon [3]-[4].
        // The character went through (or was put) inside with nav still on [1]: on to [3], not a hold.
        FakeHost.Reset(); At(-300, 0); Indoors();
        var portal = Pt(20, 0, T.PortalNPC); portal.TargetName = "Abandoned Experiment";
        var route = Route(RT.Once, Pt(0, 0), Pt(10, 0), portal, Pt(-290, 0), Pt(-280, 0));
        var nav = new Nav(route, idx: 1, planner: AreaWhere((n, e) => n < -200));
        nav.Tick();
        Check.Eq(nav.Idx, 3, "carries on from [3], the first waypoint inside (the portal step out there is passed)");
        nav.Run(0.5);
        Check.True(FakeHost.AutoRun, "walks toward [3]");
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("different area")), 0, "never held");

        // Nothing is walked out of order on a Once route: points before the current one are never picked.
        FakeHost.Reset(); At(-330, 0); Indoors();   // 40 yd from [0]: not standing at the way out
        var back = new Nav(Route(RT.Once, Pt(-290, 0), Pt(10, 0), Pt(20, 0)), idx: 1, planner: AreaWhere((n, e) => n < -200));
        back.Tick();
        Check.Eq(back.Idx, 1, "a Once route never goes back to [0]");
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("nothing ahead on it is here")), 1, "it holds and says nothing ahead is here");
    }

    private static void AreaCarryOnLinearBack()
    {
        FakeHost.Reset(); At(-330, 0); Indoors();   // 40 yd from [0]: not standing at the way out
        var nav = new Nav(Route(RT.Linear, Pt(-290, 0), Pt(10, 0), Pt(20, 0)), idx: 1, planner: AreaWhere((n, e) => n < -200));
        nav.Tick();
        Check.Eq(nav.Idx, 0, "nothing ahead to the end: back from it to [0]");
        Check.Eq(nav.E.GetStateSnapshot().LinearDir, -1, "reached heading back");
    }

    private static void AreaBoundaryNotCarried()
    {
        // The route walks into a portal at [1]; [0] is in this area too. Standing at [1] (the way out), it
        // walks on through as before rather than turning back to [0].
        FakeHost.Reset(); At(0.5, 0);
        var nav = new Nav(Route(RT.Circular, Pt(-20, 0), Pt(0, 0), Pt(900, 0)), idx: 2, planner: AreaWhere((n, e) => n < 100, "dungeon 0x01D9", "on the landscape"));
        nav.Tick();
        Check.Eq(nav.Idx, 2, "keeps the waypoint past the portal");
        Check.True(nav.S.NavStatusLine.Contains("walking on through"), "the grace walk");
        Check.False(FakeHost.Chat.Exists(c => c.Contains("carrying on")), "no carry-on");
    }

    private static void AreaNoneHereDungeon()
    {
        FakeHost.Reset(); At(-500, -500); Indoors();
        var nav = new Nav(Route(RT.Circular, Pt(100, 0), Pt(110, 0), Pt(120, 0)), idx: 1, planner: AreaWhere((n, e) => false));
        nav.Tick();
        Check.False(FakeHost.AutoRun, "held");
        var lines = FakeHost.Chat.Where(c => c.Contains("different area")).ToList();
        Check.Eq(lines.Count, 1, "one chat line");
        Check.True(lines.Count == 1 && lines[0].Contains("nothing ahead on it is here") && lines[0].Contains("press Patrol"),
            $"it says what to do ({(lines.Count > 0 ? lines[0] : "")})");
        Check.True(nav.S.NavStatusLine.Contains("press Patrol") && nav.S.NavStatusLine.Contains("the landscape"), $"status says it too ({nav.S.NavStatusLine})");
        Check.True(nav.S.NavAreaHoldOffersPatrol, "the nav window offers the Patrol button");
        nav.Run(12);
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("different area")), 1, "still one line after 12 s of rechecks");
        Check.Eq(nav.Idx, 1, "the waypoint is kept");
    }

    private static void AreaNoneHereLandscape()
    {
        FakeHost.Reset(); At(30, 0);
        var nav = new Nav(Route(RT.Circular, Pt(0, 0), Pt(50, 0)), idx: 1, planner: new FakePlanner { Area = NavAreaCheck.Mismatch });
        nav.Tick();
        var line = FakeHost.Chat.FirstOrDefault(c => c.Contains("different area")) ?? "";
        Check.True(line.Contains("load a route for here") && !line.Contains("Patrol"), $"load a route, no Patrol on the landscape ({line})");
        Check.False(nav.S.NavAreaHoldOffersPatrol, "no Patrol button");
    }

    private static void AreaReloadAndPatrol()
    {
        FakeHost.Reset(); At(-500, -500); Indoors();
        var p = AreaWhere((n, e) => n < -400);
        var landscape = Route(RT.Circular, Pt(100, 0), Pt(110, 0));
        var nav = new Nav(landscape, idx: 1, planner: p);
        nav.Tick();
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("different area")), 1, "held, said once");

        // The player loads the same nav file again: a new route object, the same hold - and it says so again.
        nav.S.CurrentRoute = Route(RT.Circular, Pt(100, 0), Pt(110, 0));
        nav.Run(0.3);
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("different area")), 2, "the load is answered: still nothing here, said again");

        // Patrol (or a route for this dungeon) replaces it: walks at once, the hold and its button are gone.
        nav.S.CurrentRoute = Route(RT.Circular, Pt(-490, -500), Pt(-480, -500));
        nav.S.ActiveNavIndex = 0;
        nav.Run(0.5);
        Check.True(FakeHost.AutoRun, "walking the route for here");
        Check.Eq(nav.Recovery, "none", "no hold");
        Check.False(nav.S.NavAreaHoldOffersPatrol, "no Patrol button any more");
    }

    private static void ContainingCellByFloor()
    {
        static RynthCore.Plugin.RynthAi.Raycasting.Vector3[] Sq(float x0, float y0, float x1, float y1, float z) => new[]
        {
            new RynthCore.Plugin.RynthAi.Raycasting.Vector3(x0, y0, z), new RynthCore.Plugin.RynthAi.Raycasting.Vector3(x1, y0, z),
            new RynthCore.Plugin.RynthAi.Raycasting.Vector3(x1, y1, z), new RynthCore.Plugin.RynthAi.Raycasting.Vector3(x0, y1, z),
        };
        // Room A: x 0..20 (centre 10,10). Room B: x 20..60 (centre 40,10). Wall at x = 20.
        // (20.5, 10) is in B, but 10.5 from A's centre and 19.5 from B's: nearest-centre said A.
        var floors = new List<(uint, RynthCore.Plugin.RynthAi.Raycasting.Vector3[])>
        {
            (0x63460101u, Sq(0, 0, 20, 20, 0)),
            (0x63460102u, Sq(20, 0, 60, 20, 0)),
            (0x63460103u, Sq(20, 0, 60, 20, 12)),   // a floor above B (stacked level)
        };
        Check.Eq(NavRecoveryPlanner.PickContainingCell(floors, 20.5, 10, 0f), 0x63460102u, "behind the wall: room B");
        Check.Eq(NavRecoveryPlanner.PickContainingCell(floors, 19.5, 10, 0f), 0x63460101u, "this side: room A");
        Check.Eq(NavRecoveryPlanner.PickContainingCell(floors, 30, 10, 12.5f), 0x63460103u, "stacked: the floor under the feet");
        Check.Eq(NavRecoveryPlanner.PickContainingCell(floors, 70, 10, 0f), 0u, "outside every floor: 0 (nearest centre is the fallback)");
    }

    // ── Nav point reach (FollowNavMin) and doorway points ─────────────────────

    private static void ReachBelowOneAndAHalf()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Circular, Pt(10, 0), Pt(30, 0)));
        nav.S.FollowNavMin = 0.5f;
        nav.Tick();
        At(9.0, 0); nav.Tick();
        Check.Eq(nav.Idx, 0, "1 yd short with a 0.5 yd reach: not there yet (the old 1.5 floor said arrived)");
        At(9.6, 0); nav.Tick();
        Check.Eq(nav.Idx, 1, "0.4 yd: arrived");
    }

    private static NavPoint Door(double north, double east) { var p = Pt(north, east); p.Doorway = true; return p; }

    private static void DoorwayPointTight()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Circular, Door(10, 0), Pt(10, 10)));
        nav.Tick();
        At(8.8, 0); nav.Tick();
        Check.Eq(nav.Idx, 0, "1.2 yd from a doorway point: not there (a plain point would count at 1.5)");
        At(9.1, 0); nav.Tick();
        Check.Eq(nav.Idx, 1, "0.9 yd: reached");

        FakeHost.Reset(); At(0, 0);
        var sweep = new Nav(Route(RT.Circular, Door(10, 0), Pt(10, 10)));
        sweep.Tick();
        At(7, 0); sweep.Tick();       // 3 yd: inside a plain point's 3.75 yd sweep radius
        At(6.5, 0); sweep.Tick();     // moving away
        Check.Eq(sweep.Idx, 0, "no sweep pass 3 yd out from a doorway point (a plain point advances, see the sweep test)");
        At(8.7, 0); sweep.Tick();     // 1.3 yd
        At(8.2, 0); sweep.Tick();     // moving away again
        Check.Eq(sweep.Idx, 1, "a sweep pass within 1.5 yd still counts");

        FakeHost.Reset(); At(0, 0);
        var small = new Nav(Route(RT.Circular, Door(10, 0), Pt(10, 10)));
        small.S.FollowNavMin = 0.6f;
        small.Tick();
        At(9.2, 0); small.Tick();
        Check.Eq(small.Idx, 0, "a nav point reach under 1 yd applies to doorway points too");
    }

    private static void DoorwayNoLookahead()
    {
        // 3 yd short of a point, the next one due east, with a 2.8 yd reach (big enough to round
        // corners: 3.6 yd of lookahead): a plain point blends the aim east, a doorway point keeps
        // aiming straight at itself. At the 1.5 yd default reach there is no rounding at all
        // (the lookahead scales with the reach since 2026-10-05, see NavReachTests).
        foreach (bool doorway in new[] { false, true })
        {
            FakeHost.Reset(); At(7, 0); Face(10, 0);
            var first = doorway ? Door(10, 0) : Pt(10, 0);
            var nav = new Nav(Route(RT.Circular, first, Pt(10, 10)));
            nav.S.FollowNavMin = 2.8f;
            nav.Tick();
            double h = FakeHost.HeadingDeg;
            if (doorway) Check.True(h < 1.0 || h > 359.0, $"doorway point: still heading north ({h:F1})");
            else Check.True(h > 3.0 && h < 90.0, $"plain point: turning east early ({h:F1})");
        }

        FakeHost.Reset(); At(8, 0); Face(10, 0);
        var dflt = new Nav(Route(RT.Circular, Pt(10, 0), Pt(10, 10)));
        dflt.Tick();
        double hd = FakeHost.HeadingDeg;
        Check.True(hd < 1.0 || hd > 359.0, $"1.5 yd default reach, 2 yd short: a plain point is walked straight at too ({hd:F1})");
    }

    private static void FollowUsesReach()
    {
        const uint leader = 0x50000077;
        void LeaderAt(double north, double east)
        {
            uint cell = FakeHost.NavCell(NS0 + north / 240.0, EW0 + east / 240.0, out float x, out float y);
            FakeHost.Positions[leader] = (cell, x, y, 0f);
        }
        FakeHost.Reset(); At(0, 0); Face(10, 0);
        var nav = new Nav(Route(RT.Circular, Pt(50, 0)));
        nav.S.FollowMode = true;
        nav.S.FollowTargetId = leader;
        LeaderAt(2.5, 0); nav.Tick();
        Check.False(FakeHost.AutoRun, "a standing leader 2.5 yd off: inside reach + 1.5 (3), stays put");
        LeaderAt(5.5, 0); nav.Tick();
        Check.True(FakeHost.AutoRun, "they move off: follows at once");
        At(3, 0); LeaderAt(5.6, 0); nav.Tick();
        Check.True(FakeHost.AutoRun, "2.6 yd behind one still moving: keeps going (their spot only updates about once a second)");
        nav.Run(2.0);
        Check.False(FakeHost.AutoRun, "they stand: stops");

        // Standing, from a stop: 5 yd is inside stop + 3 (6), 8 yd is past it.
        FakeHost.Reset(); At(0, 0); Face(10, 0);
        var rest = new Nav(Route(RT.Circular, Pt(50, 0)));
        rest.S.FollowMode = true;
        rest.S.FollowTargetId = leader;
        LeaderAt(2.5, 0); rest.Tick();
        LeaderAt(5, 0); rest.Run(2.0);
        Check.True(FakeHost.AutoRun, "5 yd, after they moved: closing in");
        At(2.5, 0); rest.Run(0.3);
        Check.False(FakeHost.AutoRun, "2.5 yd: stops");
        At(0, 0); rest.Run(0.3);
        Check.False(FakeHost.AutoRun, "5 yd from a standing leader after a stop: stays put");
        At(-3, 0); rest.Run(0.3);
        Check.True(FakeHost.AutoRun, "8 yd: goes again");
    }

    private const uint FlLeader = 0x50000077, FlPortal = 0x7018A07F, FlMe = 0x50000001;

    private static void FlLeaderAt(double north, double east)
    {
        uint cell = FakeHost.NavCell(NS0 + north / 240.0, EW0 + east / 240.0, out float x, out float y);
        FakeHost.Positions[FlLeader] = (cell, x, y, 0f);
    }

    /// <summary>Following a leader who runs 24 yd north, the character 5 yd behind.</summary>
    private static Nav FollowRig(out WorldObjectCache cache)
    {
        FakeHost.Reset(); At(0, 0); Face(10, 0);
        FakeHost.WeaponCalls = true;   // UseObject
        cache = FakeHost.MakeCache(FakeHost.Create(), FlMe, new List<uint>());
        var nav = new Nav(Route(RT.Circular, Pt(50, 0)));
        nav.E.SetWorldObjectCache(cache);
        nav.S.FollowMode = true;
        nav.S.FollowTargetId = FlLeader;
        for (int n = 3; n <= 24; n += 3) { FlLeaderAt(n, 0); At(Math.Max(0, n - 5), 0); nav.Run(0.5); }
        Check.True(FakeHost.AutoRun, "rig: following");
        return nav;
    }

    private static void PortalAppears(WorldObjectCache cache, double north)
    {
        uint cell = FakeHost.NavCell(NS0 + north / 240.0, EW0, out float x, out float y);
        FakeHost.Names[FlPortal] = "Portal to Holtburg";
        FakeHost.ItemTypes[FlPortal] = 0x10000;
        FakeHost.Positions[FlPortal] = (cell, x, y, 0f);
        cache.OnCreateObject(FlPortal);
        for (int i = 0; i < 5; i++) cache.Tick();
        Check.True(cache.GetLandscapeObjects().Any(o => (uint)o.Id == FlPortal && o.ObjectClass == RynthCore.Loot.AcObjectClass.Portal), "rig: the portal is known as one");
    }

    private static void FollowPortal(bool known)
    {
        var nav = FollowRig(out var cache);
        if (known) PortalAppears(cache, 27);
        nav.Run(0.3);
        FlLeaderAt(33000, 4000);   // gone: the server's next spot for them is the far side
        nav.Run(0.5);
        Check.Eq(FakeHost.Uses.Count, 0, "not used from 8 yd off");
        Check.True(FakeHost.AutoRun && (FakeHost.HeadingDeg < 20 || FakeHost.HeadingDeg > 340), $"walks on north to where they were, not after them ({FakeHost.HeadingDeg:F0})");
        if (!known) PortalAppears(cache, 27);
        At(23, 0); nav.Run(0.6);
        At(25, 0); nav.Run(0.6);
        Check.True(FakeHost.Uses.Contains(FlPortal), "the portal is used once it is near");
        Check.True(FakeHost.Logs.Any(l => l.Contains(known ? "the leader jumped by portal" : "came into view")), "and the log says which way it was found");
    }

    private static void FollowPortalChoice()
    {
        const uint Beside = 0x7018A07E;
        var nav = FollowRig(out var cache);       // they run north at 6 yd/s, last seen at 24
        PortalAppears(cache, 29);                 // ahead on their way
        uint cell = FakeHost.NavCell(NS0 + 22 / 240.0, EW0 + 4 / 240.0, out float x, out float y);
        FakeHost.Names[Beside] = "Portal to Kryst"; FakeHost.ItemTypes[Beside] = 0x10000; FakeHost.Positions[Beside] = (cell, x, y, 0f);
        cache.OnCreateObject(Beside);             // nearer their last spot, off their way
        for (int i = 0; i < 5; i++) cache.Tick();
        nav.Run(0.4);
        FlLeaderAt(33000, 4000);
        nav.Run(1.0);
        At(26, 0); nav.Run(0.6);
        Check.True(FakeHost.Uses.Contains(FlPortal) && !FakeHost.Uses.Contains(Beside), $"the one ahead is used ({string.Join(", ", FakeHost.Uses.Select(u => u.ToString("X8")))})");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("the leader jumped by portal")), 1, "chosen once");
    }

    private static void FollowPortalByPlace()
    {
        Check.Eq(string.Join("|", new[] { "Portal to Holtburg", "Lin Portal", "Facility Hub" }.Select(NavigationEngine.PortalPlace)), "Holtburg|Lin|Facility Hub", "the place in a portal's name");
        const string Atlas = "{\"id\":1,\"op\":\"atlas\",\"state\":\"done\",\"detail\":\"\",\"result\":{\"places\":[{\"name\":\"Holtburg\",\"kind\":\"Portal\",\"ns\":45.0,\"ew\":32.3},"
            + "{\"name\":\"Holtburg South\",\"kind\":\"Town\",\"ns\":1.0,\"ew\":2.0},{\"name\":\"Holtburg\",\"kind\":\"Town\",\"ns\":42.1,\"ew\":33.6}]}}";
        Check.True(RynthAiPlugin.TryReadPlace(Atlas, "holtburg", out var at) && at == (42.1, 33.6), $"the town of that name from the Atlas ({at})");
        Check.False(RynthAiPlugin.TryReadPlace("{\"id\":1,\"state\":\"queued\",\"result\":null}", "Holtburg", out _), "not done yet: asked again");

        // They run north for Kara's portal and turn off into Holtburg's beside it.
        const uint Beside = 0x7018A07E;
        foreach (bool known in new[] { true, false })
        {
            var nav = FollowRig(out var cache);
            nav.E.PlaceOf = n => !known ? null : n switch
            {
                "Holtburg" => (NS0 + 6000 / 240.0, EW0 + 3000 / 240.0),
                "Kara" => (NS0 - 6000 / 240.0, EW0),
                _ => null,
            };
            PortalAppears(cache, 29);
            FakeHost.Names[FlPortal] = "Portal to Kara";
            uint cell = FakeHost.NavCell(NS0 + 27 / 240.0, EW0 + 5 / 240.0, out float x, out float y);
            FakeHost.Names[Beside] = "Portal to Holtburg"; FakeHost.ItemTypes[Beside] = 0x10000; FakeHost.Positions[Beside] = (cell, x, y, 0f);
            cache = FakeHost.MakeCache(FakeHost.Create(), FlMe, new[] { FlPortal, Beside });
            nav.E.SetWorldObjectCache(cache);
            nav.Run(2.2);                       // the list of portals is read again every 2 s
            FlLeaderAt(24.5, 0); nav.Run(0.3);
            FlLeaderAt(6000, 3100);
            nav.Run(0.5);
            At(26, 1); nav.Run(0.6);
            uint want = known ? Beside : FlPortal;
            Check.True(FakeHost.Uses.Count > 0 && FakeHost.Uses.All(u => u == want), $"{(known ? "they came out in Holtburg: its portal" : "towns not known: the one ahead, as before")} ({string.Join(", ", FakeHost.Uses.Select(u => u.ToString("X8")))})");
        }
    }

    private static void FollowClickedPortal()
    {
        const uint Beside = 0x7018A07E;
        byte[] Motion(uint who, byte type, bool own, uint target) => BitConverter.GetBytes(who).Concat(new byte[6])
            .Concat(new byte[] { (byte)(own ? 1 : 0), 0, type, 0, 0x3D, 0 }).Concat(BitConverter.GetBytes(target)).ToArray();

        foreach (var (what, type, by, then, town, want) in new[]
        {
            ("walking to it", (byte)6, FlLeader, false, false, Beside),
            ("turning to it", (byte)8, FlLeader, false, false, Beside),
            ("somebody else's click", (byte)6, 0x50000099u, false, false, FlPortal),
            ("called off by their own step", (byte)6, FlLeader, true, false, FlPortal),
            ("clicked, but named for another town than they are in", (byte)6, FlLeader, false, true, FlPortal),
        })
        {
            var nav = FollowRig(out var cache);
            PortalAppears(cache, 29);                  // ahead on their way
            FakeHost.Names[FlPortal] = "Facility Hub";
            uint cell = FakeHost.NavCell(NS0 + 23 / 240.0, EW0 + 6 / 240.0, out float x, out float y);
            FakeHost.Names[Beside] = town ? "Portal to Kara" : "Deep Cave"; FakeHost.ItemTypes[Beside] = 0x10000; FakeHost.Positions[Beside] = (cell, x, y, 0f);
            nav.E.SetWorldObjectCache(FakeHost.MakeCache(FakeHost.Create(), FlMe, new[] { FlPortal, Beside }));
            nav.E.PlaceOf = n => n == "Kara" ? (NS0 - 6000 / 240.0, EW0) : null;
            nav.Run(2.2);
            nav.E.NoteMotion(Motion(by, type, own: false, Beside));
            if (then) nav.E.NoteMotion(Motion(FlLeader, 0, own: true, 0));
            FlLeaderAt(24.5, 0); nav.Run(0.3);
            FlLeaderAt(6000, 3000);
            nav.Run(0.5);
            At(26, 3); nav.Run(0.8);
            Check.True(FakeHost.Uses.Count > 0 && FakeHost.Uses.All(u => u == want), $"{what}: {(want == Beside ? "the clicked one" : "the one ahead")} ({string.Join(", ", FakeHost.Uses.Select(u => u.ToString("X8")))})");
        }
    }

    private static void FollowStopsWithThem()
    {
        // id, three sequences, their own, pad, type 0, flags, stance; then flags, stance, forward command, forward speed
        byte[] Step(ushort forward) => BitConverter.GetBytes(FlLeader).Concat(new byte[6]).Concat(new byte[] { 1, 0, 0, 0, 0x3D, 0 })
            .Concat(BitConverter.GetBytes(forward != 0 ? 0x07u : 0x01u)).Concat(BitConverter.GetBytes((ushort)0x3D))
            .Concat(forward != 0 ? BitConverter.GetBytes(forward).Concat(BitConverter.GetBytes(2.5f)) : Array.Empty<byte>()).ToArray();

        foreach (bool told in new[] { true, false })
        {
            var nav = FollowRig(out _);
            nav.E.NoteMotion(Step(0x07));
            FlLeaderAt(25, 0); At(23.4, 0); nav.Tick(100);
            Check.True(FakeHost.AutoRun, "1.6 yd behind one who runs: runs on");
            if (told) nav.E.NoteMotion(Step(0));
            nav.Tick(100);
            Check.Eq(FakeHost.AutoRun, !told, told ? "they stopped: stops at once" : "without the word: not yet, their spot is a second old");
        }

        // They set off again: with them at once, the way they face, though their spot is still the old one.
        var off = FollowRig(out _);
        FlLeaderAt(24, 0); At(22.5, 0); off.E.NoteMotion(Step(0)); off.Run(0.4);
        Check.False(FakeHost.AutoRun, "they stand, 1.5 yd off: stands");
        FakeHost.ObjectHeadings[FlLeader] = 90f;   // they turned east
        off.E.NoteMotion(Step(0x07)); off.Run(0.5);
        Check.True(FakeHost.AutoRun, "they set off: so does he, before their spot changes");
        Check.True(FakeHost.HeadingDeg is > 40 and < 100, $"the way they face, east ({FakeHost.HeadingDeg:F0})");
        off.Run(2.0);
        Check.False(FakeHost.AutoRun, "no new spot in 1.5 s: waits again");
        Check.Eq(string.Join(",", new ushort[] { 0x07, 0x05, 0x06, 0 }.Select(f => NavigationEngine.StepYdPerSec(Step(f).AsSpan(16)))), "10,3,-2,0", "run, walk, back, stand");

        // a motion missed: their spot keeps changing, so they run
        var on = FollowRig(out _);
        on.E.NoteMotion(Step(0));
        for (int n = 25; n <= 29; n++) { FlLeaderAt(n, 0); At(n - 2.5, 0); on.Tick(100); }
        Check.True(FakeHost.AutoRun, "spots that keep changing win over an old 'stands'");
    }

    private static void FollowBrakesForPortal()
    {
        var nav = FollowRig(out var cache);   // running north behind them, at 19; they are at 24
        PortalAppears(cache, 25);
        nav.Run(2.2);
        At(14, 0); Face(30, 0); FlLeaderAt(25.5, 1); nav.Run(0.3);
        Check.True(FakeHost.AutoRun, "11 yd short of it: runs");
        At(21.5, 0); Face(30, 0); FlLeaderAt(25.6, 1); nav.Tick(100);
        Check.False(FakeHost.AutoRun, "3.5 yd before it with the leader a yard beside it: stops");
        Check.Eq(FakeHost.Uses.Count, 0, "and doesn't use it");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("stops short of a portal")), 1, "said once");
        FlLeaderAt(21.5, 8); nav.Run(0.5);
        Check.True(FakeHost.AutoRun, "they go on to the east: after them");
    }

    private static void FollowOutOfSight()
    {
        foreach (bool teleported in new[] { false, true })
        {
            var nav = FollowRig(out var cache);
            PortalAppears(cache, 27);
            nav.Run(0.3);
            FakeHost.Positions.Remove(FlLeader);   // the client has nothing on them any more
            nav.Run(0.5);
            At(23.5, 0); nav.Run(1.0);
            Check.Eq(FakeHost.Uses.Count, 0, "out of sight 3 yd from a portal: not used");
            if (teleported) FlLeaderAt(6000, 3000);
            nav.Run(2.0);
            Check.Eq(FakeHost.Uses.Contains(FlPortal), teleported, teleported ? "then far away: they took it, so does he" : "still nothing on them: waits there");
        }
    }

    private static void FollowRecalled()
    {
        var nav = FollowRig(out _);
        FlLeaderAt(33000, 4000);
        nav.Run(0.5);
        At(24, 0); nav.Run(15);
        Check.False(FakeHost.AutoRun, "at their last spot: waits, doesn't run 33 km after them");
        Check.Eq(FakeHost.Uses.Count, 0, "nothing used");
        FlLeaderAt(32, 0); nav.Run(0.3);
        Check.True(FakeHost.AutoRun, "they are back 8 yd off: followed again");
    }

    private static void ReachFromMetas()
    {
        var s = new LegacyUiSettings();
        var e = ExpressionTests.Engine(settings: s);
        Check.Eq(e.Evaluate("vtsetsetting[NavCloseStopRange, 0.00625]"), "1", "VTank's option name is known");
        Check.Near(s.FollowNavMin, 1.5, 1e-4, "0.00625 landblocks = 1.5 yd");
        Check.Eq(e.Evaluate("vtsetsetting[FollowNavMin, 0.8]"), "1", "RynthAi's own name");
        Check.Near(s.FollowNavMin, 0.8, 1e-4, "set in yards");
        Check.Near(double.Parse(e.Evaluate("vtgetsetting[NavCloseStopRange]"), System.Globalization.CultureInfo.InvariantCulture), 0.8 / 240.0, 1e-6, "read back in landblocks");
        e.Evaluate("vtsetsetting[FollowNavMin, 0.1]");
        Check.Near(s.FollowNavMin, 0.5, 1e-4, "clamped to the 0.5 yd minimum");
        e.Evaluate("vtsetsetting[NavCloseStopRange, 0]");
        Check.Near(s.FollowNavMin, 0.5, 1e-4, "0 (VTank's 'off') leaves it alone");
        Check.True(RynthCore.Plugin.RynthAi.Meta.MetaManager.TryMapVtOption("navclosestoprange", out string ra) && ra == "NavCloseStopRange", "/vt opt navclosestoprange maps to it");
        Check.True(RynthCore.Plugin.RynthAi.Meta.MetaManager.TryMapVtOption("FollowNavMin", out string ra2) && ra2 == "FollowNavMin", "/vt opt follownavmin too");
    }

    private static void ClassifyArea()
    {
        // Landblock 0x01D9 is a dungeon here; its cells reach (72.05N, 100.75W) and (72.9N, 100.75W).
        const uint Dungeon = 0x01D9, Other = 0x01DA;
        var dungeons = new HashSet<uint> { Dungeon, Other };
        bool IsDungeon(uint lb) => dungeons.Contains(lb);
        bool Near(uint lb, double ns, double ew) =>
            lb == Dungeon && Math.Abs(ew - -100.75) < 0.01 && (Math.Abs(ns - 72.05) < 0.01 || Math.Abs(ns - 72.9) < 0.01);

        NavAreaCheck Classify(uint cell, double ns, double ew, out string route, out string player)
            => NavRecoveryPlanner.ClassifyArea(cell, ns, ew, IsDungeon, Near, out route, out player);

        const uint InDungeon = 0x01D90105, Outside = 0xA9B4001C, InBuilding = 0xA9B40105;

        Check.Eq(Classify(InDungeon, 72.05, -100.75, out _, out _), NavAreaCheck.Match, "same dungeon landblock");
        Check.Eq(Classify(InDungeon, 72.9, -100.75, out _, out _), NavAreaCheck.Match,
            "a waypoint mapping to the next landblock but near one of this dungeon's cells");
        Check.Eq(Classify(InDungeon, 72.85, -100.8, out string r1, out string p1), NavAreaCheck.Mismatch, "another dungeon");
        Check.Eq(r1, "dungeon 0x01DA", "names the other dungeon");
        Check.Eq(p1, "in dungeon 0x01D9", "names ours");
        Check.Eq(Classify(InDungeon, 42.1, 33.6, out string r2, out _), NavAreaCheck.Mismatch, "a landscape waypoint from a dungeon");
        Check.Eq(r2, "the landscape", "names the landscape");

        Check.Eq(Classify(Outside, 72.05, -100.75, out string r3, out string p3), NavAreaCheck.Mismatch, "a dungeon waypoint from the landscape");
        Check.Eq(r3, "dungeon 0x01D9", "names the dungeon");
        Check.Eq(p3, "on the landscape", "and where we are");
        Check.Eq(Classify(Outside, 72.3, -100.75, out _, out _), NavAreaCheck.Match,
            "in a dungeon landblock but near none of its cells: not provably in the dungeon");
        Check.Eq(Classify(Outside, 42.2, 33.7, out _, out _), NavAreaCheck.Match, "landscape to landscape");
        Check.Eq(Classify(InBuilding, 42.2, 33.7, out _, out _), NavAreaCheck.Match, "inside a building counts as the landscape");
        // A dungeon the landblock test misses (north-west corner, or terrain): the player is in
        // a cell, and a room past its landblock edge can sit near the next dungeon's cells.
        Check.Eq(Classify(InBuilding, 72.05, -100.75, out _, out _), NavAreaCheck.Match,
            "in a cell of a non-dungeon landblock: never provably elsewhere");
        // Pinned: a landscape waypoint in another town is the "same area", so nav walks there.
        Check.Eq(Classify(Outside, -30.0, 90.0, out _, out _), NavAreaCheck.Match, "a landscape waypoint across the world: Match (pinned)");

        Check.Eq(Classify(Outside, 0, -110, out _, out _), NavAreaCheck.Unknown, "west of the map: unknown");
        Check.Eq(Classify(Outside, 110, 0, out _, out _), NavAreaCheck.Unknown, "north of the map: unknown");

        // Holtburg (42.1N 33.6E) maps to landblock 0xA9B4.
        dungeons.Add(0xA9B4);
        Classify(InDungeon, 42.1, 33.6, out string holt, out _);
        Check.Eq(holt, "dungeon 0xA9B4", "42.1N 33.6E is landblock 0xA9B4");
    }

    // ── Bug tests (fixed by 91178c1, a8e5de0 and 5cfbcea) ─────────────────────

    private static void CampCircularHolds()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Circular, Pt(20, 0)));
        nav.Tick();
        Check.True(FakeHost.AutoRun, "walks to the camp spot");
        At(19.6, 0);
        for (int i = 0; i < 10; i++) nav.Tick();
        Check.False(FakeHost.AutoRun, "on the spot: autorun off");
        Check.True(LogCount("arrived at") <= 1, $"'arrived' logged at most once (got {LogCount("arrived at")})");
    }

    private static void CampLinearWalksBack()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Linear, Pt(20, 0)));
        nav.Tick();
        At(19.6, 0);
        nav.Tick(); nav.Tick();
        Check.Eq(nav.Idx, 0, "on the spot, the index stays on the point");
        At(0, 0);   // a fight took the character 20 yd away
        FakeHost.HeadingDeg = 0;
        nav.Tick(); nav.Tick();
        Check.Eq(nav.Idx, 0, "index still on the point");
        Check.True(FakeHost.AutoRun, "walks back to the point");
    }

    private static void TwoPointsOneSpot()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Circular, Pt(20, 0), Pt(20.3, 0)));
        nav.Tick();
        At(19.9, 0);
        nav.Tick();
        int worst = 0;
        foreach (string l in FakeHost.Logs)
        {
            var m = Regex.Match(l, @"skipped (\d+) dense");
            if (m.Success) worst = Math.Max(worst, int.Parse(m.Groups[1].Value));
        }
        Check.True(worst <= 1, $"at most one lap of skipping (skipped {worst})");
    }

    private static void OnceDenseEnd()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Once, Pt(10, 0), Pt(20, 0), Pt(20.5, 0), Pt(21, 0)), idx: 1);
        nav.Tick();
        At(19.8, 0);
        Exception? threw = null;
        try { nav.Tick(); } catch (Exception ex) { threw = ex; }
        Check.Null(threw?.GetType().Name, "no exception out of the tick");
        Check.False(nav.S.EnableNavigation, "the route finished: nav off");
    }

    private static void LinearIndexOffEnd()
    {
        FakeHost.Reset(); At(0, 0);
        var nav = new Nav(Route(RT.Linear, Pt(10, 0), Pt(20, 0), Pt(30, 0)), idx: 5);   // e.g. after a route edit
        nav.Tick(); nav.Tick(); nav.Tick();
        Check.Eq(nav.Idx, 2, "back on the route at the end it fell off");
        Check.True(FakeHost.AutoRun, "walking");
    }

    private static void ChatLoadsRoute()
    {
        var next = Route(RT.Circular, Pt(100, 0), Pt(110, 0), Pt(120, 0));

        FakeHost.Reset(); At(0, 0);
        var chat = Pt(0, 0, T.Chat); chat.ChatCommand = "/vt nav load next";
        var once = new Nav(Route(RT.Once, Pt(-10, 0), chat), idx: 1);
        once.E.ChatSubmit = _ => { once.S.CurrentRoute = next; once.S.ActiveNavIndex = 2; };   // what the loader does
        once.Tick();
        Check.True(ReferenceEquals(once.S.CurrentRoute, next), "the new route is loaded");
        Check.Eq(once.Idx, 2, "Once route ending in the chat point: the new route starts where its loader said");
        Check.True(once.S.EnableNavigation, "and nav stays on");

        FakeHost.Reset(); At(0, 0);
        var chat2 = Pt(0, 0, T.Chat); chat2.ChatCommand = "/vt nav load next";
        var circ = new Nav(Route(RT.Circular, Pt(-10, 0), chat2), idx: 1);
        circ.E.ChatSubmit = _ => { circ.S.CurrentRoute = next; circ.S.ActiveNavIndex = 2; };
        circ.Tick();
        Check.Eq(circ.Idx, 2, "Circular: the new route starts where its loader said");
    }
}
