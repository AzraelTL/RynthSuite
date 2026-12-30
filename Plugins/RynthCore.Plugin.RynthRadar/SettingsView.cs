// RynthRadar - SettingsView.cs
// The "Radar Settings" window (12-29): what the radar shows, its labels and extras, the dots' size, and a colour for
// each kind of dot. Opened by the gear at the radar's bottom-left corner, a right click on the radar, or /radar settings.
// Every change is kept at once (Settings.Changed; the file is written a moment later).
using System;
using System.Numerics;
using ImGuiNET;
using RynthCore.Plugin.Shared;

namespace RynthRadar
{
    internal sealed class SettingsView
    {
        private static bool Box(Settings set, string label, ref bool v, string tip = null)
        {
            bool hit = ImGui.Checkbox(label, ref v);
            if (hit) set.Changed();
            if (tip != null && ImGui.IsItemHovered()) SafeImGui.SetTooltip(tip);
            return hit;
        }

        public void Draw(Settings set, Palette pal)
        {
            pal.Update(set);
            if (ImGui.BeginTabBar("##radarsettings"))
            {
                if (ImGui.BeginTabItem("Show"))
                {
                    try { Show(set); } finally { ImGui.EndTabItem(); }
                }
                if (ImGui.BeginTabItem("Colours"))
                {
                    try { Colours(set, pal); } finally { ImGui.EndTabItem(); }
                }
                ImGui.EndTabBar();
            }
        }

        private static void Show(Settings set)
        {
            SafeImGui.TextDisabled("Dots");
            Box(set, "Monsters", ref set.ShowMonsters); ImGui.SameLine(170f);
            Box(set, "Players", ref set.ShowPlayers);
            Box(set, "NPCs", ref set.ShowNpcs); ImGui.SameLine(170f);
            Box(set, "Vendors", ref set.ShowVendors);
            Box(set, "Portals", ref set.ShowPortals); ImGui.SameLine(170f);
            Box(set, "Doors", ref set.ShowDoors);
            Box(set, "Corpses", ref set.ShowCorpses); ImGui.SameLine(170f);
            Box(set, "Lifestones", ref set.ShowLifestones);
            ImGui.SetNextItemWidth(180f);
            float size = set.DotSize;
            if (ImGui.SliderFloat("Dot size", ref size, 0.5f, 3f, "%.1fx")) { set.DotSize = Math.Max(0.5f, Math.Min(3f, size)); set.Changed(); }

            ImGui.Separator();
            SafeImGui.TextDisabled("Labels");
            Box(set, "Portal names", ref set.PortalLabels, "The name beside each portal near you.");
            Box(set, "Place names", ref set.PlaceLabels, "Towns and portals from your own places list (places.tsv), outdoors.");
            Box(set, "Player names", ref set.PlayerNames, "Each player's name beside their dot, where there is room.");
            Box(set, "Name under the mouse", ref set.HoverNames, "The name of the dot the mouse is on.");

            ImGui.Separator();
            SafeImGui.TextDisabled("Extras");
            Box(set, "Distance rings", ref set.RangeRings, "The rings round you with their distances.");
            Box(set, "Arrows on the rim", ref set.RimMarks, "Small arrows on the rim for things past the edge (up to 300 m).");
            Box(set, "Selection ring", ref set.SelectionRing, "A ring on whatever you have selected in game.");
            Box(set, "Day and night clock", ref set.Clock, "The sun or moon and the minutes left, top right.");
            Box(set, "Coordinates plate", ref set.Plate, "The plate under the radar: your coordinates (click to copy) or the dungeon's name.");

            ImGui.Separator();
            SafeImGui.TextDisabled("Map");
            Box(set, "North up", ref set.NorthUp, "Off: the way you face is up.");
            Box(set, "Yards and miles", ref set.Imperial, "Off: metres and kilometres.");
            Box(set, "Dungeons: levels above too", ref set.AllLevels, "Also draws the levels above yours, faintly.");
        }

        private static void Colours(Settings set, Palette pal)
        {
            const ImGuiColorEditFlags flags = ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoAlpha;
            foreach ((string key, string label) in Settings.ColorKeys)
            {
                uint abgr = pal.Shown(key);
                var v = new Vector3((abgr & 0xFF) / 255f, ((abgr >> 8) & 0xFF) / 255f, ((abgr >> 16) & 0xFF) / 255f);
                if (ImGui.ColorEdit3(label + "##c_" + key, ref v, flags))
                    set.SetColor(key, Palette.ToRgb(v));
            }
            ImGui.Spacing();
            if (ImGui.Button("Reset colours")) set.ResetColors();
            if (ImGui.IsItemHovered()) SafeImGui.SetTooltip("Every colour back to the radar's own.");
            SafeImGui.TextDisabled("Click a swatch to change that colour.");
        }
    }
}
