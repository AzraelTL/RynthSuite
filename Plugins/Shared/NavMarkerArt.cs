// ============================================================================
//  RynthSuite - Plugins/Shared/NavMarkerArt.cs
//  The "Beacon" look for markers in the world, on the engine's Nav3D buffer:
//  rings that lie on the slope and point to the next waypoint, chevrons that
//  run along the path the way it is walked, a light beam, gem and closing
//  ring at the waypoint being walked to, swirls at portals, and small icons
//  for what happens at a point. RynthAi's routes (NavMarkerRenderer) and
//  RynthNav's trips (PathMarkers) both draw with it. Compiled into each plugin
//  (linked source); no host calls, so the offline tests compile it too.
//
//  Frame: the Nav3D one (X = east metres, Y = height, Z = north metres, in the
//  player's landblock). Call only from the plugin tick (the Nav3D submit side).
//
//  How it is drawn there, and what follows from it:
//    * One colour (with alpha) per triangle, no depth write: later triangles
//      cover earlier ones, so emit ground first, then upright things far to near.
//    * Some clients cull one side of a triangle, ours doesn't, so every face is
//      sent in both windings with the alpha split between the two (Tri).
//    * The buffer (8192 triangles a tick) is every plugin's: a NavArt has its own
//      budget, and an element that doesn't fit whole is left out whole.
// ============================================================================

using System;

namespace RynthCore.Plugin.Shared;

/// <summary>What an icon over a point says happens there.</summary>
internal enum NavIcon : byte { None, Portal, Recall, Npc, Vendor, Chat, Pause, Checkpoint, Finish, Town }

/// <summary>A point on the ground and the slope under it (rise per metre east and north; 0 = level).</summary>
internal readonly record struct GroundSpot(float X, float Y, float Z, float SlopeX = 0f, float SlopeZ = 0f)
{
    public float HeightAt(float dx, float dz) => Y + SlopeX * dx + SlopeZ * dz;
}

internal sealed partial class NavArt
{
    // Colours (0xRRGGBB; each element sets its own alpha).
    public const uint Route = 0x7ADCFF, Passed = 0x7C8FA3, Active = 0x2F8DFF, Jump = 0xC8FF4A, Gold = 0xFFD24D,
        Portal = 0xC95CFF, Recall = 0xFFB040, Npc = 0x7FE8D4, Vendor = 0xFFD24D, Chat = 0xE6F2FF, Pause = 0xA9BDD2,
        Town = 0x2ED9D0, Guide = 0xFFD21E;

    public const float ChevronRange = 45f, ChevronSpacing = 2.4f, ChevronSpeed = 2f;
    /// <summary>Ring detail by distance: soft glow within Near, plain ring to Far, past it a small diamond.</summary>
    public const float NearRange = 14f, FarRange = 70f;
    /// <summary>The most triangles <see cref="Beacon"/> uses (room to keep for it).</summary>
    public const int BeaconTriangles = 570;

    private readonly INav3DSink _sink;
    private readonly float _vx, _vz;
    private readonly double _t;
    private readonly bool _motion;
    private int _budget;

    /// <param name="budget">Triangles this art may use on a host without the mesh call, all windings counted.</param>
    /// <param name="viewX">Where the character stands (upright things face it).</param>
    /// <param name="seconds">The animation clock; ignored with <paramref name="motion"/> off.</param>
    public NavArt(INav3DSink sink, int budget, float viewX, float viewZ, double seconds, bool motion)
    {
        _sink = sink;
        _mesh = sink as INavMeshSink is { HasMesh: true } m ? m : null;
        _budget = _mesh != null ? MeshTriangles : budget;
        _vx = viewX; _vz = viewZ;
        _motion = motion;
        _t = motion ? seconds : 0.0;
    }

    public int Used { get; private set; }
    public int Left => _budget - Used;

    /// <summary>Room to keep for a <see cref="Beacon"/> on this host, and the <see cref="Comet"/> with it.</summary>
    public int BeaconRoom => Rich ? MeshBeaconTriangles + CometTriangles : BeaconTriangles;

    /// <summary>Holds back (positive) or gives back (negative) part of the budget for what is drawn later.</summary>
    public void Reserve(int triangles) => _budget -= triangles;

    public static uint ColorOf(NavIcon i) => i switch
    {
        NavIcon.Portal => Portal,
        NavIcon.Recall => Recall,
        NavIcon.Npc => Npc,
        NavIcon.Vendor => Vendor,
        NavIcon.Chat => Chat,
        NavIcon.Pause => Pause,
        NavIcon.Town => Town,
        _ => Gold,
    };

    public static uint Argb(uint rgb, float alpha) =>
        ((uint)(Math.Clamp(alpha, 0f, 1f) * 255f + 0.5f) << 24) | (rgb & 0xFFFFFF);

    // ── On the ground ────────────────────────────────────────────────────

    /// <summary>
    /// A waypoint: a ring of its reach with a pointer on its rim toward the next one (<paramref name="dirX"/>,
    /// <paramref name="dirZ"/>, unit; 0,0 = none) and a small diamond at its middle; past <see cref="FarRange"/>, or
    /// with the budget nearly gone, the diamond alone.
    /// </summary>
    public void Waypoint(in GroundSpot g, float reach, float width, uint rgb, float strength, float dirX, float dirZ)
    {
        if (_mesh != null) { MeshWaypoint(g, reach, width, rgb, strength, dirX, dirZ); return; }
        float d = Distance(g);
        if (d > FarRange || !Room(FullRing(d) + 8))
        {
            Diamond(g, 0.30f + Math.Min(d, 200f) * 0.004f, rgb, 0.8f * strength);
            return;
        }
        int segs = SegmentsAt(d);
        if (d < NearRange) Arc(g, reach, width * 3.2f, 0f, 1f, segs, rgb, 0.16f * strength);
        Arc(g, reach, width, 0f, 1f, segs, rgb, 0.85f * strength);
        Diamond(g, 0.13f, rgb, 0.7f * strength);
        if (dirX != 0f || dirZ != 0f) Pointer(g, reach + width * 1.2f, 0.32f, dirX, dirZ, rgb, 0.95f * strength);
    }

    private static int SegmentsAt(float d) => d < NearRange ? 24 : d < 35f ? 16 : 12;
    private static int FullRing(float d) => SegmentsAt(d) * 4 * (d < NearRange ? 2 : 1);

    /// <summary>A doorway's two sides: a bar each side of the way through (<paramref name="dirX"/>, <paramref name="dirZ"/>).</summary>
    public void DoorPosts(in GroundSpot g, float reach, uint rgb, float strength, float dirX, float dirZ)
    {
        if ((dirX == 0f && dirZ == 0f) || !Room(16)) return;
        float sx = dirZ, sz = -dirX;   // to the right of the way through
        for (int side = -1; side <= 1; side += 2)
        {
            float bx = sx * side * (reach + 0.25f), bz = sz * side * (reach + 0.25f);
            float ax = dirX * 0.45f, az = dirZ * 0.45f, w = 0.07f;
            GroundQuad(g, bx - ax - sx * w, bz - az - sz * w, bx + ax - sx * w, bz + az - sz * w,
                          bx + ax + sx * w, bz + az + sz * w, bx - ax + sx * w, bz - az + sz * w, rgb, 0.95f * strength);
        }
    }

    /// <summary>Part of a ring lying on the ground: from turn <paramref name="from"/> to <paramref name="to"/> (0..1, clockwise from north).</summary>
    public bool Arc(in GroundSpot g, float radius, float width, float from, float to, int segments, uint rgb, float alpha)
    {
        if (_mesh != null) { MeshArc(g, radius, width, from, to, rgb, alpha); return true; }
        int n = Math.Max(1, (int)MathF.Ceiling(segments * Math.Abs(to - from) - 0.001f));
        if (!Room(n * 4)) return false;
        float rIn = Math.Max(0f, radius - width * 0.5f), rOut = radius + width * 0.5f;
        float a0 = from * MathF.Tau;
        float s0 = MathF.Sin(a0), c0 = MathF.Cos(a0);
        for (int i = 1; i <= n; i++)
        {
            float a1 = (from + (to - from) * i / n) * MathF.Tau;
            float s1 = MathF.Sin(a1), c1 = MathF.Cos(a1);
            GroundQuad(g, s0 * rIn, c0 * rIn, s0 * rOut, c0 * rOut, s1 * rOut, c1 * rOut, s1 * rIn, c1 * rIn, rgb, alpha);
            s0 = s1; c0 = c1;
        }
        return true;
    }

    private void Diamond(in GroundSpot g, float r, uint rgb, float alpha)
    {
        if (Room(4)) GroundQuad(g, 0f, r, r, 0f, 0f, -r, -r, 0f, rgb, alpha);
    }

    private void Pointer(in GroundSpot g, float at, float size, float dx, float dz, uint rgb, float alpha)
    {
        if (!Room(2)) return;
        float bx = dx * at, bz = dz * at, sx = dz * size * 0.6f, sz = -dx * size * 0.6f;
        float tx = dx * (at + size), tz = dz * (at + size);
        Tri(g.X + bx - sx, g.HeightAt(bx - sx, bz - sz), g.Z + bz - sz,
            g.X + tx, g.HeightAt(tx, tz), g.Z + tz,
            g.X + bx + sx, g.HeightAt(bx + sx, bz + sz), g.Z + bz + sz, rgb, alpha);
    }

    /// <summary>
    /// Chevrons along one stretch, pointing the way it is walked and moving that way, within
    /// <see cref="ChevronRange"/> of the character; they fade out toward the rings at its ends
    /// (<paramref name="gap"/>). <paramref name="heights"/>: the line's height at equal steps, or null for straight.
    /// At most <paramref name="max"/>; returns how many it drew.
    /// </summary>
    public int Chevrons(float ax, float ay, float az, float bx, float by, float bz, float[]? heights,
        float gap, float scale, uint rgb, float strength, int max)
    {
        float dx = bx - ax, dz = bz - az;
        float len = MathF.Sqrt(dx * dx + dz * dz);
        if (len < gap * 2f + 0.5f || max <= 0) return 0;
        dx /= len; dz /= len;
        // The part of the stretch in range of the character.
        float along = (_vx - ax) * dx + (_vz - az) * dz;
        float off2 = Sq(ax + dx * along - _vx) + Sq(az + dz * along - _vz);
        if (off2 >= ChevronRange * ChevronRange) return 0;
        float half = MathF.Sqrt(ChevronRange * ChevronRange - off2);
        float lo = Math.Max(gap, along - half), hi = Math.Min(len - gap, along + half);
        if (hi <= lo) return 0;

        float phase = _motion ? (float)(_t * ChevronSpeed % ChevronSpacing) : ChevronSpacing * 0.5f;
        float first = phase + MathF.Ceiling((lo - phase) / ChevronSpacing) * ChevronSpacing;
        int drawn = 0;
        for (float s = first; s <= hi && drawn < max && Room(8); s += ChevronSpacing)
        {
            float cx = ax + dx * s, cz = az + dz * s;
            float d = MathF.Sqrt(Sq(cx - _vx) + Sq(cz - _vz));
            float fade = Math.Clamp((ChevronRange - d) / 20f, 0f, 1f)
                       * Math.Clamp((s - gap) / 0.8f, 0f, 1f) * Math.Clamp((len - gap - s) / 0.8f, 0f, 1f);
            if (fade <= 0.02f) continue;
            float y0 = At(s - 0.2f), y1 = At(s + 0.2f);
            Chevron(cx, cz, (y0 + y1) * 0.5f, (y1 - y0) / 0.4f, dx, dz, scale, rgb, 0.9f * strength * fade);
            drawn++;
        }
        return drawn;

        float At(float s)
        {
            float t = Math.Clamp(s / len, 0f, 1f);
            if (heights == null || heights.Length < 2) return ay + (by - ay) * t;
            float f = t * (heights.Length - 1);
            int i = Math.Min((int)f, heights.Length - 2);
            return heights[i] + (heights[i + 1] - heights[i]) * (f - i);
        }
    }

    // ">" lying on the ground: two arms swept back from the tip; rise = height per metre forward.
    private void Chevron(float x, float z, float y, float rise, float dx, float dz, float scale, uint rgb, float alpha)
    {
        rise = Math.Clamp(rise, -2f, 2f);
        var g = new GroundSpot(x, y + 0.03f, z, rise * dx, rise * dz);
        float sx = dz, sz = -dx;
        if (_mesh != null) { MeshChevron(g, dx, dz, scale, rgb, alpha); return; }
        float wide = 0.42f * scale, back = 0.32f * scale, thick = 0.30f * scale;
        for (int side = -1; side <= 1; side += 2)
        {
            float wx = sx * wide * side - dx * back, wz = sz * wide * side - dz * back;
            float tx = dx * thick * 0.5f, tz = dz * thick * 0.5f;
            GroundQuad(g, tx, tz, wx + tx, wz + tz, wx - tx, wz - tz, -tx, -tz, rgb, alpha);
        }
    }

    /// <summary>Which way a jump goes and how far: an arrow on the ground along its heading, longer for more power (0..1).</summary>
    public void JumpArrow(in GroundSpot g, float reach, float headingDeg, float power, float strength)
    {
        float a = headingDeg * MathF.PI / 180f, dx = MathF.Sin(a), dz = MathF.Cos(a);
        float from = reach + 0.15f, len = 0.8f + 1.8f * Math.Clamp(power, 0f, 1f);
        int n = 3;
        if (!Room(n * 8)) return;
        for (int i = 0; i < n; i++)
        {
            float s = from + len * (i + 0.5f) / n;
            Chevron(g.X + dx * s, g.Z + dz * s, g.HeightAt(dx * s, dz * s), g.SlopeX * dx + g.SlopeZ * dz, dx, dz, 1.25f, Jump, Wave(i / (float)n) * strength);
        }
    }

    // ── The waypoint being walked to ─────────────────────────────────────

    /// <summary>
    /// Its reach ring, filling clockwise with <paramref name="progress"/> (0..1: how much of the way there is
    /// behind you), three arcs turning round it, a ripple closing in, a beam of light seen from afar, and a turning gem.
    /// </summary>
    public void Beacon(in GroundSpot g, float reach, float width, float progress, uint rgb)
    {
        progress = Math.Clamp(progress, 0f, 1f);
        if (_mesh != null) { MeshBeacon(g, reach, width, progress, rgb); return; }
        Arc(g, reach, width * 4f, 0f, 1f, 24, rgb, 0.16f);
        Arc(g, reach, width, 0f, 1f, 28, rgb, 0.35f);
        if (progress > 0.02f) Arc(g, reach, width * 1.7f, 0f, progress, 28, rgb, 1f);

        float turn = (float)(_t * 0.12 % 1.0);
        for (int k = 0; k < 3; k++)
        {
            float a = turn + k / 3f;
            Arc(g, reach + width * 1.5f + 0.22f, 0.07f, a, a + 0.17f, 28, rgb, 0.8f);
        }
        if (_motion)
        {
            float p = 1f - (float)(_t * 0.55 % 1.0);           // from the rim to the middle
            Arc(g, Math.Max(0.1f, reach * p), 0.09f, 0f, 1f, 16, rgb, 0.55f * MathF.Sin(p * MathF.PI));
        }
        Beam(g, 8f, 1f, rgb);
        float bob = 0.12f * MathF.Sin((float)(_t * 2.0 % Math.Tau));
        Gem(g.X, g.Y + 2.25f + bob, g.Z, 0.27f, 0.42f, (float)(_t * 1.1 % Math.Tau), rgb);
    }

    /// <summary>An upright shaft of light, bright at the foot and gone at <paramref name="height"/>.</summary>
    public void Beam(in GroundSpot g, float height, float strength, uint rgb)
    {
        if (_mesh != null) { MeshBeam(g, height, strength, rgb); return; }
        const int Steps = 9;
        if (!Room(3 * Steps * 4)) return;
        // Wider with distance, so it is still there across a field.
        float scale = 1f + Distance(g) * 0.012f;
        for (int layer = 0; layer < 3; layer++)
        {
            float half = (layer == 0 ? 0.30f : layer == 1 ? 0.14f : 0.04f) * scale;
            float alpha = layer == 0 ? 0.10f : layer == 1 ? 0.18f : 0.60f;
            uint c = layer == 2 ? Mix(rgb, 0xFFFFFF, 0.55f) : rgb;
            for (int i = 0; i < Steps; i++)
            {
                float v0 = height * i / Steps, v1 = height * (i + 1) / Steps;
                float fade = 1f - (i + 0.5f) / Steps;
                UprightQuad(g.X, g.Y, g.Z, -half, v0, half, v0, half, v1, -half, v1, c, alpha * fade * strength);
            }
        }
    }

    // An octahedron, lit from above; the faces away from the character go in first.
    private void Gem(float x, float y, float z, float r, float h, float turn, uint rgb)
    {
        if (!Room(16)) return;
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < 4; i++)
            {
                float a0 = turn + i * MathF.PI / 2f, a1 = a0 + MathF.PI / 2f, am = a0 + MathF.PI / 4f;
                float x0 = MathF.Sin(a0) * r, z0 = MathF.Cos(a0) * r, x1 = MathF.Sin(a1) * r, z1 = MathF.Cos(a1) * r;
                bool front = MathF.Sin(am) * (_vx - x) + MathF.Cos(am) * (_vz - z) > 0f;
                if (front != (pass == 1)) continue;
                float side = 0.5f + 0.5f * MathF.Sin(am + 0.7f);
                uint top = Mix(rgb, 0xFFFFFF, 0.25f + 0.5f * side), low = Mix(rgb, 0x001018, 0.55f - 0.35f * side);
                float alpha = front ? 0.92f : 0.45f;
                Tri(x + x0, y, z + z0, x, y + h, z, x + x1, y, z + z1, top, alpha);
                Tri(x + x0, y, z + z0, x + x1, y, z + z1, x, y - h, z, low, alpha);
            }
    }

    /// <summary>A portal's (or a recall's) pull: arms turning in toward the middle, on the ground.</summary>
    public void Swirl(in GroundSpot g, float radius, uint rgb, float strength)
    {
        if (_mesh != null) { MeshSwirl(g, radius, rgb, strength); return; }
        const int Arms = 3, Steps = 7;
        if (!Room(Arms * Steps * 4)) return;
        float turn = (float)(_t * 1.6 % Math.Tau);
        for (int arm = 0; arm < Arms; arm++)
        {
            float px = 0f, pz = 0f, qx = 0f, qz = 0f;
            for (int i = 0; i <= Steps; i++)
            {
                float f = i / (float)Steps;                   // 0 the rim, 1 near the middle
                float a = turn + arm * MathF.Tau / Arms + f * 2.6f;
                float r = radius * (1f - 0.86f * f), w = 0.17f * radius * MathF.Sin(MathF.PI * (0.12f + 0.80f * f));
                float s = MathF.Sin(a), c = MathF.Cos(a);
                float ox = s * (r + w * 0.5f), oz = c * (r + w * 0.5f), ix = s * Math.Max(0f, r - w * 0.5f), iz = c * Math.Max(0f, r - w * 0.5f);
                if (i > 0) GroundQuad(g, px, pz, qx, qz, ix, iz, ox, oz, Mix(rgb, 0xFFFFFF, 0.35f * f), (0.35f + 0.55f * f) * strength);
                px = ox; pz = oz; qx = ix; qz = iz;
            }
        }
    }

    /// <summary>A special spot (portal, recall, the goal): its ring and glow, a swirl if things go through it, a beam.</summary>
    public void Landmark(in GroundSpot g, float radius, float width, NavIcon kind, float strength)
    {
        uint rgb = ColorOf(kind);
        if (_mesh != null) { MeshLandmark(g, radius, width, kind, rgb, strength); return; }
        float d = Distance(g);
        if (d <= FarRange * 2f)
        {
            int segs = Math.Max(16, SegmentsAt(d));
            Arc(g, radius, width * 3.2f, 0f, 1f, segs, rgb, 0.18f * strength);
            Arc(g, radius, width, 0f, 1f, segs, rgb, 0.9f * strength);
            if (kind is NavIcon.Portal or NavIcon.Recall or NavIcon.Town) Swirl(g, radius * 0.88f, rgb, strength);
            else Arc(g, radius * 0.62f, width * 0.7f, 0f, 1f, 16, rgb, 0.6f * strength);
        }
        Beam(g, 10f, 0.8f * strength, rgb);
    }

    // ── Icons ────────────────────────────────────────────────────────────

    /// <summary>The drawn radius of an icon this far off (m): grows with distance, like the labels.</summary>
    public static float IconRadius(float distance) => Math.Clamp(0.30f + 0.009f * distance, 0.30f, 1.1f);

    /// <summary>
    /// Icons side by side over a point, facing the character, their feet <paramref name="lift"/> above it: a dark
    /// disc with a coloured rim and the icon in strokes.
    /// </summary>
    public void Icons(in GroundSpot g, float lift, ReadOnlySpan<NavIcon> icons, float strength)
    {
        float r = IconRadius(Distance(g));
        float u = -(icons.Length - 1) * r * 1.15f;
        foreach (NavIcon i in icons)
        {
            Icon(g, u, lift + r, r, i, strength);
            u += r * 2.3f;
        }
    }

    private void Icon(in GroundSpot g, float cu, float cv, float r, NavIcon icon, float strength)
    {
        float[][] strokes = StrokesOf(icon);
        int need = Sides * 2 + Sides * 4;
        foreach (float[] s in strokes) need += (s.Length / 2 - 1) * 4;
        if (strokes.Length == 0 || !Room(need)) return;
        uint rgb = ColorOf(icon);
        _pivot = cv;
        if (_mesh != null) MeshSprite(g.X, g.Y + cv, g.Z, r * 1.7f, rgb, 0.22f * strength);
        for (int i = 0; i < Sides; i++)
        {
            float a0 = i * MathF.Tau / Sides, a1 = (i + 1) * MathF.Tau / Sides;
            float s0 = MathF.Sin(a0) * r, c0 = MathF.Cos(a0) * r, s1 = MathF.Sin(a1) * r, c1 = MathF.Cos(a1) * r;
            UprightTri(g.X, g.Y, g.Z, cu, cv, cu + s0, cv + c0, cu + s1, cv + c1, 0x0A1420, 0.72f * strength);
            const float In = 0.88f;
            UprightQuad(g.X, g.Y, g.Z, cu + s0 * In, cv + c0 * In, cu + s0, cv + c0, cu + s1, cv + c1, cu + s1 * In, cv + c1 * In, rgb, 0.95f * strength);
        }
        float k = r * 0.60f, half = r * 0.075f;
        uint ink = Mix(rgb, 0xFFFFFF, 0.35f);
        foreach (float[] s in strokes)
            for (int i = 0; i + 3 < s.Length; i += 2)
                Stroke(g, cu + s[i] * k, cv + s[i + 1] * k, cu + s[i + 2] * k, cv + s[i + 3] * k, half, ink, strength);
    }

    private int Sides => _mesh != null ? 28 : 12;

    private void Stroke(in GroundSpot g, float au, float av, float bu, float bv, float half, uint rgb, float alpha)
    {
        float eu = bu - au, ev = bv - av, len = MathF.Sqrt(eu * eu + ev * ev);
        if (len < 1e-5f) return;
        eu = eu / len * half; ev = ev / len * half;
        au -= eu; av -= ev; bu += eu; bv += ev;
        UprightQuad(g.X, g.Y, g.Z, au - ev, av + eu, bu - ev, bv + eu, bu + ev, bv - eu, au + ev, av - eu, rgb, alpha);
    }

    // Each icon as polylines on a -1..1 square (y up).
    private static float[] P(params float[] xy) => xy;
    private static readonly float[][] NoStrokes = Array.Empty<float[]>();
    private static readonly float[][] PortalStrokes =
        { P(0.75f, 0f, 0.5f, 0.8f, -0.1f, 1f, -0.7f, 0.55f, -0.75f, -0.2f, -0.35f, -0.8f, 0.2f, -0.7f, 0.4f, -0.1f, 0.05f, 0.35f, -0.25f, 0f) };
    private static readonly float[][] RecallStrokes =     // into the ground: an arrow down to a line
        { P(0f, 1f, 0f, -0.45f), P(-0.55f, 0.1f, 0f, -0.45f, 0.55f, 0.1f), P(-0.8f, -0.9f, 0.8f, -0.9f) };
    private static readonly float[][] NpcStrokes =
        { P(0f, 1f, 0.4f, 0.6f, 0f, 0.15f, -0.4f, 0.6f, 0f, 1f), P(-0.8f, -0.9f, -0.6f, -0.3f, 0f, -0.12f, 0.6f, -0.3f, 0.8f, -0.9f, -0.8f, -0.9f) };
    private static readonly float[][] VendorStrokes =     // a bag of coin
        { P(-0.35f, 0.5f, -0.85f, -0.35f, -0.55f, -0.9f, 0.55f, -0.9f, 0.85f, -0.35f, 0.35f, 0.5f, -0.35f, 0.5f), P(-0.35f, 0.5f, -0.5f, 0.95f, 0.5f, 0.95f, 0.35f, 0.5f), P(0f, 0.1f, 0f, -0.6f) };
    private static readonly float[][] ChatStrokes =
        { P(-0.9f, 0.8f, 0.9f, 0.8f, 0.9f, -0.35f, 0f, -0.35f, -0.5f, -0.95f, -0.5f, -0.35f, -0.9f, -0.35f, -0.9f, 0.8f), P(-0.5f, 0.23f, 0.5f, 0.23f) };
    private static readonly float[][] PauseStrokes = { P(-0.38f, 0.75f, -0.38f, -0.75f), P(0.38f, 0.75f, 0.38f, -0.75f) };
    private static readonly float[][] CheckStrokes = { P(-0.75f, 0f, -0.2f, -0.65f, 0.8f, 0.7f) };
    private static readonly float[][] FinishStrokes = { P(-0.55f, -1f, -0.55f, 0.95f, 0.8f, 0.5f, -0.55f, 0.05f) };
    private static readonly float[][] TownStrokes =
        { P(-0.95f, 0.05f, 0f, 0.95f, 0.95f, 0.05f), P(-0.65f, 0.2f, -0.65f, -0.85f, 0.65f, -0.85f, 0.65f, 0.2f), P(0f, -0.85f, 0f, -0.25f) };

    private static float[][] StrokesOf(NavIcon i) => i switch
    {
        NavIcon.Portal => PortalStrokes,
        NavIcon.Recall => RecallStrokes,
        NavIcon.Npc => NpcStrokes,
        NavIcon.Vendor => VendorStrokes,
        NavIcon.Chat => ChatStrokes,
        NavIcon.Pause => PauseStrokes,
        NavIcon.Checkpoint => CheckStrokes,
        NavIcon.Finish => FinishStrokes,
        NavIcon.Town => TownStrokes,
        _ => NoStrokes,
    };

    // ── Text ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Text over a point, its foot <paramref name="lift"/> above it and <paramref name="height"/> tall, dark-edged. Facing the
    /// character, or the camera on a host with the mesh call.
    /// </summary>
    public void Text(in GroundSpot g, float lift, float height, string text, uint rgb, float strength)
    {
        float s = height / NavStrokeFont.Height, u0 = -NavStrokeFont.Width(text) * s * 0.5f, half = NavStrokeFont.Stroke * 0.5f * s;
        int need = 0;
        foreach (char c in text) if (NavStrokeFont.Glyph(c) is { } glyph) foreach (float[] p in glyph) need += (p.Length / 2 - 1) * 4;
        if (!Room(need * 2)) return;
        _pivot = lift + height * 0.5f;
        for (int pass = 0; pass < 2; pass++)
            for (int c = 0; c < text.Length; c++)
            {
                if (NavStrokeFont.Glyph(text[c]) is not { } glyph) continue;
                float cu = u0 + c * NavStrokeFont.Advance * s;
                foreach (float[] p in glyph)
                    for (int k = 0; k + 3 < p.Length; k += 2)
                        Stroke(g, cu + p[k] * s, lift + p[k + 1] * s, cu + p[k + 2] * s, lift + p[k + 3] * s,
                            pass == 0 ? half * 2.1f : half, pass == 0 ? 0x06101Au : rgb, (pass == 0 ? 0.55f : 1f) * strength);
            }
    }

    /// <summary>How far to go, under the beacon's gem.</summary>
    public void Readout(in GroundSpot g, float yards, uint rgb)
    {
        float d = Distance(g);
        Text(g, 1.15f, Math.Clamp(0.30f + 0.014f * d, 0.30f, 1.4f), $"{MathF.Round(yards):0} YD", Mix(rgb, 0xFFFFFF, 0.92f), 1f);
    }

    /// <summary>A waypoint just reached: a ring thrown outward and sparks, over <paramref name="age"/> 0..1.</summary>
    public void Burst(in GroundSpot g, float reach, float age, uint rgb)
    {
        if (!_motion || age < 0f || age >= 1f) return;
        float fade = (1f - age) * (1f - age), spread = 1f - fade;
        Arc(g, reach * (1f + 1.1f * spread), 0.16f * (1f - age) + 0.03f, 0f, 1f, 24, rgb, 0.9f * fade);
        if (_mesh != null) MeshSparks(g, reach, age, rgb);
    }

    // ── Triangles ────────────────────────────────────────────────────────

    public float Distance(in GroundSpot g) => MathF.Sqrt(Sq(g.X - _vx) + Sq(g.Z - _vz));

    private bool Room(int triangles) => Used + triangles <= _budget;
    private static float Sq(float v) => v * v;

    // A pulse running along items in order (offset 0..1); steady with motion off.
    private float Wave(float offset) =>
        _motion ? 0.45f + 0.5f * (0.5f + 0.5f * MathF.Sin((float)(_t * 5.0 % Math.Tau) - offset * MathF.Tau)) : 0.9f;

    private static uint Mix(uint a, uint b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        uint C(int shift) => (uint)(((a >> shift) & 0xFF) * (1f - t) + ((b >> shift) & 0xFF) * t + 0.5f) << shift;
        return C(16) | C(8) | C(0);
    }

    private void GroundQuad(in GroundSpot g, float ax, float az, float bx, float bz, float cx, float cz, float dx, float dz, uint rgb, float alpha)
    {
        float ay = g.HeightAt(ax, az), by = g.HeightAt(bx, bz), cy = g.HeightAt(cx, cz), dy = g.HeightAt(dx, dz);
        Tri(g.X + ax, ay, g.Z + az, g.X + bx, by, g.Z + bz, g.X + cx, cy, g.Z + cz, rgb, alpha);
        Tri(g.X + ax, ay, g.Z + az, g.X + cx, cy, g.Z + cz, g.X + dx, dy, g.Z + dz, rgb, alpha);
    }

    // The upright plane through (x, z) that faces the character: u to its right, v up from y.
    private void Facing(float x, float z, out float rx, out float rz)
    {
        float dx = x - _vx, dz = z - _vz, d = MathF.Sqrt(dx * dx + dz * dz);
        if (d < 0.01f) { rx = 1f; rz = 0f; return; }
        rx = dz / d; rz = -dx / d;
    }

    private void UprightTri(float x, float y, float z, float au, float av, float bu, float bv, float cu, float cv, uint rgb, float alpha)
    {
        if (_mesh != null)
        {
            float p = _pivot;   // faces the camera, turning about this height
            Add(x, y + p, z, rgb, alpha, au, av - p); Add(x, y + p, z, rgb, alpha, bu, bv - p); Add(x, y + p, z, rgb, alpha, cu, cv - p);
            return;
        }
        Facing(x, z, out float rx, out float rz);
        Tri(x + rx * au, y + av, z + rz * au, x + rx * bu, y + bv, z + rz * bu, x + rx * cu, y + cv, z + rz * cu, rgb, alpha);
    }

    private void UprightQuad(float x, float y, float z, float au, float av, float bu, float bv, float cu, float cv, float du, float dv, uint rgb, float alpha)
    {
        UprightTri(x, y, z, au, av, bu, bv, cu, cv, rgb, alpha);
        UprightTri(x, y, z, au, av, cu, cv, du, dv, rgb, alpha);
    }

    // Both windings: a client that culls one side still shows it. Drawn twice where nothing is culled, so each
    // carries the alpha that makes the two together come to what was asked for.
    private void Tri(float x1, float y1, float z1, float x2, float y2, float z2, float x3, float y3, float z3, uint rgb, float alpha)
    {
        if (_mesh != null) { Add(x1, y1, z1, rgb, alpha); Add(x2, y2, z2, rgb, alpha); Add(x3, y3, z3, rgb, alpha); return; }
        uint c = Argb(rgb, 1f - MathF.Sqrt(1f - Math.Clamp(alpha, 0f, 1f)));
        _sink.Triangle(x1, y1, z1, x2, y2, z2, x3, y3, z3, c);
        _sink.Triangle(x1, y1, z1, x3, y3, z3, x2, y2, z2, c);
        Used += 2;
    }
}
