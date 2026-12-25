using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginCore;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// While RynthNav walks the character to a place, RynthAi's own walking (route, hunt walk) waits; it never waits
// for ever; and it doesn't run straight at a route left far behind (RynthAiPlugin.RynthNavWalk.cs). The hunt's
// picks leave out monsters beside portals (RynthAiPlugin.HuntPortals.cs).
internal static class RynthNavWalkTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const double NS0 = 42.0, EW0 = 33.0;

    public static void Register(Runner r)
    {
        r.Add("rynthnav walk: the route and the hunt's walk wait while RynthNav walks, and go on after", Holds);
        r.Add("rynthnav walk: never waits for ever - a stale reading holds nothing, a walk that never moves you is given up", NeverForEver);
        r.Add("rynthnav walk: ended near the route nav goes on from the nearest point; far from it nav is switched off", Ended);
        r.Add("rynthnav walk: the hunt drops the walk it had, planned from somewhere else", HuntDropsItsWalk);
        r.Add("hunt portals: a monster beside a portal is no pick (the one you chose still is)", PortalPicks);
    }

    private sealed class Rig
    {
        public readonly RynthAiPlugin P = new();
        public readonly LegacyUiSettings S = new() { IsMacroRunning = true, EnableNavigation = true };
        public bool Walking;
        public long Now = 5_000_000;

        public Rig()
        {
            FakeHost.Reset();
            var host = FakeHost.Create();
            At(0, 0);
            typeof(RynthPluginBase).GetMethod("Attach", Any)!.Invoke(P, new object[] { FakeHost.LastApi });
            var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
            typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, S);
            Set("_dashboard", dash);
            Set("_navigationEngine", new NavigationEngine(host, S));
            var route = new NavRouteParser { RouteType = NavRouteType.Linear };
            for (int i = 0; i < 4; i++) route.Points.Add(new NavPoint { Type = NavPointType.Point, NS = NS0 + i * 20 / 240.0, EW = EW0 });
            S.CurrentRoute = route;
            P.RynthNavWalkingOverride = () => Walking;
            P.RynthNavWalkClock = () => Now;
        }

        public static void At(double north, double east) => FakeHost.SetNavPosition(NS0 + north / 240.0, EW0 + east / 240.0);
        public void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(P, v);
        public bool NavWants() => (bool)typeof(RynthAiPlugin).GetMethod("NavWantsTick", Any)!.Invoke(P, new object[] { S })!;

        /// <summary>Plugin ticks over <paramref name="ms"/>, a second apart.</summary>
        public void Tick(long ms = 1000)
        {
            for (long t = 0; t < ms; t += 1000)
            {
                Now += 1000;
                typeof(RynthAiPlugin).GetMethod("TickRynthNavWalk", Any)!.Invoke(P, new object[] { S });
            }
        }
    }

    private static void Holds()
    {
        var rig = new Rig();
        rig.Tick();
        Check.True(rig.NavWants(), "no RynthNav walk: nav runs the route");
        rig.Walking = true;
        rig.Tick();
        Check.False(rig.NavWants(), "RynthNav walking: the route waits");
        rig.S.CurrentRoute.OutdoorHuntWalk = true;
        Check.False(rig.NavWants(), "the hunt's walk waits too");
        rig.Walking = false;
        rig.Tick();
        Check.True(rig.NavWants(), "the walk ended: on again");
    }

    private static void NeverForEver()
    {
        var rig = new Rig();
        rig.Walking = true;
        rig.Tick();
        Check.False(rig.NavWants(), "held");
        rig.Now += 6000;   // nothing has read RynthNav since
        Check.True(rig.NavWants(), "a stale reading holds nothing");

        // Moving: held however long.
        for (int i = 1; i <= 20; i++) { Rig.At(i * 10, 0); rig.Tick(10_000); }
        Check.False(rig.NavWants(), "moving: still RynthNav's");
        // Fighting on the spot: still held.
        rig.Set("_activity", BotActivity.Combat);
        rig.Tick(RynthAiPlugin.RynthNavWalkStillMs * 2);
        Check.False(rig.NavWants(), "standing still in a fight says nothing about the walk");
        // Standing about with nothing to do.
        rig.Set("_activity", BotActivity.Idle);
        rig.Tick(RynthAiPlugin.RynthNavWalkStillMs - 2000);
        Check.False(rig.NavWants(), "not yet");
        rig.Tick(4000);
        Check.True(rig.NavWants(), "no move in a minute: nav carries on");
        Check.True(FakeHost.Chat.Any(l => l.Contains("haven't moved")), "and says so");
        rig.Tick(120_000);
        Check.True(rig.NavWants(), "not believed again while RynthNav goes on saying it");
        rig.Walking = false;
        rig.Tick();
        rig.Walking = true;
        rig.Tick();
        Check.False(rig.NavWants(), "a new walk holds again");
    }

    private static void Ended()
    {
        var rig = new Rig();
        rig.Walking = true;
        rig.Tick();
        Rig.At(55, 5);
        rig.Walking = false;
        rig.Tick();
        Check.True(rig.S.EnableNavigation, "near the route: nav stays on");
        Check.Eq(rig.S.ActiveNavIndex, 3, "from the nearest waypoint");

        rig.Walking = true;
        rig.Tick();
        Rig.At(3000, 2000);
        rig.Walking = false;
        rig.Tick();
        Check.False(rig.S.EnableNavigation, "far from the route: not run straight at it");
        Check.True(FakeHost.Chat.Any(l => l.Contains("nav switched off")), "and says so");
    }

    private static void HuntDropsItsWalk()
    {
        var rig = new Rig();
        object? Get(string f) => typeof(RynthAiPlugin).GetField(f, Any)!.GetValue(rig.P);
        void HuntTick() => typeof(RynthAiPlugin).GetMethod("TickOutdoorHunt", Any)!.Invoke(rig.P, null);
        var hunt = (OutdoorHunt)Get("_hunt")!;
        hunt.Start(DateTime.Now, default);
        var walk = rig.S.CurrentRoute;
        walk.RouteType = NavRouteType.Once;
        walk.OutdoorHuntWalk = true;
        rig.Set("_huntRoute", walk);
        rig.Walking = true;
        rig.Tick();
        HuntTick();
        Check.True(hunt.Active, "the hunt stays on");
        Check.Eq(rig.S.CurrentRoute.Points.Count, 0, "its walk is dropped");
        Check.True(ReferenceEquals(rig.S.CurrentRoute, Get("_huntRoute")), "an empty walk of the hunt's own, so it isn't taken for another route");
        HuntTick();
        Check.True(hunt.Active && rig.S.CurrentRoute.Points.Count == 0, "and none planned while RynthNav walks");
    }

    private static void PortalPicks()
    {
        var list = new List<OutdoorHunt.Candidate>
        {
            new(1, "on the portal", new OutdoorHunt.Vec(1000, 1000, 0), 5, 1),
            new(2, "beside it", new OutdoorHunt.Vec(1007, 1000, 0), 6, 1),
            new(3, "clear of it", new OutdoorHunt.Vec(1012, 1000, 0), 7, 1),
            new(4, "chosen", new OutdoorHunt.Vec(1001, 1000, 0), 8, int.MaxValue),
        };
        var portals = new List<BuildingMap.PortalSpot> { new(9, 1000, 1000, 0) };
        Check.Eq(RynthAiPlugin.DropNearPortals(list, portals, RynthAiPlugin.HuntPortalKeepAwayM), 2, "two beside the portal left out");
        Check.Eq(string.Join(",", list.Select(c => c.Id)), "3,4", "the clear one and the chosen one stay, in order");
        Check.Eq(RynthAiPlugin.DropNearPortals(list, new List<BuildingMap.PortalSpot>(), 8), 0, "no portals: nothing taken out");
    }
}
