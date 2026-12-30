// ============================================================================
//  RynthAi - Camp/CampPlanner.cs
//  Camp (2026-11-01): the decisions, as plain maths the tests can drive.
//
//    spots        the marked spots, and the learned ones: spawn points grouped
//                 by distance (two points within GroupMeters are one group), a
//                 group seen MinSightings times or more is a spot. Its centre
//                 is the mean of its spawn points, weighted by sightings.
//    stand point  where the character stands for a learned spot: the clear floor
//                 point nearest the centre that can see it, not on a spawn
//                 point (StandKeepOutMeters). For a marked spot, the mark.
//    emptiness    another player within the empty radius of a spot's stand
//                 point (and about its height) takes it.
//    choice       the nearest free spot, marked spots first (the player chose
//                 them), skipping ones it couldn't reach this session.
//    hold         at the spot: nothing to do; a little off it the hold route
//                 walks back; far off or out of sight of it, a new path.
//  The floor is asked through ICampFloor (DungeonGeometry in game, a fake here).
// ============================================================================
using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi.Camp;

internal enum CampSpotKind { Marked, Learned }

/// <summary>One spot Camp can hold.</summary>
internal sealed class CampSpot
{
    /// <summary>"M1", "M2" for marked spots, "L1", "L2" for learned ones (in the list's order).</summary>
    public string Id = "";
    public CampSpotKind Kind;
    /// <summary>The mark, or the learned group's centre.</summary>
    public CampPoint Centre;
    /// <summary>Where the character stands.</summary>
    public CampPoint Stand;
    /// <summary>The cell the spot is in (the mark's, or the spawn point's nearest the stand point); 0 unknown.</summary>
    public uint Cell;
    /// <summary>Learned: how often monsters were first seen there, and at how many spawn points.</summary>
    public int Sightings, SpawnPoints;
    /// <summary>A marked spot's index in CampSpotData.Marked (-1 for a learned one).</summary>
    public int MarkedIndex = -1;
    public string Name = "";
    /// <summary>How the stand point was found, for the window ("clear floor 3 m from the centre", "no map: the centre").</summary>
    public string StandNote = "";

    /// <summary>Stays the same while the spot does (ids shift when one is forgotten): the stand point to the decimetre.</summary>
    public string Key => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Stand.X:0.0},{Stand.Y:0.0},{Stand.Z:0.0}");

    public string Label => Kind == CampSpotKind.Marked
        ? (Name.Length > 0 ? $"{Id} {Name}" : $"{Id} marked")
        : $"{Id} learned ({Sightings} sightings, {SpawnPoints} spawn point{(SpawnPoints == 1 ? "" : "s")})";
}

/// <summary>The dungeon's floor and walls, as Camp asks about them.</summary>
internal interface ICampFloor
{
    bool OnWalkableFloor(double x, double y, double z);
    /// <summary>Metres to the nearest wall or floor edge, up to maxR (0 off the floor).</summary>
    double Clearance(double x, double y, double z, double maxR);
    /// <summary>No wall between the two points (eye height is the caller's).</summary>
    bool SightClear(double x0, double y0, double z0, double x1, double y1, double z1);
}

internal enum CampHoldAction
{
    /// <summary>At the spot (or something else has the character): nothing to do.</summary>
    None,
    /// <summary>A little off the spot with it in sight: the hold route walks back.</summary>
    WalkBack,
    /// <summary>Far off, or the spot is out of sight: a new path to it.</summary>
    Repath,
}

internal static class CampPlanner
{
    /// <summary>Spawn points this close (each to the next) are one group: one room's spawns.</summary>
    public const double GroupMeters = 12.0;
    /// <summary>A group seen this often is a spot.</summary>
    public const int MinSightings = 3;
    /// <summary>The stand point keeps this far from every spawn point of its group.</summary>
    public const double StandKeepOutMeters = 2.5;
    /// <summary>How far from the centre the stand point is looked for.</summary>
    public const double StandSearchMeters = 12.0;
    /// <summary>The stand point keeps this far from walls and floor edges.</summary>
    public const double StandClearanceMeters = 0.8;
    /// <summary>Eye height for the sight line (the floor and kerbs don't block it).</summary>
    public const double EyeMeters = 1.2;
    /// <summary>A player counts for a spot only about its height: a floor above or below is another room.</summary>
    public const double PlayerZBandMeters = 6.0;

    // ── Learned spots ───────────────────────────────────────────────────────

    /// <summary>The spawn points in groups: single linkage, a point within GroupMeters of any point of a group joins it.</summary>
    public static List<List<CampSpawnPoint>> Group(IReadOnlyList<CampSpawnPoint> spawns, double linkMeters = GroupMeters)
    {
        int n = spawns.Count;
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
                if (spawns[i].At.DistanceTo(spawns[j].At) <= linkMeters && Math.Abs(spawns[i].Z - spawns[j].Z) <= PlayerZBandMeters)
                {
                    int a = Find(i), b = Find(j);
                    if (a != b) parent[b] = a;
                }
        var groups = new Dictionary<int, List<CampSpawnPoint>>();
        var order = new List<int>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!groups.TryGetValue(r, out var g)) { groups[r] = g = new List<CampSpawnPoint>(); order.Add(r); }
            g.Add(spawns[i]);
        }
        var result = new List<List<CampSpawnPoint>>(order.Count);
        foreach (int r in order) result.Add(groups[r]);
        return result;
    }

    /// <summary>A group's centre: the mean of its spawn points, weighted by sightings.</summary>
    public static CampPoint Centre(IReadOnlyList<CampSpawnPoint> group)
    {
        double w = 0, x = 0, y = 0, z = 0;
        foreach (var s in group)
        {
            double k = Math.Max(1, s.Sightings);
            w += k; x += s.X * k; y += s.Y * k; z += s.Z * k;
        }
        return w > 0 ? new CampPoint(x / w, y / w, z / w) : default;
    }

    /// <summary>Every spot: the marked ones (M1..), then the learned ones (L1.., most seen first).</summary>
    /// <param name="standMemo">Stand points found before, by group (its centre and size): the search is the costly part.</param>
    public static List<CampSpot> BuildSpots(CampSpotData data, ICampFloor? floor, int minSightings = MinSightings,
        Dictionary<string, (CampPoint Stand, string Note)>? standMemo = null)
    {
        var spots = new List<CampSpot>();
        for (int i = 0; i < data.Marked.Count; i++)
        {
            var m = data.Marked[i];
            spots.Add(new CampSpot
            {
                Id = "M" + (i + 1), Kind = CampSpotKind.Marked, Centre = m.At, Stand = m.At, Cell = m.Cell,
                MarkedIndex = i, Name = m.Name, StandNote = "where it was marked",
            });
        }

        var learned = new List<CampSpot>();
        foreach (var g in Group(data.Spawns))
        {
            int seen = 0;
            foreach (var s in g) seen += s.Sightings;
            if (seen < minSightings) continue;
            CampPoint centre = Centre(g);
            if (data.IsForgotten(centre)) continue;
            // A marked spot in the group's room already covers it.
            bool covered = false;
            foreach (var m in data.Marked)
                if (m.At.FlatDistanceTo(centre) <= GroupMeters * 0.5 && Math.Abs(m.Z - centre.Z) <= PlayerZBandMeters) { covered = true; break; }
            if (covered) continue;
            CampPoint stand;
            string note;
            string memoKey = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Math.Round(centre.X * 2)},{Math.Round(centre.Y * 2)},{Math.Round(centre.Z * 2)},{g.Count}");
            if (standMemo != null && standMemo.TryGetValue(memoKey, out var known)) { stand = known.Stand; note = known.Note; }
            else
            {
                stand = FindStandPoint(centre, g, floor, out note);
                if (standMemo != null)
                {
                    if (standMemo.Count > 2000) standMemo.Clear();
                    standMemo[memoKey] = (stand, note);
                }
            }
            learned.Add(new CampSpot
            {
                Kind = CampSpotKind.Learned, Centre = centre, Stand = stand, Sightings = seen, SpawnPoints = g.Count,
                Cell = NearestCell(g, stand), StandNote = note,
            });
        }
        learned.Sort((a, b) => b.Sightings.CompareTo(a.Sightings));
        for (int i = 0; i < learned.Count; i++) learned[i].Id = "L" + (i + 1);
        spots.AddRange(learned);
        return spots;
    }

    private static uint NearestCell(IReadOnlyList<CampSpawnPoint> g, CampPoint at)
    {
        uint cell = 0;
        double best = double.MaxValue;
        foreach (var s in g)
        {
            double d = s.At.DistanceTo(at);
            if (s.Cell != 0 && d < best) { best = d; cell = s.Cell; }
        }
        return cell;
    }

    /// <summary>
    /// The clear floor point nearest <paramref name="centre"/> that sees it (or, when the centre
    /// is off the floor, the spawn point nearest it), at least StandKeepOutMeters from every spawn
    /// point of the group and StandClearanceMeters from walls. Rings 0.5 m apart out to
    /// StandSearchMeters. No floor data: the centre itself.
    /// </summary>
    public static CampPoint FindStandPoint(CampPoint centre, IReadOnlyList<CampSpawnPoint> group, ICampFloor? floor, out string note)
    {
        if (floor == null) { note = "no dungeon map yet: the centre"; return centre; }

        // What it must see: the centre, or (the centre in a wall, an L-shaped room) the spawn point nearest it.
        CampPoint look = centre;
        if (!floor.OnWalkableFloor(centre.X, centre.Y, centre.Z))
        {
            double best = double.MaxValue;
            foreach (var s in group)
            {
                double d = s.At.DistanceTo(centre);
                if (d < best) { best = d; look = s.At; }
            }
        }

        const double Step = 0.5;
        for (double r = 0; r <= StandSearchMeters + 1e-9; r += Step)
        {
            int dirs = r < 1e-9 ? 1 : Math.Max(8, (int)Math.Ceiling(2 * Math.PI * r / Step));
            for (int k = 0; k < dirs; k++)
            {
                double a = k * 2 * Math.PI / dirs;
                double x = centre.X + r * Math.Cos(a), y = centre.Y + r * Math.Sin(a), z = centre.Z;
                var p = new CampPoint(x, y, z);
                if (TooNearSpawn(p, group)) continue;
                if (!floor.OnWalkableFloor(x, y, z)) continue;
                if (floor.Clearance(x, y, z, StandClearanceMeters + 0.5) < StandClearanceMeters) continue;
                if (!floor.SightClear(x, y, z + EyeMeters, look.X, look.Y, look.Z + EyeMeters)) continue;
                note = r < 1e-9 ? "the centre (clear floor)" : $"clear floor {r:0.#} m from the centre, in sight of it";
                return p;
            }
        }
        note = "no clear floor in sight of the centre: the centre";
        return centre;
    }

    private static bool TooNearSpawn(CampPoint p, IReadOnlyList<CampSpawnPoint> group)
    {
        foreach (var s in group)
            if (p.FlatDistanceTo(s.At) < StandKeepOutMeters && Math.Abs(p.Z - s.Z) <= PlayerZBandMeters) return true;
        return false;
    }

    // ── Emptiness and the choice ────────────────────────────────────────────

    /// <summary>
    /// Whether a landscape object is another player: the cache's Player class, or an id in the
    /// player range. The cache files other players as Monster (they are creatures; only its late
    /// reclassify pass reads the player bit), so the class alone saw nobody and Camp held a spot
    /// two players stood on (Conquest dungeon 0x0083, 2026-11-19).
    /// </summary>
    public static bool IsOtherPlayer(int id, int me, bool classedPlayer)
        => id != 0 && id != me
           && (classedPlayer || CreatureData.PlayerWeenies.IsPlayerGuid(unchecked((uint)id)));

    /// <summary>The other players within <paramref name="radius"/> of <paramref name="at"/> (flat), about its height.</summary>
    public static int PlayersNear(CampPoint at, IReadOnlyList<CampPoint> players, double radius)
    {
        int n = 0;
        foreach (var p in players)
            if (p.FlatDistanceTo(at) <= radius && Math.Abs(p.Z - at.Z) <= PlayerZBandMeters) n++;
        return n;
    }

    /// <summary>The nearest other player to <paramref name="at"/> within the radius, or -1.</summary>
    public static double NearestPlayer(CampPoint at, IReadOnlyList<CampPoint> players, double radius)
    {
        double best = -1;
        foreach (var p in players)
        {
            if (Math.Abs(p.Z - at.Z) > PlayerZBandMeters) continue;
            double d = p.FlatDistanceTo(at);
            if (d <= radius && (best < 0 || d < best)) best = d;
        }
        return best;
    }

    /// <summary>
    /// The spot to go to: free (no other player within <paramref name="emptyRadius"/>), not in
    /// <paramref name="skip"/> (spot keys); marked spots before learned ones, then the nearest. Null when
    /// none is free; <paramref name="taken"/> says how many were taken by players.
    /// </summary>
    public static CampSpot? Choose(IReadOnlyList<CampSpot> spots, CampPoint me, IReadOnlyList<CampPoint> players,
        double emptyRadius, ISet<string>? skip, out int taken)
    {
        taken = 0;
        CampSpot? best = null;
        double bestD = double.MaxValue;
        foreach (var s in spots)
        {
            if (skip != null && skip.Contains(s.Key)) continue;
            if (PlayersNear(s.Stand, players, emptyRadius) > 0) { taken++; continue; }
            double d = s.Stand.DistanceTo(me);
            bool better = best == null
                || (s.Kind == CampSpotKind.Marked && best.Kind != CampSpotKind.Marked)
                || (s.Kind == best.Kind && d < bestD);
            if (better) { best = s; bestD = d; }
        }
        return best;
    }

    // ── Holding ─────────────────────────────────────────────────────────────

    /// <summary>
    /// What holding the spot needs now. <paramref name="busy"/>: combat, looting or buffing has
    /// the character (they move it as they need; the hold comes back after). Within
    /// <paramref name="holdYd"/>: nothing. Out to <paramref name="repathYd"/> with the spot in
    /// sight: the hold route walks back. Farther, or out of sight: a new path.
    /// </summary>
    public static CampHoldAction Hold(double distance, bool inSight, bool busy, double holdYd, double repathYd)
    {
        if (busy || distance <= holdYd) return CampHoldAction.None;
        if (distance > repathYd || !inSight) return CampHoldAction.Repath;
        return CampHoldAction.WalkBack;
    }
}
