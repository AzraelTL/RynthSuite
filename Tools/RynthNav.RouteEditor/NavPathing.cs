using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using RynthNav.Routing;

namespace RynthNav.RouteEditor;

/// <summary>
/// RynthNav's baked navmesh for the scene: drawn as the walkable-ground overlay, and asked for a
/// path between two clicks when Auto-path is on. Outdoor tiles (nav_LLLL.tile) are on the world
/// frame (x east, up, y north; landblock (X, Y) at X * 192, Y * 192); a dungeon's tiles
/// (dun_LLLL.tile) are on its landblock-local frame shifted by the file's ShiftX / ShiftY.
/// Read only.
/// </summary>
internal sealed class NavPathing
{
    private readonly DtNavMeshQuery _query;
    private readonly float _offX, _offY;       // mesh = scene-local + offset
    private readonly DtQueryDefaultFilter _filter = new();
    public int Tiles { get; }

    private NavPathing(DtNavMesh nav, float offX, float offY, int tiles)
    {
        _query = new DtNavMeshQuery(nav);
        _offX = offX; _offY = offY; Tiles = tiles;
    }

    /// <summary>The outdoor tiles of the scene's landblocks; null when none is baked.</summary>
    public static NavPathing? LoadOutdoor(string navDir, uint lb, int radius, List<Vector3[]> polysOut, List<(Vector3, Vector3)> edgesOut)
    {
        int lx = (int)((lb >> 8) & 0xFF), ly = (int)(lb & 0xFF);
        var tiles = new List<DtMeshData>();
        for (int dx = -radius; dx <= radius; dx++)
            for (int dy = -radius; dy <= radius; dy++)
            {
                int x = lx + dx, y = ly + dy;
                if (x < 0 || x > 255 || y < 0 || y > 255) continue;
                string path = Path.Combine(navDir, $"nav_{(x << 8) | y:X4}.tile");
                if (!File.Exists(path)) continue;
                try
                {
                    using var fr = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var br = new BinaryReader(fr);
                    tiles.Add(new DtMeshDataReader().Read(br, 6));
                }
                catch (Exception) { /* a tile being rebaked: leave it out */ }
            }
        if (tiles.Count == 0) return null;
        float ox = lx * 192f, oy = ly * 192f;
        foreach (var md in tiles) Collect(md, -ox, -oy, polysOut, edgesOut);
        var nav = new DtNavMesh();
        var prm = new DtNavMeshParams { orig = new RcVec3f(0, 0, 0), tileWidth = 192f, tileHeight = 192f, maxTiles = tiles.Count + 1, maxPolys = 1 << 16 };
        nav.Init(prm, 6);
        foreach (var md in tiles) nav.AddTile(md, 0, 0, out _);
        return new NavPathing(nav, ox, oy, tiles.Count);
    }

    /// <summary>A dungeon's tiles; null when it isn't baked.</summary>
    public static NavPathing? LoadDungeon(string navDir, uint lb, List<Vector3[]> polysOut, List<(Vector3, Vector3)> edgesOut)
    {
        string path = Path.Combine(navDir, DungeonTileFile.FileName(lb));
        if (!File.Exists(path)) return null;
        var f = DungeonTileFile.Read(path);
        if (f == null || f.Tiles.Count == 0) return null;
        foreach (var md in f.Tiles) Collect(md, -f.ShiftX, -f.ShiftY, polysOut, edgesOut);
        return new NavPathing(f.BuildNavMesh(), f.ShiftX, f.ShiftY, f.Tiles.Count);
    }

    /// <summary>
    /// The ground polygons of a tile, in scene-local metres (mesh + (dx, dy)), and the edges of
    /// the walkable ground: polygon edges nothing joins onto (a tile's own border edges link to the
    /// next tile, so they don't count).
    /// </summary>
    private static void Collect(DtMeshData md, float dx, float dy, List<Vector3[]> into, List<(Vector3, Vector3)> edges)
    {
        for (int i = 0; i < md.header.polyCount; i++)
        {
            DtPoly p = md.polys[i];
            if (p.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND || p.vertCount < 3) continue;
            var pts = new Vector3[p.vertCount];
            for (int k = 0; k < p.vertCount; k++)
            {
                int v = p.verts[k] * 3;
                pts[k] = new Vector3(md.verts[v] + dx, md.verts[v + 2] + dy, md.verts[v + 1]);
            }
            into.Add(pts);
            for (int k = 0; k < p.vertCount; k++)
                if (p.neis[k] == 0) edges.Add((pts[k], pts[(k + 1) % p.vertCount]));
        }
    }

    private RcVec3f Mesh(Vector3 local) => new(local.X + _offX, local.Z, local.Y + _offY);
    private Vector3 Local(RcVec3f m) => new(m.X - _offX, m.Z - _offY, m.Y);

    /// <summary>
    /// The walk from <paramref name="a"/> to <paramref name="b"/> over the navmesh: its corners,
    /// first and last included (each snapped onto the mesh). Null when either end is off the mesh
    /// or there's no way through.
    /// </summary>
    public List<Vector3>? FindPath(Vector3 a, Vector3 b)
    {
        var half = new RcVec3f(3, 4, 3);
        _query.FindNearestPoly(Mesh(a), half, _filter, out long sRef, out RcVec3f sPt, out _);
        _query.FindNearestPoly(Mesh(b), half, _filter, out long eRef, out RcVec3f ePt, out _);
        if (sRef == 0 || eRef == 0) return null;
        Span<long> path = new long[2048];
        var st = _query.FindPath(sRef, eRef, sPt, ePt, _filter, path, out int pc, 2048);
        if (st.Failed() || pc == 0) return null;
        // A partial path (the goal can't be reached) ends somewhere else: not a path to b.
        if (path[pc - 1] != eRef) return null;
        Span<DtStraightPath> sp = new DtStraightPath[512];
        _query.FindStraightPath(sPt, ePt, path[..pc], pc, sp, out int spc, 512, 0);
        if (spc < 2) return null;
        var list = new List<Vector3>(spc);
        for (int i = 0; i < spc; i++) list.Add(Local(sp[i].pos));
        return list;
    }

    /// <summary>Is there walkable ground within a metre or so of this point?</summary>
    public bool OnMesh(Vector3 p)
    {
        _query.FindNearestPoly(Mesh(p), new RcVec3f(1.0f, 2.5f, 1.0f), _filter, out long r, out _, out _);
        return r != 0;
    }
}
