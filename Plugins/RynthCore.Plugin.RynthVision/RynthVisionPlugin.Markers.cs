// ============================================================================
//  RynthVision - RynthVisionPlugin.Markers.cs
//  World markers (2026-12-21; Markers/WorldMarkers.cs): the tick owns the store
//  and draws each marker near the player as a ring on its spot with a pole in
//  the middle (Nav3D, like the other overlays); the render thread writes the
//  names over them. /rv mark and the Vision window's Markers tab queue changes
//  for the tick. Each change is saved at once, merged with what other clients
//  wrote; their changes are taken in when the file moves (looked at every 10 s).
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using ImGuiNET;
using RynthCore.Plugin.RynthVision.Markers;
using RynthCore.Plugin.RynthVision.Overlays;
using RynthCore.Plugin.RynthVision.Ui;
using RynthCore.PluginSdk;
using RynthCore.Plugin.Shared.RynthUi;

namespace RynthCore.Plugin.RynthVision;

/// <summary>What the Markers tab shows, as the tick last published it: this server's markers, those in reach first.</summary>
internal sealed record MarkersView(string Server, IReadOnlyList<SeenMarker> Markers, bool Show, int Range);

public sealed partial class RynthVisionPlugin
{
    private const int MaxDrawnMarkers = 48;
    private const long MarkerFileCheckMs = 10_000, MarkersViewMs = 500;
    private const float PoleHeight = 2.6f, PoleHalf = 0.05f, MarkerRing = 0.9f, NoPoleWithin = 3f;

    private MarkerStore _markers = new();
    private List<WorldMarker> _serverMarkers = new();   // this server's, replaced when the store or the server changes
    private string _serverMarkersKey = "", _markerServer = "";
    private DateTime _markerFileUtc;
    private long _nextMarkerFileMs, _nextMarkersViewMs;
    private readonly List<SeenMarker> _drawnMarkers = new();
    private uint _markerCell;
    private float _markerX, _markerY, _markerZ;
    private bool _markerInWorld;

    // For the render thread.
    private volatile WorldMarker[] _labels = Array.Empty<WorldMarker>();
    private volatile MarkersView _markersView = new("", Array.Empty<SeenMarker>(), true, 150);

    internal MarkersView MarkersState => _markersView;

    private static string MarkersPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RynthCore", "rynthvision-markers.txt");

    private void LoadMarkers() => TakeInMarkerFile();

    private void ResetMarkerServer() { _markerServer = ""; _nextMarkersViewMs = 0; }

    private void TakeInMarkerFile()
    {
        try
        {
            string path = MarkersPath;
            if (!File.Exists(path)) return;
            DateTime t = File.GetLastWriteTimeUtc(path);
            if (t == _markerFileUtc) return;
            string text = File.ReadAllText(path);
            _markerFileUtc = t;
            _markers.MergeFrom(MarkerStore.Parse(text));
        }
        catch (Exception ex) { Host.Log("[RynthVision] markers: " + ex.Message); }
    }

    private void SaveMarkers()
    {
        try
        {
            _markerFileUtc = default;
            TakeInMarkerFile();
            string path = MarkersPath, tmp = path + "." + Environment.ProcessId + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(tmp, _markers.Serialize());
            File.Move(tmp, path, overwrite: true);
            _markerFileUtc = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) { Host.Log("[RynthVision] saving markers: " + ex.Message); }
    }

    /// <summary>Every tick, in and out of the world, before the overlays: where the player is, the server, the views.</summary>
    private void TickMarkers(bool inWorld, uint cell, float x, float y, float z)
    {
        _markerInWorld = inWorld;
        if (!inWorld)
        {
            if (_labels.Length > 0) _labels = Array.Empty<WorldMarker>();
            return;
        }
        (_markerCell, _markerX, _markerY, _markerZ) = (cell, x, y, z);
        if (_markerServer.Length == 0 && Host.TryGetWorldName(out string world)) _markerServer = MarkerStore.Clean(world);
        long now = Environment.TickCount64;
        if (now >= _nextMarkerFileMs) { _nextMarkerFileMs = now + MarkerFileCheckMs; TakeInMarkerFile(); }

        string key = $"{_markerServer}|{_markers.Version}";
        if (key != _serverMarkersKey)
        {
            _serverMarkersKey = key;
            _serverMarkers = _markerServer.Length > 0 ? _markers.For(_markerServer) : new();
            _nextMarkersViewMs = 0;
        }
        if (now < _nextMarkersViewMs) return;
        _nextMarkersViewMs = now + MarkersViewMs;
        var list = new List<SeenMarker>(_serverMarkers.Count);
        // Another dungeon's marker has no distance from here: listed last, by name.
        bool open = (cell & 0xFFFF) < 0x100;
        foreach (WorldMarker m in _serverMarkers)
            list.Add(MarkerStore.SameSpace(m, cell, open) ? MarkerStore.See(m, cell, x, y, z) : new SeenMarker(m, 0, 0, float.PositiveInfinity));
        list.Sort(static (a, b) => a.Distance.CompareTo(b.Distance) is int c && c != 0 ? c
            : string.Compare(a.Marker.Name, b.Marker.Name, StringComparison.OrdinalIgnoreCase));
        _markersView = new MarkersView(_markerServer, list, _settings.ShowMarkers, _settings.MarkerRange);
    }

    /// <summary>The rings and poles, with the other overlays (Nav3D: x = east, y = up, z = north).</summary>
    private void SubmitMarkers(TickContext ctx)
    {
        if (_settings.ShowMarkers && _serverMarkers.Count > 0)
            MarkerStore.Visible(_serverMarkers, ctx.CellId, ctx.X, ctx.Y, ctx.Z, ctx.OnLandscape, _settings.MarkerRange, MaxDrawnMarkers, _drawnMarkers);
        else _drawnMarkers.Clear();

        foreach (SeenMarker s in _drawnMarkers)
        {
            WorldMarker m = s.Marker;
            uint color = (m.Color & 0x00FFFFFFu) | 0xD0000000u;
            Host.Nav3DAddRingEx(s.X, m.Z + 0.06f, s.Y, MarkerRing, 0.12f, 0.25f, color);
            if (!Host.HasNav3DTriangle || s.Distance < NoPoleWithin) continue;   // standing on it, the pole would cross the view
            Pole(s.X - PoleHalf, s.Y, s.X + PoleHalf, s.Y, m.Z, color);
            Pole(s.X, s.Y - PoleHalf, s.X, s.Y + PoleHalf, m.Z, color);
        }
        PublishLabels();
    }

    /// <summary>One upright strip, both faces (Nav3D draws one side of a triangle).</summary>
    private void Pole(float x1, float n1, float x2, float n2, float z, uint color)
    {
        float top = z + PoleHeight;
        Host.Nav3DAddTriangle(x1, z, n1, x2, z, n2, x2, top, n2, color);
        Host.Nav3DAddTriangle(x1, z, n1, x2, top, n2, x1, top, n1, color);
        Host.Nav3DAddTriangle(x1, z, n1, x2, top, n2, x2, z, n2, color);
        Host.Nav3DAddTriangle(x1, z, n1, x1, top, n1, x2, top, n2, color);
    }

    private void PublishLabels()
    {
        WorldMarker[] old = _labels;
        bool same = old.Length == _drawnMarkers.Count;
        for (int i = 0; same && i < old.Length; i++) same = ReferenceEquals(old[i], _drawnMarkers[i].Marker);
        if (same) return;
        var fresh = new WorldMarker[_drawnMarkers.Count];
        for (int i = 0; i < fresh.Length; i++) fresh[i] = _drawnMarkers[i].Marker;
        _labels = fresh;
    }

    /// <summary>The names, over the poles. AC's render thread, inside the engine's ImGui frame.</summary>
    public override void OnRender()
    {
        WorldMarker[] labels = _labels;
        if (labels.Length == 0 || !Host.HasWorldToScreen || Host.ImGuiContext == IntPtr.Zero) return;
        if (Host.HasIsPortaling && Host.IsPortaling()) return;
        if (!Host.TryGetPlayerPose(out uint cell, out float x, out float y, out float z, out _, out _, out _, out _) || cell >> 16 == 0) return;
        IntPtr previous = ImGui.GetCurrentContext();
        ImGui.SetCurrentContext(Host.ImGuiContext);
        try { DrawLabels(labels, cell, x, y, z); }
        finally { ImGui.SetCurrentContext(previous); }
    }

    private void DrawLabels(WorldMarker[] labels, uint cell, float x, float y, float z)
    {
        ImDrawListPtr dl = ImGui.GetBackgroundDrawList();
        for (int i = labels.Length - 1; i >= 0; i--)   // the nearest last, on top
        {
            WorldMarker m = labels[i];
            SeenMarker s = MarkerStore.See(m, cell, x, y, z);
            if (!Host.WorldToScreen(s.X, m.Z + PoleHeight + 0.15f, s.Y, out float sx, out float sy)) continue;
            string text = $"{m.Name}  {s.Distance:F0} yd";
            Vector2 size = ImGui.CalcTextSize(text);
            Vector2 at = new(MathF.Round(sx - size.X * 0.5f), MathF.Round(sy - size.Y - 3));
            dl.AddRectFilled(at - new Vector2(4, 2), at + size + new Vector2(4, 2), 0xA0000000, 3f);
            dl.AddText(at, RynthUi.Argb(m.Color), text);
        }
    }

    // ── Changes (any thread: applied on the tick, saved at once) ─────────

    internal void QueueMarkHere(string name, uint color, bool selectedObject) => _uiActions.Enqueue(() => MarkSpot(name, color, selectedObject));
    internal void QueueMarkRemove(string id) => _uiActions.Enqueue(() => { if (_markers.Remove(id, DateTime.UtcNow)) SaveMarkers(); });
    internal void QueueMarkRename(string id, string name) => _uiActions.Enqueue(() => { if (_markers.Rename(id, name, DateTime.UtcNow)) SaveMarkers(); });
    internal void QueueMarkRecolor(string id, uint color) => _uiActions.Enqueue(() => { if (_markers.Recolor(id, color, DateTime.UtcNow)) SaveMarkers(); });
    private void QueueMarkCommand(string rest) => _uiActions.Enqueue(() => RunMark(MarkCommand.Parse(rest)));

    private void MarkSpot(string name, uint color, bool selectedObject)
    {
        if (!_markerInWorld || _markerServer.Length == 0) { _reply.Fail("Markers: you aren't in the world yet."); return; }
        uint cell = _markerCell;
        float x = _markerX, y = _markerY, z = _markerZ;
        if (selectedObject)
        {
            uint id = Host.HasGetSelectedItemId ? Host.GetSelectedItemId() : 0;
            if (id == 0) { _reply.Fail("Markers: select something in the world first."); return; }
            if (!Host.TryGetObjectPosition(id, out cell, out x, out y, out z) || cell >> 16 == 0) { _reply.Fail("Markers: the selected object isn't in the world (is it in a pack?)."); return; }
            if (string.IsNullOrWhiteSpace(name) && Host.TryGetObjectName(id, out string objectName)) name = objectName;
        }
        WorldMarker? m = _markers.Add(_markerServer, name, cell, x, y, z, color, DateTime.UtcNow);
        if (m == null) { _reply.Fail($"Markers: {MarkerStore.MaxPerServer} on this server is the most; remove one first."); return; }
        SaveMarkers();
        _reply.Ok($"Marked '{m.Name}'{(_settings.ShowMarkers ? "" : " (markers are hidden: /rv mark on)")}.");
    }

    private void RunMark(MarkCommand c)
    {
        switch (c.Verb)
        {
            case MarkVerb.Bad: _reply.Fail("Usage: " + c.Value); return;
            case MarkVerb.Help: _reply.Ok(MarkCommand.Usage); return;
            case MarkVerb.Here: MarkSpot(c.Name, MarkerColors.Default, false); return;
            case MarkVerb.Target: MarkSpot(c.Name, MarkerColors.Default, true); return;
            case MarkVerb.Show:
                if (!_hostsWindow || Host.SetPanelOpen(VisionManifest.Title, RynthPanelOpen.Open) < 0) { _reply.Fail("Markers: open the Vision window from the RynthCore bar."); return; }
                RequestTab(VisionTab.Markers);
                _reply.Ok("Vision window shown, on its Markers tab.");
                return;
            case MarkVerb.On:
            case MarkVerb.Off:
            case MarkVerb.Range:
                if (c.Verb == MarkVerb.Range) _settings.MarkerRange = c.Number; else _settings.ShowMarkers = c.Verb == MarkVerb.On;
                _settings.Save();
                MarkSettingsChanged();
                _nextMarkersViewMs = 0;
                _reply.Ok($"Markers {(_settings.ShowMarkers ? "on" : "off")}, seen within {_settings.MarkerRange} yd.");
                return;
        }
        if (_markerServer.Length == 0) { _reply.Fail("Markers: you aren't in the world yet."); return; }
        List<WorldMarker> mine = _markers.For(_markerServer);
        if (c.Verb == MarkVerb.Status)
        {
            _reply.Ok($"Markers {(_settings.ShowMarkers ? "on" : "off")}, seen within {_settings.MarkerRange} yd; {mine.Count} on this server. {MarkCommand.Usage}");
            return;
        }
        if (c.Verb == MarkVerb.List)
        {
            if (mine.Count == 0) { _reply.Ok("No markers on this server yet: /rv mark <name> marks where you stand."); return; }
            IReadOnlyList<SeenMarker> list = _markersView.Markers;
            _reply.Ok($"{list.Count} marker(s) on this server:");
            for (int i = 0; i < list.Count && i < 20; i++)
                _reply.Ok($"  {list[i].Marker.Name}, {(float.IsFinite(list[i].Distance) ? $"{list[i].Distance:F0} yd" : "in another place")}");
            if (list.Count > 20) _reply.Ok($"  and {list.Count - 20} more (Vision > Markers).");
            return;
        }
        WorldMarker? m = _markers.Pick(_markerServer, c.Name, _markerCell, _markerX, _markerY, _markerZ);
        if (m == null) { _reply.Fail($"No marker called '{c.Name}' on this server (/rv mark list)."); return; }
        DateTime now = DateTime.UtcNow;
        switch (c.Verb)
        {
            case MarkVerb.Remove: _markers.Remove(m.Id, now); _reply.Ok($"Removed the marker '{m.Name}'."); break;
            case MarkVerb.Rename: _markers.Rename(m.Id, c.Value, now); _reply.Ok($"'{m.Name}' is now '{MarkerStore.Clean(c.Value)}'."); break;
            case MarkVerb.Color:
                if (!MarkerColors.TryParse(c.Value, out uint argb))
                {
                    _reply.Fail($"'{c.Value}' isn't a colour: {string.Join(", ", Array.ConvertAll(MarkerColors.Presets, static p => p.Name))} or RRGGBB.");
                    return;
                }
                _markers.Recolor(m.Id, argb, now);
                _reply.Ok($"'{m.Name}' has its new colour.");
                break;
        }
        SaveMarkers();
    }
}
