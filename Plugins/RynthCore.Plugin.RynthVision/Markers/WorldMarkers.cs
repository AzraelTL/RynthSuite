// ============================================================================
//  RynthVision - Markers/WorldMarkers.cs
//  The spots a player marked in the world (2026-12-21, a players' ask): each a
//  name, a colour and a place (cell + landblock-local position, AC's frame:
//  x = east, y = north, z = up), kept per server, in
//  %APPDATA%\RynthCore\rynthvision-markers.txt, one tab-separated line each.
//
//  Every client writes the one file, so a removed marker stays in it marked "-"
//  and a merge keeps, for each marker, whichever change is newer.
//
//  Pure (no host, no ImGui): RynthVision.Tests compiles this file.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RynthCore.Plugin.RynthVision.Markers;

internal sealed class WorldMarker
{
    public string Id = "", Server = "", Name = "";
    public uint Cell, Color = MarkerColors.Default;
    public float X, Y, Z;
    public bool Removed;
    public DateTime WhenUtc;

    public bool Outdoors => (Cell & 0xFFFF) < 0x100;
    public WorldMarker Clone() => (WorldMarker)MemberwiseClone();
}

/// <summary>A marker as seen from the player: its offset (east, north) in the player's landblock frame, and how far it is.</summary>
internal readonly record struct SeenMarker(WorldMarker Marker, float X, float Y, float Distance);

internal static class MarkerColors
{
    public static readonly (string Name, uint Argb)[] Presets =
    {
        ("yellow", 0xFFFFD000), ("orange", 0xFFFF8A20), ("red", 0xFFFF4040), ("pink", 0xFFFF6EC7), ("purple", 0xFFB070FF),
        ("blue", 0xFF4090FF), ("cyan", 0xFF30E0F0), ("green", 0xFF40E060), ("white", 0xFFFFFFFF),
    };
    public const uint Default = 0xFFFFD000;

    /// <summary>A preset's name, or RRGGBB hex (with or without '#').</summary>
    public static bool TryParse(string text, out uint argb)
    {
        text = text.Trim();
        foreach (var p in Presets)
            if (p.Name.Equals(text, StringComparison.OrdinalIgnoreCase)) { argb = p.Argb; return true; }
        text = text.TrimStart('#');
        bool ok = uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out argb) && text.Length == 6;
        argb = 0xFF000000u | argb;
        return ok;
    }
}

internal sealed class MarkerStore
{
    public const int MaxPerServer = 500, MaxName = 40;
    private readonly List<WorldMarker> _all = new();

    /// <summary>Moves with every change worth saving.</summary>
    public int Version { get; private set; }

    public List<WorldMarker> For(string server) =>
        _all.FindAll(m => !m.Removed && m.Server.Equals(server, StringComparison.OrdinalIgnoreCase));

    private WorldMarker? ById(string id) => _all.Find(m => m.Id == id);

    /// <summary>A name as one field: no tabs or line breaks, trimmed, at most <see cref="MaxName"/> long.</summary>
    public static string Clean(string? name)
    {
        var sb = new StringBuilder();
        foreach (char c in name ?? "") sb.Append(char.IsControl(c) ? ' ' : c);
        string s = sb.ToString().Trim();
        return s.Length <= MaxName ? s : s.Substring(0, MaxName).TrimEnd();
    }

    /// <summary>A new marker ("Marker 3" when it has no name). Null when the server is full.</summary>
    public WorldMarker? Add(string server, string name, uint cell, float x, float y, float z, uint color, DateTime nowUtc)
    {
        List<WorldMarker> mine = For(server);
        if (mine.Count >= MaxPerServer) return null;
        name = Clean(name);
        for (int n = 1; name.Length == 0; n++)
            if (!mine.Exists(m => m.Name.Equals("Marker " + n, StringComparison.OrdinalIgnoreCase))) name = "Marker " + n;
        var marker = new WorldMarker
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 12), Server = Clean(server), Name = name, Cell = cell,
            X = x, Y = y, Z = z, Color = color | 0xFF000000u, WhenUtc = nowUtc,
        };
        _all.Add(marker);
        Version++;
        return marker;
    }

    public bool Remove(string id, DateTime nowUtc) => Change(id, nowUtc, static m => m.Removed = true);
    public bool Recolor(string id, uint color, DateTime nowUtc) => Change(id, nowUtc, m => m.Color = color | 0xFF000000u);

    public bool Rename(string id, string name, DateTime nowUtc)
    {
        name = Clean(name);
        return name.Length > 0 && Change(id, nowUtc, m => m.Name = name);
    }

    // Changed by replacing it: the window and the labels read the old one meanwhile.
    private bool Change(string id, DateTime nowUtc, Action<WorldMarker> change)
    {
        int i = _all.FindIndex(m => m.Id == id && !m.Removed);
        if (i < 0) return false;
        WorldMarker m = _all[i].Clone();
        change(m);
        m.WhenUtc = nowUtc;
        _all[i] = m;
        Version++;
        return true;
    }

    /// <summary>The marker a command names: the exact name, else one that contains it; of several, the nearest.</summary>
    public WorldMarker? Pick(string server, string name, uint cell, float x, float y, float z)
    {
        name = name.Trim();
        if (name.Length == 0) return null;
        List<WorldMarker> mine = For(server);
        List<WorldMarker> hits = mine.FindAll(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (hits.Count == 0) hits = mine.FindAll(m => m.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
        WorldMarker? best = null;
        float bestD = float.MaxValue;
        foreach (WorldMarker m in hits)
        {
            float d = See(m, cell, x, y, z).Distance;
            if (best == null || d < bestD) { best = m; bestD = d; }
        }
        return best;
    }

    /// <summary>
    /// The marker from a player at (cell, x, y, z). Every position is landblock-local, so another landblock's is
    /// shifted by whole landblocks.
    /// </summary>
    public static SeenMarker See(WorldMarker m, uint cell, float x, float y, float z)
    {
        float mx = m.X + ((int)(m.Cell >> 24) - (int)(cell >> 24)) * 192f;
        float my = m.Y + ((int)((m.Cell >> 16) & 0xFF) - (int)((cell >> 16) & 0xFF)) * 192f;
        float dx = mx - x, dy = my - y, dz = m.Z - z;
        return new SeenMarker(m, mx, my, MathF.Sqrt(dx * dx + dy * dy + dz * dz));
    }

    /// <summary>
    /// Whether a marker is in the same space as the player: in the player's landblock, or out in the open while the
    /// player is too. Dungeons are landblocks of their own, "beside" each other only by number.
    /// </summary>
    public static bool SameSpace(WorldMarker m, uint cell, bool playerInTheOpen) =>
        m.Cell >> 16 == cell >> 16 || (playerInTheOpen && m.Outdoors);

    /// <summary>The markers to draw, nearest first: in the player's space, within <paramref name="range"/>, at most <paramref name="max"/>.</summary>
    public static void Visible(List<WorldMarker> markers, uint cell, float x, float y, float z, bool inTheOpen, float range, int max, List<SeenMarker> into)
    {
        into.Clear();
        foreach (WorldMarker m in markers)
        {
            if (!SameSpace(m, cell, inTheOpen)) continue;
            SeenMarker s = See(m, cell, x, y, z);
            if (s.Distance <= range) into.Add(s);
        }
        into.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        if (into.Count > max) into.RemoveRange(max, into.Count - max);
    }

    /// <summary>Takes in what other clients saved: for each marker, whichever change is newer.</summary>
    public void MergeFrom(MarkerStore disk)
    {
        foreach (WorldMarker d in disk._all)
        {
            WorldMarker? mine = ById(d.Id);
            if (mine != null && mine.WhenUtc >= d.WhenUtc) continue;
            if (mine != null) _all[_all.IndexOf(mine)] = d; else _all.Add(d);
            Version++;
        }
    }

    // ── rynthvision-markers.txt ──────────────────────────────────────────
    // id, server, name, cell (hex), x, y, z, colour (RRGGBB), "+" | "-" (removed), when (UTC, round-trip)

    public string Serialize()
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("# RynthVision world markers (id, server, name, cell, x, y, z, colour, +|- removed, when)\n");
        foreach (WorldMarker m in _all)
            sb.Append(ci, $"{m.Id}\t{m.Server}\t{m.Name}\t{m.Cell:X8}\t{m.X:0.##}\t{m.Y:0.##}\t{m.Z:0.##}\t{m.Color & 0xFFFFFF:X6}\t{(m.Removed ? '-' : '+')}\t{m.WhenUtc:o}\n");
        return sb.ToString();
    }

    public static MarkerStore Parse(string text)
    {
        var store = new MarkerStore();
        var ci = CultureInfo.InvariantCulture;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#') continue;
            string[] f = line.Split('\t');
            if (f.Length < 10) continue;
            var m = new WorldMarker { Id = f[0], Server = f[1], Name = Clean(f[2]), Removed = f[8] == "-" };
            if (m.Id.Length == 0 || m.Name.Length == 0 || store.ById(m.Id) != null
                || !uint.TryParse(f[3], NumberStyles.AllowHexSpecifier, ci, out m.Cell)
                || !float.TryParse(f[4], NumberStyles.Float, ci, out m.X) || !float.TryParse(f[5], NumberStyles.Float, ci, out m.Y)
                || !float.TryParse(f[6], NumberStyles.Float, ci, out m.Z)) continue;
            if (MarkerColors.TryParse(f[7], out uint c)) m.Color = c;
            DateTime.TryParse(f[9], ci, DateTimeStyles.RoundtripKind, out m.WhenUtc);
            store._all.Add(m);
        }
        return store;
    }
}
