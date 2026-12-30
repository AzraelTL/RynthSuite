// RynthRadar - MapWorld.cs
// The map's data from the game's own dat files (LosWorld, Los.cs), read on one worker thread
// so the render thread never waits on a file: dungeon floors (LosWorld.Cells), the land points of each outdoor
// landblock (LosWorld.Land: terrain type, road bits, height), buildings, walls and trees (LosWorld.Load), and which
// indoor cells are town buildings (LosWorld.BuildingCells). The render thread asks; a missing piece is queued and
// comes back null until it has been read.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace RynthRadar
{
    /// <summary>A dungeon's floors, in landblock metres: 9 floats a triangle, with its mean height and slope.</summary>
    internal sealed class DungeonMesh
    {
        public int Lb;
        public float[] T = new float[0];   // x,y,z x3 per triangle
        public float[] Z = new float[0];   // mean height per triangle
        public bool[] Ramp = new bool[0];  // steeper than a flat floor
        public int Count;
        // the walls of the band last asked for (cached: they change only when the player changes level)
        public float BandLo = float.NaN, BandHi = float.NaN;
        public float[] Walls = new float[0];   // x0,y0,x1,y1, nx,ny (unit, into the floor), ramp (0/1) per wall edge
        public float[] LowerWalls = new float[0];   // x0,y0,x1,y1, z per edge of the levels below the band (24 m)
        // the doorways between cells (x0,y0,x1,y1, bottom z, top z each, along the floor), by 8 m square: no wall is
        // drawn across one where a corridor meets a room partway along its wall (the room's floor edge runs on past it)
        public float[] Ways = new float[0];
        public readonly Dictionary<long, List<int>> WayGrid = new Dictionary<long, List<int>>();
        // where I have been this visit (MapWorld.Explore): pieces of floor triangles (tri, x,y,...), and where last marked
        public readonly List<(int Tri, float[] P)> Seen = new List<(int, float[])>();
        public readonly HashSet<(int, int, int)> SeenSq = new HashSet<(int, int, int)>();   // 1 m squares, 2 m height steps (walls)
        public float SeenX = float.NaN, SeenY, SeenZ;
    }

    /// <summary>One outdoor landblock's land: colour per land point (lit), road strips, and whether it has land at all.</summary>
    internal sealed class LandTile
    {
        public int Lb;
        public bool None;                  // no land record
        public uint[] Col = new uint[81];  // ABGR per land point (x * 9 + y)
        public float[] Roads = new float[0];   // x0,y0,x1,y1 (landblock metres) per strip
        public uint Avg;                   // the tile's mean colour (world zoom)
    }

    /// <summary>Buildings (roof outlines as triangles) and trees/rocks (x, y, r) of an outdoor landblock.</summary>
    internal sealed class Shapes
    {
        public int Lb;
        public float[] Roofs = new float[0];   // x,y per vertex, 3 per triangle (landblock metres): buildings
        public float[] Objs = new float[0];    // the same for walls, fences and other outdoor objects
        public float[] RoofEdges = new float[0], ObjEdges = new float[0];   // x0,y0,x1,y1: their outlines from above
        public float[] Trees = new float[0];   // x, y, r, tall(0/1)
    }

    internal sealed class MapWorld : IDisposable
    {
        private readonly LosWorld _los;
        private readonly Thread _worker;
        private readonly BlockingCollection<(char Kind, int Lb)> _queue = new BlockingCollection<(char, int)>(new ConcurrentQueue<(char, int)>());
        private readonly ConcurrentDictionary<long, byte> _asked = new ConcurrentDictionary<long, byte>();
        private readonly ConcurrentDictionary<int, LandTile> _land = new ConcurrentDictionary<int, LandTile>();
        private readonly ConcurrentDictionary<int, Shapes> _shapes = new ConcurrentDictionary<int, Shapes>();
        private readonly ConcurrentDictionary<int, HashSet<int>> _buildingCells = new ConcurrentDictionary<int, HashSet<int>>();
        private volatile DungeonMesh _dungeon;
        private volatile bool _closed;
        public string Folder { get; }
        // What the reader has to say, for the log (R-20261227-052845-aa10: a radar that showed nothing, and a log
        // that said nothing: a failed read was kept here and never written). Each line once, at most NotesMax.
        private const int NotesMax = 60;
        private readonly ConcurrentQueue<string> _notes = new ConcurrentQueue<string>();
        private readonly HashSet<string> _noted = new HashSet<string>();   // the reader thread's

        private void Note(string line)
        {
            if (_noted.Count < NotesMax && _noted.Add(line)) _notes.Enqueue(line);
        }

        /// <summary>The next line for the log (the plugin's tick takes them).</summary>
        public bool TryTakeNote(out string line) => _notes.TryDequeue(out line);

        private MapWorld(LosWorld los, string folder)
        {
            _los = los; Folder = folder;
            _worker = new Thread(Work) { IsBackground = true, Name = "RynthRadar map reader", Priority = ThreadPriority.BelowNormal };
            _worker.Start();
        }

        /// <summary>The dats where the host says the client keeps them (<paramref name="hostFolder"/>: Mattekar's own folder under
        /// rynth-host, acclient's in the game), else in the usual places; null when there are none.</summary>
        public static MapWorld Open(string hostFolder, out string tried)
        {
            var dirs = new List<string>();
            string env = Environment.GetEnvironmentVariable("EHRADAR_AC_FOLDER");
            if (!string.IsNullOrEmpty(env)) dirs.Add(env);
            if (!string.IsNullOrEmpty(hostFolder)) dirs.Add(hostFolder);
            dirs.Add(@"C:\Turbine\Asheron's Call");
            dirs.Add(Environment.CurrentDirectory);
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Turbine", "Asheron's Call"));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Turbine", "Asheron's Call"));
            dirs.Add(@"C:\AC"); dirs.Add(@"C:\Games\AC"); dirs.Add(@"C:\Asheron's Call");
            tried = string.Join("; ", dirs);
            foreach (string d in dirs)
            {
                try
                {
                    LosWorld w = LosWorld.Open(d);
                    if (w != null) return new MapWorld(w, d);
                }
                catch { }
            }
            return null;
        }

        public void Dispose()
        {
            _closed = true;
            _queue.CompleteAdding();
            try { _worker.Join(2000); } catch { }
            try { _los.Dispose(); } catch { }
        }

        private void Ask(char kind, int lb)
        {
            long key = ((long)kind << 32) | (uint)lb;
            if (_closed || !_asked.TryAdd(key, 0)) return;
            try { _queue.Add((kind, lb)); } catch { }
        }

        private void Forget(char kind, int lb) { _asked.TryRemove(((long)kind << 32) | (uint)lb, out _); }

        // ---------------- what the render thread asks ----------------

        /// <summary>The dungeon at landblock lb (0xXXYY) once read; null meanwhile.</summary>
        public DungeonMesh Dungeon(int lb)
        {
            DungeonMesh d = _dungeon;
            if (d != null && d.Lb == lb) return d;
            Ask('D', lb);
            return null;
        }

        public LandTile Land(int lb)
        {
            if (_land.TryGetValue(lb, out LandTile t)) return t;
            Ask('L', lb);
            return null;
        }

        public Shapes ShapesOf(int lb)
        {
            if (_shapes.TryGetValue(lb, out Shapes s)) return s;
            Ask('S', lb);
            return null;
        }

        /// <summary>Is the indoor cell (low 16 bits) one of the landblock's town buildings? Null until known.</summary>
        public bool? IsBuildingCell(int lb, int cellLow)
        {
            if (_buildingCells.TryGetValue(lb, out HashSet<int> set)) return set.Contains(cellLow);
            Ask('B', lb);
            return null;
        }

        /// <summary>Drops the far tiles so a long ride doesn't fill memory (called now and then).</summary>
        public void Trim(int centreLb, int keepRadius)
        {
            int cx = (centreLb >> 8) & 0xFF, cy = centreLb & 0xFF;
            if (_land.Count > 12000)
                foreach (int k in _land.Keys)
                    if (Math.Abs(((k >> 8) & 0xFF) - cx) > keepRadius || Math.Abs((k & 0xFF) - cy) > keepRadius) { _land.TryRemove(k, out _); Forget('L', k); }
            if (_shapes.Count > 24)
                foreach (int k in _shapes.Keys)
                    if (Math.Abs(((k >> 8) & 0xFF) - cx) > 2 || Math.Abs((k & 0xFF) - cy) > 2) { _shapes.TryRemove(k, out _); Forget('S', k); }
        }

        // ---------------- the worker ----------------

        private void Work()
        {
            foreach (var (kind, lb) in _queue.GetConsumingEnumerable())
            {
                if (_closed) return;
                try
                {
                    switch (kind)
                    {
                        case 'D': ReadDungeon(lb); break;
                        case 'L': _land[lb] = ReadLand(lb); break;
                        case 'S': _shapes[lb] = ReadShapes(lb); break;
                        case 'B': _buildingCells[lb] = _los.BuildingCells(lb); break;
                    }
                }
                catch (Exception ex)
                {
                    string what = kind == 'D' ? "dungeon" : kind == 'L' ? "land" : kind == 'S' ? "buildings and scenery" : "building cells";
                    Note("couldn't read the " + what + " of landblock 0x" + lb.ToString("X4") + ": " + ex.GetType().Name + ": " + ex.Message);
                    if (kind == 'L') _land[lb] = new LandTile { Lb = lb, None = true };
                    if (kind == 'S') _shapes[lb] = new Shapes { Lb = lb };
                    if (kind == 'B') _buildingCells[lb] = new HashSet<int>();
                }
                if (kind == 'D') Forget('D', lb);   // a dungeon left and re-entered is read again (only one is kept)
            }
        }

        private void ReadDungeon(int lb)
        {
            List<LosWorld.CellInfo> cells = _los.Cells(lb);
            var t = new List<float>(cells.Count * 36);
            foreach (LosWorld.CellInfo c in cells) t.AddRange(c.Floor);
            int n = t.Count / 9;
            var m = new DungeonMesh { Lb = lb, T = t.ToArray(), Z = new float[n], Ramp = new bool[n], Count = n };
            for (int i = 0; i < n; i++)
            {
                int o = i * 9;
                float[] a = m.T;
                m.Z[i] = (a[o + 2] + a[o + 5] + a[o + 8]) / 3f;
                double ux = a[o + 3] - a[o], uy = a[o + 4] - a[o + 1], uz = a[o + 5] - a[o + 2];
                double vx = a[o + 6] - a[o], vy = a[o + 7] - a[o + 1], vz = a[o + 8] - a[o + 2];
                double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx, len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                m.Ramp[i] = len > 1e-6 && Math.Abs(nz / len) < 0.97;
            }
            Doorways(m, cells);
            _dungeon = m;
            Note("dungeon 0x" + lb.ToString("X4") + ": " + cells.Count + " rooms, " + n + " floor pieces" + (n == 0 ? " - nothing to draw" : ""));
        }

        // terrain colours 0-31 (AC's TerrainType), a muted set
        private static readonly int[] Ground =
        {
            0x6E685C, 0x5C7C3E, 0xBED2DC, 0x467634, 0x586442, 0x68543C, 0x343036, 0x806C4E,
            0x786E4C, 0x687A46, 0xC4B278, 0xA09882, 0xAA9870, 0x8C765C, 0x787260, 0xE4E8EE,
            0x34628C, 0x305C84, 0x2E608C, 0x2C5A86, 0x1C3C68, 0x42582E, 0x34628C, 0x466E5A,
            0x966E50, 0x46322C, 0x5A2E24, 0x96BED7, 0x506E3C, 0x3C542E, 0x6E783C, 0x96785A,
        };
        private static bool Water(int t) => t >= 16 && t <= 20 || t == 22;

        private LandTile ReadLand(int lb)
        {
            if (!_los.Land(lb, out ushort[] tt, out float[] z)) return new LandTile { Lb = lb, None = true };
            var tile = new LandTile { Lb = lb };
            const double Lx = -0.55, Ly = 0.55, Lz = 0.63;   // light from the north-west
            long sr = 0, sg = 0, sb = 0;
            for (int x = 0; x < 9; x++)
                for (int y = 0; y < 9; y++)
                {
                    int i = x * 9 + y;
                    float zl = z[Math.Max(0, x - 1) * 9 + y], zr = z[Math.Min(8, x + 1) * 9 + y];
                    float zd = z[x * 9 + Math.Max(0, y - 1)], zu = z[x * 9 + Math.Min(8, y + 1)];
                    float dzdx = (zr - zl) / ((Math.Min(8, x + 1) - Math.Max(0, x - 1)) * 24f);
                    float dzdy = (zu - zd) / ((Math.Min(8, y + 1) - Math.Max(0, y - 1)) * 24f);
                    double len = Math.Sqrt(dzdx * dzdx + dzdy * dzdy + 1);
                    double lit = (-dzdx * Lx - dzdy * Ly + Lz) / len / Lz;
                    int type = (tt[i] >> 2) & 31;
                    float shade = Water(type) ? 1f : (float)(0.55 + 0.45 * Math.Max(0, Math.Min(1.6, lit)));
                    int rgb = Ground[type];
                    if ((tt[i] & 3) != 0) rgb = 0x968462;   // road point
                    int r = Clamp(((rgb >> 16) & 0xFF) * shade), g = Clamp(((rgb >> 8) & 0xFF) * shade), b = Clamp((rgb & 0xFF) * shade);
                    tile.Col[i] = 0xFF000000u | ((uint)b << 16) | ((uint)g << 8) | (uint)r;
                    sr += r; sg += g; sb += b;
                }
            tile.Avg = 0xFF000000u | ((uint)(sb / 81) << 16) | ((uint)(sg / 81) << 8) | (uint)(sr / 81);
            // roads: strips joining road points next to each other in a 24 m square (diagonals where the sides aren't road)
            var roads = new List<float>();
            var seen = new HashSet<int>();
            for (int x = 0; x < 8; x++)
                for (int y = 0; y < 8; y++)
                {
                    int[] q = { x * 9 + y, (x + 1) * 9 + y, (x + 1) * 9 + y + 1, x * 9 + y + 1 };
                    for (int p1 = 0; p1 < 4; p1++)
                        for (int p2 = p1 + 1; p2 < 4; p2++)
                        {
                            if ((tt[q[p1]] & 3) == 0 || (tt[q[p2]] & 3) == 0) continue;
                            bool diag = (p2 - p1) == 2;
                            if (diag && ((tt[q[(p1 + 1) % 4]] & 3) != 0 || (tt[q[(p1 + 3) % 4]] & 3) != 0)) continue;
                            // a side is shared with the next square: once
                            if (!seen.Add(Math.Min(q[p1], q[p2]) * 100 + Math.Max(q[p1], q[p2]))) continue;
                            roads.Add((q[p1] / 9) * 24f); roads.Add((q[p1] % 9) * 24f);
                            roads.Add((q[p2] / 9) * 24f); roads.Add((q[p2] % 9) * 24f);
                        }
                }
            tile.Roads = roads.ToArray();
            return tile;
        }

        private static int Clamp(float v) => v < 0 ? 0 : v > 255 ? 255 : (int)v;

        private Shapes ReadShapes(int lb)
        {
            var s = new Shapes { Lb = lb };
            LosBlock blk = _los.Load(lb);
            if (blk == null || blk.Solid == null) return s;
            var roofs = new List<float>(); var objs = new List<float>();
            var roofEdges = new List<float>(); var objEdges = new List<float>();
            var trees = new List<float>();
            foreach (LosChunk ch in blk.Solid)
            {
                if (ch.Kind == LosChunk.Scenery)
                {
                    float rr = (ch.MaxX - ch.MinX) / 2;
                    bool tall = ch.MaxZ - ch.MinZ > 3;
                    float r = tall ? Math.Max(1.6f, Math.Min(4f, rr * 2.6f)) : Math.Max(0.6f, Math.Min(2.5f, rr));
                    trees.Add((ch.MinX + ch.MaxX) / 2); trees.Add((ch.MinY + ch.MaxY) / 2); trees.Add(r); trees.Add(tall ? 1 : 0);
                    continue;
                }
                if (ch.Kind != LosChunk.Building && ch.Kind != LosChunk.OutdoorObject) continue;
                if (ch.MaxZ - ch.MinZ < 0.4f) continue;
                bool building = ch.Kind == LosChunk.Building;
                List<float> into = building ? roofs : objs;
                float[] t = ch.T;
                var count = new Dictionary<(long, long), int>();
                var seg = new Dictionary<(long, long), (float, float, float, float)>();
                for (int i = 0; i + 8 < t.Length; i += 9)
                {
                    float ax = t[i], ay = t[i + 1], bx = t[i + 3], by = t[i + 4], cx = t[i + 6], cy = t[i + 7];
                    float area = (bx - ax) * (cy - ay) - (cx - ax) * (by - ay);
                    if (Math.Abs(area) < 0.05f) continue;   // edge-on from above (a wall face)
                    into.Add(ax); into.Add(ay); into.Add(bx); into.Add(by); into.Add(cx); into.Add(cy);
                    for (int e = 0; e < 3; e++)
                    {
                        int a = i + e * 3, b = i + ((e + 1) % 3) * 3;
                        long ka = Key(t[a], t[a + 1]), kb = Key(t[b], t[b + 1]);
                        if (ka == kb) continue;
                        var k = ka < kb ? (ka, kb) : (kb, ka);
                        count.TryGetValue(k, out int c); count[k] = c + 1;
                        if (c == 0) seg[k] = (t[a], t[a + 1], t[b], t[b + 1]);
                    }
                }
                List<float> edges = building ? roofEdges : objEdges;
                foreach (var kv in count)
                    if (kv.Value == 1) { var q = seg[kv.Key]; edges.Add(q.Item1); edges.Add(q.Item2); edges.Add(q.Item3); edges.Add(q.Item4); }
            }
            s.Objs = objs.ToArray(); s.RoofEdges = roofEdges.ToArray(); s.ObjEdges = objEdges.ToArray();
            s.Roofs = roofs.ToArray();
            s.Trees = trees.ToArray();
            return s;
        }

        /// <summary>The cells' doorways (the upright ones; an opening in a floor or ceiling is not a doorway) as a line
        /// along the floor, each opening once, filed by 8 m square.</summary>
        private static void Doorways(DungeonMesh m, List<LosWorld.CellInfo> cells)
        {
            var ways = new List<float>(); var seen = new HashSet<(int, int, int)>();
            foreach (LosWorld.CellInfo c in cells)
                foreach (KeyValuePair<uint, float[]> way in c.Ways)
                {
                    float[] t = way.Value;
                    float lo = float.MaxValue, hi = float.MinValue;
                    for (int i = 2; i < t.Length; i += 3) { lo = Math.Min(lo, t[i]); hi = Math.Max(hi, t[i]); }
                    if (hi - lo < 1) continue;
                    // its ends: the two corners farthest apart seen from above
                    float best = 0, ax = 0, ay = 0, bx = 0, by = 0;
                    for (int i = 0; i + 2 < t.Length; i += 3)
                        for (int j = i + 3; j + 2 < t.Length; j += 3)
                        {
                            float dx = t[j] - t[i], dy = t[j + 1] - t[i + 1], d = dx * dx + dy * dy;
                            if (d > best) { best = d; ax = t[i]; ay = t[i + 1]; bx = t[j]; by = t[j + 1]; }
                        }
                    if (best < 0.25f) continue;
                    if (!seen.Add(((int)Math.Round((ax + bx) * 5), (int)Math.Round((ay + by) * 5), (int)Math.Round(lo * 2)))) continue;
                    int n = ways.Count / 6;
                    ways.Add(ax); ways.Add(ay); ways.Add(bx); ways.Add(by); ways.Add(lo); ways.Add(hi);
                    for (int gx = Sq(Math.Min(ax, bx) - 0.5f); gx <= Sq(Math.Max(ax, bx) + 0.5f); gx++)
                        for (int gy = Sq(Math.Min(ay, by) - 0.5f); gy <= Sq(Math.Max(ay, by) + 0.5f); gy++)
                        {
                            long k = ((long)gx << 32) ^ (uint)gy;
                            if (!m.WayGrid.TryGetValue(k, out List<int> l)) m.WayGrid[k] = l = new List<int>();
                            l.Add(n);
                        }
                }
            m.Ways = ways.ToArray();
        }

        private static int Sq(float v) => (int)Math.Floor(v / 8);

        /// <summary>The parts (0..1 along it) of a wall edge that no doorway lies along: a doorway's ends both within
        /// 25 cm of the edge's line, its bottom near the floor the edge belongs to.</summary>
        private static List<(float, float)> Uncut(DungeonMesh m, int tri, float x0, float y0, float x1, float y1)
        {
            var cut = new List<(float, float)>(); var done = new HashSet<int>();
            float dx = x1 - x0, dy = y1 - y0, len2 = dx * dx + dy * dy, len = (float)Math.Sqrt(len2), z = m.Z[tri];
            for (int gx = Sq(Math.Min(x0, x1)); gx <= Sq(Math.Max(x0, x1)); gx++)
                for (int gy = Sq(Math.Min(y0, y1)); gy <= Sq(Math.Max(y0, y1)); gy++)
                {
                    if (!m.WayGrid.TryGetValue(((long)gx << 32) ^ (uint)gy, out List<int> l)) continue;
                    foreach (int n in l)
                    {
                        if (!done.Add(n)) continue;
                        int o = n * 6;
                        float[] W = m.Ways;
                        if (z < W[o + 4] - 1 || z > W[o + 5]) continue;
                        float ax = W[o] - x0, ay = W[o + 1] - y0, bx = W[o + 2] - x0, by = W[o + 3] - y0;
                        if (Math.Abs(ax * dy - ay * dx) / len > 0.25f || Math.Abs(bx * dy - by * dx) / len > 0.25f) continue;
                        float ta = (ax * dx + ay * dy) / len2, tb = (bx * dx + by * dy) / len2;
                        float c0 = Math.Max(0, Math.Min(ta, tb)), c1 = Math.Min(1, Math.Max(ta, tb));
                        if (c1 > c0) cut.Add((c0, c1));
                    }
                }
            var keep = new List<(float, float)>();
            if (cut.Count == 0) { keep.Add((0, 1)); return keep; }
            cut.Sort();
            float at = 0, min = 0.05f / len;
            foreach (var (c0, c1) in cut)
            {
                if (c0 - at > min) keep.Add((at, c0));
                at = Math.Max(at, c1);
            }
            if (1 - at > min) keep.Add((at, 1));
            return keep;
        }

        /// <summary>12-16: where I have been this visit. Each time I have moved 1.5 m, the floors of my level
        /// (lo..hi) within <see cref="SeenR"/> of me are kept as seen: a 24-sided circle cut to each floor triangle it
        /// touches. Kept with the dungeon, so leaving it forgets them.</summary>
        public static void Explore(DungeonMesh m, float x, float y, float z, float lo, float hi)
        {
            if (!float.IsNaN(m.SeenX) && (x - m.SeenX) * (x - m.SeenX) + (y - m.SeenY) * (y - m.SeenY) < 1.5f * 1.5f && Math.Abs(z - m.SeenZ) < 1) return;
            m.SeenX = x; m.SeenY = y; m.SeenZ = z;
            int gz = (int)Math.Floor(z / 2);
            // already seen all round (a bot's second lap): nothing new to keep, so a long session doesn't pile up pieces
            bool all = m.SeenSq.Contains(((int)Math.Floor(x), (int)Math.Floor(y), gz));
            for (int k = 0; k < 8 && all; k++)
                all = m.SeenSq.Contains(((int)Math.Floor(x + 0.8f * SeenR * (float)Math.Cos(k * Math.PI / 4)), (int)Math.Floor(y + 0.8f * SeenR * (float)Math.Sin(k * Math.PI / 4)), gz));
            if (all) return;
            for (int gx = (int)Math.Floor(x - SeenR); gx <= (int)Math.Floor(x + SeenR); gx++)
                for (int gy = (int)Math.Floor(y - SeenR); gy <= (int)Math.Floor(y + SeenR); gy++)
                    if ((gx + 0.5f - x) * (gx + 0.5f - x) + (gy + 0.5f - y) * (gy + 0.5f - y) <= (SeenR + 0.7f) * (SeenR + 0.7f)) m.SeenSq.Add((gx, gy, gz));
            const int N = 24;
            var circle = new List<(float, float)>(N);
            for (int k = 0; k < N; k++) circle.Add((x + SeenR * (float)Math.Cos(k * 2 * Math.PI / N), y + SeenR * (float)Math.Sin(k * 2 * Math.PI / N)));
            float[] T = m.T;
            for (int i = 0; i < m.Count; i++)
            {
                if (m.Z[i] < lo || m.Z[i] > hi) continue;
                int o = i * 9;
                float x0 = Math.Min(T[o], Math.Min(T[o + 3], T[o + 6])), x1 = Math.Max(T[o], Math.Max(T[o + 3], T[o + 6]));
                float y0 = Math.Min(T[o + 1], Math.Min(T[o + 4], T[o + 7])), y1 = Math.Max(T[o + 1], Math.Max(T[o + 4], T[o + 7]));
                if (x1 < x - SeenR || x0 > x + SeenR || y1 < y - SeenR || y0 > y + SeenR) continue;
                List<(float, float)> p = circle;
                float area = (T[o + 3] - T[o]) * (T[o + 7] - T[o + 1]) - (T[o + 6] - T[o]) * (T[o + 4] - T[o + 1]);
                if (Math.Abs(area) < 1e-6f) continue;
                for (int e = 0; e < 3 && p.Count >= 3; e++)
                {
                    float ax = T[o + e * 3], ay = T[o + e * 3 + 1], bx = T[o + (e + 1) % 3 * 3], by = T[o + (e + 1) % 3 * 3 + 1];
                    var q = new List<(float, float)>(p.Count + 2);
                    for (int k = 0; k < p.Count; k++)
                    {
                        var (px, py) = p[k]; var (nx, ny) = p[(k + 1) % p.Count];
                        float sp = ((bx - ax) * (py - ay) - (by - ay) * (px - ax)) * area, sn = ((bx - ax) * (ny - ay) - (by - ay) * (nx - ax)) * area;
                        if (sp >= 0) q.Add((px, py));
                        if (sp >= 0 != sn >= 0) { float t = sp / (sp - sn); q.Add((px + (nx - px) * t, py + (ny - py) * t)); }
                    }
                    p = q;
                }
                if (p.Count < 3) continue;
                var f = new float[p.Count * 2];
                for (int k = 0; k < p.Count; k++) { f[k * 2] = p[k].Item1; f[k * 2 + 1] = p[k].Item2; }
                m.Seen.Add((i, f));
            }
        }

        /// <summary>Have I been near this spot (a wall's) at about this height this visit?</summary>
        public static bool WasSeen(DungeonMesh m, float x, float y, float z)
        {
            int gx = (int)Math.Floor(x), gy = (int)Math.Floor(y), gz = (int)Math.Floor(z / 2);
            return m.SeenSq.Contains((gx, gy, gz)) || m.SeenSq.Contains((gx, gy, gz - 1)) || m.SeenSq.Contains((gx, gy, gz + 1));
        }

        /// <summary>How near (metres) a floor must come to me to count as where I have been.</summary>
        public const float SeenR = 5f;

        /// <summary>The walls of the band lo..hi: triangle edges no other triangle of the band shares, each with the
        /// side its floor is on; and the edges of the levels below (to 24 m), for their faint outlines.</summary>
        public static void Walls(DungeonMesh m, float lo, float hi)
        {
            if (m.BandLo == lo && m.BandHi == hi) return;
            m.Walls = Edges(m, lo, hi, true);
            m.LowerWalls = Edges(m, lo - 24, lo - 0.01f, false);
            m.BandLo = lo; m.BandHi = hi;
        }

        private static float[] Edges(DungeonMesh m, float lo, float hi, bool withSide)
        {
            var count = new Dictionary<(long, long), int>();
            var first = new Dictionary<(long, long), (int A, int B, int C, int Tri)>();   // the first triangle's edge
            for (int i = 0; i < m.Count; i++)
            {
                if (m.Z[i] < lo || m.Z[i] > hi) continue;
                int o = i * 9;
                for (int e = 0; e < 3; e++)
                {
                    int a = o + e * 3, b = o + ((e + 1) % 3) * 3, c = o + ((e + 2) % 3) * 3;
                    long ka = Key(m.T[a], m.T[a + 1]), kb = Key(m.T[b], m.T[b + 1]);
                    if (ka == kb) continue;
                    var k = ka < kb ? (ka, kb) : (kb, ka);
                    count.TryGetValue(k, out int n);
                    count[k] = n + 1;
                    if (n == 0) first[k] = (a, b, c, i);
                }
            }
            var w = new List<float>();
            foreach (var kv in count)
            {
                if (kv.Value != 1) continue;
                var f = first[kv.Key];
                float x0 = m.T[f.A], y0 = m.T[f.A + 1], x1 = m.T[f.B], y1 = m.T[f.B + 1];
                float dx = x1 - x0, dy = y1 - y0, len = (float)Math.Sqrt(dx * dx + dy * dy);
                float nx = -dy / len, ny = dx / len;
                if ((m.T[f.C] - x0) * nx + (m.T[f.C + 1] - y0) * ny < 0) { nx = -nx; ny = -ny; }
                foreach (var (t0, t1) in Uncut(m, f.Tri, x0, y0, x1, y1))
                {
                    w.Add(x0 + dx * t0); w.Add(y0 + dy * t0); w.Add(x0 + dx * t1); w.Add(y0 + dy * t1);
                    if (withSide) { w.Add(nx); w.Add(ny); w.Add(m.Ramp[f.Tri] ? 1 : 0); }
                    else w.Add(m.Z[f.Tri]);
                }
            }
            return w.ToArray();
        }

        // a point to 5 cm, as one number (edges of neighbouring cells meet at the same points)
        private static long Key(float x, float y) => ((long)Math.Round(x * 20) << 32) ^ (uint)(int)Math.Round(y * 20);
    }
}
