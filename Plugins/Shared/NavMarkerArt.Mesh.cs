// ============================================================================
//  RynthSuite - Plugins/Shared/NavMarkerArt.Mesh.cs
//  The Beacon look on an engine with the mesh call (API v107, Nav3DAddMesh): a colour at every corner, so edges
//  are soft and light falls off smoothly; glow that adds to the picture as light does; shapes that face the camera
//  in every frame. Glow alone washes out on bright ground, so every shape has a solid core on a dark edge. NavMarkerArt.cs draws the same
//  elements in flat triangles for a host without it.
// ============================================================================

using System;
using System.Runtime.InteropServices;

namespace RynthCore.Plugin.Shared;

/// <summary>A mesh corner, laid out as the SDK's Nav3DVertex (this file is compiled into tests without the SDK).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct NavCorner
{
    public float X, Y, Z;
    public uint Argb;
    public float Right, Up;
}

/// <summary>A sink that takes meshes (<see cref="HasMesh"/>: the host has the call).</summary>
internal interface INavMeshSink : INav3DSink
{
    bool HasMesh { get; }
    void Mesh(ReadOnlySpan<NavCorner> corners, uint flags);
}

internal sealed partial class NavArt
{
    /// <summary>The engine's mesh flag for light. Its other one (2, only where the world hides it) isn't used: it can't
    /// tell a monster from a wall, and drew the waypoint over whatever stood in front of it.</summary>
    public const uint Glow = 1;
    private const uint Edge = 0x030A14;   // the dark under lines, rings and arrows
    /// <summary>The most triangles on the mesh path: for the frame rate, the engine's buffer grows as needed.</summary>
    public const int MeshTriangles = 24000;
    /// <summary>The most a <see cref="Beacon"/> takes on the mesh path.</summary>
    public const int MeshBeaconTriangles = 5000;
    private const float MeshFarRange = 160f;

    private readonly INavMeshSink? _mesh;
    private NavCorner[] _run = Array.Empty<NavCorner>();
    private int _runCount;
    private uint _flags, _runFlags;   // for what comes next, and of what is held back
    private float _pivot;

    /// <summary>Drawing on the mesh path (soft edges, glow, facing the camera).</summary>
    public bool Rich => _mesh != null;

    /// <summary>Sends what is still held back. Call once, after the last element.</summary>
    public void Flush()
    {
        if (_runCount > 0) _mesh!.Mesh(_run.AsSpan(0, _runCount), _runFlags);
        _runCount = 0;
    }

    // Everything after this is drawn so, until it changes. Neighbours drawn alike go to the engine together.
    private uint Layer(uint flags)
    {
        uint was = _flags;
        _flags = flags;
        return was;
    }

    private void Add(float x, float y, float z, uint rgb, float alpha, float right = 0f, float up = 0f)
    {
        if (_flags != _runFlags) { Flush(); _runFlags = _flags; }
        if (_runCount == _run.Length) Array.Resize(ref _run, Math.Max(1536, _run.Length * 2));
        _run[_runCount++] = new NavCorner { X = x, Y = y, Z = z, Argb = Argb(rgb, alpha), Right = right, Up = up };
        if (_runCount % 3 == 0) Used++;
    }

    private void OnGround(in GroundSpot g, float dx, float dz, uint rgb, float alpha, float rise = 0f) =>
        Add(g.X + dx, g.HeightAt(dx, dz) + rise, g.Z + dz, rgb, alpha);

    private int MeshSegments(in GroundSpot g) => Distance(g) is var d && d < NearRange ? 64 : d < 45f ? 40 : 24;

    // Part of a ring from radius r0 to r1, its alpha shading from a0 to a1; r1 may stand above r0 (a curtain).
    private void Band(in GroundSpot g, float r0, float a0, float r1, float a1, float from, float to, uint rgb, float rise0 = 0f, float rise1 = 0f)
    {
        int n = Math.Max(1, (int)MathF.Ceiling(MeshSegments(g) * Math.Abs(to - from) - 0.001f));
        if (!Room(n * 2)) return;
        r0 = Math.Max(0f, r0); r1 = Math.Max(0f, r1);
        float s0 = MathF.Sin(from * MathF.Tau), c0 = MathF.Cos(from * MathF.Tau);
        for (int i = 1; i <= n; i++)
        {
            float a = (from + (to - from) * i / n) * MathF.Tau, s1 = MathF.Sin(a), c1 = MathF.Cos(a);
            OnGround(g, s0 * r0, c0 * r0, rgb, a0, rise0); OnGround(g, s0 * r1, c0 * r1, rgb, a1, rise1); OnGround(g, s1 * r1, c1 * r1, rgb, a1, rise1);
            OnGround(g, s0 * r0, c0 * r0, rgb, a0, rise0); OnGround(g, s1 * r1, c1 * r1, rgb, a1, rise1); OnGround(g, s1 * r0, c1 * r0, rgb, a0, rise0);
            s0 = s1; c0 = c1;
        }
    }

    // A ring with soft edges.
    private void MeshArc(in GroundSpot g, float radius, float width, float from, float to, uint rgb, float alpha)
    {
        // The dark edge, then the solid ring with a soft edge never thinner than about a pixel.
        float core = width * 0.45f, edge = width * 0.75f + Distance(g) * 0.0015f, dark = edge + width * 0.7f;
        Band(g, radius - dark, 0f, radius - core, 0.6f * alpha, from, to, Edge);
        Band(g, radius - core, 0.6f * alpha, radius + core, 0.6f * alpha, from, to, Edge);
        Band(g, radius + core, 0.6f * alpha, radius + dark, 0f, from, to, Edge);
        Band(g, radius - edge, 0f, radius - core, alpha, from, to, rgb);
        Band(g, radius - core, alpha, radius + core, alpha, from, to, rgb);
        Band(g, radius + core, alpha, radius + edge, 0f, from, to, rgb);
    }

    // Light spilling off a ring, both ways.
    private void Halo(in GroundSpot g, float radius, float spread, uint rgb, float alpha, float from = 0f, float to = 1f)
    {
        uint was = Layer(Glow);
        Band(g, radius - spread, 0f, radius, alpha, from, to, rgb);
        Band(g, radius, alpha, radius + spread, 0f, from, to, rgb);
        Layer(was);
    }

    // A curtain of light standing on a ring.
    private void Curtain(in GroundSpot g, float radius, float height, uint rgb, float alpha)
    {
        uint was = Layer(Glow);
        Band(g, radius, alpha, radius, alpha * 0.3f, 0f, 1f, rgb, 0f, height * 0.35f);
        Band(g, radius, alpha * 0.3f, radius, 0f, 0f, 1f, rgb, height * 0.35f, height);
        Layer(was);
    }

    // A round soft light facing the camera.
    private void MeshSprite(float x, float y, float z, float radius, uint rgb, float alpha)
    {
        const int Rim = 20;
        if (!Room(Rim * 3)) return;
        uint was = Layer(Glow);
        for (int i = 0; i < Rim; i++)
        {
            float a0 = i * MathF.Tau / Rim, a1 = (i + 1) * MathF.Tau / Rim;
            float s0 = MathF.Sin(a0) * radius, c0 = MathF.Cos(a0) * radius, s1 = MathF.Sin(a1) * radius, c1 = MathF.Cos(a1) * radius;
            const float Mid = 0.4f;   // two steps, so it falls off like light, not like a cone
            float half = alpha * 0.32f;
            Add(x, y, z, rgb, alpha); Add(x, y, z, rgb, half, s0 * Mid, c0 * Mid); Add(x, y, z, rgb, half, s1 * Mid, c1 * Mid);
            Add(x, y, z, rgb, half, s0 * Mid, c0 * Mid); Add(x, y, z, rgb, 0f, s0, c0); Add(x, y, z, rgb, 0f, s1, c1);
            Add(x, y, z, rgb, half, s0 * Mid, c0 * Mid); Add(x, y, z, rgb, 0f, s1, c1); Add(x, y, z, rgb, half, s1 * Mid, c1 * Mid);
        }
        Layer(was);
    }

    private void MeshWaypoint(in GroundSpot g, float reach, float width, uint rgb, float strength, float dirX, float dirZ)
    {
        float d = Distance(g);
        if (d > MeshFarRange || !Room(1200)) { MeshSprite(g.X, g.Y + 0.3f, g.Z, 0.5f + d * 0.006f, rgb, 0.7f * strength); return; }
        float fade = Math.Clamp((MeshFarRange - d) / 40f, 0f, 1f) * strength;
        Halo(g, reach, 0.34f, rgb, 0.30f * fade);
        MeshArc(g, reach, width, 0f, 1f, rgb, 0.9f * fade);
        MeshSprite(g.X, g.Y + 0.12f, g.Z, 0.32f, rgb, 0.55f * fade);
        if (dirX != 0f || dirZ != 0f) Pointer(g, reach + width * 1.2f, 0.32f, dirX, dirZ, rgb, 0.95f * fade);
    }

    // Bright at the tip and front edge, fading back along the arms.
    private void MeshChevron(in GroundSpot g, float dx, float dz, float scale, uint rgb, float alpha)
    {
        if (!Room(12)) return;
        float sx = dz, sz = -dx, wide = 0.42f * scale, back = 0.44f * scale, deep = 0.30f * scale;
        uint bright = Mix(rgb, 0xFFFFFF, 0.35f);
        // Its dark edge: the same arrow, a little bigger all round.
        for (int side = -1; side <= 1; side += 2)
        {
            const float Rim = 0.09f;
            float fx = dx * (0.1f + Rim * 1.4f), fz = dz * (0.1f + Rim * 1.4f), w = (wide + Rim) * side, b = back + Rim * 0.4f, t = deep + Rim * 1.6f;
            float wx = sx * w - dx * b, wz = sz * w - dz * b;
            OnGround(g, fx, fz, Edge, 0.7f * alpha); OnGround(g, wx + fx, wz + fz, Edge, 0.7f * alpha); OnGround(g, wx - dx * t, wz - dz * t, Edge, 0.45f * alpha);
            OnGround(g, fx, fz, Edge, 0.7f * alpha); OnGround(g, wx - dx * t, wz - dz * t, Edge, 0.45f * alpha); OnGround(g, -dx * t, -dz * t, Edge, 0.45f * alpha);
        }
        for (int pass = 0; pass < 2; pass++)
        {
            uint was = Layer(pass == 0 ? 0u : Glow);
            float a = pass == 0 ? alpha : alpha * 0.45f, grow = pass == 0 ? 1f : 1.7f, tail = pass == 0 ? 0.75f * alpha : 0f;
            for (int side = -1; side <= 1; side += 2)
            {
                float wx = sx * wide * side - dx * back, wz = sz * wide * side - dz * back, bx = dx * deep * grow, bz = dz * deep * grow;
                OnGround(g, dx * 0.1f, dz * 0.1f, bright, a); OnGround(g, wx + dx * 0.1f, wz + dz * 0.1f, rgb, a); OnGround(g, wx - bx, wz - bz, rgb, tail);
                OnGround(g, dx * 0.1f, dz * 0.1f, bright, a); OnGround(g, wx - bx, wz - bz, rgb, tail); OnGround(g, -bx, -bz, rgb, tail);
            }
            Layer(was);
        }
    }

    /// <summary>The path on the ground from a to b: a thread of light, soft at its sides. False on a host without the mesh call.</summary>
    public bool Ribbon(float ax, float ay, float az, float bx, float by, float bz, float width, uint rgb, float alpha)
    {
        if (_mesh == null) return false;
        float dx = bx - ax, dz = bz - az, len = MathF.Sqrt(dx * dx + dz * dz);
        if (len < 0.001f || !Room(12)) return true;
        float sx = dz / len, sz = -dx / len;
        // No thinner than about a pixel far off.
        float wa = width + 0.0016f * MathF.Sqrt(Sq(ax - _vx) + Sq(az - _vz)), wb = width + 0.0016f * MathF.Sqrt(Sq(bx - _vx) + Sq(bz - _vz));
        for (int pass = -1; pass < 2; pass++)   // the dark edge, the thread, its light
        {
            uint was = Layer(pass <= 0 ? 0u : Glow), c = pass < 0 ? Edge : rgb;
            float a = pass < 0 ? 0.7f * alpha : pass == 0 ? Math.Min(1f, alpha * 1.3f) : alpha * 0.28f, k = pass < 0 ? 3f : pass == 0 ? 1.5f : 5f;
            for (int side = -1; side <= 1; side += 2)
            {
                float oa = side * wa * k, ob = side * wb * k;
                Add(ax, ay, az, c, a); Add(ax + sx * oa, ay, az + sz * oa, c, 0f); Add(bx + sx * ob, by, bz + sz * ob, c, 0f);
                Add(ax, ay, az, c, a); Add(bx + sx * ob, by, bz + sz * ob, c, 0f); Add(bx, by, bz, c, a);
            }
            Layer(was);
        }
        return true;
    }

    private void MeshBeacon(in GroundSpot g, float reach, float width, float progress, uint rgb)
    {
        float bob = 0.12f * MathF.Sin((float)(_t * 2.0 % Math.Tau));
        float gemY = g.Y + 2.25f + bob, turn = (float)(_t * 1.1 % Math.Tau);

        Halo(g, reach, 0.55f, rgb, 0.40f);
        Band(g, 0f, 0.10f, reach, 0.30f, 0f, 1f, rgb);           // the ground inside, tinted
        MeshArc(g, reach, width, 0f, 1f, rgb, 0.65f);
        if (progress > 0.02f)
        {
            MeshArc(g, reach, width * 1.8f, 0f, progress, Mix(rgb, 0xFFFFFF, 0.45f), 1f);
            Halo(g, reach, 0.40f, rgb, 0.45f, 0f, progress);
        }
        float spin = (float)(_t * 0.12 % 1.0);
        for (int k = 0; k < 3; k++)
        {
            // Each arc trails off behind its head.
            const int Parts = 8;
            for (int i = 0; i < Parts; i++)
            {
                float a = spin + k / 3f + 0.2f * i / Parts;
                MeshArc(g, reach + width * 1.5f + 0.22f, 0.08f, a, a + 0.2f / Parts, rgb, 0.9f * (i + 1) / Parts);
            }
        }
        if (_motion)
            for (int k = 0; k < 2; k++)
            {
                float p = 1f - (float)((_t * 0.45 + k * 0.5) % 1.0);   // from the rim to the middle
                Halo(g, reach * p, 0.22f, rgb, 0.40f * MathF.Sin(p * MathF.PI));
            }
        Curtain(g, reach, 1.1f, rgb, 0.34f);
        MeshBeam(g, 11f, 1f, rgb);
        MeshSprite(g.X, gemY, g.Z, 1.15f + 0.1f * bob, rgb, 0.55f);
        MeshGem(g.X, gemY, g.Z, turn, rgb, 1f);
    }

    private void MeshGem(float x, float y, float z, float turn, uint rgb, float strength)
    {
        const int Faces = 6;
        const float R = 0.27f, H = 0.44f;
        if (!Room(Faces * 2)) return;
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < Faces; i++)
            {
                float a0 = turn + i * MathF.Tau / Faces, a1 = a0 + MathF.Tau / Faces, am = (a0 + a1) * 0.5f;
                bool front = MathF.Sin(am) * (_vx - x) + MathF.Cos(am) * (_vz - z) > 0f;
                if (front != (pass == 1)) continue;
                float x0 = x + MathF.Sin(a0) * R, z0 = z + MathF.Cos(a0) * R, x1 = x + MathF.Sin(a1) * R, z1 = z + MathF.Cos(a1) * R;
                float lit = 0.5f + 0.5f * MathF.Sin(am + 0.7f), alpha = (front ? 0.95f : 0.4f) * strength;
                uint top = Mix(rgb, 0xFFFFFF, 0.35f + 0.6f * lit), mid = Mix(rgb, 0xFFFFFF, 0.45f * lit), low = Mix(rgb, 0x00121C, 0.6f - 0.35f * lit);
                Add(x0, y, z0, mid, alpha); Add(x, y + H, z, top, alpha); Add(x1, y, z1, mid, alpha);
                Add(x0, y, z0, mid, alpha); Add(x1, y, z1, mid, alpha); Add(x, y - H, z, low, alpha);
            }
    }

    private void MeshBeam(in GroundSpot g, float height, float strength, uint rgb)
    {
        float scale = 1f + Distance(g) * 0.012f;   // still there across a field
        Shaft(g, height, 0.30f * scale, 0.40f * strength, Edge);   // solid under the light, for a bright background
        Shaft(g, height, 0.15f * scale, 0.90f * strength, rgb);
        uint was = Layer(Glow);
        Shaft(g, height, 0.62f * scale, 0.20f * strength, rgb);
        Shaft(g, height, 0.24f * scale, 0.40f * strength, rgb);
        Shaft(g, height, 0.06f * scale, 0.85f * strength, Mix(rgb, 0xFFFFFF, 0.7f));
        Layer(was);
    }

    // Upright light, brightest along its middle and fading out as it climbs, with brighter stretches rising in it.
    private void Shaft(in GroundSpot g, float height, float half, float alpha, uint rgb)
    {
        const int Steps = 16;
        if (!Room(Steps * 4)) return;
        for (int i = 0; i < Steps; i++)
        {
            float v0 = (float)i / Steps, v1 = (float)(i + 1) / Steps, a0 = At(v0), a1 = At(v1), y0 = g.Y + v0 * height, y1 = g.Y + v1 * height;
            for (int side = -1; side <= 1; side += 2)
            {
                float w = side * half;
                Add(g.X, y0, g.Z, rgb, a0); Add(g.X, y0, g.Z, rgb, 0f, w); Add(g.X, y1, g.Z, rgb, 0f, w);
                Add(g.X, y0, g.Z, rgb, a0); Add(g.X, y1, g.Z, rgb, 0f, w); Add(g.X, y1, g.Z, rgb, a1);
            }
        }

        float At(float v)
        {
            float wave = _motion ? 0.82f + 0.18f * MathF.Sin(v * 14f - (float)(_t * 3.0 % Math.Tau)) : 0.9f;
            return alpha * (1f - v) * (1f - v * 0.5f) * wave;
        }
    }

    private void MeshSwirl(in GroundSpot g, float radius, uint rgb, float strength)
    {
        const int Arms = 4, Steps = 20;
        if (!Room(Arms * Steps * 4)) return;
        uint was = Layer(Glow);
        float turn = (float)(_t * 1.6 % Math.Tau);
        for (int arm = 0; arm < Arms; arm++)
            for (int i = 0; i < Steps; i++)
            {
                Point(arm, i, out float x0, out float z0, out float ox0, out float oz0, out float a0, out uint c0);
                Point(arm, i + 1, out float x1, out float z1, out float ox1, out float oz1, out float a1, out uint c1);
                for (int side = -1; side <= 1; side += 2)
                {
                    OnGround(g, x0, z0, c0, a0); OnGround(g, x0 + ox0 * side, z0 + oz0 * side, c0, 0f); OnGround(g, x1 + ox1 * side, z1 + oz1 * side, c1, 0f);
                    OnGround(g, x0, z0, c0, a0); OnGround(g, x1 + ox1 * side, z1 + oz1 * side, c1, 0f); OnGround(g, x1, z1, c1, a1);
                }
            }
        Layer(was);

        // Along an arm, from the rim (0) in: the middle of it, half its width outward, its alpha and colour.
        void Point(int arm, int i, out float x, out float z, out float ox, out float oz, out float alpha, out uint color)
        {
            float f = i / (float)Steps, a = turn + arm * MathF.Tau / Arms + f * 3.6f, r = radius * (1f - 0.97f * f);
            float s = MathF.Sin(a), c = MathF.Cos(a), w = 0.20f * radius * MathF.Sin(MathF.PI * (0.10f + 0.80f * f));
            x = s * r; z = c * r; ox = s * w; oz = c * w;
            alpha = MathF.Min(1f, f * 5f) * (0.45f + 0.55f * f) * strength;
            color = Mix(rgb, 0xFFFFFF, 0.6f * f * f);
        }
    }

    private void MeshLandmark(in GroundSpot g, float radius, float width, NavIcon kind, uint rgb, float strength)
    {
        if (Distance(g) <= MeshFarRange)
        {
            Halo(g, radius, 0.5f, rgb, 0.40f * strength);
            MeshArc(g, radius, width, 0f, 1f, rgb, 0.95f * strength);
            if (kind is NavIcon.Portal or NavIcon.Recall or NavIcon.Town)
            {
                Band(g, 0f, 0.34f * strength, radius, 0.05f * strength, 0f, 1f, Mix(rgb, 0x000000, 0.65f));   // the dark it turns in
                MeshSwirl(g, radius * 0.94f, rgb, strength);
                MeshSprite(g.X, g.Y + 0.25f, g.Z, radius * 0.7f, Mix(rgb, 0xFFFFFF, 0.3f), 0.45f * strength);
            }
            else MeshArc(g, radius * 0.62f, width * 0.7f, 0f, 1f, rgb, 0.6f * strength);
            Curtain(g, radius, 1.3f, rgb, 0.32f * strength);
        }
        MeshBeam(g, 13f, 0.85f * strength, rgb);
    }

    private void MeshSparks(in GroundSpot g, float reach, float age, uint rgb)
    {
        const int Sparks = 18;
        float fade = 1f - age;
        for (int i = 0; i < Sparks; i++)
        {
            float a = i * 2.39996f, fast = 0.7f + 0.6f * ((i * 7) % 11) / 11f;   // spread evenly, at different speeds
            float r = reach * 0.4f + 2.4f * fast * age, h = 0.2f + 4.2f * fast * age - 3.6f * age * age;
            MeshSprite(g.X + MathF.Sin(a) * r, g.Y + Math.Max(0.05f, h), g.Z + MathF.Cos(a) * r, 0.20f * fade + 0.04f, Mix(rgb, 0xFFFFFF, 0.4f), fade);
        }
        MeshSprite(g.X, g.Y + 1.2f, g.Z, 2.2f * (0.4f + age), rgb, 0.6f * fade * fade);
    }
}
