using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;
using RynthCore.Plugin.Shared;
using T = RynthCore.Plugin.RynthAi.LegacyUi.NavPointType;
using RT = RynthCore.Plugin.RynthAi.LegacyUi.NavRouteType;

namespace RynthCore.RynthAiHostTests.Tests;

// Marker Style Beacon (NavMarkerRenderer.Beacon.cs, Plugins/Shared/NavMarkerArt.cs): what is drawn for a route, that
// it says the right things (the way it is walked, what is behind you, what happens where) and that it keeps to its
// share of the engine's triangle buffer. NAVART_DUMP=<file> also records a walk of a sample route, both styles, for a
// viewer (see Dump).
internal static class NavMarkerBeaconTests
{
    private const double NS0 = 42.0, EW0 = 33.0;

    public static void Register(Runner r)
    {
        r.Add("beacon markers: the default style; Classic draws exactly the old rings and lines", DefaultAndClassic);
        r.Add("beacon markers: a long dense route keeps to the triangle budget, and the active waypoint is always whole", Budget);
        r.Add("beacon markers: chevrons point the way the route is walked, back again on a Linear route's return", ChevronsFollowTheWalk);
        r.Add("beacon markers: chevrons and beam move with the clock; Marker Motion off stands still", Motion);
        r.Add("beacon markers: points behind you are grey on Once and Linear routes, never on a Circular one", Passed);
        r.Add("beacon markers: icons hang on the point where nav does the step, a finish flag on a Once route", Icons);
        r.Add("beacon markers: the line goes on past a pause or vendor, not past a portal or a far chat step", LineBridges);
        r.Add("beacon markers: the active ring fills on the way there", RingFills);
        r.Add("beacon markers: a ring takes the slope under it, not a ledge's or another floor's", Slopes);
        r.Add("beacon markers: both windings of every face, alpha split between them", Windings);
        r.Add("beacon markers: style and motion are saved, copied and taken from the settings panel", Settings);
        r.Add("beacon markers: with the mesh call everything goes there, soft-edged, with light, never over what stands in front", MeshPath);
        r.Add("beacon markers: a crowded route keeps the mesh path's limit, and room for the beacon", MeshLimit);
        r.Add("beacon markers: a waypoint walked to bursts once; one skipped from afar doesn't", ArrivalBurst);
        r.Add("beacon markers: the comet runs from the character along the path, at an even pace, and only with motion on", CometRuns);
        r.Add("beacon markers: the comet follows the walk both ways on a Linear route, and starts on the leg", CometFollowsTheWalk);
        r.Add("beacon markers: every ring follows Nav Point Reach, a doorway's too", RingsFollowReach);
        r.Add("beacon markers: the distance in yards stands under the gem, gone on arrival", DistanceReadout);
        if (Environment.GetEnvironmentVariable("NAVART_DUMP") is { Length: > 0 } path)
            r.Add("beacon markers: sample walk recorded", () => Dump(path));
    }

    private static NavPoint Pt(double north, double east, T type = T.Point)
        => new() { Type = type, NS = NS0 + north / 240.0, EW = EW0 + east / 240.0 };

    private sealed class Rig
    {
        public readonly LegacyUiSettings S;
        public readonly NavMarkerRenderer R;
        public double Now = 100.0;
        public int LinearDir = 1;
        public float Px => FakeHost.PlayerPose.X;
        public float Py => FakeHost.PlayerPose.Y;

        public Rig(RT type, int active, params NavPoint[] pts) : this(false, type, active, pts) { }

        public Rig(bool mesh, RT type, int active, params NavPoint[] pts)
        {
            FakeHost.Reset();
            FakeHost.Nav3DMeshCalls = mesh;
            FakeHost.Nav3DCalls = true;
            FakeHost.SetNavPosition(NS0, EW0);
            var route = new NavRouteParser { RouteType = type };
            route.Points.AddRange(pts);
            S = new LegacyUiSettings { CurrentRoute = route, ActiveNavIndex = active, NavHeightOffset = 0f, NavSlopeSink = 0f };
            R = new NavMarkerRenderer(FakeHost.Create(), S) { Clock = () => Now, LinearDirection = () => LinearDir };
        }

        public Rig Submit()
        {
            FakeHost.Nav3DRings.Clear(); FakeHost.Nav3DLines.Clear(); FakeHost.Nav3DTriangles.Clear(); FakeHost.Nav3DMeshes.Clear();
            R.SubmitNav3D();
            return this;
        }
    }

    private static uint Rgb(uint c) => c & 0xFFFFFF;

    private static void DefaultAndClassic()
    {
        Check.Eq(new LegacyUiSettings().NavMarkerStyle, NavMarkerStyles.Beacon, "Beacon by default");
        Check.True(new LegacyUiSettings().NavMarkerMotion, "motion on by default");
        var rig = new Rig(RT.Once, 0, Pt(8, 0), Pt(20, 0), Pt(20, 12)).Submit();
        Check.Eq(FakeHost.Nav3DRings.Count, 0, "no engine rings");
        Check.True(FakeHost.Nav3DTriangles.Count > 200, "drawn as triangles");
        Check.Eq(FakeHost.Nav3DLines.Count, 2, "a line a leg");
        Check.True(FakeHost.Nav3DTriangles.Max(t => t.Y1) > 6f, "a beam at the active waypoint");

        rig.S.NavMarkerStyle = NavMarkerStyles.Classic;
        rig.S.NavRingStyle = 1;
        rig.Submit();
        Check.True(FakeHost.Nav3DRings.Count == 3 && FakeHost.Nav3DLines.Count == 2 && FakeHost.Nav3DTriangles.Count == 0, "Classic, Band: rings and lines only");
    }

    private static void Budget()
    {
        // 300 points 1.5 yd apart round a loop, an action at every third: far more than fits.
        var pts = new List<NavPoint>();
        for (int i = 0; i < 300; i++)
        {
            double a = i * Math.Tau / 300;
            pts.Add(Pt(70 * Math.Cos(a) - 60, 70 * Math.Sin(a)));
            if (i % 3 == 0) pts.Add(new NavPoint { Type = T.Pause, PauseTimeMs = 100 });
        }
        foreach (int active in new[] { 0, 1, 150, 399 })
        {
            var rig = new Rig(RT.Circular, active, pts.ToArray());
            if (pts[active].Type != T.Point) continue;
            rig.Submit();
            int tris = FakeHost.Nav3DTriangles.Count;
            Check.True(tris <= NavMarkerRenderer.BeaconTriangleBudget, $"active {active}: within the budget ({tris})");
        }
        var near = new Rig(RT.Circular, 0, pts.ToArray()).Submit();
        Check.True(FakeHost.Nav3DTriangles.Count > 1500, "and most of it is used");
        Check.True(FakeHost.Nav3DTriangles.Max(t => t.Y1) > 6f, "the active waypoint's beam is there on a crowded route");
        Check.True(FakeHost.Nav3DLines.Count <= 128, "at most one line a drawn waypoint");

        var rec = new Recorder();
        var art = new NavArt(rec, 100000, 0, 0, 12.3, motion: true);
        art.Beacon(new GroundSpot(0, 0, 10), 1.5f, 0.12f, 1f, NavArt.Active);
        Check.True(art.Used <= NavArt.BeaconTriangles && art.Used == rec.Tris.Count, $"the room kept for the beacon is enough ({art.Used} of {NavArt.BeaconTriangles})");
        var tight = new Recorder();
        var small = new NavArt(tight, 50, 0, 0, 0, true);
        small.Beacon(new GroundSpot(0, 0, 10), 1.5f, 0.12f, 1f, NavArt.Active);
        small.Landmark(new GroundSpot(0, 0, 10), 1.5f, 0.12f, NavIcon.Portal, 1f);
        small.Icons(new GroundSpot(0, 0, 10), 1f, new[] { NavIcon.Portal }, 1f);
        Check.True(tight.Tris.Count <= 50, "never past a small budget");
    }

    // The mean north position of the chevrons on a leg running north, for the clock now.
    private static List<float> ChevronTips(Rig rig, bool north)
    {
        // A chevron's triangles between the two rings, on the ground: its tip is its farthest corner the way it points.
        var z = new List<float>();
        foreach (var t in FakeHost.Nav3DTriangles)
        {
            float mid = (t.Z1 + t.Z2 + t.Z3) / 3f - rig.Py;
            if (mid < 6f || mid > 24f || Math.Max(t.Y1, Math.Max(t.Y2, t.Y3)) > 0.2f) continue;
            z.Add(mid);
        }
        return z;
    }

    private static void ChevronsFollowTheWalk()
    {
        foreach (int dir in new[] { 1, -1 })
        {
            var rig = new Rig(RT.Linear, dir > 0 ? 1 : 0, Pt(2, 0), Pt(28, 0)) { LinearDir = dir };
            rig.S.NavMarkerMotion = false;
            rig.Submit();
            // Off the centre line, a chevron's arm ends lie behind its tip (on the line).
            var tris = FakeHost.Nav3DTriangles.Where(t => t.Z1 - rig.Py > 6 && t.Z1 - rig.Py < 24 && t.Y1 < 0.2f).ToList();
            Check.True(tris.Count >= 8, $"chevrons on the leg ({tris.Count} triangles)");
            var corners = tris.SelectMany(t => new[] { (X: t.X1, Z: t.Z1), (X: t.X2, Z: t.Z2), (X: t.X3, Z: t.Z3) }).ToList();
            double onLine = corners.Where(c => Math.Abs(c.X - rig.Px) < 0.01).Average(c => Frac(c.Z - rig.Py));
            double arms = corners.Where(c => Math.Abs(c.X - rig.Px) > 0.3).Average(c => Frac(c.Z - rig.Py));
            Check.True(dir > 0 ? arms < onLine : arms > onLine, $"direction {dir}: the arms trail the tip ({arms:0.00} / {onLine:0.00})");
        }

        // Place within the spacing, centred so one chevron doesn't wrap.
        static double Frac(double z)
        {
            double s = NavArt.ChevronSpacing, f = (z - 2.0) % s;
            return f;
        }
    }

    private static void Motion()
    {
        var rig = new Rig(RT.Once, 1, Pt(2, 0), Pt(28, 0), Pt(40, 0)).Submit();
        var a = FakeHost.Nav3DTriangles.ToArray();
        rig.Now += 0.35;
        rig.Submit();
        Check.False(a.SequenceEqual(FakeHost.Nav3DTriangles), "a moment later it has moved");

        rig.S.NavMarkerMotion = false;
        rig.Submit();
        a = FakeHost.Nav3DTriangles.ToArray();
        rig.Now += 0.35;
        rig.Submit();
        Check.True(a.Length > 0 && a.SequenceEqual(FakeHost.Nav3DTriangles), "motion off: the same picture");
    }

    private static void Passed()
    {
        Check.True(NavMarkerRenderer.IsPassed(RT.Once, 1, 2, 1) && !NavMarkerRenderer.IsPassed(RT.Once, 2, 2, 1), "Once: before the active one");
        Check.True(NavMarkerRenderer.IsPassed(RT.Linear, 3, 2, -1) && !NavMarkerRenderer.IsPassed(RT.Linear, 1, 2, -1), "Linear coming back: the far end is behind");
        Check.False(NavMarkerRenderer.IsPassed(RT.Circular, 0, 2, 1), "Circular: it comes round again");

        NavPoint[] step = { Pt(-20, 0), Pt(0, 0), new() { Type = T.PortalNPC }, Pt(20, 0) };
        Check.Eq(NavMarkerRenderer.PointOf(step, 2), 1, "doing a step: still at the point it is done at");
        Check.Eq(NavMarkerRenderer.PointOf(step, 3), 3, "walking on: the next point");
        Check.Eq(NavMarkerRenderer.PointOf(step, 4), 4, "a finished route: all of it behind");

        new Rig(RT.Once, 2, Pt(-20, 0), Pt(-10, 0), Pt(10, 0), Pt(20, 0)).Submit();
        Check.True(FakeHost.Nav3DTriangles.Any(t => Rgb(t.Color) == NavArt.Passed), "grey behind");
        Check.Eq(FakeHost.Nav3DLines.Count(l => Rgb(l.Color) == NavArt.Passed), 1, "the leg done is grey");
        Check.Eq(FakeHost.Nav3DLines.Count(l => Rgb(l.Color) == NavArt.Active), 1, "the leg being walked is in the active colour");
        new Rig(RT.Circular, 2, Pt(-20, 0), Pt(-10, 0), Pt(10, 0), Pt(20, 0)).Submit();
        Check.False(FakeHost.Nav3DTriangles.Any(t => Rgb(t.Color) == NavArt.Passed), "no grey on a loop");
    }

    private static void Icons()
    {
        var pts = new List<NavPoint>
        {
            new() { Type = T.Recall, SpellId = 48 },                 // before any ground point: nowhere to show it
            Pt(5, 0),
            new() { Type = T.Npc, TargetName = "Town Crier" },
            new() { Type = T.Pause, PauseTimeMs = 500 },
            new() { Type = T.Pause, PauseTimeMs = 500 },
            Pt(10, 0, T.Checkpoint),
            new() { Type = T.PortalNPC, TargetName = "Gateway" },
            Pt(15, 0),
        };
        var once = NavMarkerRenderer.IconsOf(pts, RT.Once);
        Check.Eq(string.Join(",", once[1]!), "Npc,Pause", "steps on the point before them, one of a kind");
        Check.Eq(string.Join(",", once[5]!), "Checkpoint,Portal", "a checkpoint's own icon first");
        Check.Eq(string.Join(",", once[7]!), "Finish", "the last point of a Once route");
        Check.Null(once[0], "a recall with no point before it has none");
        Check.Null(NavMarkerRenderer.IconsOf(pts, RT.Circular)[7], "no finish on a loop");
    }

    private static void LineBridges()
    {
        int Lines(NavPoint step, double secondNorth)
        {
            new Rig(RT.Once, 0, Pt(5, 0), step, Pt(secondNorth, 0)).Submit();
            return FakeHost.Nav3DLines.Count;
        }
        Check.Eq(Lines(new() { Type = T.Pause }, 60), 1, "past a pause");
        Check.Eq(Lines(new() { Type = T.OpenVendor }, 60), 1, "past a vendor");
        Check.Eq(Lines(new() { Type = T.Chat, ChatCommand = "/wave" }, 20), 1, "past a chat step to a near point");
        Check.Eq(Lines(new() { Type = T.Chat, ChatCommand = "/ls" }, 60), 0, "not to a far one: it may be a recall");
        Check.Eq(Lines(new() { Type = T.PortalNPC }, 10), 0, "never past a portal");
        Check.Eq(Lines(new() { Type = T.Recall }, 10), 0, "never past a recall");
    }

    private static void RingFills()
    {
        var rig = new Rig(RT.Once, 0, Pt(41.5, 0), Pt(60, 0));
        rig.S.NavMarkerMotion = false;
        int Bright()
        {
            rig.Submit();
            return FakeHost.Nav3DTriangles.Count(t => Rgb(t.Color) == NavArt.Active && t.Color >> 24 == 255);
        }
        int start = Bright();
        FakeHost.SetNavPosition(NS0 + 20 / 240.0, EW0);
        int half = Bright();
        FakeHost.SetNavPosition(NS0 + 39 / 240.0, EW0);
        int near = Bright();
        Check.True(start < half && half < near, $"fuller the nearer you are ({start}, {half}, {near})");
    }

    private static void Slopes()
    {
        var hill = NavMarkerRenderer.SlopeOf((x, z, _) => 10f + 0.4f * x - 0.2f * z, 5, 11.4f, 3, 1.5f);
        Check.True(hill is { } h && Math.Abs(h.X - 0.4f) < 1e-3 && Math.Abs(h.Z + 0.2f) < 1e-3, "an even slope: its rise east and north");
        Check.True(NavMarkerRenderer.SlopeOf((x, _, _) => x > 5.5f ? 13f : 10f, 5, 10f, 3, 1.5f) == null, "a ledge under the ring: level");
        Check.True(NavMarkerRenderer.SlopeOf((_, _, _) => 7f, 5, 10f, 3, 1.5f) == null, "a building's floor over the terrain: level");
        Check.True(NavMarkerRenderer.SlopeOf((x, _, _) => x > 6f ? float.NaN : 10f, 5, 10f, 3, 1.5f) == null, "no floor on one side: level");

        var rec = new Recorder();
        new NavArt(rec, 10000, 0, 0, 0, false).Arc(new GroundSpot(5, 11.4f, 3, 0.4f, -0.2f), 1.5f, 0.12f, 0, 1, 16, NavArt.Route, 1f);
        Check.True(rec.Tris.All(t => Math.Abs(t[1] - (11.4f + 0.4f * (t[0] - 5) - 0.2f * (t[2] - 3))) < 1e-3), "the ring's corners lie on it");
    }

    private static void Windings()
    {
        var rec = new Recorder();
        new NavArt(rec, 10000, 0, 0, 0, false).Arc(new GroundSpot(5, 0, 3), 1.5f, 0.12f, 0, 1, 16, NavArt.Route, 0.75f);
        int up = rec.Tris.Count(t => (t[5] - t[2]) * (t[6] - t[0]) - (t[3] - t[0]) * (t[8] - t[2]) > 0);
        Check.Eq(up * 2, rec.Tris.Count, "as many facing up as down");
        Check.True(rec.Colors.All(c => c >> 24 == 128), "0.75 as two layers of 0.5");
    }

    private static void Settings()
    {
        var s = new LegacyUiSettings { NavMarkerStyle = NavMarkerStyles.Classic, NavMarkerMotion = false };
        var ctx = RynthAiJsonContext.Default;
        var back = System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(s, ctx.LegacyUiSettings), ctx.LegacyUiSettings)!;
        Check.True(back.NavMarkerStyle == NavMarkerStyles.Classic && !back.NavMarkerMotion, "saved per character");
        var old = System.Text.Json.JsonSerializer.Deserialize("{\"NavRingThickness\":6}", ctx.SettingsBridgePayload)!;
        Check.True(old.NavMarkerStyle == null && old.NavMarkerMotion == null, "an older engine's payload leaves both alone");
        var nulls = System.Text.Json.JsonSerializer.Deserialize("{\"NavMarkerStyle\":null,\"NavMarkerMotion\":null}", ctx.SettingsBridgePayload)!;
        Check.True(nulls.NavMarkerStyle == null && nulls.NavMarkerMotion == null, "so do nulls");
        Check.Eq(NavMarkerStyles.Clamp(9), NavMarkerStyles.Beacon, "a bad style reads as Beacon");
    }

    private static int MeshTris() => FakeHost.Nav3DMeshes.Sum(m => m.Corners.Length / 3);

    private static void MeshPath()
    {
        var rig = new Rig(true, RT.Once, 0, Pt(8, 0), Pt(20, 0), new() { Type = T.PortalNPC, TargetName = "Gateway" }, Pt(20, 12));
        rig.S.NavLabelMode = 2;
        rig.Submit();
        Check.True(FakeHost.Nav3DTriangles.Count == 0 && FakeHost.Nav3DLines.Count == 0 && FakeHost.Nav3DRings.Count == 0, "nothing through the old calls");
        var all = FakeHost.Nav3DMeshes;
        Check.True(all.All(m => m.Corners.Length % 3 == 0 && m.Corners.Length > 0 && m.Flags <= NavArt.Glow), "whole triangles; none drawn through walls or monsters");
        foreach (uint flags in new uint[] { 0, NavArt.Glow })
            Check.True(all.Any(m => m.Flags == flags), $"flags {flags} used");
        Check.True(all.Zip(all.Skip(1)).All(p => p.First.Flags != p.Second.Flags), "neighbours drawn alike go together");
        Check.True(all.SelectMany(m => m.Corners).All(v => float.IsFinite(v.X + v.Y + v.Z + v.Right + v.Up)), "no bad numbers");
        Check.True(all.SelectMany(m => m.Corners).Any(v => v.Argb >> 24 == 0), "edges fade out");
        rig.S.NavMarkerStyle = NavMarkerStyles.Classic;
        rig.Submit();
        Check.Eq(FakeHost.Nav3DMeshes.Count, 0, "Classic doesn't use it");
    }

    private static void MeshLimit()
    {
        var pts = new List<NavPoint>();
        for (int i = 0; i < 300; i++)
        {
            double a = i * Math.Tau / 300;
            pts.Add(Pt(70 * Math.Cos(a) - 60, 70 * Math.Sin(a)));
            if (i % 3 == 0) pts.Add(new NavPoint { Type = T.Pause, PauseTimeMs = 100 });
        }
        new Rig(true, RT.Circular, 0, pts.ToArray()).Submit();
        Check.True(MeshTris() <= NavArt.MeshTriangles, $"within the limit ({MeshTris()} of {NavArt.MeshTriangles})");
        Check.True(FakeHost.Nav3DMeshes.Any(m => m.Corners.Any(v => v.Y > 6f)), "the beacon is there");

        var rec = new MeshRecorder();
        var art = new NavArt(rec, 0, 0, 0, 12.3, motion: true);
        art.Beacon(new GroundSpot(0, 0, 10), 1.5f, 0.12f, 1f, NavArt.Active);
        art.Flush();
        Check.True(art.Used <= NavArt.MeshBeaconTriangles && art.Used * 3 == rec.Corners, $"the room kept for the beacon is enough ({art.Used} of {NavArt.MeshBeaconTriangles})");
    }

    private static void ArrivalBurst()
    {
        var rig = new Rig(true, RT.Once, 0, Pt(1, 0), Pt(30, 0), Pt(60, 0));
        int High() => FakeHost.Nav3DMeshes.Where(m => m.Flags == NavArt.Glow).SelectMany(m => m.Corners)
                              .Count(v => v.Right != 0 && Math.Abs(v.Z - rig.Py - 1) < 5 && Math.Abs(v.X - rig.Px) < 5);
        rig.S.NavLabelMode = 0;
        rig.Submit();
        rig.S.ActiveNavIndex = 1;
        rig.Now += 0.1; rig.Submit();
        rig.Now += 0.3; rig.Submit();
        int during = High();
        rig.Now = 101.7; rig.Submit();   // the comet rests from 101.6 to 102.3
        int after = High();
        Check.True(during > after + 500, $"sparks, then gone ({during}, {after})");
        rig.S.ActiveNavIndex = 2;   // point 1 is 30 yd away: skipped, not reached
        rig.Submit(); rig.Now += 0.3; rig.Submit();
        Check.Eq(High(), after, "none for a skipped one");
    }

    // The comet's head: the one small, fully white light.
    private static (float X, float Z)? Head()
    {
        foreach (var (flags, corners) in FakeHost.Nav3DMeshes)
            if (flags == NavArt.Glow)
                foreach (var v in corners)
                    if (Rgb(v.Argb) == 0xFFFFFF && v.Argb >> 24 > 200 && v.Right == 0 && v.Up == 0) return (v.X, v.Z);
        return null;
    }

    private static void CometRuns()
    {
        var rig = new Rig(true, RT.Once, 0, Pt(20, 0), Pt(20, 60));
        var seen = new List<float>();   // metres of path from the character
        for (int i = 0; i < 60; i++)
        {
            rig.Now = 1000 + i * 0.05;
            rig.Submit();
            if (Head() is not { } h) continue;
            float n = h.Z - rig.Py, e = h.X - rig.Px;
            Check.True(Math.Abs(e) < 0.05f && n <= 20.05f || Math.Abs(n - 20) < 0.05f && e >= 0, $"on the path ({n:F2}, {e:F2})");
            seen.Add(n + e);
        }
        Check.True(seen.Count > 15 && seen.Max() > 25f && seen.Max() <= NavArt.CometRange, $"past the first waypoint, within its range ({seen.Count}, {seen.Max():F1})");
        int on = seen.Zip(seen.Skip(1)).Count(p => Math.Abs(p.Second - p.First - 1f) < 0.05f);
        Check.True(on >= seen.Count - 2, $"a metre further every 0.05 s ({on} of {seen.Count - 1})");
        rig.S.NavMarkerMotion = false;
        for (int i = 0; i < 60; i++) { rig.Now = 1000 + i * 0.05; rig.Submit(); Check.True(Head() == null, "still: none"); }

        var rec = new MeshRecorder();
        var art = new NavArt(rec, 0, 0, 0, 1.0, true);
        art.Comet(new() { (0, 0, 0), (0, 0, 50) }, NavArt.Active);
        art.Flush();
        Check.True(art.Used > 300 && art.Used <= NavArt.CometTriangles, $"the room it asks for is enough ({art.Used} of {NavArt.CometTriangles})");
        int before = art.Used;
        art.Comet(new() { (0, 0, 0), (0, 0, 1) }, NavArt.Active);
        art.Comet(new(), NavArt.Active);
        Check.Eq(art.Used, before, "none on a step's length or no path");
    }

    private static void CometFollowsTheWalk()
    {
        // Three points north; the character is a yard beside the middle leg.
        foreach (int way in new[] { 1, -1 })
        {
            var rig = new Rig(true, RT.Linear, way > 0 ? 1 : 0, Pt(-15, 1), Pt(15, 1), Pt(30, 1)) { LinearDir = way };
            var seen = new List<float>();
            for (int i = 0; i < 60; i++)
            {
                rig.Now = 1000 + i * 0.05;
                rig.Submit();
                if (Head() is { } h) { Check.True(Math.Abs(h.X - rig.Px - 1) < 0.05f, "on the leg, not cutting across"); seen.Add(h.Z - rig.Py); }
            }
            Check.True(seen.Count > 5 && seen.All(z => z * way > 0), $"way {way}: ahead only ({seen.Count})");
        }

        var leg = new List<(float X, float Y, float Z)> { (0, 0, 0), (0, 2, 10), (10, 4, 10) };
        Check.True(!NavArt.StartAt(leg, 30, 40, 4) && leg.Count == 3, "too far off: left alone");
        Check.True(NavArt.StartAt(leg, 5, 11, 4) && leg.Count == 2 && leg[0] == (5f, 3f, 10f), "cut to what is ahead, at the leg's height");
    }

    private static void RingsFollowReach()
    {
        foreach (bool doorway in new[] { false, true })
            foreach (int active in new[] { 0, 1 })
            {
                var pts = new[] { Pt(12, 0), Pt(40, 0) };
                pts[0].Doorway = doorway;
                var rig = new Rig(true, RT.Circular, active, pts);
                rig.S.NavMarkerMotion = false;
                // The widest solid, blue ground corner round the first point.
                float Widest(float reach)
                {
                    rig.S.FollowNavMin = reach;
                    rig.Submit();
                    return FakeHost.Nav3DMeshes.Where(m => m.Flags == 0).SelectMany(m => m.Corners)
                        .Where(v => v.Right == 0 && v.Up == 0 && v.Y < 0.5f && v.Argb >> 24 > 90 && (v.Argb & 0xFF) > 0xF0 && v.X - rig.Px < -0.8f && Math.Abs(v.Z - rig.Py - 12) < 0.3f)
                        .Select(v => MathF.Sqrt((v.X - rig.Px) * (v.X - rig.Px) + (v.Z - rig.Py - 12) * (v.Z - rig.Py - 12)))
                        .Where(d => d < 8).DefaultIfEmpty(0).Max();
                }
                float small = Widest(1.5f), big = Widest(4f);
                Check.True(Math.Abs(small - 1.5f) < 0.45f && Math.Abs(big - 4f) < 0.45f, $"doorway {doorway}, active {active}: {small:F2} at 1.5, {big:F2} at 4");
            }
    }

    private static void DistanceReadout()
    {
        int White(double yards)
        {
            var rec = new MeshRecorder();
            var art = new NavArt(rec, 0, 0, 0, 0, false);
            art.Readout(new GroundSpot(0, 0, 10), (float)yards, NavArt.Active);
            art.Flush();
            return rec.Corners;
        }
        Check.True(White(12) > 0 && White(128) > White(12), "drawn, a digit more for a digit more");
        var far = new Rig(true, RT.Once, 0, Pt(20, 0)).Submit();
        int withText = MeshTris();
        FakeHost.SetNavPosition(NS0 + 19.5 / 240.0, EW0);
        far.Submit();
        Check.True(withText > 0 && MeshTris() > 0, "drawn at both distances");
    }

    private sealed class MeshRecorder : INavMeshSink
    {
        public int Corners;
        public bool HasMesh => true;
        public void Mesh(ReadOnlySpan<NavCorner> corners, uint flags) => Corners += corners.Length;
        public void Line(float x1, float y1, float z1, float x2, float y2, float z2, float t, uint c) { }
        public void Triangle(float x1, float y1, float z1, float x2, float y2, float z2, float x3, float y3, float z3, uint c) { }
    }

    private sealed class Recorder : INav3DSink
    {
        public readonly List<float[]> Tris = new();
        public readonly List<uint> Colors = new();
        public void Line(float x1, float y1, float z1, float x2, float y2, float z2, float t, uint c) { }
        public void Triangle(float x1, float y1, float z1, float x2, float y2, float z2, float x3, float y3, float z3, uint c)
        {
            Tris.Add(new[] { x1, y1, z1, x2, y2, z2, x3, y3, z3 });
            Colors.Add(c);
        }
    }

    // ── The sample walk ─────────────────────────────────────────────────

    // Little-endian: int frames, float fps; per frame: 3 float character (east, height, north from the start), then for
    // Beacon and Classic each: int triangles, int lines, int rings, and per item its corners as int16 centimetres from
    // the start, then its colour (a line also its thickness, a ring its radius, in centimetres).
    private static void Dump(string path)
    {
        const int Fps = 12;
        const double Speed = 4.5;
        NavPoint[] pts =
        {
            Pt(0, 0), Pt(11, 3),
            new() { Type = T.Npc, TargetName = "Town Crier" }, new() { Type = T.Pause, PauseTimeMs = 1000 },
            Pt(20, 12), new() { Type = T.Chat, ChatCommand = "/say hail" }, Pt(26, 14),
            Pt(33, 14, T.Checkpoint), Pt(43, 5, T.Jump), Pt(56, 2), new() { Type = T.OpenVendor, TargetName = "Shopkeeper" },
            Pt(66, 12), Pt(64, 27), Pt(50, 34), new() { Type = T.PortalNPC, TargetName = "Gateway" },
        };
        pts[8].JumpHeading = 345; pts[8].JumpMs = 700;
        pts[9].Doorway = true;
        var walk = new List<(double N, double E, int Active)>();
        double n = -6, e = -2, wait = 0;
        int active = 0;
        while (active < pts.Length && walk.Count < Fps * 30)
        {
            if (pts[active].Type is not (T.Point or T.Checkpoint or T.Jump)) { wait += 1.0 / Fps; if (wait > (pts[active].Type == T.PortalNPC ? 3.0 : 0.5)) { wait = 0; if (++active == pts.Length) break; } walk.Add((n, e, active)); continue; }
            double dn = (pts[active].NS - NS0) * 240 - n, de = (pts[active].EW - EW0) * 240 - e, d = Math.Sqrt(dn * dn + de * de);
            if (d < 0.5) { active++; continue; }
            double step = Math.Min(d, Speed / Fps);
            n += dn / d * step; e += de / d * step;
            walk.Add((n, e, active));
        }
        var rig = new Rig(true, RT.Once, 0, pts);
        rig.S.NavHeightOffset = 0.05f;
        float ox = 0f, oz = 0f;   // the start, in the frame of the landblock the character is in
        const uint Gateway = 0x70001234;
        FakeHost.Positions[Gateway] = (FakeHost.NavCell(NS0 + 42 / 240.0, EW0 + 39 / 240.0, out float gx, out float gy), gx, gy, 0f);
        using var w = new BinaryWriter(File.Create(path));
        w.Write(walk.Count); w.Write((float)Fps);
        void P(float x, float y, float z) { w.Write((short)Math.Round((x - ox) * 100)); w.Write((short)Math.Round(y * 100)); w.Write((short)Math.Round((z - oz) * 100)); }
        int most = 0;
        for (int f = 0; f < walk.Count; f++)
        {
            FakeHost.SetNavPosition(NS0 + walk[f].N / 240.0, EW0 + walk[f].E / 240.0);
            ox = rig.Px - (float)walk[f].E; oz = rig.Py - (float)walk[f].N;
            rig.S.ActiveNavIndex = walk[f].Active;
            rig.S.ActivePortalObjId = pts[Math.Min(walk[f].Active, pts.Length - 1)].Type == T.PortalNPC ? Gateway : 0;
            rig.Now = 100 + f / (double)Fps;
            w.Write((float)walk[f].E); w.Write(0f); w.Write((float)walk[f].N);
            foreach (int style in new[] { NavMarkerStyles.Beacon, NavMarkerStyles.Classic })
            {
                rig.S.NavMarkerStyle = style;
                rig.S.NavRingStyle = 1;
                rig.Submit();
                most = Math.Max(most, MeshTris());
                if (style == NavMarkerStyles.Beacon)
                {
                    // int batches; each: int flags, int corners, then per corner position and right/up (float) and colour
                    w.Write(FakeHost.Nav3DMeshes.Count);
                    foreach (var (flags, corners) in FakeHost.Nav3DMeshes)
                    {
                        w.Write(flags); w.Write(corners.Length);
                        foreach (var v in corners) { P(v.X, v.Y, v.Z); w.Write((short)Math.Round(v.Right * 100)); w.Write((short)Math.Round(v.Up * 100)); w.Write(v.Argb); }
                    }
                    continue;
                }
                var tris = FakeHost.Nav3DTriangles;
                w.Write(tris.Count); w.Write(FakeHost.Nav3DLines.Count); w.Write(FakeHost.Nav3DRings.Count);
                foreach (var t in tris) { P(t.X1, t.Y1, t.Z1); P(t.X2, t.Y2, t.Z2); P(t.X3, t.Y3, t.Z3); w.Write(t.Color); }
                foreach (var l in FakeHost.Nav3DLines) { P(l.X1, l.Y1, l.Z1); P(l.X2, l.Y2, l.Z2); w.Write((short)Math.Round(l.Thick * 1000)); w.Write(l.Color); }
                foreach (var g in FakeHost.Nav3DRings) { P(g.X, g.Y, g.Z); w.Write((short)Math.Round(g.Radius * 100)); w.Write(g.Color); }
            }
        }
        Console.WriteLine($"  recorded {walk.Count} frames, at most {most} triangles");
        Check.True(most > 0, "recorded");
    }
}
