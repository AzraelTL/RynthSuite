using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi.Raycasting;

/// <summary>
/// A door's own line across its doorway: its direction, and how far it reaches from its middle each way.
///
/// The closed-door test took a door for what lies within 1.6 m of its middle. About 1,950 of the 26,350 doors the
/// server places are 5.4 m double doors, and a shot through the outer metre of one read as clear (2026-12-23). The
/// client doesn't say how wide a door is, but a door fills its doorway: the walls beside it do.
/// </summary>
internal readonly record struct DoorSpan(double DirX, double DirY, double Back, double Ahead)
{
    /// <summary>No half of a door is looked for past this.</summary>
    public const float HalfWidthMaxM = 4.0f;
    /// <summary>Half a double door: what stands in an opening too wide to measure (over 8 m) is no single door.</summary>
    public const double DoubleDoorHalfM = 2.7;

    /// <summary>
    /// Measures the doorway of a door standing at (x, y, z), along its line (its model's x axis), 1 m up: on each
    /// side to the end of the opening, which is a wall across that line (the jamb) or the wall the opening is cut
    /// in, met by a short look through the line. A side with neither within <see cref="HalfWidthMaxM"/> gets
    /// <paramref name="least"/>; when both have neither, half a double door.
    /// </summary>
    public static DoorSpan Measure(List<BoundingVolume> walls, float x, float y, float z, float headingDegrees, double least)
    {
        double yaw = -headingDegrees * Math.PI / 180.0;   // AC's headings run clockwise from north
        float ux = (float)Math.Cos(yaw), uy = (float)Math.Sin(yaw);
        Vector3 At(float along, float across) => new(x + ux * along - uy * across, y + uy * along + ux * across, z + 1.0f);
        double Reach(int way)
        {
            const float Past = 0.3f;   // the ray test passes over what is this close to its far end
            const float Look = 0.8f, Step = 0.1f;
            double reach = double.MaxValue;
            if (RaycastEngine.IsLinearPathBlocked(At(0, 0), At((HalfWidthMaxM + Past) * way, 0), walls, false, out var jamb))
                reach = (jamb - At(0, 0)).Length();
            for (float u = (float)least; u <= HalfWidthMaxM && u < reach; u += Step)
                if (RaycastEngine.IsLinearPathBlocked(At(u * way, -Look), At(u * way, Look), walls))
                    reach = u;
            return reach == double.MaxValue ? 0 : Math.Max(least, reach);
        }
        double back = Reach(-1), ahead = Reach(1);
        double unknown = back == 0 && ahead == 0 ? DoubleDoorHalfM : least;
        return new DoorSpan(ux, uy, back == 0 ? unknown : back, ahead == 0 ? unknown : ahead);
    }

    /// <summary>
    /// Whether the line (dx, dy) crosses the door, whose middle is at (mx, my), both from the line's start.
    /// <paramref name="t"/>: where on the line, 0 to 1 between its ends.
    /// </summary>
    public bool Crosses(double mx, double my, double dx, double dy, out double t)
    {
        t = 0;
        double det = DirY * dx - DirX * dy;
        if (Math.Abs(det) < 1e-9) return false;   // along the door, or no span known
        t = (DirY * mx - DirX * my) / det;
        double at = (dy * mx - dx * my) / det;    // along the door from its middle
        return at >= -Back && at <= Ahead;
    }
}
