// ============================================================================
//  RynthSuite - Plugins/Shared/NavMarkerArt.Comet.cs
//  A light that runs from the character along the path ahead, over and over: where to go next, at a glance.
//  Only with the mesh call (NavMarkerArt.Mesh.cs) and with Marker Motion on.
// ============================================================================

using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.Shared;

internal sealed partial class NavArt
{
    /// <summary>How far ahead the comet runs, in metres of path.</summary>
    public const float CometRange = 45f;
    /// <summary>The most a <see cref="Comet"/> takes.</summary>
    public const int CometTriangles = 1400;
    private const float CometSpeed = 20f, CometTail = 7f, CometRest = 0.7f, CometFade = 10f;

    /// <summary>
    /// The comet, on a path that begins at the character. Its run takes the same time whatever the path's length, so
    /// it doesn't jump as the path shortens underfoot: on a short path it runs into the end and waits.
    /// </summary>
    public void Comet(List<(float X, float Y, float Z)> path, uint rgb)
    {
        if (_mesh == null || !_motion || path.Count < 2 || !Room(CometTriangles)) return;
        float length = 0f;
        for (int i = 1; i < path.Count; i++) length += Flat(path[i - 1], path[i]);
        if (length < 1.5f) return;
        float end = Math.Min(length, CometRange);
        float head = (float)(_t % ((CometRange + CometTail) / CometSpeed + CometRest)) * CometSpeed;
        if (head - CometTail >= end) return;

        const int Beads = 16;
        uint hot = Mix(rgb, 0xFFFFFF, 0.75f);
        (float X, float Y, float Z) last = default;
        bool any = false;
        for (int i = Beads; i >= 0; i--)   // from the tail to the head
        {
            float back = (float)i / Beads, s = head - back * CometTail;
            if (s < 0f || s > end) { any = false; continue; }
            float near = 1f - back, glow = near * near * Edge(s);
            var p = Along(path, s);
            uint c = Mix(rgb, hot, near);
            if (any) Ribbon(last.X, last.Y + 0.03f, last.Z, p.X, p.Y + 0.03f, p.Z, 0.05f + 0.16f * near, c, 0.9f * glow);
            MeshSprite(p.X, p.Y + 0.35f, p.Z, 0.10f + 0.30f * near, c, 0.55f * glow);
            last = p; any = true;
        }
        if (head > end) return;
        var h = Along(path, head);
        float lit = Edge(head);
        MeshSprite(h.X, h.Y + 0.35f, h.Z, 1.25f, rgb, 0.50f * lit);
        MeshSprite(h.X, h.Y + 0.35f, h.Z, 0.34f, 0xFFFFFF, lit);

        // Up over the first steps, down over the last of its range; a path that ends sooner takes it at full light.
        float Edge(float s) => Math.Clamp(s / 2f, 0f, 1f) * Math.Clamp((CometRange - s) / CometFade, 0f, 1f);
    }

    /// <summary>
    /// Cuts a leg to what is ahead of the character: it then begins at the place on it nearest to them. False (left as it
    /// is) when they are further than <paramref name="reach"/> off it.
    /// </summary>
    public static bool StartAt(List<(float X, float Y, float Z)> leg, float x, float z, float reach)
    {
        int best = -1;
        float bestT = 0f, bestD = reach * reach;
        for (int i = 0; i + 1 < leg.Count; i++)
        {
            float dx = leg[i + 1].X - leg[i].X, dz = leg[i + 1].Z - leg[i].Z, sq = dx * dx + dz * dz;
            float t = sq < 1e-6f ? 0f : Math.Clamp(((x - leg[i].X) * dx + (z - leg[i].Z) * dz) / sq, 0f, 1f);
            float d = Sq(leg[i].X + dx * t - x) + Sq(leg[i].Z + dz * t - z);
            if (d <= bestD) { best = i; bestT = t; bestD = d; }
        }
        if (best < 0) return false;
        leg[best] = Between(leg[best], leg[best + 1], bestT);
        leg.RemoveRange(0, best);
        return true;
    }

    private static float Flat((float X, float Y, float Z) a, (float X, float Y, float Z) b) => MathF.Sqrt(Sq(b.X - a.X) + Sq(b.Z - a.Z));

    private static (float X, float Y, float Z) Between((float X, float Y, float Z) a, (float X, float Y, float Z) b, float t) =>
        (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);

    private static (float X, float Y, float Z) Along(List<(float X, float Y, float Z)> path, float s)
    {
        for (int i = 1; i < path.Count; i++)
        {
            float d = Flat(path[i - 1], path[i]);
            if (s <= d) return d < 1e-4f ? path[i] : Between(path[i - 1], path[i], s / d);
            s -= d;
        }
        return path[^1];
    }
}
