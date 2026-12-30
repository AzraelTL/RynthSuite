// ============================================================================
//  RynthAi - RynthAiPlugin.CampWindow.cs
//  The Camp window (2026-11-01; buttons first, commands as extras): right-click
//  the dashboard's Camp key, or /ra camp panel.
//
//    Start / Stop camping here
//    the status    what it is doing, the chosen spot, why it waits
//    Mark this spot, the spot list (marked and learned; free or taken by a
//    player; distance; the chosen one; Forget on each)
//    the settings  Empty Radius, Fight Radius, Loot Reach, Fellows count
//  RynthUi's colours and 14 pt text, resizable, its size remembered (as the
//  Outdoor Hunt window). Render thread: it draws the tick's CampView, the
//  sliders write the live settings (the autosave keeps them), the buttons go to
//  the plugin tick.
// ============================================================================
using System;
using System.Numerics;
using ImGuiNET;
using RynthCore.Plugin.RynthAi.Camp;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.PluginSdk;
using Ui = RynthCore.Plugin.Shared.RynthUi.RynthUi;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private volatile bool _campPanelOpen;

    public void ToggleCampPanel() => _campPanelOpen = !_campPanelOpen;
    internal bool CampPanelOpen => _campPanelOpen;

    private void RenderCampWindow()
    {
        if (!_campPanelOpen) return;
        var s = _dashboard?.Settings;
        if (s == null) return;
        float k = Math.Max(0.5f, Ui.Font(RynthUiFont.Ui14).FontSize / 14f);
        ImGui.SetNextWindowSize(new Vector2(500 * k, 520 * k), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(340 * k, 260 * k), new Vector2(1600 * k, 1400 * k));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Ui.WithAlpha(Ui.Background, 0xF2));
        ImGui.PushStyleColor(ImGuiCol.TitleBg, Ui.Color(RynthUiColor.TitleBar));
        ImGui.PushStyleColor(ImGuiCol.TitleBgActive, Ui.Color(RynthUiColor.TitleBar));
        ImGui.PushStyleColor(ImGuiCol.Border, Ui.Accent);
        ImGui.PushStyleColor(ImGuiCol.Text, Ui.Text);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12 * k, 10 * k));
        bool open = true;
        bool visible = ImGui.Begin("Camp##rynthcamp", ref open, ImGuiWindowFlags.NoCollapse);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(5);
        if (!open) _campPanelOpen = false;
        if (!visible) { ImGui.End(); return; }
        try
        {
            using (Ui.PushFont(RynthUiFont.Ui14))
                CampWindowBody(s, k);
        }
        finally { ImGui.End(); }
    }

    private void CampWindowBody(LegacyUiSettings s, float k)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8 * k, 5 * k));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8 * k, 6 * k));
        try
        {
            CampView? v = _campView;
            bool on = v?.Active ?? _campActiveFlag;
            bool inDungeon = v?.InDungeon == true;

            if (ImGui.Button(on ? "Stop camping##camp_toggle" : "Start camping here##camp_toggle", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
                QueueDashAction(ToggleCamp);
            SafeImGui.SetItemTooltip(on
                ? "Stop Camp (and the macro, if Camp started it). Also: /ra camp off"
                : "Choose a free spot in this dungeon, walk there once and hold it. Also: /ra camp on");

            // Status, in colour on its own line, then why.
            string status = v?.Status ?? "Off.";
            uint col = !on ? Ui.Mute : v?.State == "Holding" ? Ui.Green : v?.State == "Walking" ? Ui.Accent : Ui.Highlight;
            using (Ui.PushFont(RynthUiFont.UiBold14)) CampWrapped(status, col);
            if (v != null && v.Detail.Length > 0) CampWrapped(v.Detail, Ui.Text);
            if (!inDungeon)
            {
                CampWrapped("Camp works inside a dungeon. Its spots are kept per server and dungeon.", Ui.Mute);
                return;
            }
            ImGui.Separator();

            // Spots.
            using (Ui.PushFont(RynthUiFont.UiBold14))
                ImGui.TextUnformatted($"Spots in this dungeon (0x{v!.Landblock:X4})");
            float avail = ImGui.GetContentRegionAvail().X;
            if (ImGui.Button("Mark this spot##camp_mark", new Vector2(avail, 0)))
                QueueDashAction(() => CampMarkHere(""));
            SafeImGui.SetItemTooltip("The spot you stand on is a camp spot of this dungeon (saved for this server). Also: /ra camp mark [name]");

            if (v.Rows.Count == 0)
            {
                CampWrapped("None yet. Stand on a spot and press Mark this spot, or leave Camp on (or this window open) while monsters appear: "
                    + $"spawn points seen {CampPlanner.MinSightings} times or more become spots.", Ui.Mute);
            }
            else
            {
                float lineH = ImGui.GetTextLineHeightWithSpacing();
                float h = Math.Clamp(v.Rows.Count * lineH * 2.3f + 10 * k, lineH * 3, Math.Max(lineH * 3, ImGui.GetContentRegionAvail().Y - 230 * k));
                ImGui.PushStyleColor(ImGuiCol.ChildBg, Ui.Field);
                ImGui.BeginChild("##camp_spots", new Vector2(0, h), ImGuiChildFlags.Borders);
                ImGui.PopStyleColor();
                try
                {
                    for (int i = 0; i < v.Rows.Count; i++)
                    {
                        var r = v.Rows[i];
                        string forget = "Forget##camp_forget_" + i;
                        float fw = ImGui.CalcTextSize("Forget").X + 18 * k;
                        float textW = ImGui.GetContentRegionAvail().X - fw - 8 * k;
                        float rightX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - fw;
                        using (Ui.PushFont(RynthUiFont.UiBold14))
                        {
                            ImGui.PushStyleColor(ImGuiCol.Text, r.Chosen ? Ui.Accent : Ui.Text);
                            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Math.Max(40 * k, textW));
                            SafeImGui.TextWrapped((r.Chosen ? "> " : "") + r.Label);
                            ImGui.PopTextWrapPos();
                            ImGui.PopStyleColor();
                        }
                        ImGui.SameLine(Math.Max(0, rightX));
                        string key = r.Key;
                        if (ImGui.Button(forget, new Vector2(fw, 0)))
                            QueueDashAction(() => CampForget(key));
                        SafeImGui.SetItemTooltip(r.Marked ? "Forget this marked spot. Also: /ra camp forget " + r.Id
                            : "Forget this learned spot: it isn't offered again in this dungeon. Also: /ra camp forget " + r.Id);
                        string state = r.Players > 0 ? $"taken: {r.Players} player{(r.Players == 1 ? "" : "s")} within {s.CampEmptyRadiusYd:0} yd" : "free";
                        if (r.Unreachable) state += ", can't walk there this session";
                        CampWrapped($"{state} · {r.Distance:0} yd away · {r.Note}", r.Players > 0 ? Ui.Red : r.Unreachable ? Ui.Highlight : Ui.Green);
                        if (i < v.Rows.Count - 1) ImGui.Separator();
                    }
                }
                finally { ImGui.EndChild(); }
            }
            CampWrapped($"Learning: {v.SpawnPoints} spawn point{(v.SpawnPoints == 1 ? "" : "s")}, {v.Sightings} sighting{(v.Sightings == 1 ? "" : "s")}"
                + (v.MapLoaded ? "." : " (the dungeon map isn't loaded yet: learned spots stand at their centre for now)."), Ui.Mute);
            ImGui.Separator();

            // Settings.
            float radius = s.CampEmptyRadiusYd;
            if (CampSlider("Empty Radius", "##camp_radius", ref radius, CampRadiusMin, CampRadiusMax, "%.0f yd", k))
                s.CampEmptyRadiusYd = radius;
            CampWrapped("Another player this close to a spot takes it. One who comes after Camp is holding a spot doesn't move it.", Ui.Text);

            float fight = s.CampFightRadiusYd;
            if (CampSlider("Fight Radius", "##camp_fight", ref fight, 0f, 60f, fight < 1f ? "Monster Range" : "%.0f yd", k))
                s.CampFightRadiusYd = fight < 1f ? 0f : fight;
            CampWrapped("Holding a spot: monsters farther than this from it are left alone (melee doesn't chase out of the room). 0: only Monster Range.", Ui.Text);

            float reach = s.CampLootReachYd;
            if (CampSlider("Loot Reach", "##camp_loot", ref reach, 1f, 30f, "%.0f yd", k))
                s.CampLootReachYd = reach;
            CampWrapped("Holding a spot: only corpses this close to it are looted, so looting doesn't walk away.", Ui.Text);

            bool fellows = s.CampFellowsCount;
            if (ImGui.Checkbox("Fellows count as other players##camp_fellows", ref fellows))
                s.CampFellowsCount = fellows;
            SafeImGui.SetItemTooltip("On: any other player takes a spot. Off: your fellowship can share one.");
            CampWrapped("Ctrl+click a slider to type a number. Spots file: " + v.FilePath, Ui.Mute);
        }
        finally { ImGui.PopStyleVar(2); }
    }

    /// <summary>A bold label, then a slider across the window. True when the value changed.</summary>
    private static bool CampSlider(string label, string id, ref float value, float min, float max, string format, float k)
    {
        using (Ui.PushFont(RynthUiFont.UiBold14)) ImGui.TextUnformatted(label);
        ImGui.SetNextItemWidth(Math.Max(80 * k, ImGui.GetContentRegionAvail().X));
        return ImGui.SliderFloat(id, ref value, min, max, format);
    }

    private static void CampWrapped(string text, uint color)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        SafeImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }
}
