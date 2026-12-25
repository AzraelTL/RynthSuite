// ============================================================================
//  RynthAi - Editors/NavData.cs (from RynthCore's Engine/UI/Data/NavData.cs, 2026-12-10)
//  RynthAi's nav route (active nav, status, route type, waypoints, nav files)
//  for both Nav faces.
//
//  Read and sent in process (EditorBackend: what RynthPluginGetNavJson and
//  RynthPluginSendNavCommand call), with the engine's JSON, so the moved code
//  stays as it was. The hub polls it (NavSource, 1 s); commands are posted to
//  the hub and applied on RynthAi's tick, on the spot, so the next poll
//  (requested right after) shows the result.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RynthCore.Plugin.RynthAi.Editors;

internal sealed class NavPoint
{
    public int Idx { get; set; }
    public string Type { get; set; } = string.Empty;
    public string Desc { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;   // Chat points: the command (editable)
    public double NS { get; set; }
    public double EW { get; set; }
    public double Z { get; set; }
    // RynthAi 2026-11-29 (the Nav panel's step rows and Jump editor); older plugins omit them.
    public string Name { get; set; } = string.Empty;    // Portal / Vendor / NPC: the object; Recall: the spell
    public double Seconds { get; set; }                 // Pause
    public double Heading { get; set; }                 // Jump: facing, degrees (0 north)
    public double Ms { get; set; }                      // Jump: hold 0-1000 (the power)
    public bool Shift { get; set; }                     // Jump: a walking jump
}

/// <summary>A player near the character (the Follow tab's list).</summary>
internal sealed class NavNearby
{
    public string Name { get; set; } = string.Empty;
    public double Dist { get; set; }
    public string Tag { get; set; } = string.Empty;
}

internal sealed class NavPayload
{
    // The step new points go by, shared by the Nav panel and the World Map (RynthAi keeps it: it follows the step
    // when others are added, moved or deleted). Version 0: an older RynthAi, or nothing selected yet.
    public int EditSelectedIndex { get; set; } = -1;
    public int EditAddMode { get; set; }               // 0 = the end, 1 = before it, 2 = after it
    public long EditSelectionVersion { get; set; }
    public long EditPick { get; set; }                 // the last selectEditPoint's Pick
    public string ActiveNavName { get; set; } = string.Empty;
    public string NavStatusLine { get; set; } = string.Empty;
    public bool NavIsStuck { get; set; }
    public bool MacroRunning { get; set; }
    public bool NavigationEnabled { get; set; }
    public int RouteType { get; set; }
    public int ActiveNavIndex { get; set; }
    public List<string> NavFiles { get; set; } = new();
    public List<NavPoint> Points { get; set; } = new();
    /// <summary>RynthAi records (and draws) the walked breadcrumb trail. Older plugins omit it (false).</summary>
    public bool TrackBreadcrumbs { get; set; }
    /// <summary>RynthAi draws the route overlay (rings / lines, waypoint labels, guide line).</summary>
    public bool ShowRouteOverlay { get; set; }
    /// <summary>Route recording is on (points are added as you walk). Older plugins omit it.</summary>
    public bool IsRecording { get; set; }
    /// <summary>Breadcrumb trail size, for "Trail to route" / "Backtrack".</summary>
    public int TrailPoints { get; set; }
    public double TrailYards { get; set; }
    /// <summary>The last route edit's result, for a few seconds after it (empty otherwise).</summary>
    public string EditStatus { get; set; } = string.Empty;
    /// <summary>Map editing commands RynthAi understands (addPointAt, movePointTo, setActive): 1 from
    /// RynthAi 2026-10-12. Older plugins omit it (0) and the Dungeon Map doesn't offer editing.</summary>
    public int MapEdit { get; set; }
    /// <summary>VirindiTank navs RynthAi found outside its NavProfiles folder (RynthAi 2026-11-22), and
    /// the line saying where they are. The Nav face shows them with a "Copy them into NavProfiles"
    /// button (copyStrayNavs). Older plugins omit both (0 / empty: nothing shown).</summary>
    public int StrayNavCount { get; set; }
    public string StrayNavText { get; set; } = string.Empty;

    // ── RynthAi 2026-11-29: the Nav panel's Route / Follow / Patrol / Hunt tabs. An older plugin
    //    omits them all (defaults below): the tabs then show no state, and Hunt stays hidden. ──
    /// <summary>What moves the character now: "route", "follow", "patrol", "hunt" or "" (nothing).</summary>
    public string Mode { get; set; } = string.Empty;
    public double ActiveDist { get; set; } = -1;
    public bool HereKnown { get; set; }
    public double HereNS { get; set; }
    public double HereEW { get; set; }
    /// <summary>Steps the last delete or clear took out that Undo (undoDelete) puts back.</summary>
    public int UndoCount { get; set; }
    public bool FollowOn { get; set; }
    public int FollowWho { get; set; }                  // 1 the fellowship leader, 2 someone by name
    public string FollowName { get; set; } = string.Empty;
    public double FollowDist { get; set; } = -1;
    public string LeaderName { get; set; } = string.Empty;
    public double LeaderDist { get; set; } = -1;
    public string SelectedName { get; set; } = string.Empty;   // the player selected in the game
    public double SelectedDist { get; set; } = -1;
    public List<NavNearby> Nearby { get; set; } = new();
    public bool InDungeon { get; set; }
    public string PlaceName { get; set; } = string.Empty;
    public bool PatrolOn { get; set; }
    /// <summary>False in builds that leave the hunt out of their panels (public releases): no Hunt tab.</summary>
    public bool HuntAvailable { get; set; }
    public bool HuntOn { get; set; }
    public string HuntTarget { get; set; } = string.Empty;
    public double HuntTargetDist { get; set; } = -1;
    public string HuntNote { get; set; } = string.Empty;
    public bool HuntKeepAfterDeath { get; set; }

    /// <summary>A copy a face may change (its own point list); the points themselves are shared.</summary>
    public NavPayload Clone()
    {
        var c = (NavPayload)MemberwiseClone();
        c.Points = new List<NavPoint>(Points);
        return c;
    }
}

internal sealed class NavCmd
{
    public string Cmd { get; set; } = string.Empty;
    public int SpellId { get; set; }
    public int Index { get; set; }
    public int RouteType { get; set; }
    public int AddMode { get; set; }
    public int InsertAt { get; set; } = -1;
    public bool UseEditSelection { get; set; }         // an add: go by the shared selection, AddMode / InsertAt only without one
    public long Pick { get; set; }                     // selectEditPoint from the Nav panel: its number (0: from the map)
    public string NavName { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;   // addChat
    public bool On { get; set; }                       // setBreadcrumbs / setRouteOverlay / setRecording
    public List<int>? Indices { get; set; }            // movePoints / duplicatePoints / deletePoints
    public int Delta { get; set; }                     // movePoints: -1 up, +1 down
    public double Seconds { get; set; }                // addPause
    public double Yards { get; set; }                  // simplifyRoute tolerance
    public bool Reverse { get; set; }                  // trailToRoute: backtrack
    public double NS { get; set; }                     // addPointAt / movePointTo: nav coordinates
    public double EW { get; set; }
    public double Z { get; set; }                      // nav Z (world Z / 240)
    public double Heading { get; set; } = -1;          // addJump / setJump / tryJump: degrees (-1: unchanged / the way you face)
    public double Ms { get; set; } = -1;               // addJump / setJump / tryJump: hold 0-1000 (-1: unchanged / 300)
    public bool Shift { get; set; }                    // addJump / setJump / tryJump: a walking jump
}

[JsonSerializable(typeof(NavPayload))]
[JsonSerializable(typeof(NavCmd))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = false, IncludeFields = false)]
internal partial class NavJsonContext : JsonSerializerContext { }

/// <summary>RynthAi's nav JSON while the Nav window is open (1 s, and after each command).</summary>
internal sealed class NavSource : UiSource<NavPayload>
{
    private string? _lastJson;

    public NavSource() : base("Nav", periodMs: 1000) { }

    protected internal override void Poll()
    {
        if (EditorHost.Backend is not { } b) return;
        string? json = b.NavJson();
        if (string.IsNullOrEmpty(json) || json == _lastJson) return;
        _lastJson = json;
        NavPayload? parsed = JsonSerializer.Deserialize(json, NavJsonContext.Default.NavPayload);
        if (parsed != null) Publish(parsed);
    }

    protected internal override void Reset()
    {
        _lastJson = null;
        ClearSnapshot();
    }
}

/// <summary>Nav panel commands and vocabulary, shared by both faces.</summary>
internal static class NavCommands
{
    /// <summary><paramref name="cmd"/> must not be changed after this call. Applied on RynthAi's tick.</summary>
    public static void Send(NavCmd cmd)
    {
        string json = JsonSerializer.Serialize(cmd, NavJsonContext.Default.NavCmd);
        UiDataHub.Post("Nav " + cmd.Cmd, () =>
        {
            EditorHost.Backend?.NavCommand(json);
            UiSources.Nav.RequestRefresh();   // the plugin applied it: the window shows it next poll
        });
    }

    public static readonly string[] RouteTypes = { "Once", "Circular", "Linear", "Follow" };
    public static readonly string[] AddModes = { "End", "Above", "Below" };

    public static readonly double[] PauseSeconds = { 1, 2, 3, 5, 10, 15, 30, 60 };
    public static readonly string[] PauseLabels = Array.ConvertAll(PauseSeconds, s => $"Pause {s:0} s");

    public static readonly double[] SimplifyYards = { 0.5, 1, 2, 3, 5 };
    public static readonly string[] SimplifyLabels =
        Array.ConvertAll(SimplifyYards, y => $"Drop points within {y:0.#} yd of a straight line");

    public static readonly string[] TrailChoices =
    {
        "Replace route with the trail (walk it again)",
        "Replace route with a backtrack (walk it back)",
        "Clear the trail (start a new one from here)",
    };

    /// <summary>The <see cref="TrailChoices"/> entry that wipes the trail (/ra navtrail clear) instead of making a route.</summary>
    public const int TrailClearChoice = 2;

    /// <summary>Route picker index for the plugin's RouteType (1 Circular, 2 Linear, 3 Follow, else Once).</summary>
    public static int RouteIndex(int routeType) => routeType switch { 1 => 1, 2 => 2, 3 => 3, _ => 0 };

    /// <summary>The plugin's RouteType for a route picker index (Once = 4).</summary>
    public static int RouteTypeFor(int index) => index switch { 1 => 1, 2 => 2, 3 => 3, _ => 4 };

    public static readonly int[] RecallIds =
    {
        48, 2645, 2647,
        1635, 1636,
        157, 158, 1637,
        2648, 2649, 2650,
        2931, 2023, 2041, 2358, 2813, 2941, 2943,
        3865, 3929, 3930, 4084, 4198, 4213,
        4907, 4908, 4909,
        5175, 5330, 5541, 6150, 6321, 6322,
    };

    /// <summary>
    /// "Lifestone Recall (1635)": the recall spells by name (2026-10-08: they showed as
    /// "Spell 1635 (1635)"). The names come from the client's spell table, which loads in the
    /// background, so the list is rebuilt until every name is known.
    /// </summary>
    public static string[] RecallLabels
    {
        get
        {
            if (_recallLabels == null || !_recallLabelsNamed)
            {
                PortalSpellTable.EnsureLoadQueued();
                _recallLabels = BuildRecallLabels(out _recallLabelsNamed);
            }
            return _recallLabels;
        }
    }

    private static string[]? _recallLabels;
    private static bool _recallLabelsNamed;

    private static string[] BuildRecallLabels(out bool allNamed)
    {
        allNamed = true;
        var labels = new string[RecallIds.Length];
        for (int i = 0; i < labels.Length; i++)
        {
            if (PortalSpellTable.TryGetName((uint)RecallIds[i], out string name) && name.Length > 0)
                labels[i] = $"{name} ({RecallIds[i]})";
            else
            {
                labels[i] = $"Spell {RecallIds[i]} ({RecallIds[i]})";
                allNamed = false;
            }
        }
        return labels;
    }

    /// <summary>"[3] Recall ..." or "[3] Point (12.34N, 56.78E, 12.3)".</summary>
    public static string PointText(NavPoint pt, int i) =>
        !string.IsNullOrEmpty(pt.Desc)
            ? $"[{i}] {pt.Desc}"
            : $"[{i}] {pt.Type} ({pt.NS:F2}N, {pt.EW:F2}E, {pt.Z:F1})";
}
