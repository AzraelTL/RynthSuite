using System.Numerics;
using RynthCore.Install;
using DatDatabase = RynthCore.Plugin.RynthAi.Raycasting.DatDatabase;
using RynthCore.TerrainData;
using RynthNav.TownNet;

namespace RynthNav.RouteEditor;

/// <summary>The AC dats, opened read only (sharing everything, so a running client is fine).</summary>
internal sealed class DatSet : IDisposable
{
    public readonly DatDatabase Cell = new(), Portal = new();
    public readonly TerrainSampler Terrain = new();
    public readonly ModelReader Models;
    public string Folder { get; }

    private DatSet(string folder) { Folder = folder; Models = new ModelReader(Portal); }

    /// <summary>Folders the dats are usually in, best first.</summary>
    public static IEnumerable<string> CandidateFolders()
    {
        yield return Path.Combine(RynthInstallPaths.CoreDir, "AcClient");
        yield return @"C:\Games\ACE\Dats";
        yield return @"C:\Turbine\Asheron's Call";
        yield return @"C:\Program Files (x86)\Turbine\Asheron's Call";
    }

    public static bool HasDats(string folder) =>
        File.Exists(Path.Combine(folder, "client_cell_1.dat")) && File.Exists(Path.Combine(folder, "client_portal.dat"));

    public static DatSet? Open(string folder, out string error)
    {
        error = "";
        if (!HasDats(folder)) { error = $"no client_cell_1.dat + client_portal.dat in {folder}"; return null; }
        var d = new DatSet(folder);
        if (!d.Cell.Open(Path.Combine(folder, "client_cell_1.dat")) || !d.Portal.Open(Path.Combine(folder, "client_portal.dat")))
        {
            error = "couldn't open the dat files";
            d.Dispose();
            return null;
        }
        if (!d.Terrain.Initialize(folder))
        {
            error = "terrain: " + d.Terrain.Status;
            d.Dispose();
            return null;
        }
        return d;
    }

    public void Dispose() { Cell.Dispose(); Portal.Dispose(); Terrain.Dispose(); }
}

/// <summary>Builds a <see cref="Scene"/> from the dats (and RynthNav's baked tiles, when there are any).</summary>
internal sealed class SceneLoader
{
    private readonly DatSet _dats;
    private readonly AtlasIndex _atlas;
    private readonly string _navDir;

    public SceneLoader(DatSet dats, AtlasIndex atlas, string navDir) { _dats = dats; _atlas = atlas; _navDir = navDir; }

    public const uint SeenOutside = 0x01;

    /// <summary>
    /// Is this landblock a dungeon? The Atlas says so, or it has indoor cells that don't see
    /// outside and no land to speak of (flat at one height).
    /// </summary>
    public bool LooksLikeDungeon(uint lb, out int dungeonCells, out int buildingCells)
    {
        dungeonCells = buildingCells = 0;
        foreach (uint id in _dats.Cell.GetLandblockCellIds(lb))
        {
            byte[]? d = _dats.Cell.GetFileData(id);
            if (d == null || d.Length < 8) continue;
            if ((BitConverter.ToUInt32(d, 4) & SeenOutside) != 0) buildingCells++; else dungeonCells++;
        }
        if (_atlas.DungeonLandblocks.Contains(lb)) return dungeonCells > 0 || buildingCells > 0;
        if (dungeonCells == 0) return false;
        var land = _dats.Terrain.LoadLandblock(lb);
        if (land == null) return true;
        land.GetHeightRange(out float min, out float max);
        return buildingCells == 0 && max - min < 0.5f;
    }

    public Scene Load(uint lb, SceneKind kind, int radius)
        => kind == SceneKind.Dungeon ? LoadDungeon(lb) : LoadOutdoor(lb, Math.Clamp(radius, 0, 2));

    // ── Dungeon ──────────────────────────────────────────────────────────────

    public Scene LoadDungeon(uint lb)
    {
        var s = new Scene { Kind = SceneKind.Dungeon, Landblock = lb };
        string name = _atlas.DungeonName(lb);
        s.Title = name.Length > 0 ? $"{name} ({lb:X4})" : $"Dungeon {lb:X4}";
        var cells = CellDat.LoadLandblock(_dats.Cell, _dats.Portal, lb);
        int bad = 0;
        var byShort = cells.ToDictionary(c => c.Id & 0xFFFF);
        var domes = new List<Vector3[]>();
        int domeCells = 0;
        foreach (var c in cells)
        {
            if (!c.GeometryOk) bad++;
            if (IsCeilingDome(c, byShort)) { domeCells++; domes.AddRange(c.Floors); continue; }
            AddCell(s, c, 0, 0, Vector2.Zero);
        }
        s.Notes.Add($"{cells.Count} cells" + (bad > 0 ? $" ({bad} without collision geometry)" : "")
                    + (domeCells > 0 ? $"; {domeCells} ceiling domes left off the map (nothing can walk into them)" : ""));
        if (cells.Count == 0) s.Notes.Add("this landblock has no indoor cells");

        // Atlas places inside this dungeon: at their cell's middle (the Atlas has no position in a cell).
        var byCell = cells.ToDictionary(c => c.Id);
        foreach (var p in _atlas.Places)
        {
            if (p.Cell == 0 || (p.Cell >> 16) != lb || (p.Cell & 0xFFFF) < 0x100) continue;
            if (!AtlasIndex.MarkerTypes.Contains(p.Type) || !byCell.TryGetValue(p.Cell, out var c)) continue;
            s.Markers.Add(new Marker { Name = p.Name, Type = p.Type, Pos = CellMiddle(c), Approx = true });
        }
        AddArrivals(s, lb, byCell);

        s.Pathing = NavPathing.LoadDungeon(_navDir, lb, s.Mesh, s.MeshEdges);
        s.Notes.Add(s.Pathing != null ? $"navmesh: {s.Mesh.Count} walkable polygons ({s.Pathing.Tiles} tiles)" : "navmesh: not baked for this dungeon (no dun_" + $"{lb:X4}.tile)");
        DropMeshOn(s, domes);
        s.Domes = domes;
        Finish(s);
        return s;
    }

    /// <summary>
    /// A shallow cell sitting in a room's ceiling: under 2 m of geometry, every opening a flat hole
    /// at its bottom, and no floor on the other side climbing up to the hole. Its inside faces count
    /// as floor, so drawn they lie over the real room's floor a storey below.
    /// </summary>
    private static bool IsCeilingDome(EnvCell c, Dictionary<uint, EnvCell> cells)
    {
        if (c.Floors.Count == 0 || c.Portals.Count == 0) return false;
        float low = c.Floors.Min(f => f.Min(v => v.Z));
        float high = c.Floors.Concat(c.Walls).Max(f => f.Max(v => v.Z));
        if (high - low > 2f) return false;
        foreach (var p in c.Portals)
        {
            if (p.Polygon.Length < 3) return false;
            float z0 = p.Polygon.Min(v => v.Z), z1 = p.Polygon.Max(v => v.Z);
            if (z1 - z0 > 0.05f || z1 > low + 0.05f) return false;
            if (!cells.TryGetValue(p.OtherCell, out var under) || under.Floors.Any(f => f.Max(v => v.Z) > z0 - 2f)) return false;
        }
        return true;
    }

    /// <summary>Takes the navmesh's pieces lying on the given (left off) floors out of the overlay.</summary>
    private static void DropMeshOn(Scene s, List<Vector3[]> floors)
    {
        if (floors.Count == 0) return;
        bool On(Vector3 v) => floors.Any(f => f.Min(q => q.X) <= v.X + 0.5f && f.Max(q => q.X) >= v.X - 0.5f
                                           && f.Min(q => q.Y) <= v.Y + 0.5f && f.Max(q => q.Y) >= v.Y - 0.5f
                                           && v.Z >= f.Min(q => q.Z) - 0.8f && v.Z <= f.Max(q => q.Z) + 0.8f);
        s.Mesh.RemoveAll(m => On(m.Aggregate(Vector3.Zero, (a, v) => a + v) / m.Length));
        s.MeshEdges.RemoveAll(e => On((e.Item1 + e.Item2) / 2f));
    }

    /// <summary>
    /// Where portals drop you in this dungeon: one Arrival marker per spot, named for the portals
    /// that land there. At the Atlas's exact spot when it has one, else at the cell's middle.
    /// </summary>
    private void AddArrivals(Scene s, uint lb, Dictionary<uint, EnvCell> byCell)
    {
        var spots = new Dictionary<(uint Cell, int X, int Y), (Vector3 Pos, bool Approx, List<string> From)>();
        foreach (var p in _atlas.Places)
        {
            if (p.Type != "Portal" || p.DestCell == 0 || (p.DestCell >> 16) != lb || (p.DestCell & 0xFFFF) < 0x100) continue;
            if (!byCell.TryGetValue(p.DestCell, out var c)) continue;
            var pos = p.HasDestSpot ? new Vector3(p.DestX, p.DestY, p.DestZ) : CellMiddle(c);
            // Portals that land within a metre of each other share a marker.
            var key = (p.DestCell, (int)MathF.Round(pos.X), (int)MathF.Round(pos.Y));
            if (!spots.TryGetValue(key, out var spot)) spots[key] = spot = (pos, !p.HasDestSpot, new List<string>());
            if (!spot.From.Contains(p.Name, StringComparer.OrdinalIgnoreCase)) spot.From.Add(p.Name);
        }
        foreach (var (pos, approx, from) in spots.Values)
            s.Markers.Add(new Marker { Name = ArrivalName(from), Type = "Arrival", Pos = pos, Approx = approx });
    }

    internal static string ArrivalName(List<string> from)
    {
        var names = from.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        return "from " + string.Join(", ", names.Take(2)) + (names.Count > 2 ? $" +{names.Count - 2} more" : "");
    }

    private static Vector3 CellMiddle(EnvCell c)
    {
        if (c.Floors.Count == 0) return c.Origin;
        Vector3 sum = Vector3.Zero;
        int n = 0;
        foreach (var f in c.Floors) foreach (var v in f) { sum += v; n++; }
        var m = sum / n;
        return new Vector3(m.X, m.Y, c.Floors.Min(f => f.Min(v => v.Z)));
    }

    // ── Outdoor ──────────────────────────────────────────────────────────────

    public Scene LoadOutdoor(uint lb, int radius)
    {
        var s = new Scene { Kind = SceneKind.Outdoor, Landblock = lb, Radius = radius };
        int lx = (int)((lb >> 8) & 0xFF), ly = (int)(lb & 0xFF);
        int buildings = 0, objects = 0, cellars = 0;
        for (int dx = -radius; dx <= radius; dx++)
            for (int dy = -radius; dy <= radius; dy++)
            {
                int x = lx + dx, y = ly + dy;
                if (x < 0 || x > 255 || y < 0 || y > 255) continue;
                uint nlb = (uint)((x << 8) | y);
                var off = new Vector2(dx * 192f, dy * 192f);
                var land = _dats.Terrain.LoadLandblock(nlb);
                if (land != null) s.Land[(dx, dy)] = land;

                foreach (var c in CellDat.LoadLandblock(_dats.Cell, _dats.Portal, nlb))
                {
                    if ((c.Flags & SeenOutside) == 0) { cellars++; continue; }
                    AddCell(s, c, dx, dy, off);
                }
                foreach (var (kind, model, origin, rot) in LandblockInfo(nlb))
                {
                    var shape = _dats.Models.Get(model);
                    if (shape.IsEmpty) continue;
                    if (kind == "bld") buildings++; else objects++;
                    AddShape(s, shape, origin + new Vector3(off, 0), rot, $"{kind} {model:X8}");
                }
            }
        var nearest = _atlas.Places.Where(p => p.HasLoc && p.Type is "Town" or "Landmark" && NavMath.LandblockAt(p.Ns, p.Ew) == lb).Select(p => p.Name).FirstOrDefault();
        s.Title = nearest != null ? $"{nearest} ({lb:X4})" : $"Landblock {lb:X4}";
        if (radius > 0) s.Title += $" + {(2 * radius + 1) * (2 * radius + 1) - 1} around";
        s.Notes.Add($"{s.Land.Count} landblocks of land, {buildings} buildings, {objects} static objects" + (cellars > 0 ? $"; {cellars} underground cells not shown (load as dungeon to see them)" : ""));

        // Atlas places with a map position inside the area.
        float x0 = -radius * 192f, x1 = (radius + 1) * 192f;
        foreach (var p in _atlas.Places)
        {
            if (!p.HasLoc || p.Place == "dungeon" || !AtlasIndex.MarkerTypes.Contains(p.Type)) continue;
            float px = (float)NavMath.X(lb, p.Ew), py = (float)NavMath.Y(lb, p.Ns);
            if (px < x0 || px > x1 || py < x0 || py > x1) continue;
            float z = s.TerrainZ(px, py);
            s.Markers.Add(new Marker { Name = p.Name, Type = p.Type, Pos = new Vector3(px, py, float.IsNaN(z) ? 0 : z) });
        }

        s.Terrain = TerrainPainter.Paint(s);
        s.Pathing = NavPathing.LoadOutdoor(_navDir, lb, radius, s.Mesh, s.MeshEdges);
        s.Notes.Add(s.Pathing != null ? $"navmesh: {s.Mesh.Count} walkable polygons ({s.Pathing.Tiles} tiles)" : "navmesh: not baked here (no nav_LLLL.tile)");
        Finish(s);
        return s;
    }

    /// <summary>LandBlockInfo (0xXXYYFFFE): the static objects, then the buildings (as the baker reads it).</summary>
    private IEnumerable<(string Kind, uint Model, Vector3 Origin, Quaternion Rot)> LandblockInfo(uint lb)
    {
        byte[]? data = _dats.Cell.GetFileData((lb << 16) | 0xFFFE);
        if (data == null || data.Length < 12) yield break;
        uint numObjects = BitConverter.ToUInt32(data, 8);
        int pos = 12;
        for (uint i = 0; i < numObjects && pos + 32 <= data.Length; i++, pos += 32)
            yield return ("obj", BitConverter.ToUInt32(data, pos), V3(data, pos + 4), Q(data, pos + 16));
        if (pos + 4 > data.Length) yield break;
        ushort numB = BitConverter.ToUInt16(data, pos);
        int b = pos + 4;
        for (int k = 0; k < numB && b + 40 <= data.Length; k++)
        {
            yield return ("bld", BitConverter.ToUInt32(data, b), V3(data, b + 4), Q(data, b + 16));
            b += 36;
            uint numPortals = BitConverter.ToUInt32(data, b); b += 4;
            for (uint pp = 0; pp < numPortals && b + 8 <= data.Length; pp++)
            {
                ushort numStabs = BitConverter.ToUInt16(data, b + 6);
                int psz = 8 + numStabs * 2; psz += (4 - (psz & 3)) & 3;
                b += psz;
            }
        }

        static Vector3 V3(byte[] d, int o) => new(BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4), BitConverter.ToSingle(d, o + 8));
        static Quaternion Q(byte[] d, int o)
        {
            // Stored w, x, y, z.
            var q = new Quaternion(BitConverter.ToSingle(d, o + 4), BitConverter.ToSingle(d, o + 8), BitConverter.ToSingle(d, o + 12), BitConverter.ToSingle(d, o));
            return q.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(q);
        }
    }

    // ── Shared ───────────────────────────────────────────────────────────────

    /// <summary>A cell's floors, walls, doorways and static objects, shifted by <paramref name="off"/>.</summary>
    private void AddCell(Scene s, EnvCell c, int dx, int dy, Vector2 off)
    {
        var o3 = new Vector3(off, 0);
        foreach (var f in c.Floors)
        {
            var p = f.Select(v => v + o3).ToArray();
            var n = CellDat.Normal(p);
            s.Floors.Add(Bounds(new FloorPoly { P = p, Cell = c.Id, Sloped = n.Z < 0.985f }));
        }
        foreach (var w in c.Walls)
        {
            var p = w.Select(v => v + o3).ToArray();
            var n = CellDat.Normal(p);
            if (n.Z <= -CellDat.FloorZ) continue;          // a ceiling: nothing to walk into
            s.Solids.Add(Bounds(new Solid { P = p, Source = $"wall of cell {c.Id:X8}" }));
        }
        foreach (var portal in c.Portals)
        {
            if (portal.Polygon.Length < 2) continue;
            // A flat hole with this cell above it: a way down (FindAccesses sorts stairwells from drops).
            if (portal.OtherCell != 0xFFFF && portal.Polygon.Length >= 3 && c.Floors.Count + c.Walls.Count > 0
                && portal.Polygon.Max(v => v.Z) - portal.Polygon.Min(v => v.Z) < 0.1f
                && c.Floors.Concat(c.Walls).SelectMany(f => f).Average(v => v.Z) > portal.Polygon[0].Z + 0.1f)
                s.Openings.Add(portal.Polygon.Select(v => v + o3).ToArray());
            // The doorway seen from above: its two furthest-apart corners.
            Vector3 a = portal.Polygon[0], b = a;
            float best = -1;
            foreach (var u in portal.Polygon)
                foreach (var v in portal.Polygon)
                {
                    float d = (u.X - v.X) * (u.X - v.X) + (u.Y - v.Y) * (u.Y - v.Y);
                    if (d > best) { best = d; a = u; b = v; }
                }
            s.Doors.Add(new Doorway
            {
                A = new Vector2(a.X, a.Y) + off, B = new Vector2(b.X, b.Y) + off,
                Z = portal.Polygon.Min(v => v.Z), Exit = portal.OtherCell == 0xFFFF,
            });
        }
        foreach (var st in c.Stabs)
        {
            var shape = _dats.Models.Get(st.Id);
            if (!shape.IsEmpty) AddShape(s, shape, st.Origin + o3, st.Rotation, $"object {st.Id:X8} in cell {c.Id:X8}");
        }
    }

    private static void AddShape(Scene s, ModelShape shape, Vector3 origin, Quaternion rot, string source)
    {
        if (rot.LengthSquared() < 1e-6f) rot = Quaternion.Identity;
        foreach (var poly in shape.Polygons)
        {
            var p = poly.Select(v => Vector3.Transform(v, rot) + origin).ToArray();
            s.Solids.Add(Bounds(new Solid { P = p, IsObject = true, Source = source }));
        }
        foreach (var (o, r, h) in shape.Cylinders)
        {
            var c = Vector3.Transform(o, rot) + origin;
            s.Solids.Add(Bounds(new Solid { C = new Vector2(c.X, c.Y), R = r, MinZ = c.Z, MaxZ = c.Z + h, IsObject = true, Source = source }));
        }
        foreach (var (o, r) in shape.Spheres)
        {
            var c = Vector3.Transform(o, rot) + origin;
            s.Solids.Add(Bounds(new Solid { C = new Vector2(c.X, c.Y), R = r, MinZ = c.Z - r, MaxZ = c.Z + r, IsObject = true, Source = source }));
        }
    }

    private static FloorPoly Bounds(FloorPoly f)
    {
        f.MinX = f.P.Min(v => v.X); f.MaxX = f.P.Max(v => v.X);
        f.MinY = f.P.Min(v => v.Y); f.MaxY = f.P.Max(v => v.Y);
        f.MinZ = f.P.Min(v => v.Z); f.MaxZ = f.P.Max(v => v.Z);
        return f;
    }

    private static Solid Bounds(Solid s)
    {
        if (s.P != null)
        {
            s.MinX = s.P.Min(v => v.X); s.MaxX = s.P.Max(v => v.X);
            s.MinY = s.P.Min(v => v.Y); s.MaxY = s.P.Max(v => v.Y);
            s.MinZ = s.P.Min(v => v.Z); s.MaxZ = s.P.Max(v => v.Z);
        }
        else
        {
            s.MinX = s.C.X - s.R; s.MaxX = s.C.X + s.R;
            s.MinY = s.C.Y - s.R; s.MaxY = s.C.Y + s.R;
        }
        return s;
    }

    private static void Finish(Scene s)
    {
        s.ComputeBounds();
        s.BuildLevels();
        s.BuildIndex();
        s.FindAccesses();
    }
}
