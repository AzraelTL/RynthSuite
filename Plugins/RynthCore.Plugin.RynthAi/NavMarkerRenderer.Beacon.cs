using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

// Marker Style "Beacon" (2026-12-28), the default: the route drawn with the shared NavArt (Plugins/Shared/NavMarkerArt.cs).
// What it shows beyond the classic rings and lines:
//   * chevrons run along the path the way nav walks it (a Linear route turns them round on the way back), and each
//     ring points to the next waypoint;
//   * what is behind you on a Once or Linear route is grey, what is ahead is brighter the sooner it comes;
//   * the waypoint nav is heading for has a beam you can see across a field, and its ring fills as you close in;
//   * icons over a point say what nav does there (portal, recall, NPC, vendor, chat, pause), without labels on;
//   * rings lie on the slope they are on (terrain or dungeon floor) and are still exactly the nav point reach;
//   * the line carries on past a pause, vendor or chat step, where the classic one breaks.
internal sealed partial class NavMarkerRenderer
{
    /// <summary>The most Nav3D triangles the Beacon markers use a tick (the engine keeps 8192 for every plugin; labels have their own).</summary>
    internal const int BeaconTriangleBudget = 3600;
    private const int MaxChevrons = 60;
    private const int MaxIconPoints = 14;
    private const float IconRange = 90f;
    private const int IconReserve = 900;
    // A chat or NPC step can teleport: the line is carried past one only to a point this near.
    private const float BridgeYards = 30f;

    /// <summary>The way a Linear route is being walked, 1 or -1 (NavigationEngine.LinearDirection).</summary>
    internal Func<int>? LinearDirection { get; set; }
    /// <summary>The animation clock, in seconds (the tests set their own).</summary>
    internal Func<double> Clock { get; set; } = static () => Environment.TickCount64 / 1000.0;

    // What happens at each ground point, worked out once per route.
    private object? _iconRoute;
    private int _iconCount;
    private NavIcon[]?[] _icons = Array.Empty<NavIcon[]?>();

    // The slope under each waypoint, worked out once per route and landblock (cleared with the floor cache).
    private readonly Dictionary<int, (float X, float Z)> _slopeCache = new();

    // How far off the active waypoint was when nav turned to it: its ring fills from there.
    private int _legIndex = -1;
    private object? _legRoute;
    private float _legStart;

    private void RenderBeacon(NavRouteParser route, int winStart, int count, float px, float py, float pz,
        double playerNS, double playerEW, float ringRadius, float heightOffset)
    {
        float ringWidth = _settings.NavRingThickness * 0.02f;
        float lineThick = _settings.NavLineThickness * 0.01f;
        var points = route.Points;
        int n = points.Count, active = _settings.ActiveNavIndex;
        int dir = route.RouteType == NavRouteType.Linear && LinearDirection?.Invoke() < 0 ? -1 : 1;

        int at = dir > 0 ? PointOf(points, active) : active;   // what is behind you is counted from here

        NavOverlayFrame overlay = BuildOverlay(route, px, py, pz, playerNS, playerEW, heightOffset);
        INav3DSink sink = _sink ??= new HostNav3DSink(_host);
        NavOverlay.EmitGuide(overlay, sink, lineThick);
        PrepareFloorCache(route);
        PrepareIcons(route);

        var art = new NavArt(sink, BeaconTriangleBudget, px, py, Clock(), _settings.NavMarkerMotion);

        // ── Where everything is ──────────────────────────────────────
        var spots = new GroundSpot[count];
        var valid = new bool[count];
        var dist = new float[count];
        for (int k = 0; k < count; k++)
        {
            int i = WindowAbsIdx(winStart, k, n);
            var pt = points[i];
            if (!HasGroundCoords(pt.Type)) continue;
            float wx = px + (float)((pt.EW - playerEW) * 240.0), wz = py + (float)((pt.NS - playerNS) * 240.0);
            float floorY = (float)(pt.Z * NavToMetres);
            // On a known slope the ring is tilted to lie on it; otherwise it is sunk into it as before (Slope Sink).
            spots[k] = SlopeAt(i, wx, floorY, wz, ringRadius) is { } slope
                ? new GroundSpot(wx, floorY + heightOffset, wz, slope.X, slope.Z)
                : new GroundSpot(wx, ResolveMarkerWorldY(route, i, heightOffset), wz);
            valid[k] = true;
            dist[k] = art.Distance(spots[k]);
        }

        // ── The path ────────────────────────────────────────────────
        var toward = new (float X, float Z)[count];   // each ring's pointer
        var legs = new Dictionary<int, (int To, List<(float X, float Y, float Z)> Points)>();   // by the slot walked from
        int chevrons = MaxChevrons;
        for (int k = 0; k < count; k++)
        {
            if (!valid[k]) continue;
            int nk = NextTravelSlot(points, spots, valid, winStart, k, count, n, route.RouteType == NavRouteType.Circular);
            if (nk < 0) continue;
            GroundSpot a = spots[k], b = spots[nk];
            int ia = WindowAbsIdx(winStart, k, n), ib = WindowAbsIdx(winStart, nk, n);

            float dx = b.X - a.X, dz = b.Z - a.Z, len = MathF.Sqrt(dx * dx + dz * dz);
            if (len > 0.01f)
            {
                if (dir > 0) toward[k] = (dx / len, dz / len);
                else toward[nk] = (-dx / len, -dz / len);
            }

            float[]? heights = FloorHeights(ia, ib, a.X, a.Y, a.Z, b.X, b.Y, b.Z, heightOffset);
            int target = dir > 0 ? ib : ia;
            bool passed = IsPassed(route.RouteType, target, at, dir);
            uint rgb = passed ? NavArt.Passed : target == active ? NavArt.Active : NavArt.Route;
            float strength = StrengthOf(route.RouteType, target, at, dir, n);

            // A thin line keeps the path readable past the chevrons' range.
            uint line = NavArt.Argb(rgb, 0.60f * strength);
            float ribbon = Math.Max(0.03f, lineThick);
            int steps = heights?.Length - 1 ?? 1;
            var laid = new List<(float X, float Y, float Z)>(steps + 1) { (a.X, heights?[0] ?? a.Y, a.Z) };
            for (int s = 0; s < steps; s++)
            {
                float t0 = (float)s / steps, t1 = (float)(s + 1) / steps;
                float x0 = a.X + dx * t0, y0 = heights?[s] ?? a.Y, z0 = a.Z + dz * t0;
                float x1 = a.X + dx * t1, y1 = heights?[s + 1] ?? b.Y, z1 = a.Z + dz * t1;
                laid.Add((x1, y1, z1));
                if (!art.Ribbon(x0, y0, z0, x1, y1, z1, ribbon, rgb, 0.75f * strength))
                    sink.Line(x0, y0, z0, x1, y1, z1, lineThick * 0.5f, line);
            }
            if (passed) continue;
            if (dir < 0) laid.Reverse();
            legs[dir > 0 ? k : nk] = (dir > 0 ? nk : k, laid);
            float gap = ringRadius + 0.3f, scale = Math.Clamp(lineThick / 0.06f, 0.6f, 1.8f);
            chevrons -= dir > 0
                ? art.Chevrons(a.X, a.Y, a.Z, b.X, b.Y, b.Z, heights, gap, scale, rgb, strength, chevrons)
                : art.Chevrons(b.X, b.Y, b.Z, a.X, a.Y, a.Z, Reversed(heights), gap, scale, rgb, strength, chevrons);
        }

        // ── Rings, nearest first (the far ones shrink to a diamond, or give way when the budget runs out) ──
        var order = new List<int>(count);
        int activeSlot = -1;
        for (int k = 0; k < count; k++)
        {
            if (!valid[k]) continue;
            order.Add(k);
            if (WindowAbsIdx(winStart, k, n) == active) activeSlot = k;
        }
        order.Sort((a, b) => dist[a].CompareTo(dist[b]));
        int later = art.BeaconRoom + (art.Rich ? 4 * IconReserve : IconReserve);
        art.Reserve(later);
        foreach (int k in order)
        {
            if (k == activeSlot) continue;
            int i = WindowAbsIdx(winStart, k, n);
            var pt = points[i];
            bool passed = IsPassed(route.RouteType, i, at, dir);
            uint rgb = passed ? NavArt.Passed : pt.Type switch
            {
                NavPointType.Jump => NavArt.Jump,
                NavPointType.Checkpoint => NavArt.Gold,
                _ => NavArt.Route,
            };
            float strength = StrengthOf(route.RouteType, i, at, dir, n);
            float reach = ringRadius;
            art.Waypoint(spots[k], reach, ringWidth, rgb, strength, toward[k].X, toward[k].Z);
            Extras(art, pt, spots[k], reach, dist[k], toward[k], rgb, strength);
        }
        art.Reserve(-later);

        // ── The waypoint nav is heading for ─────────────────────────
        if (activeSlot >= 0)
        {
            var pt = points[active];
            float reach = ringRadius;
            art.Beacon(spots[activeSlot], reach, ringWidth, LegProgress(route, active, dist[activeSlot], ReachOf(pt, ringRadius)), NavArt.Active);
            Extras(art, pt, spots[activeSlot], reach, dist[activeSlot], toward[activeSlot], NavArt.Active, 1f);
        }

        // ── The light racing on ahead ───────────────────────────────
        if (activeSlot >= 0 && _settings.ActivePortalObjId == 0)
            art.Comet(PathAhead(legs, activeSlot, spots[activeSlot], px, pz + heightOffset, py), NavArt.Active);

        // ── The waypoint just reached ───────────────────────────────
        NoteArrival(route, active, winStart, count, n, valid, dist, ringRadius);
        if (_burstIndex >= 0)
        {
            float age = (float)((Clock() - _burstAt) / BurstSeconds);
            if (age >= 1f || age < 0f || !ReferenceEquals(_burstRoute, route)) _burstIndex = -1;
            else
                for (int k = 0; k < count; k++)
                    if (valid[k] && WindowAbsIdx(winStart, k, n) == _burstIndex)
                        art.Burst(spots[k], ringRadius, age, NavArt.Active);
        }

        // ── The portal in use, at its real place ────────────────────
        uint portalId = _settings.ActivePortalObjId;
        if (portalId != 0 && _host.HasGetObjectPosition &&
            _host.TryGetObjectPosition(portalId, out uint pcell, out float ppx, out float ppy, out float ppz) &&
            NavCoordinateHelper.TryConvertPoseToCoords(pcell, ppx, ppy, out double portNS, out double portEW))
        {
            var gate = new GroundSpot(px + (float)((portEW - playerEW) * 240.0), ppz + heightOffset, py + (float)((portNS - playerNS) * 240.0));
            float underfoot = pz + heightOffset;
            if (!art.Ribbon(px, underfoot, py, gate.X, gate.Y, gate.Z, lineThick, NavArt.Portal, 0.75f))
                sink.Line(px, underfoot, py, gate.X, gate.Y, gate.Z, lineThick * 0.5f, NavArt.Argb(NavArt.Portal, 0.6f));
            art.Chevrons(px, underfoot, py, gate.X, gate.Y, gate.Z, null, 0.6f, 1f, NavArt.Portal, 1f, 12);
            art.Comet(new() { (px, underfoot, py), (gate.X, gate.Y, gate.Z) }, NavArt.Portal);
            art.Landmark(gate, Math.Max(ringRadius, 1.5f), ringWidth, NavIcon.Portal, 1f);
        }

        // ── Icons, far to near (nothing here writes depth: the nearer covers the farther) ──
        int first = 0, shown = 0;
        for (; first < order.Count && shown < MaxIconPoints && dist[order[first]] <= IconRange; first++)
            if (_icons[WindowAbsIdx(winStart, order[first], n)] != null) shown++;
        for (int o = first - 1; o >= 0; o--)
        {
            int k = order[o], i = WindowAbsIdx(winStart, k, n);
            if (_icons[i] is not { } icons) continue;
            float lift = k == activeSlot ? 3.0f : 1.1f;   // over the gem
            float labels = LabelTop(overlay, spots[k], dist[k]);
            lift = art.Rich && labels > 0f ? lift + labels - Nav3DText.LabelLift : Math.Max(lift, labels);
            art.Icons(spots[k], lift, icons, IsPassed(route.RouteType, i, at, dir) ? 0.4f : 1f);
        }

        if (activeSlot >= 0 && dist[activeSlot] > ringRadius + 1f)
            art.Readout(spots[activeSlot], dist[activeSlot], NavArt.Active);
        if (overlay.Labels.Count > 0 && !art.Rich) NavOverlay.EmitLabels(overlay, sink, NavArt.Argb(NavArt.Active, 1f));
        else
            foreach (NavLabel l in overlay.Labels)
            {
                bool own = l.Color == NavOverlay.ActiveLabelColor;
                var spot = new GroundSpot(l.X, l.Y, l.Z);
                float h = Nav3DText.LineHeight(art.Distance(spot));
                float foot = activeSlot >= 0 && MathF.Abs(l.X - spots[activeSlot].X) < 0.01f && MathF.Abs(l.Z - spots[activeSlot].Z) < 0.01f ? 3f : Nav3DText.LabelLift;
                art.Text(spot, foot + l.Row * h * 1.5f, h, l.Text, own ? NavArt.Active : l.Color & 0xFFFFFF, 1f);
            }
        art.Flush();
    }

    // How far off the leg nav is walking the character can be with the comet still starting on it.
    private const float OnLegYards = 4f;

    // From the character to the active waypoint, along the leg there when they are on it, and on over the legs after it.
    private static List<(float X, float Y, float Z)> PathAhead(Dictionary<int, (int To, List<(float X, float Y, float Z)> Points)> legs,
        int activeSlot, in GroundSpot target, float x, float underfoot, float z)
    {
        var path = new List<(float X, float Y, float Z)>();
        foreach (var leg in legs.Values)
            if (leg.To == activeSlot) { path.AddRange(leg.Points); break; }
        if (!NavArt.StartAt(path, x, z, OnLegYards))
        {
            path.Clear();
            path.Add((x, underfoot, z));
            path.Add((target.X, target.Y, target.Z));
        }
        // At most once round: a short Circular route comes back to where it began.
        for (int at = activeSlot, hops = 0; hops < legs.Count && legs.TryGetValue(at, out var next); at = next.To, hops++)
            path.AddRange(next.Points);
        return path;
    }

    // How close nav goes to a point. The rings are drawn at the Nav Point Reach setting itself, so they change with it.
    private static float ReachOf(NavPoint pt, float ringRadius) =>
        pt.Doorway ? Math.Min(ringRadius, (float)NavigationEngine.DoorwayReachYd) : ringRadius;

    private static void Extras(NavArt art, NavPoint pt, in GroundSpot g, float reach, float distance, (float X, float Z) toward, uint rgb, float strength)
    {
        if (distance > NavArt.FarRange) return;
        if (pt.Doorway)
        {
            // Nav goes closer to a doorway point than the setting: a second ring at the reach it uses there.
            float tight = ReachOf(pt, reach);
            if (tight < reach - 0.1f) art.Arc(g, tight, 0.07f, 0f, 1f, 24, rgb, 0.8f * strength);
            art.DoorPosts(g, tight, rgb, strength, toward.X, toward.Z);
        }
        if (pt.Type == NavPointType.Jump) art.JumpArrow(g, reach, (float)pt.JumpHeading, (float)(pt.JumpMs / 1000.0), strength);
    }

    /// <summary>Behind you on this pass: a Once route's done points, a Linear one's on the way it is going. A Circular route has none.</summary>
    internal static bool IsPassed(NavRouteType type, int i, int active, int dir) =>
        type is NavRouteType.Once or NavRouteType.Linear && (dir > 0 ? i < active : i > active);

    /// <summary>
    /// The ground point nav is at or heading for: the active one, or, while it does a step (a portal, an NPC), the
    /// point the step is done at, which isn't behind you yet.
    /// </summary>
    internal static int PointOf(IReadOnlyList<NavPoint> points, int active)
    {
        if (active < 0 || active >= points.Count) return active;
        for (int i = active; i >= 0; i--)
            if (HasGroundCoords(points[i].Type)) return i;
        return active;
    }

    // Brightest at the active waypoint, down to a bit over half twenty points on.
    private static float StrengthOf(NavRouteType type, int i, int active, int dir, int n)
    {
        if (IsPassed(type, i, active, dir)) return 0.4f;
        int ahead = (i - active) * dir;
        if (ahead < 0) ahead += n;
        return 1f - 0.45f * Math.Clamp(ahead, 0, 20) / 20f;
    }

    /// <summary>
    /// The window slot of the waypoint walked to after slot <paramref name="k"/>, past steps done in place: a pause or
    /// vendor always, a chat or NPC step only to a near point (it may teleport). -1: a portal or recall, or none.
    /// </summary>
    private static int NextTravelSlot(List<NavPoint> points, GroundSpot[] spots, bool[] valid, int winStart, int k, int count, int n, bool circular)
    {
        bool mayTeleport = false;
        for (int at = NextInWindow(k, count, n, circular), hops = 0; at >= 0 && at != k && hops < count; at = NextInWindow(at, count, n, circular), hops++)
        {
            if (valid[at])
            {
                if (!mayTeleport) return at;
                float dx = spots[at].X - spots[k].X, dz = spots[at].Z - spots[k].Z;
                return dx * dx + dz * dz <= BridgeYards * BridgeYards ? at : -1;
            }
            switch (points[WindowAbsIdx(winStart, at, n)].Type)
            {
                case NavPointType.Pause or NavPointType.OpenVendor: break;
                case NavPointType.Chat or NavPointType.Npc: mayTeleport = true; break;
                default: return -1;
            }
        }
        return -1;
    }

    private static float[]? Reversed(float[]? h)
    {
        if (h == null) return null;
        var r = (float[])h.Clone();
        Array.Reverse(r);
        return r;
    }

    // The waypoint nav has just walked to: it moved on from it while the character stood within reach.
    private const double BurstSeconds = 0.9;
    private int _burstIndex = -1, _lastActive = -1;
    private object? _burstRoute, _lastRoute;
    private double _burstAt;

    private void NoteArrival(object route, int active, int winStart, int count, int n, bool[] valid, float[] dist, float ringRadius)
    {
        int was = _lastActive;
        bool same = ReferenceEquals(route, _lastRoute);
        _lastActive = active;
        _lastRoute = route;
        if (!same || was == active || was < 0) return;
        for (int k = 0; k < count; k++)
            if (valid[k] && WindowAbsIdx(winStart, k, n) == was && dist[k] <= ringRadius + 1.5f)
            {
                _burstIndex = was;
                _burstRoute = route;
                _burstAt = Clock();
            }
    }

    private float LegProgress(object route, int active, float distance, float reach)
    {
        if (active != _legIndex || !ReferenceEquals(route, _legRoute)) { _legIndex = active; _legRoute = route; _legStart = distance; }
        else if (distance > _legStart) _legStart = distance;   // moved away: a fight, a detour
        float whole = _legStart - reach;
        return whole <= 0.01f ? 1f : Math.Clamp(1f - (distance - reach) / whole, 0f, 1f);
    }

    // The top of a point's label lines, over the point (0: none).
    private static float LabelTop(NavOverlayFrame overlay, in GroundSpot g, float distance)
    {
        int rows = 0;
        foreach (NavLabel l in overlay.Labels)
            if (Math.Abs(l.X - g.X) < 0.01f && Math.Abs(l.Z - g.Z) < 0.01f) rows = Math.Max(rows, l.Row + 1);
        return rows == 0 ? 0f : Nav3DText.LabelLift + rows * Nav3DText.LineHeight(distance) * 1.5f;
    }

    private void PrepareIcons(NavRouteParser route)
    {
        if (ReferenceEquals(route, _iconRoute) && _iconCount == route.Points.Count) return;
        _iconRoute = route;
        _iconCount = route.Points.Count;
        _icons = IconsOf(route.Points, route.RouteType);
    }

    /// <summary>
    /// Each ground point's icons (null: none): a checkpoint's own, then the steps done there (up to three, as listed,
    /// one of a kind), and a Once route's last point the finish.
    /// </summary>
    internal static NavIcon[]?[] IconsOf(IReadOnlyList<NavPoint> points, NavRouteType type)
    {
        const int Most = 3;
        var icons = new NavIcon[]?[points.Count];
        int ground = -1;
        for (int i = 0; i < points.Count; i++)
        {
            NavIcon icon = points[i].Type switch
            {
                NavPointType.Checkpoint => NavIcon.Checkpoint,
                NavPointType.PortalNPC => NavIcon.Portal,
                NavPointType.Recall => NavIcon.Recall,
                NavPointType.Npc => NavIcon.Npc,
                NavPointType.OpenVendor => NavIcon.Vendor,
                NavPointType.Chat => NavIcon.Chat,
                NavPointType.Pause => NavIcon.Pause,
                _ => NavIcon.None,
            };
            if (HasGroundCoords(points[i].Type)) ground = i;
            if (icon != NavIcon.None && ground >= 0) Hang(ground, icon);
        }
        if (type == NavRouteType.Once && ground >= 0) Hang(ground, NavIcon.Finish);
        return icons;

        void Hang(int at, NavIcon icon)
        {
            NavIcon[] had = icons[at] ?? Array.Empty<NavIcon>();
            if (had.Length >= Most || Array.IndexOf(had, icon) >= 0) return;
            icons[at] = new NavIcon[had.Length + 1];
            had.CopyTo(icons[at]!, 0);
            icons[at]![^1] = icon;
        }
    }

    // ── The slope under a waypoint ──────────────────────────────────────

    // Null: not known (no map loaded, a building's floor, a ledge): the ring is drawn level.
    private (float X, float Z)? SlopeAt(int index, float x, float y, float z, float reach)
    {
        if (_slopeCache.TryGetValue(index, out var known)) return float.IsNaN(known.X) ? null : known;
        if (FloorSource() is not { } floor) return null;   // still loading: ask again
        (float X, float Z)? s = SlopeOf(floor, x, y, z, Math.Max(0.75f, reach));
        _slopeCache[index] = s ?? (float.NaN, float.NaN);
        return s;
    }

    /// <summary>
    /// The slope at (x, z) from the floor's height each side of it, or null when the floor there isn't the one
    /// recorded (<paramref name="y"/>) or isn't one even slope.
    /// </summary>
    internal static (float X, float Z)? SlopeOf(Func<float, float, float, float> floor, float x, float y, float z, float r)
    {
        float c = floor(x, z, y), e = floor(x + r, z, y), w = floor(x - r, z, y), no = floor(x, z + r, y), so = floor(x, z - r, y);
        if (float.IsNaN(c + e + w + no + so) || MathF.Abs(c - y) > 0.75f) return null;
        // A step or a ridge across the ring: its two sides don't mirror each other.
        if (MathF.Abs(e + w - 2f * c) > r * 0.6f || MathF.Abs(no + so - 2f * c) > r * 0.6f) return null;
        float sx = (e - w) / (2f * r), sz = (no - so) / (2f * r);
        return MathF.Abs(sx) > 1.5f || MathF.Abs(sz) > 1.5f ? null : (sx, sz);
    }

    // The floor's height at a spot of the player's landblock, nearest a height; NaN with none.
    private Func<float, float, float, float>? FloorSource()
    {
        var geo = GeometrySource?.Invoke();
        if (geo == null) return null;
        uint cell = _frameCell;
        float baseX = ((cell >> 24) & 0xFF) * 192f, baseY = ((cell >> 16) & 0xFF) * 192f;
        if ((cell & 0xFFFF) < 0x0100) return (x, z, _) => geo.GetTerrainZWorld(baseX + x, baseY + z);
        DungeonGeometry? map;
        try { map = DungeonPathfinder.GetGeometry(cell >> 16, geo.CellDat, geo.DungeonLOS); } catch { map = null; }
        return map == null ? null : (x, z, near) => MapFloor(map, baseX + x, baseY + z, near);
    }
}
