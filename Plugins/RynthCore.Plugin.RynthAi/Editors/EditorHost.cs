// ============================================================================
//  RynthAi - Editors/EditorHost.cs
//  What the Meta and Loot Editor windows (moved from RynthCore's engine,
//  2026-12-10) need from around them, by the engine's names so the moved code
//  reads as it did there:
//
//   RynthTheme / ImGuiFonts / UiFont   the player's colour theme and the engine's
//                                      baked fonts, through RynthUi (plugin API v89+)
//   PhosphorIcons                      RynthIcons' glyphs (the ones the editors use)
//   PanelColumnStore                   column widths and the Compact switch, in
//                                      RynthAi's editor_layout.txt
//   RynthLog.UI                        the RynthCore log, "[RynthAi] Editors:"
//   IImGuiPanel                        OnShown / OnHidden / Draw, called by EditorWindows
//   EditorHost                         the host, its grip room, the drop target and
//                                      the panel open / toggle calls
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using ImGuiNET;
using RynthCore.Plugin.Shared.RynthUi;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi.Editors;

/// <summary>The host and the few engine services the editors use. Set in RynthAiPlugin.Initialize.</summary>
internal static class EditorHost
{
    private static RynthCoreHost? _host;

    public static void Init(RynthCoreHost host, IEditorBackend backend)
    {
        _host = host;
        Backend = backend;
        UiSources.EnsureRegistered();
    }

    public static RynthCoreHost? Host => _host;

    /// <summary>RynthAi's side of the editors' data (null before Initialize).</summary>
    public static IEditorBackend? Backend { get; private set; }

    /// <summary>
    /// The room the engine's resize grip takes at the bottom right of an edge-to-edge window's body
    /// (the engine's ImGuiPanelHost.BodyGripReserve: a 16 px grip and 1 px, at the panel's text size).
    /// </summary>
    public static float BodyGripReserve => 17f * TextScale;

    /// <summary>The panel's text size as a factor (the baked 11 px font's size / 11).</summary>
    public static float TextScale
    {
        get
        {
            float px = RynthUi.Font(RynthUiFont.Ui11).FontSize;
            return px > 0 ? px / 11f : 1f;
        }
    }

    /// <summary>The window titled <paramref name="title"/> is open (false on an engine without plugin windows).</summary>
    public static bool IsOpen(string title) => _host is { HasSetPanelOpen: true } h && h.SetPanelOpen(title, RynthPanelOpen.Ask) == 1;

    public static void Toggle(string title)
    {
        if (_host is { HasSetPanelOpen: true } h) h.SetPanelOpen(title, RynthPanelOpen.Toggle);
    }

    public static void Open(string title)
    {
        if (_host is { HasSetPanelOpen: true } h) h.SetPanelOpen(title, RynthPanelOpen.Open);
    }

    /// <summary>The cimgui module ImGui.NET is bound to (the engine's RynthCore.cimgui.dll, else cimgui.dll).</summary>
    public static IntPtr ImGuiNativeHandle
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return System.Runtime.InteropServices.NativeLibrary.TryLoad("cimgui", typeof(ImGuiNET.ImGui).Assembly, null, out IntPtr h) ? h : IntPtr.Zero;
            IntPtr m = GetModuleHandleA("RynthCore.cimgui.dll");
            return m != IntPtr.Zero ? m : GetModuleHandleA("cimgui.dll");
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern IntPtr GetModuleHandleA(string name);

    /// <summary>An object's name, or false (and "") when the engine doesn't know it.</summary>
    public static bool TryGetObjectName(uint id, out string name)
    {
        name = string.Empty;
        if (_host is not { HasGetObjectName: true } h) return false;
        if (!h.TryGetObjectName(id, out string? n) || n == null) return false;
        name = n;
        return true;
    }

    /// <summary>
    /// The engine's drop target (plugin API v90): an item dragged out of AC's UI and let go over
    /// <paramref name="min"/>-<paramref name="max"/> while <paramref name="accepting"/>. Returns the
    /// item dropped (0 none); <paramref name="dragging"/>: AC is dragging an item now. Every frame
    /// the window draws.
    /// </summary>
    public static void RemoteCommand(string action, string value) => Backend?.RemoteCommand(action, value);

    public static uint DropTarget(string window, Vector2 min, Vector2 max, bool accepting, out bool dragging)
    {
        dragging = false;
        if (_host is not { HasDropTargets: true } h) return 0;
        return h.DropTarget(window, min, max, accepting, out dragging);
    }
}

/// <summary>A window body the plugin draws: what the engine's panel host called on its faces.</summary>
internal interface IImGuiPanel
{
    void OnShown();
    void OnHidden();
    void Draw();
}

/// <summary>The player's colour theme, by the engine's RynthTheme names (ABGR).</summary>
internal static class RynthTheme
{
    public static uint Accent => RynthUi.Accent;
    public static uint Highlight => RynthUi.Highlight;
    /// <summary>The engine's MuteAlt is what plugins get as TextMuted.</summary>
    public static uint MuteAlt => RynthUi.Mute;
    public static uint Text => RynthUi.Text;
    public static uint Background => RynthUi.Background;
    public static uint Field => RynthUi.Field;
    public static uint RowAlt => RynthUi.RowAlt;
    public static uint Button => RynthUi.ButtonFill;
    public static uint Border => RynthUi.Border;
    public static uint Selected => RynthUi.Selected;
    public static uint AccentFill => RynthUi.AccentFill;
    public static uint BoxBg => RynthUi.Color(RynthUiColor.BoxBg);
    public static uint BarButtonBorder => RynthUi.Border;
    public static uint DashBorder => RynthUi.Border;

    /// <summary>ARGB (the engine's palette literals) to ImGui's ABGR.</summary>
    public static uint Argb(uint argb) => RynthUi.Argb(argb);

    /// <summary>ARGB to a Vector4.</summary>
    public static Vector4 Vec(uint argb) => new(
        ((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f, ((argb >> 24) & 0xFF) / 255f);

    /// <summary>ABGR to a Vector4.</summary>
    public static Vector4 VecOf(uint abgr) => ImGui.ColorConvertU32ToFloat4(abgr);

    public static uint WithAlpha(uint abgr, uint alpha) => (abgr & 0x00FFFFFF) | (alpha << 24);
}

/// <summary>The engine's fonts the editors use (UiFont), by its names.</summary>
internal enum UiFont { Ui9, Ui10, Ui11, Ui14, UiBold11, UiBold14, NarrowBold11, Code12 }

internal static class ImGuiFonts
{
    public static ImFontPtr Get(UiFont font) => RynthUi.Font(font switch
    {
        UiFont.Ui9 => RynthUiFont.Ui9,
        UiFont.Ui10 => RynthUiFont.Ui10,
        UiFont.Ui14 => RynthUiFont.Ui14,
        UiFont.UiBold11 => RynthUiFont.UiBold11,
        UiFont.UiBold14 => RynthUiFont.UiBold14,
        UiFont.NarrowBold11 => RynthUiFont.NarrowBold11,
        UiFont.Code12 => RynthUiFont.Mono12,   // plugins get Mono12 for the engine's code font
        _ => RynthUiFont.Ui11,
    });
}

/// <summary>The engine's PhosphorIcons.DrawCentered (the glyphs themselves are RynthIcons').</summary>
internal static class PhosphorIcons
{
    public static void DrawCentered(ImDrawListPtr dl, ImFontPtr font, string glyph, Vector2 min, Vector2 size, uint color) =>
        RynthUi.DrawCentered(dl, font, glyph, min, size, color);

    /// <summary>DrawCentered at <paramref name="px"/> pixels instead of the font's own size; the glyph box scales with it.</summary>
    public static unsafe void DrawCentered(ImDrawListPtr dl, ImFontPtr font, float px, string glyph, Vector2 min, Vector2 size, uint color)
    {
        if (glyph.Length == 0 || px <= 0) return;
        float k = font.FontSize > 0 ? px / font.FontSize : 1f;
        Vector2 centre;
        // ImFontGlyph (1.91): a 4-byte bitfield, AdvanceX, then X0 Y0 X1 Y1 (read by offset).
        byte* g = font.NativePtr == null ? null : (byte*)ImGuiNative.ImFont_FindGlyphNoFallback(font.NativePtr, glyph[0]);
        if (g != null && glyph.Length == 1)
        {
            float* box = (float*)(g + 8);
            centre = new Vector2((box[0] + box[2]) * 0.5f, (box[1] + box[3]) * 0.5f) * k;
        }
        else
            centre = font.CalcTextSizeA(px, float.MaxValue, 0f, glyph) * 0.5f;
        Vector2 at = min + size * 0.5f - centre;
        dl.AddText(font, px, new Vector2(MathF.Round(at.X), MathF.Round(at.Y)), color, glyph);
    }
}

/// <summary>
/// The engine's ImGuiTextFocus marks a text box as holding the keyboard one frame before
/// io.WantTextInput does. A plugin window has io.WantTextInput only (as every plugin window).
/// </summary>
internal static class ImGuiTextFocus
{
    public static void NoteActive(string id) { }
}

/// <summary>Spell names for the meta rules' text: RynthAi's own spell table.</summary>
internal static class PortalSpellTable
{
    public static bool Ready => true;
    public static void EnsureLoadQueued() { }

    public static bool TryGetName(uint spellId, out string name)
    {
        name = SpellDatabase.GetSpellName((int)spellId);
        return !name.StartsWith("Unknown Spell", StringComparison.Ordinal);
    }
}

/// <summary>The player's position for the Landblock / Landcell conditions' Set current.</summary>
internal static class PlayerPhysicsHooks
{
    public static bool TryGetPlayerPoseSnapshot(out uint cell, out float x, out float y, out float z,
        out float qw, out float qx, out float qy, out float qz)
    {
        cell = 0; x = y = z = qw = qx = qy = qz = 0;
        return EditorHost.Host is { } h && h.TryGetPlayerPose(out cell, out x, out y, out z, out qw, out qx, out qy, out qz);
    }
}

/// <summary>
/// Column widths and switches the editors keep (the engine kept them in panel_state.txt), in
/// RynthAi's editor_layout.txt ("key=value" lines). Render thread.
/// </summary>
internal static class PanelColumnStore
{
    private static Dictionary<string, float>? _values;
    private static string FilePath => Path.Combine(RynthCore.Install.RynthInstallPaths.RynthAiDir, "editor_layout.txt");

    public static float Get(string key, float fallback)
    {
        Load();
        return _values!.TryGetValue(key, out float v) ? v : fallback;
    }

    public static void Set(string key, float value)
    {
        Load();
        if (_values!.TryGetValue(key, out float old) && old == value) return;
        _values[key] = value;
        try
        {
            var sb = new StringBuilder();
            foreach (var (k, v) in _values) sb.Append(k).Append('=').Append(v.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, sb.ToString());
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) { RynthLog.UI($"couldn't save {FilePath}: {ex.Message}"); }
    }

    private static void Load()
    {
        if (_values != null) return;
        _values = new Dictionary<string, float>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(FilePath)) return;
            foreach (string line in File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (float.TryParse(line.AsSpan(eq + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                    _values[line[..eq]] = v;
            }
        }
        catch { }
    }
}

/// <summary>The editors' log lines go to the RynthCore log.</summary>
internal static class RynthLog
{
    public static void UI(string message) => EditorHost.Host?.Log("[RynthAi] Editors: " + message);
}
