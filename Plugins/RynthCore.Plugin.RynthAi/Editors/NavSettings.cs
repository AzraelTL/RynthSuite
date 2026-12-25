// ============================================================================
//  RynthAi - Editors/NavSettings.cs
//  The settings the Nav window shows and changes (the waypoint reach, the
//  overlay switches, the Patrol and Hunt tabs' options). In the engine the Nav
//  face read the whole settings copy (UiSources.Settings, RynthAiSettings) and
//  saved through SettingsCommands; here it reads the same fields of the same
//  JSON (what RynthPluginGetSettingsJson answers) and sends only the fields it
//  changed (what RynthPluginSetSettingsJson takes: RynthAi lays them over its
//  own and keeps the rest), from the hub, on RynthAi's tick.
// ============================================================================

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace RynthCore.Plugin.RynthAi.Editors;

/// <summary>The engine RynthAiSettings fields the Nav window uses, by the same names and types.</summary>
internal sealed class NavSettings
{
    public float FollowNavMin { get; set; } = 1.5f;
    public bool? TrackBreadcrumbs { get; set; }
    public bool? ShowRouteOverlay { get; set; }
    public int DunPatrolCoverage { get; set; }
    public int DunPatrolSkipDeadEnds { get; set; } = 10;
    public bool DunPatrolAvoidFloors { get; set; } = true;
    public float DunPatrolWallDistance { get; set; } = 2.5f;
    public bool PatrolOnLogin { get; set; }
    public bool? HuntOnLogin { get; set; }
    public float? OutdoorHuntRange { get; set; }
    public float? OutdoorHuntRadius { get; set; }
    public int? OutdoorHuntPick { get; set; }

    /// <summary>The snapshot this copy came from (what a save compares against).</summary>
    [JsonIgnore] public NavSettings? Base { get; private set; }

    public NavSettings Clone()
    {
        var copy = (NavSettings)MemberwiseClone();
        copy.Base = Base ?? this;
        return copy;
    }
}

[JsonSerializable(typeof(NavSettings))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = false, IncludeFields = false)]
internal partial class NavSettingsJsonContext : JsonSerializerContext { }

/// <summary>RynthAi's settings, the Nav window's fields of them, while it is open (5 s, and after each save).</summary>
internal sealed class NavSettingsSource : UiSource<NavSettings>
{
    private string? _lastJson;

    public NavSettingsSource() : base("Settings", periodMs: 5000) { }

    protected internal override void Poll()
    {
        if (EditorHost.Backend is not { } b) return;
        string? json = b.SettingsJson();
        if (string.IsNullOrEmpty(json) || json == "{}")
        {
            // The character's profile isn't loaded (RynthAi answers nothing until then): no copy shown or saved.
            if (_lastJson != null) { _lastJson = null; ClearSnapshot(); }
            return;
        }
        if (json == _lastJson) return;
        _lastJson = json;
        NavSettings? parsed = JsonSerializer.Deserialize(json, NavSettingsJsonContext.Default.NavSettings);
        if (parsed != null) Publish(parsed);
    }

    protected internal override void Reset()
    {
        _lastJson = null;
        ClearSnapshot();
    }
}

internal static class NavSettingsCommands
{
    /// <summary>
    /// The fields of <paramref name="settings"/> that differ from the snapshot it was cloned from, as a
    /// JSON object. Null when nothing differs, or when the copy has no snapshot behind it.
    /// </summary>
    internal static string? ChangedFieldsJson(NavSettings settings)
    {
        if (settings.Base is not { } baseline) return null;
        var now = JsonSerializer.SerializeToNode(settings, NavSettingsJsonContext.Default.NavSettings)?.AsObject();
        var before = JsonSerializer.SerializeToNode(baseline, NavSettingsJsonContext.Default.NavSettings)?.AsObject();
        if (now == null || before == null) return null;
        var changed = new JsonObject();
        foreach (var (name, value) in now)
        {
            string a = value?.ToJsonString() ?? "null";
            string b = before.TryGetPropertyValue(name, out var old) ? old?.ToJsonString() ?? "null" : "\u0000";
            if (a != b && value != null) changed[name] = value.DeepClone();   // a null is a field RynthAi didn't send
        }
        return changed.Count == 0 ? null : changed.ToJsonString();
    }

    /// <summary><paramref name="settings"/> must be a copy the caller no longer changes. Applied on RynthAi's tick.</summary>
    public static void Save(NavSettings settings)
    {
        string? json = ChangedFieldsJson(settings);
        if (json == null) return;
        UiDataHub.Post("Nav settings", () =>
        {
            EditorHost.Backend?.SettingsChanged(json);
            UiSources.NavSettings.RequestRefresh();
            UiSources.Nav.RequestRefresh();   // the Breadcrumbs / Route overlay switches
        });
    }
}

/// <summary>The engine SettingsSchema tooltips the Nav window shows.</summary>
internal static class SettingsSchema
{
    public const string NavPointReachTip =
        "How close to get to each nav point before moving on to the next, in yards. VTank calls it " +
        "Follow/Nav Min Distance (metas: FollowNavMin, or VTank's NavCloseStopRange). Follow stops this " +
        "close to its leader, and the nav marker ring shows it. Dungeon doorways use at most 1 yd. Up to 2 yd, " +
        "nav walks right up to each point before turning (tight dungeons); bigger values round corners.";
    public const string BreadcrumbsTip =
        "Record the trail you walk and draw it on the ground (/ra navtrail on|off).\n" +
        "Turning it off hides the trail; /ra navtrail clear wipes it.";
    public const string RouteOverlayTip =
        "Draw the route in the world: waypoint rings and lines, waypoint labels and the guide line\n" +
        "to the active waypoint (/ra navoverlay on|off). The waypoint HUD window is separate.";
}
