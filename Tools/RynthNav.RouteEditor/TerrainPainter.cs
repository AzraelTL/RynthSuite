using System.Numerics;
using RynthCore.TerrainData;
using LandblockData = RynthCore.Plugin.RynthAi.Raycasting.LandblockData;

namespace RynthNav.RouteEditor;

/// <summary>
/// The outdoor ground as a dim, hill-shaded picture: land by terrain type, roads, water, and
/// slopes too steep to walk (AC's FloorZ) tinted red. Half a metre per pixel.
/// </summary>
internal static class TerrainPainter
{
    public const float MetresPerPixel = 0.5f;

    // AC terrain types 0..20 (BarrenRock .. WaterDeepSea); the rest are unused outdoors.
    private static readonly uint[] TypeColour =
    {
        0x6B6358, 0x5A7A3A, 0xC8DDE8, 0x4A7A32, 0x4F5F3A, 0x5E4A32, 0x2A2A30, 0x7A6448,
        0x7A6A4A, 0x687A42, 0xC2B070, 0x9A9480, 0xA09070, 0x7A6E5E, 0x6E6A5A, 0xE8EEF2,
        0x2E5A8A, 0x2E5A7A, 0x3A6A9A, 0x3A6A9A, 0x1E3A6A,
    };
    private const uint RoadColour = 0x8A7A5A;
    public static bool IsWater(int type) => type >= 16 && type <= 20;

    public static TerrainImage Paint(Scene s)
    {
        float x0 = -s.Radius * 192f, y0 = x0, size = (2 * s.Radius + 1) * 192f;
        int n = (int)(size / MetresPerPixel);
        var img = new TerrainImage { W = n, H = n, X0 = x0, Y1 = y0 + size, MetresPerPixel = MetresPerPixel, Px = new uint[n * n] };
        var light = Vector3.Normalize(new Vector3(-1f, 1f, 1.6f));
        const float h = 0.25f;
        Parallel.For(0, n, j =>
        {
            float y = img.Y1 - (j + 0.5f) * MetresPerPixel;
            for (int i = 0; i < n; i++)
            {
                float x = x0 + (i + 0.5f) * MetresPerPixel;
                int dx = (int)MathF.Floor(x / 192f), dy = (int)MathF.Floor(y / 192f);
                if (!s.Land.TryGetValue((dx, dy), out var lb)) { img.Px[j * n + i] = 0xFF101418; continue; }
                float lx = x - dx * 192f, ly = y - dy * 192f;
                float z = TerrainSampler.GetTerrainZ(lb, lx, ly);
                float zx = TerrainSampler.GetTerrainZ(lb, MathF.Min(lx + h, 191.99f), ly) - TerrainSampler.GetTerrainZ(lb, MathF.Max(lx - h, 0f), ly);
                float zy = TerrainSampler.GetTerrainZ(lb, lx, MathF.Min(ly + h, 191.99f)) - TerrainSampler.GetTerrainZ(lb, lx, MathF.Max(ly - h, 0f));
                var normal = Vector3.Normalize(new Vector3(-zx / (2 * h), -zy / (2 * h), 1f));
                int ix = Math.Clamp((int)MathF.Round(lx / 24f), 0, 8), iy = Math.Clamp((int)MathF.Round(ly / 24f), 0, 8);
                int type = TerrainSampler.GetTerrainType(lb, ix, iy);
                var (r, g, b) = Blend(lb, lx, ly);
                if (!IsWater(type) && OnRoad(lb, lx, ly)) (r, g, b) = Rgb(RoadColour);
                float shade = 0.45f + 0.55f * MathF.Max(0f, Vector3.Dot(normal, light));
                r *= shade; g *= shade; b *= shade;
                if (normal.Z < TerrainSampler.FloorZ && !IsWater(type)) { r = r * 0.55f + 150f * 0.45f; g *= 0.55f; b *= 0.55f; }
                // Dimmed for the dark editor, so the route stands out.
                r *= 0.72f; g *= 0.72f; b *= 0.72f;
                img.Px[j * n + i] = 0xFF000000u | ((uint)Math.Clamp(r, 0, 255) << 16) | ((uint)Math.Clamp(g, 0, 255) << 8) | (uint)Math.Clamp(b, 0, 255);
            }
        });
        return img;
    }

    private static (float, float, float) Rgb(uint c) => (((c >> 16) & 0xFF), ((c >> 8) & 0xFF), (c & 0xFF));

    private static uint TypeRgb(LandblockData lb, int ix, int iy)
    {
        int t = TerrainSampler.GetTerrainType(lb, Math.Clamp(ix, 0, 8), Math.Clamp(iy, 0, 8));
        return t >= 0 && t < TypeColour.Length ? TypeColour[t] : 0x555555;
    }

    /// <summary>The terrain colours of the cell's four corners, blended by position (AC blends its textures too).</summary>
    private static (float, float, float) Blend(LandblockData lb, float lx, float ly)
    {
        float fx = Math.Clamp(lx / 24f, 0f, 7.999f), fy = Math.Clamp(ly / 24f, 0f, 7.999f);
        int x0 = (int)fx, y0 = (int)fy;
        float tx = fx - x0, ty = fy - y0;
        // A sharper blend than linear, so the land keeps its patches.
        tx = tx * tx * (3 - 2 * tx); ty = ty * ty * (3 - 2 * ty);
        var (r00, g00, b00) = Rgb(TypeRgb(lb, x0, y0));
        var (r10, g10, b10) = Rgb(TypeRgb(lb, x0 + 1, y0));
        var (r01, g01, b01) = Rgb(TypeRgb(lb, x0, y0 + 1));
        var (r11, g11, b11) = Rgb(TypeRgb(lb, x0 + 1, y0 + 1));
        float L(float a, float b, float c, float d) => (a * (1 - tx) + b * tx) * (1 - ty) + (c * (1 - tx) + d * tx) * ty;
        return (L(r00, r10, r01, r11), L(g00, g10, g01, g11), L(b00, b10, b01, b11));
    }

    /// <summary>
    /// Roads: AC marks the land vertices a road runs through. A road is drawn along the cell
    /// edges and diagonals joining marked corners, and around a lone marked corner, 5 m wide.
    /// </summary>
    private static bool OnRoad(LandblockData lb, float lx, float ly)
    {
        var words = lb.TerrainWords;
        if (words == null) return false;
        int cx = Math.Clamp((int)(lx / 24f), 0, 7), cy = Math.Clamp((int)(ly / 24f), 0, 7);
        bool R(int ix, int iy) => (words[ix * 9 + iy] & 0x3) != 0;
        var corners = new List<Vector2>(4);
        for (int a = 0; a <= 1; a++)
            for (int b = 0; b <= 1; b++)
                if (R(cx + a, cy + b)) corners.Add(new Vector2((cx + a) * 24f, (cy + b) * 24f));
        if (corners.Count == 0) return false;
        const float half = 5f;
        var p = new Vector2(lx, ly);
        if (corners.Count == 1) return Vector2.Distance(p, corners[0]) < half;
        for (int i = 0; i < corners.Count; i++)
            for (int k = i + 1; k < corners.Count; k++)
                if (DistToSeg(p, corners[i], corners[k]) < half) return true;
        return false;
    }

    private static float DistToSeg(Vector2 p, Vector2 a, Vector2 b)
    {
        var d = b - a;
        float t = Math.Clamp(Vector2.Dot(p - a, d) / d.LengthSquared(), 0f, 1f);
        return Vector2.Distance(p, a + d * t);
    }
}
