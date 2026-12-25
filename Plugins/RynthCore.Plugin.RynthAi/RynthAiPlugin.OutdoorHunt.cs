using System;
using System.Collections.Generic;
using System.Numerics;
using ImGuiNET;
using RynthCore.PluginSdk;
using Ui = RynthCore.Plugin.Shared.RynthUi.RynthUi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Outdoor hunting (OutdoorHunt, 2026-10-23): /ra hunt, the dashboard's Hunt button and Settings >
/// Navigation > Outdoor Hunt. Each walk is a Once route along RynthNav's path (RynthNav.Path v2:
/// portals and walls kept clear of), walked by the navigation engine like any route, with its stuck
/// recovery and doors; combat, looting and buffing take the character over as usual, and the hunt is
/// asked again only when the arbiter's last decision was navigation or nothing. Outdoors and in the
/// buildings outdoors (2026-10-25: BuildingMap, in through a door and out again); the Dungeon Patrol
/// hunts in dungeons, and starting one stops the other.
/// </summary>
public sealed partial class RynthAiPlugin
{
    private readonly OutdoorHunt _hunt = new();
    private bool _huntFenceHooked;
    private readonly List<OutdoorHunt.Candidate> _huntCandidates = new();
    private NavRouteParser? _huntRoute;      // the route the hunt installed; another one loaded ends the hunt
    private NavRecoveryPlanner? _huntDungeonCheck;
    private int _huntStuckSeq;   // NavigationEngine.StuckSpotSeq last looked at
    private BuildingMap? _huntBuildings;
    private long _huntPortalsAt;
    private string _huntNoteLogged = "";
    private bool _huntNoMapSaid;   // the no-map note went to chat since the hunt was last started
    private bool _huntOnLoginPending;        // Hunt On Login: read at login, run once by TickLoginAutoStart
    private bool _huntResumePending;         // the macro's stop ended the hunt: it starts again with the macro (HuntResume)
    private NavRouteParser? _huntResumeRoute; // the empty route the stop left (another one loaded = the player moved on)
    private OutdoorHunt.Vec? _huntLastCentre; // the Hunt Radius's centre when the hunt last stopped (OutdoorHunt.CentreToKeep)
    private const string HuntMacroStopped = "the macro stopped";
    private const int HuntMaxCorners = 128;
    // Also the stuck recovery's outdoor detours (NavRecovery.PlanOutdoor) and a script's GoTo: one set of rules for every
    // walk RynthAi lays on RynthNav's map.
    internal const int HuntPathFlags = RynthNavPathApiV1.PathAvoidPortals | RynthNavPathApiV1.PathWallClearance
                                     | RynthNavPathApiV1.PathAllowPartial | RynthNavPathApiV1.PathQuiet;
    private const uint HuntItemTypePortal = 0x00010000;
    private const long HuntPortalRefreshMs = 1000;

    internal bool HuntActive => _hunt.Active;

    private void HandleHuntCommand(string[] parts)
    {
        // parts[0] = "ra", parts[1] = "hunt", parts[2] = what (before 10-23 evening this read parts[1],
        // so "/ra hunt status" and "/ra hunt stop" toggled the hunt instead).
        string arg = parts.Length > 2 ? parts[2].ToLowerInvariant() : "";
        switch (arg)
        {
            case "start": case "on": StartHunt(); break;
            case "stop": case "off": StopHunt("stopped", say: true); break;
            case "status":
                ChatLine(_hunt.Active
                    ? $"[RynthAi] Outdoor hunt: on, {(_hunt.WalkingOut ? "walking back out of a building" : _hunt.TargetId != 0 ? $"walking to 0x{(uint)_hunt.TargetId:X8}" : "waiting")}. {_hunt.Note}"
                    : "[RynthAi] Outdoor hunt: off. /ra hunt to start it here.");
                if (_dashboard?.Settings is { } st) ChatLine("[RynthAi] " + HuntSettingsText(st));
                break;
            // Typed by hand, so they answer (/mt opt set outdoorhunt... is silent: metas send it all the time).
            case "range":
            case "radius":
                SetHuntSetting(arg, parts.Length > 3 ? parts[3] : "");
                break;
            case "fence":
                SetHuntFence(parts);
                break;
            case "pick":
                SetHuntPick(parts.Length > 3 ? string.Join(" ", parts, 3, parts.Length - 3) : "");
                break;
            case "login":
                SetHuntOnLogin(parts.Length > 3 ? parts[3] : "");
                break;
            case "death":
            case "keep":
                SetKeepHuntingAfterDeath(parts.Length > 3 ? parts[3] : "");
                break;
            case "panel":
            case "settings":
                ToggleHuntPanel();
                break;
            case "":
                if (_hunt.Active) StopHunt("stopped", say: true); else StartHunt();
                break;
            default:
                ChatLine("[RynthAi] /ra hunt [start|stop|status|panel] | /ra hunt range <yd> | /ra hunt radius <yd, 0 = anywhere> | /ra hunt fence <x> <y> <radius> | off | " + HuntPickUsage + " | " + HuntLoginUsage + " | " + KeepHuntingUsage);
                break;
        }
    }

    internal const string HuntPickUsage = "/ra hunt pick [nearest|pack|xp]";

    /// <summary>The setting's words (OutdoorHuntPick 0 / 1 / 2): the short name, and what it does.</summary>
    internal static (string Name, string Does) HuntPickWords(int pick) => Math.Clamp(pick, 0, 2) switch
    {
        1 => ("Biggest pack", "goes for the biggest pack of monsters (a near pack wins unless a farther one is clearly bigger)"),
        2 => ("Most XP", "goes for the pack worth the most experience (the XP per kill it has learned; by size until it knows)"),
        _ => ("Nearest", "goes for the nearest monster (the shortest walk)"),
    };

    /// <summary>"/ra hunt pick [nearest|pack|xp]": no word says the choice now and the usage; a word sets it and says so.</summary>
    private void SetHuntPick(string value)
    {
        var s = _dashboard?.Settings;
        if (s == null) { ReplyFail("[RynthAi] Settings not ready."); return; }
        string v = value.Trim().ToLowerInvariant();
        if (v.Length == 0)
        {
            var (name, does) = HuntPickWords(s.OutdoorHuntPick);
            ReplyOk($"[RynthAi] Outdoor hunt pick: {name}, it {does}. {HuntPickUsage} to change it.");
            return;
        }
        int? pick = v switch
        {
            "nearest" or "near" or "closest" or "0" => 0,
            "pack" or "biggest" or "biggest pack" or "dense" or "densest" or "most dense" or "1" => 1,
            "xp" or "exp" or "experience" or "most xp" or "highest experience" or "2" => 2,
            _ => null,
        };
        if (pick is not int p)
        {
            ReplyFail($"[RynthAi] Outdoor hunt pick: '{value.Trim()}' isn't one of nearest, pack or xp (it is {HuntPickWords(s.OutdoorHuntPick).Name} now). Usage: {HuntPickUsage}");
            return;
        }
        s.OutdoorHuntPick = p;
        var (n, d) = HuntPickWords(p);
        ReplyOk($"[RynthAi] Outdoor hunt pick set: {n}, it {d}." + (_hunt.Active ? " In use from the next monster." : ""));
    }

    private void SetHuntSetting(string what, string value)
    {
        var s = _dashboard?.Settings;
        if (s == null) { ChatLine("[RynthAi] Settings not ready."); return; }
        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double yd))
        {
            ChatLine("[RynthAi] Outdoor hunt: " + HuntSettingsText(s) + $" /ra hunt {what} <yd> to change it.");
            return;
        }
        double max = what == "range" ? OutdoorHuntRangeMax : OutdoorHuntRadiusMax;
        double set = Math.Clamp(yd, what == "range" ? OutdoorHuntRangeMin : 0, max);
        if (what == "range") s.OutdoorHuntRange = (float)set; else s.OutdoorHuntRadius = (float)set;
        string capped = set != yd ? $" ({yd:0} is outside {(what == "range" ? OutdoorHuntRangeMin : 0):0}-{max:0})" : "";
        ChatLine("[RynthAi] Outdoor hunt set" + capped + ": " + HuntSettingsText(s) + (_hunt.Active ? " In use now." : ""));
    }

    /// <summary>The two distances, each with what it does (Tom set Hunt Radius 2000 and saw no farther hunting: that one is the roaming limit).</summary>
    private static string HuntSettingsText(LegacyUiSettings s) =>
        $"looks for monsters out to {s.OutdoorHuntRange:0} yd (Hunt Range), "
        + (s.OutdoorHuntRadius > 0 ? $"and only within {s.OutdoorHuntRadius:0} yd of where it started (Hunt Radius)." : "anywhere it goes (Hunt Radius 0).")
        + $" Pick: {HuntPickWords(s.OutdoorHuntPick).Name}.";

    // ── The Outdoor Hunt window (Tom 10-23: "we need a small panel to change the settings") ──
    // Right-click the dashboard's Hunt button, or /ra hunt panel. Render thread: the sliders write the
    // two settings straight into the live settings (as the other RynthAi windows do; the autosave
    // picks them up), Start/Stop goes to the plugin tick.
    private volatile bool _huntPanelOpen;

    public void ToggleHuntPanel() => _huntPanelOpen = !_huntPanelOpen;

    private void RenderHuntPanel()
    {
        if (!_huntPanelOpen) return;
        var s = _dashboard?.Settings;
        if (s == null) return;
        // Resizable (the owner 11-01: "very small, hard to read, no way to resize it"): RynthUi's
        // colours and 14 pt text, a remembered size, text that wraps to the width, full-width sliders.
        float k = Math.Max(0.5f, Ui.Font(RynthUiFont.Ui14).FontSize / 14f);
        ImGui.SetNextWindowSize(new Vector2(460 * k, 360 * k), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(320 * k, 240 * k), new Vector2(1600 * k, 1200 * k));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Ui.WithAlpha(Ui.Background, 0xF2));
        ImGui.PushStyleColor(ImGuiCol.TitleBg, Ui.Color(RynthUiColor.TitleBar));
        ImGui.PushStyleColor(ImGuiCol.TitleBgActive, Ui.Color(RynthUiColor.TitleBar));
        ImGui.PushStyleColor(ImGuiCol.Border, Ui.Accent);
        ImGui.PushStyleColor(ImGuiCol.Text, Ui.Text);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12 * k, 10 * k));
        bool open = true;
        bool visible = ImGui.Begin("Outdoor Hunt##rynthhunt", ref open, ImGuiWindowFlags.NoCollapse);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(5);
        if (!open) _huntPanelOpen = false;
        if (!visible) { ImGui.End(); return; }
        try
        {
            using (Ui.PushFont(RynthUiFont.Ui14))
                HuntPanelBody(s, k);
        }
        finally { ImGui.End(); }
    }

    private void HuntPanelBody(LegacyUiSettings s, float k)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8 * k, 5 * k));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8 * k, 6 * k));
        try
        {
            bool on = _hunt.Active;
            if (ImGui.Button(on ? "Stop hunting" : "Start hunting here", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
                QueueDashAction(ToggleHunt);

            string status = !on ? "Off."
                : _hunt.WalkingOut ? "Walking back out of a building."
                : _hunt.TargetId != 0 ? "Walking to a monster."
                : _hunt.Roaming ? "Roaming the area for monsters."
                : "Waiting for a monster in range.";
            using (Ui.PushFont(RynthUiFont.UiBold14))
                Wrapped(status, !on ? Ui.Mute : _hunt.TargetId != 0 || _hunt.WalkingOut || _hunt.Roaming ? Ui.Green : Ui.Highlight);
            string note = _hunt.Note;
            if (on && note.Length > 0) Wrapped(note, Ui.Text);
            HuntOnLoginCheckbox(s);
            ImGui.Checkbox("Keep Hunting After Death##huntkeepdeath", ref s.KeepHuntingAfterDeath);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(AfterDeath.Tip);
            ImGui.Separator();

            float range = s.OutdoorHuntRange;
            if (HuntSlider("Hunt Range", "##huntrange", ref range, (float)OutdoorHuntRangeMin, (float)OutdoorHuntRangeMax,
                    "%.0f yd", "Max", (float)OutdoorHuntRangeMax, k))
                s.OutdoorHuntRange = range;
            Wrapped("How far it goes for the next monster. It only knows the ones the game has shown you "
                + "(roughly the landblocks round you), so past a few hundred yards it means all of them. "
                + "Monsters in buildings too: in through a door, out by the nearest one.", Ui.Text);
            ImGui.Spacing();

            float radius = s.OutdoorHuntRadius;
            if (HuntSlider("Hunt Radius", "##huntradius", ref radius, 0f, (float)OutdoorHuntRadiusMax,
                    radius < 1f ? "anywhere" : "%.0f yd", "Anywhere", 0f, k))
                s.OutdoorHuntRadius = radius < 1f ? 0f : radius;
            // A landblock is 192 yd: 2000 reads small, but it is about 10 landblocks every way (2026-12-10 report).
            Wrapped("How far from where it started it may roam. Anywhere: no limit."
                + (s.OutdoorHuntRadius >= 1f ? $" {s.OutdoorHuntRadius:0} yd is about {s.OutdoorHuntRadius / 192f:0.#} landblocks every way." : ""), Ui.Text);
            ImGui.Checkbox("Roam when nothing is in range##huntroam", ref s.OutdoorHuntRoam);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("With no monster in range it walks round the parts of the Hunt Radius it hasn't looked at in\n"
                    + "the last 5 minutes (Hunt Range round the start when the radius is Anywhere), and goes for\n"
                    + "the first monster that comes in range. Off: it waits where it is.");
            ImGui.Spacing();

            // Go for (2026-11-08): Nearest, Biggest pack or Most XP (OutdoorHuntPick).
            using (Ui.PushFont(RynthUiFont.UiBold14)) ImGui.TextUnformatted("Go for");
            int pick = Math.Clamp(s.OutdoorHuntPick, 0, 2);
            float third = (ImGui.GetContentRegionAvail().X - 2 * ImGui.GetStyle().ItemSpacing.X) / 3f;
            for (int i = 0; i < 3; i++)
            {
                if (i > 0) ImGui.SameLine();
                bool chosen = pick == i;
                if (chosen) ImGui.PushStyleColor(ImGuiCol.Button, Ui.Accent);
                if (ImGui.Button(HuntPickWords(i).Name + "##huntpick" + i, new Vector2(Math.Max(40 * k, third), 0))) s.OutdoorHuntPick = i;
                if (chosen) ImGui.PopStyleColor();
            }
            Wrapped("It " + HuntPickWords(pick).Does + ".", Ui.Text);
            ImGui.Spacing();
            Wrapped("Ctrl+click a slider to type a number.", Ui.Mute);
        }
        finally { ImGui.PopStyleVar(2); }
    }

    /// <summary>A label, then a slider across the window with one preset button at its end. True when the value changed.</summary>
    private static bool HuntSlider(string label, string id, ref float value, float min, float max, string format,
        string presetLabel, float preset, float k)
    {
        using (Ui.PushFont(RynthUiFont.UiBold14)) ImGui.TextUnformatted(label);
        float presetW = ImGui.CalcTextSize(presetLabel).X + 20 * k;
        ImGui.SetNextItemWidth(Math.Max(80 * k, ImGui.GetContentRegionAvail().X - presetW - ImGui.GetStyle().ItemSpacing.X));
        bool changed = ImGui.SliderFloat(id, ref value, min, max, format, ImGuiSliderFlags.Logarithmic);
        ImGui.SameLine();
        if (ImGui.Button(presetLabel + id + "_preset", new Vector2(presetW, 0))) { value = preset; changed = true; }
        return changed;
    }

    private static void Wrapped(string text, uint color)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    /// <summary>The dashboard's Hunt button (on the plugin tick).</summary>
    public void ToggleHunt()
    {
        if (_hunt.Active) StopHunt("stopped", say: true);
        else StartHunt();
    }

    internal const string HuntOnLoginRefusedPrefix = "[RynthAi] Hunt On Login: the hunt didn't start. ";

    /// <summary>
    /// The Hunt button, /ra hunt, Hunt On Login (<paramref name="onLogin"/>) and Keep Hunting After Death
    /// (<paramref name="afterDeath"/>): their lines say which.
    /// </summary>
    internal void StartHunt(bool onLogin = false, bool afterDeath = false, bool resumed = false)
    {
        // Picked up again (the macro, a death): the same hunt, round the same centre. Any other start is a new one.
        OutdoorHunt.Vec? lastCentre = resumed || afterDeath ? _huntLastCentre : null;
        _huntLastCentre = null;
        _huntAfterDeath = false;   // started now, by whichever: nothing waits for the respawn any more
        _huntResumePending = false;
        _huntResumeRoute = null;
        var s = _dashboard?.Settings;
        uint cell = 0;
        OutdoorHunt.Vec me = default;
        bool hasPosition = s != null && TryHuntPosition(out cell, out me);
        uint at = cell;
        var from = me;
        // In a building: it can start when it knows the building's doors (and RynthNav plans from a doorstep).
        var block = OutdoorHunt.WhyNoStart(s != null, hasPosition,
            inDungeon: () => InDungeon(at),
            unknownBuilding: () => OutdoorHunt.IsIndoorCell(at) && !HuntKnowsBuilding(at),
            noRynthNav: () => HuntPath(from, from).Status == OutdoorHunt.PathStatus.Unavailable);
        if (block != OutdoorHunt.StartBlock.None || s == null)
        {
            string why = OutdoorHunt.StartBlockText(block);
            if (onLogin) Host.Log("[RynthAi] Hunt On Login: not started (" + block + ").");
            ChatLine((onLogin ? HuntOnLoginRefusedPrefix : afterDeath ? KeepHuntingRefusedPrefix : resumed ? HuntResumeRefusedPrefix : "[RynthAi] ") + why);
            return;
        }
        if (!s.IsMacroRunning && RefuseMacroStartForVTank()) return;   // one bot per client (Decal bridge)

        _dunPatrolActive = false;   // the hunt's route replaces the patrol's
        CopyHuntSettings(s);
        var centre = OutdoorHunt.CentreToKeep(lastCentre, me, _hunt.RadiusYd);
        _huntNoMapSaid = false;
        _hunt.Start(RynthClock.Now, me, centre);
        string whereFrom = centre is OutdoorHunt.Vec c
            ? $"the Hunt Radius still round where it started ({me.FlatDistanceTo(c):0} yd from here): "
            : "from here: ";
        _huntRoute = new NavRouteParser { RouteType = NavRouteType.Once, OutdoorHuntWalk = true, MadeBy = "the hunt" };
        s.CurrentNavPath = string.Empty;
        s.CurrentRoute = _huntRoute;
        s.ActiveNavIndex = 0;
        s.EnableNavigation = true;
        if (!s.IsMacroRunning)
        {
            s.SetMacroRunning(true, "the outdoor hunt");
            _macroWasRunning = true;   // no macro-start "nearest waypoint" pick: the hunt plans its own walks
        }
        ChatLine((onLogin ? "[RynthAi] Hunt On Login: outdoor hunt on: "
                  : afterDeath ? "[RynthAi] Outdoor hunt on again after the death (Keep Hunting After Death), " + whereFrom
                  : resumed ? "[RynthAi] Outdoor hunt on again with the macro, " + whereFrom
                  : "[RynthAi] Outdoor hunt on: ")
            + HuntSettingsText(s) + " /ra hunt range <yd> to change.");
    }

    /// <summary>
    /// "/ra hunt login [on|off]": Hunt On Login, the box in the Outdoor Hunt window. No word: says it now.
    /// On clears Patrol On Login (one or the other) and says so.
    /// </summary>
    private void SetHuntOnLogin(string value)
    {
        var s = _dashboard?.Settings;
        if (s == null) { ReplyFail("[RynthAi] Settings not ready."); return; }
        string v = value.Trim().ToLowerInvariant();
        bool? on = v switch
        {
            "on" or "true" or "1" or "yes" => true,
            "off" or "false" or "0" or "no" => false,
            _ => null,
        };
        if (v.Length == 0)
        {
            ReplyOk($"[RynthAi] Hunt On Login: {(s.HuntOnLogin ? "on" : "off")}. {HuntLoginUsage} to change it.");
            return;
        }
        if (on is not bool want)
        {
            ReplyFail($"[RynthAi] Hunt On Login: '{value.Trim()}' isn't on or off (it is {(s.HuntOnLogin ? "on" : "off")} now). Usage: {HuntLoginUsage}");
            return;
        }
        bool patrolWas = s.PatrolOnLogin;
        (s.PatrolOnLogin, s.HuntOnLogin) = LoginAutoStart.Exclusive(s.PatrolOnLogin, s.HuntOnLogin, s.PatrolOnLogin, want);
        ReplyOk($"[RynthAi] Hunt On Login set: {(s.HuntOnLogin ? "on, the Outdoor Hunt starts once you're in the world" : "off")}."
            + (patrolWas && !s.PatrolOnLogin ? " Patrol On Login is off now (one or the other)." : ""));
    }

    internal const string HuntLoginUsage = "/ra hunt login [on|off]";

    /// <summary>The Hunt On Login box (the Outdoor Hunt window; render thread, as its sliders). On clears Patrol On Login.</summary>
    private static void HuntOnLoginCheckbox(LegacyUiSettings s)
    {
        bool on = s.HuntOnLogin;
        if (ImGui.Checkbox("Hunt On Login##huntonlogin", ref on))
            (s.PatrolOnLogin, s.HuntOnLogin) = LoginAutoStart.Exclusive(s.PatrolOnLogin, s.HuntOnLogin, s.PatrolOnLogin, on);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(LoginAutoStart.HuntOnLoginTip);
    }

    /// <summary>
    /// Patrol On Login / Hunt On Login, once the character is in the world and the dats are open (the same
    /// gate Patrol On Login always had): the Dungeon Patrol, the Outdoor Hunt, or (both on) the one that
    /// fits where the character is. The flags are read at login and cleared here, so it runs once.
    /// </summary>
    private void TickLoginAutoStart()
    {
        if (!_patrolOnLoginPending && !_huntOnLoginPending) return;
        if (_raycast?.GeometryLoader?.CellDat?.IsLoaded != true) return;
        bool patrol = _patrolOnLoginPending, hunt = _huntOnLoginPending;
        _patrolOnLoginPending = false;
        _huntOnLoginPending = false;
        bool inDungeon = patrol && hunt && TryHuntPosition(out uint cell, out _) && InDungeon(cell);
        switch (LoginAutoStart.Choose(patrol, hunt, inDungeon))
        {
            case LoginAutoStart.Start.Patrol:
                HandleDungeonNavPatrol();
                break;
            case LoginAutoStart.Start.Hunt:
                if (!_hunt.Active) StartHunt(onLogin: true);
                break;
        }
    }

    private void StopHunt(string why, bool say = false)
    {
        // Only the macro's own stop is picked up again when the macro starts; any other stop (the
        // Hunt button, /ra hunt stop, a route loaded, a dungeon, a death) is final.
        _huntResumePending = false;
        _huntResumeRoute = null;
        if (!_hunt.Active) { if (say) ChatLine("[RynthAi] Outdoor hunt is off."); return; }
        _huntLastCentre = _hunt.Anchor;   // for a pick-up (StartHunt resumed / afterDeath); a fresh start drops it
        _hunt.Stop();
        var s = _dashboard?.Settings;
        if (s != null && ReferenceEquals(s.CurrentRoute, _huntRoute))
        {
            s.CurrentRoute = new NavRouteParser();
            s.ActiveNavIndex = 0;
            _navigationEngine?.Stop();
        }
        _huntRoute = null;
        if (why == HuntMacroStopped && s != null)
        {
            _huntResumePending = true;
            _huntResumeRoute = s.CurrentRoute;
            why += "; it starts again when the macro does";
        }
        Host.Log($"[RynthAi] Hunt: off ({why})");
        if (say) ChatLine($"[RynthAi] Outdoor hunt off ({why}).");
    }

    internal const string HuntNavOffLine = "[RynthAi] Hunt off: you turned Nav off.";

    /// <summary>
    /// The player's own Nav off (LegacyDashboardRenderer.PlayerTurnedNavOff: the Nav switch, a hotkey, a remote, the Nav
    /// panel's Stop) ends the hunt: it owns nav while it runs and turned it straight back on (owner, 2026-12-06: a player
    /// turned nav off and it kept coming back on). A hunt the macro's stop left waiting to start again is dropped too, so
    /// starting the macro doesn't bring nav back. Said once in chat. Nav stays off whatever the hunt's last tick did.
    /// </summary>
    internal void EndHuntForPlayerNavOff()
    {
        if (!_hunt.Active && !_huntResumePending) return;
        StopHunt("you turned Nav off");
        if (_dashboard?.Settings is { } s) s.EnableNavigation = false;
        ChatLine(HuntNavOffLine);
    }

    internal const string HuntResumeRefusedPrefix = "[RynthAi] The outdoor hunt didn't start again with the macro: ";

    /// <summary>
    /// Each tick the hunt is off: a hunt the macro's stop ended starts again when the macro is started
    /// again (R-20261205-211802-2eac: Pause to read scrolls, Pause again, and Hunt read as switched off).
    /// </summary>
    private void TickHuntResume()
    {
        if (!_huntResumePending) return;
        var s = _dashboard?.Settings;
        if (s == null) return;
        bool replaced = !ReferenceEquals(s.CurrentRoute, _huntResumeRoute) || s.CurrentNavPath.Length > 0;
        bool busy = _huntAfterDeath || _deathHolding || _deathRecall != null || _ownCorpseTravel != OwnCorpseTravelState.None;
        bool portaling = Host.HasIsPortaling && Host.IsPortaling();
        switch (HuntResume.Decide(s.IsMacroRunning, replaced, busy, portaling))
        {
            case HuntResume.Step.Wait:
                return;
            case HuntResume.Step.Start:
                _huntResumePending = false;
                _huntResumeRoute = null;
                StartHunt(resumed: true);
                return;
            default:
                _huntResumePending = false;
                _huntResumeRoute = null;
                Host.Log("[RynthAi] Hunt: not started again with the macro (another route was loaded while it was off).");
                return;
        }
    }

    /// <summary>Each plugin tick while logged in: the hunt's next walk, when nothing else wants the character.</summary>
    private void TickOutdoorHunt()
    {
        if (!_hunt.Active) { TickHuntResume(); TickHuntAfterDeath(); return; }
        var s = _dashboard?.Settings;
        if (s == null) return;
        if (!s.IsMacroRunning) { StopHunt(HuntMacroStopped); return; }
        if (!ReferenceEquals(s.CurrentRoute, _huntRoute) || s.CurrentNavPath.Length > 0)
        {
            StopHunt("another route was loaded", say: true);
            return;
        }
        // A walk that ran out: the nav engine turned nav off, as for any finished Once route (so the
        // arbiter doesn't hold "Navigating" for nothing). The hunt owns nav while it runs: on again at once
        // with no walk left (an empty route: nothing to hold the tick for), not off until the next walk.
        // Off in between, the Nav switch kept flicking off, and stayed off while the hunt waited
        // ("nav keeps shutting off", Tom 2026-11-16).
        if (s.NavRouteFinished())
        {
            InstallHuntRoute(s, Array.Empty<OutdoorHunt.Vec>());
            s.EnableNavigation = true;
        }
        if (!TryHuntPosition(out uint cell, out var me)) return;
        if (InDungeon(cell)) { StopHunt("went into a dungeon", say: true); return; }
        // Navigation stuck at one spot again and again on the hunt's walk (a snag RynthNav's map doesn't hold):
        // the hunt leaves that monster and keeps its walks off the spot (OutdoorHunt.Snagged). 2026-11-17 11:14,
        // the fort Thread 3073: the same walk was planned through a piece of wall every 8 s for 90 s.
        var navE = _navigationEngine;
        if (navE != null && navE.StuckSpotSeq != _huntStuckSeq)
        {
            _huntStuckSeq = navE.StuckSpotSeq;
            if (_animReadsStuck)
            {
                // The walk stalled on the client's stuck gesture, not on terrain: no snag, nothing left out.
                if (!_animHuntWaitLogged)
                {
                    _animHuntWaitLogged = true;
                    Host.Log("[RynthAi] Hunt: waiting on the animation, not terrain: no snag recorded, nothing left out (R-20261211-215549-ea15)");
                }
            }
            else if (navE.StuckSpotHits >= NavigationEngine.StuckSpotRepeatHits && s.CurrentRoute.Points.Count > 0)
            {
                // Where the snag is, on one line with the stuck line's words (cell, local x/y/z, headings, the walk's
                // target, metres moved): the snags in the logs had x,y only, and the A9B4 replays failed for want of z.
                Host.Log($"[RynthAi] Hunt: snag x{navE.StuckSpotHits} on the walk to 0x{(uint)_hunt.TargetId:X8} | {navE.LastStuckWhere}");
                _hunt.Snagged(RynthClock.Now, me);
            }
        }
        // A building's rooms (InDungeon said it isn't a dungeon): off RynthNav's landscape map. The way in
        // is kept on every tick, a fight's chase included, for the walk back out of a building whose
        // doors aren't known.
        bool indoors = OutdoorHunt.IsIndoorCell(cell);
        _hunt.Track(me, indoors);
        // RynthNav is walking you somewhere: the walk in hand is dropped (it was planned from somewhere else),
        // and the next is planned from wherever RynthNav leaves you.
        if (RynthNavWalkHoldsNav)
        {
            if (s.CurrentRoute.Points.Count > 0) InstallHuntRoute(s, Array.Empty<OutdoorHunt.Vec>());
            return;
        }
        // Only when the arbiter's last decision left the character free (a fight, loot, buffs, salvage come first).
        if (_activity != BotActivity.Navigating && _activity != BotActivity.Idle) return;

        CopyHuntSettings(s);
        var route = s.CurrentRoute;
        bool routeDone = route.Points.Count == 0 || !s.EnableNavigation || s.ActiveNavIndex >= route.Points.Count;
        // The buildings round it (cell.dat): into them through their doors, out of the one it is in.
        // From inside, RynthNav must plan from a doorstep (RynthNav.Path v3); an older one: the way back out.
        var buildings = HuntBuildings();
        RefreshHuntPortals(buildings);
        OutdoorHunt.Decision d;
        if (indoors && (buildings == null || HuntNavVersion() < 3))
            d = _hunt.Indoors(RynthClock.Now, me, routeDone);
        else
        {
            // Out to twice Hunt Range: new picks stay inside it, the one being walked to is kept (OutdoorHunt.KeepFactor).
            _combatManager?.HuntCandidates(_hunt.RangeYd * OutdoorHunt.KeepFactor, _huntCandidates);
            NoteHuntPortalsDropped(DropNearPortals(_huntCandidates, _huntPortals, HuntPortalKeepAwayM));
            d = _hunt.Tick(RynthClock.Now, me, cell, routeDone, _huntCandidates, HuntPath, buildings);
        }
        foreach (string note in _hunt.PendingNotes)
        {
            if (note == _huntNoteLogged) continue;
            _huntNoteLogged = note;
            Host.Log("[RynthAi] Hunt: " + note);
            if (note == OutdoorHunt.NoMapNote && !_huntNoMapSaid)
            {
                _huntNoMapSaid = true;
                ChatLine("[RynthAi] Outdoor hunt: " + note);
            }
        }
        _hunt.ClearNotes();
        switch (d.Act)
        {
            case OutdoorHunt.Act.Walk when d.Corners != null:
                InstallHuntRoute(s, d.Corners);
                break;
            case OutdoorHunt.Act.Idle when route.Points.Count > 0:
                InstallHuntRoute(s, Array.Empty<OutdoorHunt.Vec>());
                break;
        }
    }

    private void InstallHuntRoute(LegacyUiSettings s, IReadOnlyList<OutdoorHunt.Vec> corners)
    {
        // Marked as the hunt's walk: Boost Nav Priority does not count it as a nav route (BoostNavRule).
        var route = new NavRouteParser { RouteType = NavRouteType.Once, OutdoorHuntWalk = true };
        foreach (var c in corners)
        {
            route.Points.Add(new NavPoint
            {
                Type = NavPointType.Point,
                EW = (c.X / 24.0 - 1019.5) / 10.0,
                NS = (c.Y / 24.0 - 1019.5) / 10.0,
                Z = c.Z / 240.0,
                Doorway = c.Door,   // a building's door or a doorway inside: reached tightly, walked through straight
            });
        }
        _huntRoute = route;
        route.MadeBy = "the hunt";
        s.CurrentNavPath = string.Empty;
        s.CurrentRoute = route;
        s.ActiveNavIndex = 0;
        if (route.Points.Count > 0) s.EnableNavigation = true;
    }

    private void CopyHuntSettings(LegacyUiSettings s)
    {
        _hunt.RangeYd = Math.Clamp(s.OutdoorHuntRange, OutdoorHuntRangeMin, OutdoorHuntRangeMax);
        _hunt.RadiusYd = Math.Clamp(s.OutdoorHuntRadius, 0, OutdoorHuntRadiusMax);
        _hunt.Pick = (OutdoorHunt.PickMode)Math.Clamp(s.OutdoorHuntPick, 0, 2);
        _hunt.Roam = s.OutdoorHuntRoam;
        if (!_huntFenceHooked) { _hunt.Fence = p => InHuntFence(p.X, p.Y); _hunt.WalkFence = WalkInHuntFence; _huntFenceHooked = true; }
        _hunt.XpLookup ??= XpPerKill;   // the learned XP per kill (MonsterXpTable), for Most XP
    }

    // Range up to 2000 (Tom 10-23): past what the client knows of (the landblocks round you) it means "every monster in sight".
    internal const double OutdoorHuntRangeMin = 10, OutdoorHuntRangeMax = 2000, OutdoorHuntRadiusMax = 2000;

    /// <summary>The character's cell and world position (x = east, y = north, as RynthNav's map).</summary>
    private bool TryHuntPosition(out uint cell, out OutdoorHunt.Vec at)
    {
        at = default;
        cell = 0;
        if (!Host.HasGetPlayerPose || !Host.TryGetPlayerPose(out cell, out float lx, out float ly, out float lz, out _, out _, out _, out _))
            return false;
        at = new OutdoorHunt.Vec(((cell >> 24) & 0xFF) * 192.0 + lx, ((cell >> 16) & 0xFF) * 192.0 + ly, lz);
        return true;
    }

    /// <summary>In a dungeon (not a building's rooms, which a walk outdoors may pass through).</summary>
    private bool InDungeon(uint cell) => InDungeonKnown(cell) ?? true;   // can't tell: an indoor cell counts as a dungeon

    /// <summary>In a dungeon; null while the cell data that tells isn't loaded (an indoor cell only).</summary>
    private bool? InDungeonKnown(uint cell)
    {
        if ((cell & 0xFFFF) < 0x0100) return false;
        var cellDat = _raycast?.GeometryLoader?.CellDat;
        if (cellDat == null || !cellDat.IsLoaded) return null;
        _huntDungeonCheck ??= new NavRecoveryPlanner(Host, () => _raycast, () => _objectCache?.GetHazardCells());
        return _huntDungeonCheck.IsDungeonLandblock(cell >> 16, cellDat);
    }

    /// <summary>The building map on the client's cell.dat (null until the dats are open).</summary>
    private BuildingMap? HuntBuildings()
    {
        var cellDat = _raycast?.GeometryLoader?.CellDat;
        if (cellDat == null || !cellDat.IsLoaded) return null;
        if (_huntBuildings == null || !ReferenceEquals(_huntBuildings.CellDat, cellDat))
        {
            _huntDungeonCheck ??= new NavRecoveryPlanner(Host, () => _raycast, () => _objectCache?.GetHazardCells());
            var check = _huntDungeonCheck;
            // The cells' furniture too (the stairs left out): walks round tables and chairs, not through them.
            // The ground's height too: an opening whose foot is a step over it and over the room's floor is a window.
            _huntBuildings = new BuildingMap(cellDat, () => _raycast?.GeometryLoader?.DungeonLOS, lb => check.IsDungeonLandblock(lb, cellDat),
                                             lb => _raycast?.GeometryLoader?.GetDungeonStaticMeshes(lb),
                                             (x, y) => _raycast?.GeometryLoader is { } gl ? gl.GetTerrainZWorld((float)x, (float)y) : double.NaN);
        }
        return _huntBuildings;
    }

    /// <summary>The character's building is known, with a door, and RynthNav plans from a doorstep.</summary>
    private bool HuntKnowsBuilding(uint cell)
    {
        var map = HuntBuildings();
        if (map == null || HuntNavVersion() < 3) return false;
        int b = map.BuildingOf(cell);
        return b != 0 && map.Doors(b).Count > 0;
    }

    /// <summary>
    /// The portal objects the client knows (static and summoned: object class Portal, or an unclassified
    /// object whose item type says portal), for the walks inside buildings to keep out of and the doors
    /// to drop (a portal by a door's step out: RynthNav's way there may end in its circle, since its
    /// goal is always allowed); between doors RynthNav keeps out of portals itself. Read again at most
    /// once a second.
    /// </summary>
    private void RefreshHuntPortals(BuildingMap? map)
    {
        long now = Environment.TickCount64;
        if (now < _huntPortalsAt) return;
        _huntPortalsAt = now + HuntPortalRefreshMs;
        var list = new List<BuildingMap.PortalSpot>();
        if (_objectCache != null && Host.HasGetObjectPosition)
        {
            foreach (var wo in _objectCache.GetLandscapeObjects())
            {
                uint uid = unchecked((uint)wo.Id);
                bool portal = wo.ObjectClass == AcObjectClass.Portal
                    || (wo.ObjectClass == AcObjectClass.Unknown && Host.TryGetItemType(uid, out uint type) && (type & HuntItemTypePortal) != 0);
                if (!portal) continue;
                if (!Host.TryGetObjectPosition(uid, out uint cell, out float x, out float y, out float z) || cell == 0) continue;
                list.Add(new BuildingMap.PortalSpot(uid, ((cell >> 24) & 0xFF) * 192.0 + x, ((cell >> 16) & 0xFF) * 192.0 + y, z));
            }
        }
        list.Sort((a, b) => a.Id.CompareTo(b.Id));   // the same portals in the same order: the walks worked out stay
        _huntPortals = list;   // and the picks keep away from them (RynthAiPlugin.HuntPortals.cs)
        if (map != null) map.Portals = list;
    }

    /// <summary>The "RynthNav.Path" version RynthNav serves (0: not loaded). 3 plans from a building's doorstep while inside.</summary>
    private uint HuntNavVersion()
    {
        if (!Host.HasGetPluginInterface) return 0;
        unsafe
        {
            var t = (RynthNavPathApiV1*)Host.GetPluginInterface(RynthNavPathApiV1.PluginName, RynthNavPathApiV1.InterfaceName, 2);
            return t == null ? 0 : t->Version;
        }
    }

    /// <summary>RynthNav's way from <paramref name="a"/> to <paramref name="b"/> (RynthNav.Path v2), the start left off.
    /// From v3 every start counts as on the landscape (the hunt plans from doorsteps, never from inside a building).</summary>
    private OutdoorHunt.PathResult HuntPath(OutdoorHunt.Vec a, OutdoorHunt.Vec b)
    {
        var none = new OutdoorHunt.PathResult(OutdoorHunt.PathStatus.Unavailable, Array.Empty<OutdoorHunt.Vec>(), 0, 0);
        if (!Host.HasGetPluginInterface) return none;
        double[] buf = new double[HuntMaxCorners * 3];
        double[] info = new double[RynthNavPathApiV1.InfoLength];
        int count = 0;
        int result;
        unsafe
        {
            // Resolved on every call: RynthNav may be missing, or reloaded since last time.
            IntPtr p = Host.GetPluginInterface(RynthNavPathApiV1.PluginName, RynthNavPathApiV1.InterfaceName, 2);
            var t = (RynthNavPathApiV1*)p;
            if (t == null || t->Version < 2 || t->StructSize < (uint)sizeof(RynthNavPathApiV1) || t->FindPathEx == null)
                return none;
            int flags = HuntPathFlags | (t->Version >= 3 ? RynthNavPathApiV1.PathStartOutdoors : 0);
            fixed (double* pts = buf)
            fixed (double* inf = info)
                result = t->FindPathEx(a.X, a.Y, a.Z, b.X, b.Y, b.Z, flags, 0, pts, HuntMaxCorners, &count, inf);
        }
        var status = result switch
        {
            RynthNavPathApiV1.ResultOk => OutdoorHunt.PathStatus.Ok,
            RynthNavPathApiV1.ResultPartial => OutdoorHunt.PathStatus.Partial,
            RynthNavPathApiV1.ResultNoMesh => OutdoorHunt.PathStatus.NoMesh,
            _ => OutdoorHunt.PathStatus.NoPath,
        };
        var corners = new List<OutdoorHunt.Vec>(Math.Max(0, count - 1));
        for (int i = 1; i < count; i++)   // corner 0 is the start
            corners.Add(new OutdoorHunt.Vec(buf[i * 3], buf[i * 3 + 1], buf[i * 3 + 2]));
        return new OutdoorHunt.PathResult(status, corners, info[0], info[5]);
    }

    /// <summary>HuntRaycast's answer when RynthNav (v2 or later) isn't loaded.</summary>
    internal const int HuntRayUnavailable = -2;

    /// <summary>
    /// RynthNav's raycast (RynthNav.Path v2): RayClear when walking straight from (ax, ay, az) to (bx, by, bz), world
    /// units, stays on the navmesh (the agent radius from every wall it knows), RayBlocked when a wall, building, drop
    /// or the mesh's edge is in the way, ResultNoMesh off the landscape mesh (a building's cells, a dungeon), or
    /// <see cref="HuntRayUnavailable"/>. The navigation engine's corner gate asks it on hunt walks, planned GoTo
    /// walks and navmesh detours (NavigationEngine.NavmeshRaycast), as RynthNav's own walker does (PathFollow.Advance).
    /// </summary>
    internal int HuntRaycast(double ax, double ay, double az, double bx, double by, double bz)
    {
        if (!Host.HasGetPluginInterface) return HuntRayUnavailable;
        unsafe
        {
            // Resolved on every call, as HuntPath.
            var t = (RynthNavPathApiV1*)Host.GetPluginInterface(RynthNavPathApiV1.PluginName, RynthNavPathApiV1.InterfaceName, 2);
            if (t == null || t->Version < 2 || t->StructSize < (uint)sizeof(RynthNavPathApiV1) || t->Raycast == null)
                return HuntRayUnavailable;
            return t->Raycast(ax, ay, az, bx, by, bz);
        }
    }
}

/// <summary>The decision half of the hunt starting again with the macro (pure, for the tests).</summary>
internal static class HuntResume
{
    internal enum Step
    {
        /// <summary>Not yet: the macro is still off, a death's steps run, or the character is in portal space.</summary>
        Wait,
        /// <summary>Start the hunt again from here.</summary>
        Start,
        /// <summary>Another route was loaded while it was off: forget it.</summary>
        DropRoute,
    }

    internal static Step Decide(bool macroRunning, bool routeReplaced, bool deathStepsBusy, bool portaling)
    {
        if (routeReplaced) return Step.DropRoute;
        if (!macroRunning || deathStepsBusy || portaling) return Step.Wait;
        return Step.Start;
    }
}
