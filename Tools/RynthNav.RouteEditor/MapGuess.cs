using System.Globalization;
using System.Numerics;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthNav.TownNet;

namespace RynthNav.RouteEditor;

/// <summary>What to load: a landblock and how to show it.</summary>
internal readonly record struct MapRequest(uint Landblock, SceneKind Kind, string Why);

/// <summary>
/// Which map a typed text or an opened route belongs to. A nav file carries no landblock: an
/// outdoor route's coordinates give it, but a dungeon's cells sit outside their landblock's square
/// (local x/y from about -360 to 390 m), so the dungeon landblocks around the first point are tried
/// and the one with the route's points on its floors wins.
/// </summary>
internal static class MapGuess
{
    /// <summary>
    /// "01CD", "0x01CD", "01CD0145" (a cell), "C98C" (outdoor), "10.8N, 59.3E" (/loc), or a name
    /// from the Atlas (dungeon or town). <paramref name="forceKind"/> overrides the automatic choice.
    /// </summary>
    public static MapRequest? FromText(string text, AtlasIndex atlas, SceneLoader loader, SceneKind? forceKind, out string error)
    {
        error = "";
        string t = (text ?? "").Trim();
        if (t.Length == 0) { error = "type a dungeon or place name, a landblock (01CD), or a /loc"; return null; }
        int dash = t.IndexOf("  — ", StringComparison.Ordinal);   // a picked search row
        var picked = atlas.Choices.FirstOrDefault(c => string.Equals(c.Text, t, StringComparison.OrdinalIgnoreCase));
        if (picked != null)
            return new MapRequest(picked.Landblock, forceKind ?? (picked.Dungeon ? SceneKind.Dungeon : SceneKind.Outdoor), picked.Text);
        if (dash > 0) t = t[..dash].Trim();

        string hex = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? t[2..] : t;
        if ((hex.Length == 4 || hex.Length == 8) && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v))
        {
            uint lb = hex.Length == 8 ? v >> 16 : v;
            var kind = forceKind ?? (loader.LooksLikeDungeon(lb, out _, out _) ? SceneKind.Dungeon : SceneKind.Outdoor);
            return new MapRequest(lb, kind, $"landblock {lb:X4}");
        }
        if (NavMath.TryParseLoc(t.Replace("/loc", "", StringComparison.OrdinalIgnoreCase), out double ns, out double ew))
        {
            uint lb = NavMath.LandblockAt(ns, ew);
            return new MapRequest(lb, forceKind ?? SceneKind.Outdoor, $"{NavMath.LocShort(ns, ew)} (landblock {lb:X4})");
        }
        var byName = atlas.Choices.FirstOrDefault(c => c.Text.StartsWith(t + "  —", StringComparison.OrdinalIgnoreCase))
                  ?? atlas.Choices.FirstOrDefault(c => c.Text.StartsWith(t, StringComparison.OrdinalIgnoreCase))
                  ?? atlas.Choices.FirstOrDefault(c => c.Text.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (byName != null)
            return new MapRequest(byName.Landblock, forceKind ?? (byName.Dungeon ? SceneKind.Dungeon : SceneKind.Outdoor), byName.Text);
        error = $"nothing called '{t}' in the Atlas, and it isn't a landblock (4 hex digits) or a /loc";
        return null;
    }

    /// <summary>The map a route was made in.</summary>
    public static MapRequest ForRoute(IReadOnlyList<NavPoint> pts, DatSet dats, SceneLoader loader)
    {
        var walk = pts.Where(p => !RouteCheck.IsInPlace(p.Type)).ToList();
        if (walk.Count == 0) walk = pts.ToList();
        if (walk.Count == 0) return new MapRequest(0, SceneKind.Outdoor, "empty route");
        uint lb0 = NavMath.LandblockAt(walk[0].NS, walk[0].EW);
        int x0 = (int)(lb0 >> 8), y0 = (int)(lb0 & 0xFF);
        var sample = walk.Count <= 60 ? walk : Enumerable.Range(0, 60).Select(i => walk[i * walk.Count / 60]).ToList();

        uint bestLb = 0; int bestOn = 0;
        foreach (var (dx, dy) in Ring(2))
        {
            int x = x0 + dx, y = y0 + dy;
            if (x < 0 || x > 255 || y < 0 || y > 255) continue;
            uint lb = (uint)((x << 8) | y);
            if (!loader.LooksLikeDungeon(lb, out int dc, out _) || dc == 0) continue;
            int on = OnFloors(dats, lb, sample);
            if (on > bestOn) { bestOn = on; bestLb = lb; }
            if (on >= sample.Count * 0.9) break;
        }
        if (bestLb != 0 && bestOn >= Math.Max(1, sample.Count / 2))
            return new MapRequest(bestLb, SceneKind.Dungeon, $"{bestOn} of {sample.Count} points on dungeon {bestLb:X4}'s floors");
        return new MapRequest(lb0, SceneKind.Outdoor, $"outdoors at landblock {lb0:X4}");
    }

    private static IEnumerable<(int, int)> Ring(int r)
    {
        yield return (0, 0);
        for (int k = 1; k <= r; k++)
            for (int dx = -k; dx <= k; dx++)
                for (int dy = -k; dy <= k; dy++)
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) == k) yield return (dx, dy);
    }

    private static int OnFloors(DatSet dats, uint lb, List<NavPoint> pts)
    {
        var floors = CellDat.LoadLandblock(dats.Cell, dats.Portal, lb).SelectMany(c => c.Floors).ToList();
        int on = 0;
        foreach (var p in pts)
        {
            Vector3 v = NavMath.Local(lb, p);
            if (floors.Any(f => Geo.InsideXY(f, v.X, v.Y) && MathF.Abs(Geo.PlaneZ(f, v.X, v.Y) - v.Z) < 2f)) on++;
        }
        return on;
    }
}
