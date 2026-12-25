using System.Globalization;
using System.Numerics;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthNav.RouteEditor;

/// <summary>
/// Scene-local metres to and from nav coordinates: NS/EW as /loc shows them and Z = metres / 240.
/// The same formula VTank and RynthAi use for a cell position (NavCoords.FromCell):
///     EW = (lbX * 8 + x / 24 - 1019.5) / 10,   NS = (lbY * 8 + y / 24 - 1019.5) / 10
/// Inside a dungeon x and y may be negative or past 192; the formula holds all the same, so a
/// dungeon route's coordinates only make sense together with its landblock.
/// </summary>
internal static class NavMath
{
    public const double ZScale = 240.0;

    public static double Ew(uint lb, double x) => ((((lb >> 8) & 0xFF) * 192.0 + x) / 24.0 - 1019.5) / 10.0;
    public static double Ns(uint lb, double y) => (((lb & 0xFF) * 192.0 + y) / 24.0 - 1019.5) / 10.0;
    public static double X(uint lb, double ew) => (ew * 10.0 + 1019.5) * 24.0 - ((lb >> 8) & 0xFF) * 192.0;
    public static double Y(uint lb, double ns) => (ns * 10.0 + 1019.5) * 24.0 - (lb & 0xFF) * 192.0;

    public static Vector3 Local(uint lb, NavPoint p) => new((float)X(lb, p.EW), (float)Y(lb, p.NS), (float)(p.Z * ZScale));

    public static void Set(uint lb, NavPoint p, Vector3 local)
    {
        p.EW = Ew(lb, local.X);
        p.NS = Ns(lb, local.Y);
        p.Z = local.Z / ZScale;
    }

    /// <summary>The landblock under a map coordinate (an outdoor one; dungeons need their own).</summary>
    public static uint LandblockAt(double ns, double ew)
    {
        int x = (int)Math.Floor((ew * 10.0 + 1019.5) * 24.0 / 192.0);
        int y = (int)Math.Floor((ns * 10.0 + 1019.5) * 24.0 / 192.0);
        return (uint)((Math.Clamp(x, 0, 255) << 8) | Math.Clamp(y, 0, 255));
    }

    public static string Loc(double ns, double ew) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Abs(ns):0.000}{(ns >= 0 ? 'N' : 'S')}, {Math.Abs(ew):0.000}{(ew >= 0 ? 'E' : 'W')}");

    public static string LocShort(double ns, double ew) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Abs(ns):0.0}{(ns >= 0 ? 'N' : 'S')}, {Math.Abs(ew):0.0}{(ew >= 0 ? 'E' : 'W')}");

    /// <summary>"42.5N, 33.6E" (also "42.5 N 33.6 E", either order when lettered).</summary>
    public static bool TryParseLoc(string s, out double ns, out double ew)
    {
        ns = ew = 0;
        var parts = new List<string>();
        foreach (var t in s.Replace(',', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (t.Length == 1 && "NSEWnsew".Contains(t[0]) && parts.Count > 0) parts[^1] += t;
            else parts.Add(t);
        }
        if (parts.Count != 2) return false;
        if (!One(parts[0], out double a, out char ka) || !One(parts[1], out double b, out char kb)) return false;
        if (ka == 'E' || kb == 'N') { ns = b; ew = a; }
        else { ns = a; ew = b; }
        return ka != kb || ka == ' ';

        static bool One(string t, out double v, out char axis)
        {
            axis = ' ';
            v = 0;
            char last = char.ToUpperInvariant(t[^1]);
            double sign = 1;
            if ("NSEW".Contains(last))
            {
                axis = last is 'N' or 'S' ? 'N' : 'E';
                if (last is 'S' or 'W') sign = -1;
                t = t[..^1];
            }
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return false;
            v *= sign;
            return true;
        }
    }

    public static double Dist2D(Vector3 a, Vector3 b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>A copy of a nav point with every field.</summary>
    public static NavPoint Clone(NavPoint p) => new()
    {
        Type = p.Type, NS = p.NS, EW = p.EW, Z = p.Z,
        SpellId = p.SpellId, PauseTimeMs = p.PauseTimeMs, ChatCommand = p.ChatCommand,
        JumpHeading = p.JumpHeading, JumpShift = p.JumpShift, JumpMs = p.JumpMs,
        TargetName = p.TargetName, ObjectClass = p.ObjectClass, IsTie = p.IsTie, VendorId = p.VendorId,
        PortalExitNS = p.PortalExitNS, PortalExitEW = p.PortalExitEW, PortalExitZ = p.PortalExitZ,
        Doorway = p.Doorway,
    };
}
