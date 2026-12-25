using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.Editors;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiTests.Harness;
using NavPoint = RynthCore.Plugin.RynthAi.LegacyUi.NavPoint;
using T = RynthCore.Plugin.RynthAi.LegacyUi.NavPointType;

namespace RynthCore.RynthAiHostTests.Tests;

// 2026-12-21, from an outside patch series: the Nav panel and the World Map's Edit route share one selected step,
// kept by RynthAi. Points clicked on the map go after the step selected in the panel and in the order clicked, and
// a pause goes where the last one is. Its map cases are kept; the rest drives the real panel (NavFace) against the
// real command handling: several selected steps stay selected, and steps added above a step stay in order.
internal static class SharedNavSelectionTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("shared nav selection: map points and a pause go after the step selected in the panel, in order", MapAdds);
        r.Add("shared nav selection: steps added above a step stay in order; End adds at the end", AboveAndEnd);
        r.Add("shared nav selection: it stays with its step, and goes with it or with the route", Identity);
        r.Add("shared nav selection: a pause is drawn at the step it follows", PauseAnchors);
        r.Add("shared nav selection: the panel takes a step clicked on the map; the map learns only of the panel's picks", PanelAndMap);
        r.Add("shared nav selection: several selected steps stay selected through polls, moves and copies", KeepsSeveral);
        r.Add("shared nav selection: an old poll doesn't undo a pick; an older RynthAi leaves the panel alone", StalePolls);
        r.Add("shared nav selection: other panels' adds and numbers are left alone", OthersUnchanged);
    }

    private static NavPoint P(double ns, double ew = 1, T type = T.Point) => new() { Type = type, NS = ns, EW = ew, Z = -0.1 };

    /// <summary>The plugin's side: a dashboard with a route, no game client.</summary>
    private sealed class Rig : IEditorBackend
    {
        public readonly LegacyUiSettings S = new();
        public readonly LegacyDashboardRenderer Dash;
        public List<NavPoint> Pts => S.CurrentRoute.Points;

        public Rig(int points)
        {
            S.CurrentRoute = new NavRouteParser { RouteType = NavRouteType.Circular };
            for (int i = 0; i < points; i++) Pts.Add(P(i / 100.0));
            Dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
            var ui = RuntimeHelpers.GetUninitializedObject(typeof(LegacyNavigationUi));
            typeof(LegacyNavigationUi).GetField("_settings", Any)!.SetValue(ui, S);
            void Set(string f, object v) => typeof(LegacyDashboardRenderer).GetField(f, Any)!.SetValue(Dash, v);
            Set("_settings", S); Set("_navigationUi", ui); Set("_navFiles", new List<string>());
            Set("_navEditStatus", string.Empty); Set("_profileLoaded", true); Set("_editLastIndex", -1);   // field initializers don't run
        }

        /// <summary>As RynthPluginSendNavCommand sorts them.</summary>
        public void Send(NavCommand cmd)
        {
            if (NavMapEdit.Handles(cmd.Cmd)) Dash.HandleMapNavCommand(cmd);
            else Dash.HandleNavCommand(JsonSerializer.Serialize(cmd, RynthAiJsonContext.Default.NavCommand));
        }

        public void MapClick(double ns, double z = 0.1) => Send(new NavCommand { Cmd = "addPointAt", NS = ns, EW = 1, Z = z, UseEditSelection = true });
        public void MapPick(int index) => Send(new NavCommand { Cmd = "selectEditPoint", Index = index, AddMode = 2 });
        public NavPayload Payload() => JsonSerializer.Deserialize(Dash.BuildNavJson(), NavJsonContext.Default.NavPayload)!;

        public string? MetaJson() => null;
        public void MetaCommand(string json) { }
        public int LootRevision() => 0;
        public string? LootStateJson() => null;
        public string? LootRuleJson(int index) => null;
        public string? LootVocabJson() => null;
        public void LootCommand(string json) { }
        public void LootWhy() { }
        public string? NavJson() => Dash.BuildNavJson();
        public void NavCommand(string json) => Send(JsonSerializer.Deserialize(json, RynthAiJsonContext.Default.NavCommand)!);
        public string? SettingsJson() => null;
        public void SettingsChanged(string json) { }
        public void RemoteCommand(string action, string value) { }
    }

    /// <summary>The real Nav panel on a rig: its private selection methods, and its poll.</summary>
    private sealed class Panel : IDisposable
    {
        private readonly NavFace _face = new();
        private readonly PropertyInfo _backend = typeof(EditorHost).GetProperty("Backend", Any)!;
        private readonly object? _before;

        public Panel(Rig rig)
        {
            _before = _backend.GetValue(null);
            _backend.SetValue(null, rig);
            UiSources.EnsureRegistered();
            UiSources.Nav.Subscribe();
            UiSources.Nav.RequestRefresh();
            Poll();
        }

        /// <summary>The hub runs the commands and polls; the panel reads the snapshot.</summary>
        public void Poll()
        {
            UiSources.Nav.RequestRefresh();
            UiDataHub.Step();
            Read();
        }

        public void Read() => Call("TakeSnapshot");
        public void Call(string method, params object[] args) => typeof(NavFace).GetMethod(method, Any)!.Invoke(_face, args);
        private object Get(string field) => typeof(NavFace).GetField(field, Any)!.GetValue(_face)!;
        public int Selected => (int)Get("_selected");
        public string Place => Get("_place").ToString()!;
        public int[] Multi => ((HashSet<int>)Get("_multi")).OrderBy(i => i).ToArray();
        public NavPayload Data { get => (NavPayload)Get("_data"); set => typeof(NavFace).GetField("_data", Any)!.SetValue(_face, value); }

        /// <summary>What a click on a row does without keys, or a Shift / Ctrl one: the rows, then the pick.</summary>
        public void Pick(int focus, params int[] rows)
        {
            Call("SelectOnly", focus);
            var multi = (HashSet<int>)Get("_multi");
            foreach (int i in rows) multi.Add(i);
            typeof(NavFace).GetField("_place", Any)!.SetValue(_face, Enum.Parse(typeof(NavFace).GetNestedType("Place", Any)!, "After"));
            Call("Pick");
        }

        public void Dispose()
        {
            UiDataHub.Step();
            UiSources.Nav.Unsubscribe();
            _backend.SetValue(null, _before);
        }
    }

    private static string Order(Rig rig) => string.Join(" ", rig.Pts.Select(p => (p.Type == T.Pause ? "pause" : "") + p.NS.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)));

    private static void MapAdds()
    {
        var rig = new Rig(35);
        var after = rig.Pts[32];
        rig.Send(new NavCommand { Cmd = "selectEditPoint", Index = 31, AddMode = 2, Pick = 7 });
        rig.MapClick(1.2);
        rig.MapClick(1.3, z: 0.2);
        Check.Eq(rig.Pts[32].NS, 1.2, "the first map click goes after 31");
        Check.Eq(rig.Pts[33].NS, 1.3, "the second after the first");
        rig.Send(new NavCommand { Cmd = "addPause", Seconds = 10, UseEditSelection = true, AddMode = 2, InsertAt = 31 });
        Check.Eq(rig.Pts[34].Type, T.Pause, "a pause after the last point, whatever number the panel still had");
        Check.True(rig.Pts[34].NS == 1.3 && rig.Pts[34].Z == 0.2 && rig.Pts[34].PauseTimeMs == 10000, "drawn at that point");
        Check.True(ReferenceEquals(rig.Pts[35], after), "the rest of the route follows");
        var p = rig.Payload();
        Check.True(p.EditSelectedIndex == 34 && p.EditAddMode == 2 && p.EditPick == 7, "the panels are told: the pause is selected");
    }

    private static void AboveAndEnd()
    {
        var rig = new Rig(3);
        rig.Send(new NavCommand { Cmd = "selectEditPoint", Index = 1, AddMode = 1, Pick = 1 });
        rig.MapClick(2);
        rig.MapClick(3);
        Check.Eq(Order(rig), "0 2 3 0.01 0.02", "above: in the order they were added, the same step still selected");
        Check.Eq(rig.Payload().EditSelectedIndex, 3, "it moved down two");
        rig.Send(new NavCommand { Cmd = "selectEditPoint", Index = 3, AddMode = 0, Pick = 2 });
        rig.MapClick(4);
        Check.Eq(Order(rig), "0 2 3 0.01 0.02 4", "At the end: at the end though a step is selected");
        Check.Eq(rig.Payload().EditSelectedIndex, 3, "and it stays selected");
        rig.MapPick(-1);
        rig.MapClick(5);
        Check.Eq(rig.Pts[^1].NS, 5.0, "nothing selected: at the end");
        Check.Eq(rig.Payload().EditSelectedIndex, -1, "and nothing gets selected");
    }

    private static void Identity()
    {
        var rig = new Rig(6);
        var step = rig.Pts[3];
        rig.MapPick(3);
        long v = rig.Payload().EditSelectionVersion;
        Check.Eq(rig.Payload().EditSelectionVersion, v, "a poll changes nothing");
        rig.Pts.Insert(0, P(9));
        var p = rig.Payload();
        Check.True(p.EditSelectedIndex == 4 && p.EditSelectionVersion > v, "a step before it: its number and the version go up");
        rig.Send(new NavCommand { Cmd = "reverseRoute" });
        Check.True(ReferenceEquals(rig.Pts[rig.Payload().EditSelectedIndex], step), "reversed: still the same step");
        rig.Send(new NavCommand { Cmd = "deletePoint", Index = rig.Payload().EditSelectedIndex });
        Check.Eq(rig.Payload().EditSelectedIndex, -1, "deleted: nothing selected");
        rig.MapClick(5);
        Check.Eq(rig.Pts[^1].NS, 5.0, "so new points go at the end");
        rig.MapPick(1);
        rig.S.CurrentRoute = new NavRouteParser();
        rig.MapClick(6);
        rig.MapClick(7);
        Check.Eq(Order(rig), "6 7", "another route: nothing selected in it");
    }

    private static void PauseAnchors()
    {
        NavPoint first = P(1), chat = P(0, 0, T.Chat), last = P(2, 2);
        NavPoint[] pts = { first, chat, last };
        Check.True(ReferenceEquals(NavMapEdit.PauseAnchor(pts, 2, 0), first), "after a step: there");
        Check.True(ReferenceEquals(NavMapEdit.PauseAnchor(pts, 1, 2), last), "before a step: there");
        Check.True(ReferenceEquals(NavMapEdit.PauseAnchor(pts, 0, 0), last), "at the end: at the last step");
        Check.True(ReferenceEquals(NavMapEdit.PauseAnchor(pts, 2, 1), first), "after a step with no place on the map: at the one before it");
        Check.Null(NavMapEdit.PauseAnchor(Array.Empty<NavPoint>(), 0, -1), "an empty route: where the player stands");
    }

    private static void PanelAndMap()
    {
        var rig = new Rig(10);
        using var panel = new Panel(rig);
        Check.Eq(panel.Selected, -1, "nothing selected at first");
        panel.Pick(4);
        panel.Poll();
        long pick = rig.Payload().EditPick;
        Check.True(rig.Payload().EditSelectedIndex == 4 && pick != 0, "the panel's pick reaches the map, with a number");
        rig.MapClick(1);
        rig.MapClick(2);
        panel.Poll();
        Check.True(panel.Selected == 6 && panel.Multi.SequenceEqual(new[] { 6 }), "two map clicks later the panel shows the second");
        rig.MapPick(2);
        panel.Poll();
        Check.True(panel.Selected == 2 && panel.Place == "After", "a step clicked on the map is selected in the panel");
        Check.Eq(rig.Payload().EditPick, pick, "the pick's number is the panel's only: the map doesn't move for its own");
        rig.MapPick(-1);
        panel.Poll();
        Check.True(panel.Selected == -1 && panel.Multi.Length == 0, "let go on the map: let go in the panel");
        panel.Pick(5);
        panel.Call("ClearSelection");
        panel.Poll();
        Check.Eq(rig.Payload().EditSelectedIndex, -1, "and the other way round");
    }

    private static void KeepsSeveral()
    {
        var rig = new Rig(10);
        using var panel = new Panel(rig);
        panel.Pick(5, 3, 4);
        panel.Poll();
        Check.True(panel.Multi.SequenceEqual(new[] { 3, 4, 5 }), "three rows stay selected after the poll");
        Check.Eq(rig.Payload().EditAddMode, 0, "with several selected new steps go at the end, as the panel says");
        var moved = rig.Pts.Skip(3).Take(3).ToArray();
        panel.Call("MoveSelected", 1);
        panel.Poll();
        Check.True(panel.Multi.SequenceEqual(new[] { 4, 5, 6 }) && panel.Selected == 6, "moved down one: all three still selected");
        Check.True(rig.Pts.Skip(4).Take(3).SequenceEqual(moved), "and moved in the route");
        panel.Call("MoveSelected", -1);
        panel.Call("MoveSelected", -1);
        panel.Poll();
        Check.True(panel.Multi.SequenceEqual(new[] { 2, 3, 4 }), "moved up two");
        rig.MapClick(9);
        panel.Poll();
        Check.True(rig.Pts[^1].NS == 9 && panel.Multi.Length == 3, "a map click adds at the end and leaves them selected");
        panel.Call("DuplicateSelected");
        panel.Poll();
        Check.True(panel.Multi.SequenceEqual(new[] { 3, 5, 7 }), "copies: the three copies are selected");
        Check.Eq(rig.Payload().EditSelectedIndex, 3, "the first of them on the map");
        rig.MapPick(3);
        panel.Poll();
        Check.True(panel.Multi.SequenceEqual(new[] { 3 }), "clicked on the map: that one alone");
        panel.Call("DeleteSelected");
        panel.Poll();
        Check.True(panel.Selected == -1 && rig.Payload().EditSelectedIndex == -1, "deleted: nothing selected, in both");
    }

    private static void StalePolls()
    {
        var rig = new Rig(10);
        using var panel = new Panel(rig);
        panel.Pick(2);
        panel.Poll();
        // The map moves the selection, the poll arrives, and by then the player has clicked another row.
        rig.MapPick(7);
        var old = rig.Payload();
        panel.Pick(4);
        panel.Data = old;
        panel.Call("TakeSharedSelection", 10);
        Check.Eq(panel.Selected, 4, "a poll from before the click doesn't undo it");
        panel.Poll();
        Check.True(panel.Selected == 4 && rig.Payload().EditSelectedIndex == 4, "and the click wins in both");

        var before = new NavPayload();
        Check.True(before.EditSelectionVersion == 0 && before.EditSelectedIndex == -1, "an older RynthAi's JSON has none of it");
        panel.Data = before;
        panel.Call("TakeSharedSelection", 10);
        Check.Eq(panel.Selected, 4, "the panel keeps its own selection then");
    }

    private static void OthersUnchanged()
    {
        var rig = new Rig(5);
        rig.Send(new NavCommand { Cmd = "addPointAt", NS = 7, EW = 1, UseEditSelection = true, AddMode = 2, InsertAt = 1 });
        Check.Eq(rig.Pts[2].NS, 7.0, "before anything was ever selected the command's own place counts (RynthAi just reloaded)");
        rig.MapPick(0);
        rig.Send(new NavCommand { Cmd = "addPointAt", NS = 8, EW = 1, AddMode = 2, InsertAt = 4 });
        Check.True(rig.Pts[5].NS == 8 && rig.Payload().EditSelectedIndex == 0, "the Dungeon Map's add goes by its own selection");
        rig.Send(new NavCommand { Cmd = "addPointAt", NS = 9, EW = 1, AddMode = 0, InsertAt = -1 });
        Check.True(rig.Pts[^1].NS == 9 && rig.Payload().EditSelectedIndex == 0, "an older map's add goes at the end");
    }
}
