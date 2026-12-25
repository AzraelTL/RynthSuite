// ============================================================================
//  RynthVision - Ui/VisionWindow.Markers.cs
//  The Vision window's Markers tab (2026-12-21): show them or not, how far,
//  a name and a colour for the next one, Mark here / Mark selected, and this
//  server's markers, nearest first. Clicking one picks it: its name goes in the
//  box for Rename, and the colours change it. Draws the tick's MarkersView and
//  queues every change (RynthVisionPlugin.Markers.cs).
// ============================================================================

using System;
using System.Numerics;
using ImGuiNET;
using RynthCore.Plugin.RynthVision.Markers;
using RynthCore.Plugin.Shared;
using RynthCore.PluginSdk;
using RynthCore.Plugin.Shared.RynthUi;
using static RynthCore.Plugin.Shared.RynthUi.RynthUi;

namespace RynthCore.Plugin.RynthVision.Ui;

internal sealed partial class VisionWindow
{
    private string _markName = "", _markPicked = "";
    private uint _markColor = MarkerColors.Default;
    private int? _dragMarkRange;

    private void DrawMarkers(float w, float room)
    {
        MarkersView view = _plugin.MarkersState;
        SeenMarker? picked = null;
        foreach (SeenMarker s in view.Markers)
            if (s.Marker.Id == _markPicked) { picked = s; break; }
        if (picked == null) _markPicked = "";

        ImGui.BeginChild("##vision_markers", new Vector2(w, room));
        float cw = ImGui.GetContentRegionAvail().X - Px(4), h = Px(22), gap = Px(4);

        Header("World markers");
        ImGui.PushStyleColor(ImGuiCol.FrameBg, ButtonFill);
        ImGui.PushStyleColor(ImGuiCol.CheckMark, Accent);
        ImGui.PushStyleColor(ImGuiCol.SliderGrab, Accent);
        ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, Highlight);
        bool show = view.Show;
        if (ImGui.Checkbox("Show markers", ref show)) { bool on = show; _plugin.QueueSettingsChange(st => st.ShowMarkers = on); }
        int range = _dragMarkRange ?? view.Range;
        ImGui.SetNextItemWidth(cw);
        ImGui.SliderInt("##mark_range", ref range, VisionSettings.MinMarkerRange, VisionSettings.MaxMarkerRange, "seen within %d yd", ImGuiSliderFlags.AlwaysClamp);
        bool held = ImGui.IsItemActive();
        if (ImGui.IsItemDeactivatedAfterEdit()) { int yd = range; _plugin.QueueSettingsChange(st => st.MarkerRange = yd); }
        _dragMarkRange = held ? range : null;
        ImGui.PopStyleColor(4);

        Header(picked is { } pk ? "Change: " + pk.Marker.Name : "New marker");
        Vector2 p = ImGui.GetCursorScreenPos();
        TextBox("##mark_name", ref _markName, p, cw, "Name (optional)", out _, maxLength: MarkerStore.MaxName);
        NextLine(p, h + gap);

        // Colours: for the next marker, or the picked one's.
        p = ImGui.GetCursorScreenPos();
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        uint current = picked?.Marker.Color ?? _markColor;
        float side = MathF.Min(h, (cw - gap * (MarkerColors.Presets.Length - 1)) / MarkerColors.Presets.Length);
        for (int i = 0; i < MarkerColors.Presets.Length; i++)
        {
            (string name, uint argb) = MarkerColors.Presets[i];
            Vector2 at = new(p.X + i * (side + gap), p.Y);
            ImGui.PushID(i);
            ImGui.SetCursorScreenPos(at);
            bool click = ImGui.InvisibleButton("##mark_color", new Vector2(side, side));
            SafeImGui.SetItemTooltip(name);
            ImGui.PopID();
            dl.AddRectFilled(at, at + new Vector2(side, side), Argb(argb), 3);
            dl.AddRect(at, at + new Vector2(side, side), current == argb ? Text : Border, 3, ImDrawFlags.None, current == argb ? 2f : 1f);
            if (!click) continue;
            _markColor = argb;
            if (picked is { } c) _plugin.QueueMarkRecolor(c.Marker.Id, argb);
        }
        NextLine(p, side + gap);

        p = ImGui.GetCursorScreenPos();
        float bw = MathF.Floor((cw - gap) / 2);
        if (picked is { } sel)
        {
            if (Button("##mark_rename", "Rename", p, new Vector2(bw, Px(24)), Text, ButtonFill) && MarkerStore.Clean(_markName).Length > 0)
                _plugin.QueueMarkRename(sel.Marker.Id, _markName);
            if (Button("##mark_done", "Done", new Vector2(p.X + bw + gap, p.Y), new Vector2(bw, Px(24)), Text, ButtonFill)) Unpick();
        }
        else
        {
            if (Button("##mark_here", "Mark here", p, new Vector2(bw, Px(24)), Text, AccentFill)) { _plugin.QueueMarkHere(_markName, _markColor, false); _markName = ""; }
            SafeImGui.SetItemTooltip("Marks where you stand (/rv mark <name>).");
            if (Button("##mark_target", "Mark selected", new Vector2(p.X + bw + gap, p.Y), new Vector2(bw, Px(24)), Text, ButtonFill)) { _plugin.QueueMarkHere(_markName, _markColor, true); _markName = ""; }
            SafeImGui.SetItemTooltip("Marks where the selected object stands; without a name it takes the object's (/rv mark target).");
        }
        NextLine(p, Px(28));

        Header(view.Server.Length > 0 ? $"On {view.Server} ({view.Markers.Count})" : "Not in the world yet");
        if (view.Server.Length > 0 && view.Markers.Count == 0) Label("None yet: Mark here marks where you stand.", Mute);
        foreach (SeenMarker s in view.Markers)
        {
            WorldMarker m = s.Marker;
            bool isPicked = m.Id == _markPicked;
            ImGui.PushID(m.Id);
            p = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(p);
            bool click = ImGui.InvisibleButton("##row", new Vector2(cw - h - gap, h));
            if (isPicked || ImGui.IsItemHovered()) dl.AddRectFilled(p, p + new Vector2(cw - h - gap, h), isPicked ? Selected : ButtonFill, 3);
            SafeImGui.SetItemTooltip(m.Name + "\nClick to rename it or change its colour.");
            float ty = p.Y + (h - ImGui.GetFontSize()) * 0.5f;
            dl.AddRectFilled(p + new Vector2(Px(5), Px(6)), p + new Vector2(Px(15), Px(16)), Argb(m.Color), 2);
            string far = float.IsFinite(s.Distance) ? $"{s.Distance:F0} yd" : "elsewhere";
            float farX = p.X + cw - h - gap - ImGui.CalcTextSize(far).X - Px(6);
            dl.PushClipRect(p, new Vector2(farX - Px(4), p.Y + h), true);
            dl.AddText(new Vector2(p.X + Px(21), ty), Text, m.Name);
            dl.PopClipRect();
            dl.AddText(new Vector2(farX, ty), Mute, far);
            if (click)
            {
                if (isPicked) Unpick();
                else { _markPicked = m.Id; _markName = m.Name; }
            }
            if (IconButton("##mark_remove", RynthIcons.Trash, new Vector2(p.X + cw - h, p.Y), new Vector2(h, h), Mute, ButtonFill, font: RynthUiFont.Ui11))
                _plugin.QueueMarkRemove(m.Id);
            SafeImGui.SetItemTooltip("Remove this marker.");
            ImGui.PopID();
            NextLine(p, h + Px(3));
        }
        ImGui.EndChild();
    }

    private void Unpick() { _markPicked = ""; _markName = ""; }
}
