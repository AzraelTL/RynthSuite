// The map's data from the game's own files (client_cell_1.dat, client_portal.dat): dungeon and building cells (walls,
// floors, ceilings), the solid objects standing in them, building shells, outdoor objects, the scenery (trees, rocks)
// and the ground; objects without solid polygons by their collision cylinders and spheres. The reader is cut
// down to what the radar draws (no line-of-sight or missile-arc tests). The code is our own; for the
// files' layouts we read ACE.DatLoader (DatDatabase, EnvCell, Environment/CellStruct, GfxObj, SetupModel,
// LandblockInfo, CellLandblock).
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace RynthRadar
{
    /// <summary>A little-endian reader over one dat file's bytes.</summary>
    internal sealed class LosRd
    {
        public readonly byte[] B; public int P;
        public LosRd(byte[] b) { B = b; }
        public byte U8() { return B[P++]; }
        public ushort U16() { ushort v = BitConverter.ToUInt16(B, P); P += 2; return v; }
        public uint U32() { uint v = BitConverter.ToUInt32(B, P); P += 4; return v; }
        public int I32() { int v = BitConverter.ToInt32(B, P); P += 4; return v; }
        public float F32() { float v = BitConverter.ToSingle(B, P); P += 4; return v; }
        public void Skip(long n) { if (n < 0 || P + n > B.Length) throw new EndOfStreamException(); P += (int)n; }
        public void Align() { int d = P % 4; if (d != 0) Skip(4 - d); }
        /// <summary>The dats' packed count: the first byte's top two bits say how long it is. 0x: 7 bits in one byte;
        /// 10: 14 bits in two; 11: 30 bits in four (the low 16 last).</summary>
        public uint Packed()
        {
            uint first = U8();
            switch (first >> 6)
            {
                case 0: case 1: return first;
                case 2: return ((first & 0x3F) << 8) | U8();
                default: uint high = ((first & 0x3F) << 8) | U8(); return (high << 16) | U16();
            }
        }
    }

    /// <summary>One of the client's dat files: a B-tree of file ids over chained blocks. Opened shared, read only.</summary>
    internal sealed class LosDat : IDisposable
    {
        private readonly FileStream _fs; private readonly int _block; private readonly uint _root;
        private readonly Dictionary<uint, uint[]> _nodes = new Dictionary<uint, uint[]>();
        private const int NodeUints = 62 + 1 + 61 * 6;

        public LosDat(string path)
        {
            _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var h = new byte[36];
            _fs.Position = 0x140;
            if (_fs.Read(h, 0, 36) != 36) throw new InvalidDataException("dat header");
            _block = BitConverter.ToInt32(h, 4);
            _root = BitConverter.ToUInt32(h, 32);
            if (_block < 64 || _block > 65536 || _root == 0) throw new InvalidDataException("dat header");
        }

        public void Dispose() { try { _fs.Dispose(); } catch { } }

        /// <summary>The file's bytes, or null if the dat has no such id.</summary>
        public byte[] Read(uint id)
        {
            lock (_fs)
            {
                uint at = _root;
                for (int depth = 0; depth < 32 && at != 0; depth++)
                {
                    uint[] n = Node(at);
                    int count = (int)n[62], i = 0;
                    if (count < 0 || count > 61) throw new InvalidDataException("dat node");
                    while (i < count && n[63 + i * 6 + 1] < id) i++;
                    if (i < count && n[63 + i * 6 + 1] == id) return Chain(n[63 + i * 6 + 2], (int)n[63 + i * 6 + 3]);
                    if (n[0] == 0) return null;   // a leaf
                    at = n[i];
                }
                return null;
            }
        }

        private uint[] Node(uint at)
        {
            uint[] n;
            if (_nodes.TryGetValue(at, out n)) return n;
            byte[] raw = Chain(at, NodeUints * 4);
            n = new uint[NodeUints];
            Buffer.BlockCopy(raw, 0, n, 0, raw.Length);
            _nodes[at] = n;
            return n;
        }

        // each block starts with the offset of the next one
        private byte[] Chain(uint at, int size)
        {
            if (size < 0 || size > 64 * 1024 * 1024) throw new InvalidDataException("dat size");
            var buf = new byte[size]; var next = new byte[4]; int done = 0;
            while (done < size)
            {
                if (at == 0) throw new InvalidDataException("dat chain");
                _fs.Position = at;
                if (_fs.Read(next, 0, 4) != 4) throw new EndOfStreamException();
                int want = Math.Min(size - done, _block - 4), got = 0;
                while (got < want)
                {
                    int r = _fs.Read(buf, done + got, want - got);
                    if (r <= 0) throw new EndOfStreamException();
                    got += r;
                }
                done += want;
                at = BitConverter.ToUInt32(next, 0);
            }
            return buf;
        }
    }

    /// <summary>A position and rotation (quaternion), as the dats store them.</summary>
    internal struct LosFrame
    {
        public float X, Y, Z, W, QX, QY, QZ;
        public static LosFrame Read(LosRd r)
        {
            LosFrame f;
            f.X = r.F32(); f.Y = r.F32(); f.Z = r.F32();
            f.W = r.F32(); f.QX = r.F32(); f.QY = r.F32(); f.QZ = r.F32();
            return f;
        }
        public void Apply(ref float x, ref float y, ref float z)
        {
            // v + 2w(q x v) + 2 q x (q x v)
            float tx = 2 * (QY * z - QZ * y), ty = 2 * (QZ * x - QX * z), tz = 2 * (QX * y - QY * x);
            float nx = x + W * tx + (QY * tz - QZ * ty), ny = y + W * ty + (QZ * tx - QX * tz), nz = z + W * tz + (QX * ty - QY * tx);
            x = nx + X; y = ny + Y; z = nz + Z;
        }
    }

    /// <summary>A model in its own space: solid triangles (9 floats each) and, for a cell shape, its polygons by id
    /// (the doorways between cells are among them).</summary>
    internal sealed class LosMesh
    {
        public float[] T = new float[0];
        public Dictionary<ushort, float[]> Polys;   // cell shapes only: polygon id -> its triangles
    }

    /// <summary>A piece of a landblock in landblock coordinates: triangles and their bounding box.</summary>
    internal sealed class LosChunk
    {
        public const byte Cell = 0, Object = 1, Building = 2, Ground = 3, Doorway = 4, OutdoorObject = 5, Scenery = 6;
        public float[] T; public byte Kind; public uint Id;
        public float MinX, MinY, MinZ, MaxX, MaxY, MaxZ;

        public LosChunk(float[] t, byte kind, uint id)
        {
            T = t; Kind = kind; Id = id;
            MinX = MinY = MinZ = float.MaxValue; MaxX = MaxY = MaxZ = float.MinValue;
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                if (t[i] < MinX) MinX = t[i]; if (t[i] > MaxX) MaxX = t[i];
                if (t[i + 1] < MinY) MinY = t[i + 1]; if (t[i + 1] > MaxY) MaxY = t[i + 1];
                if (t[i + 2] < MinZ) MinZ = t[i + 2]; if (t[i + 2] > MaxZ) MaxZ = t[i + 2];
            }
        }

        public string What()
        {
            switch (Kind)
            {
                case Cell: return "wall or floor (cell " + Id.ToString("X8") + ")";
                case Object: case OutdoorObject: return "object " + Id.ToString("X8");
                case Building: return "building " + Id.ToString("X8");
                case Scenery: return "tree or rock " + Id.ToString("X8");
                case Ground: return "the ground";
                default: return "closed door (cell " + Id.ToString("X8") + ")";
            }
        }
    }

    /// <summary>The solid geometry of one landblock (192 m square, or a dungeon), in landblock coordinates.</summary>
    internal sealed class LosBlock
    {
        public int Landblock;
        public LosChunk[] Solid = new LosChunk[0];
        public LosChunk[] Doorways = new LosChunk[0];
        public int Cells, Failed;   // cells read; pieces that could not be read (left out: sight passes through them)
    }

    /// <summary>Reads landblocks from the dats and keeps the last few. <see cref="Get"/> never waits: a landblock
    /// not read yet is read on a worker thread and null comes back meanwhile (callers then fall back to their
    /// older rules).</summary>
    internal sealed class LosWorld : IDisposable
    {
        private readonly LosDat _cell, _portal;
        private readonly object _lock = new object();
        private readonly Dictionary<int, LosBlock> _blocks = new Dictionary<int, LosBlock>();
        private readonly List<int> _order = new List<int>();
        private readonly HashSet<int> _loading = new HashSet<int>();
        private const int Keep = 9;   // (RynthRadar uses its own caches)
        private volatile bool _closed;
        // parsed models (touched only while reading a landblock, under _readLock)
        private readonly object _readLock = new object();
        private readonly Dictionary<uint, Dictionary<uint, LosMesh>> _envs = new Dictionary<uint, Dictionary<uint, LosMesh>>();
        private readonly Dictionary<uint, LosMesh> _models = new Dictionary<uint, LosMesh>();
        private float[] _heights;            // RegionDesc: the land height table
        private uint[][] _terrainScenes;     // RegionDesc: per terrain type, its scene types
        private uint[][] _sceneTypes;        // RegionDesc: per scene type, its scene files
        private bool _regionRead;
        private HashSet<int> _buildingCells;
        private readonly Dictionary<uint, SceneObj[]> _scenes = new Dictionary<uint, SceneObj[]>();
        public string LastError;

        public LosWorld(string cellDat, string portalDat)
        {
            _cell = new LosDat(cellDat);
            try { _portal = new LosDat(portalDat); } catch { _cell.Dispose(); throw; }
        }

        /// <summary>The dats next to the game's exe (null if they aren't there).</summary>
        public static LosWorld Open(string dir)
        {
            try
            {
                string c = Path.Combine(dir, "client_cell_1.dat"), p = Path.Combine(dir, "client_portal.dat");
                if (!File.Exists(c) || !File.Exists(p)) return null;
                return new LosWorld(c, p);
            }
            catch { return null; }
        }

        public void Dispose() { _closed = true; lock (_readLock) { _cell.Dispose(); _portal.Dispose(); } }

        /// <summary>The landblock's geometry if it has been read; else null, and it is read in the background.</summary>
        public LosBlock Get(int landblock)
        {
            landblock &= 0xFFFF;
            lock (_lock)
            {
                LosBlock b;
                if (_blocks.TryGetValue(landblock, out b)) return b;
                if (_closed || !_loading.Add(landblock)) return null;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                LosBlock b = null;
                try { b = Load(landblock); } catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; }
                if (b == null) { b = new LosBlock(); b.Landblock = landblock; b.Failed = 1; }   // unreadable: empty, and not tried again
                lock (_lock)
                {
                    _loading.Remove(landblock);
                    if (_closed) return;
                    _blocks[landblock] = b; _order.Add(landblock);
                    while (_order.Count > Keep) { _blocks.Remove(_order[0]); _order.RemoveAt(0); }
                }
            });
            return null;
        }

        /// <summary>v0.5.334: the indoor cells (low 16 bits) that belong to a landblock's buildings, from its
        /// LandBlockInfo (each building's doorways and the cells they see). Tools: tells a portal in a town building,
        /// which stands at real map coords, from one in a dungeon.</summary>
        public HashSet<int> BuildingCells(int landblock)
        {
            var set = new HashSet<int>();
            lock (_readLock)
            {
                if (_closed) return set;
                byte[] raw = _cell.Read(((uint)(landblock & 0xFFFF) << 16) | 0xFFFE);
                if (raw == null) return set;
                try
                {
                    var r = new LosRd(raw);
                    r.Skip(8);
                    uint objects = r.U32();
                    for (uint i = 0; i < objects; i++) { r.U32(); LosFrame.Read(r); }
                    uint buildings = r.U16(); r.Skip(2);
                    for (uint i = 0; i < buildings; i++)
                    {
                        r.U32(); LosFrame.Read(r); r.Skip(4);
                        uint portals = r.U32();
                        for (uint p = 0; p < portals; p++)
                        {
                            r.U16(); set.Add(r.U16()); r.U16();
                            uint stabs = r.U16();
                            for (uint k = 0; k < stabs; k++) set.Add(r.U16());
                            r.Align();
                        }
                    }
                }
                catch { }
            }
            set.RemoveWhere(c => c < 0x100 || c == 0xFFFF);
            return set;
        }

        /// <summary>Reads a landblock now (tests; the worker).</summary>
        public LosBlock Load(int landblock)
        {
            lock (_readLock)
            {
                if (_closed) return null;
                landblock &= 0xFFFF;
                uint lb = (uint)landblock << 16;
                var b = new LosBlock(); b.Landblock = landblock;
                var solid = new List<LosChunk>(); var doorways = new List<LosChunk>();
                byte[] raw = _cell.Read(lb | 0xFFFE);
                if (raw != null)
                {
                    var r = new LosRd(raw);
                    r.Skip(4);
                    uint cells = r.U32();
                    var buildingCells = new HashSet<int>();
                    try
                    {
                        uint objects = r.U32();
                        for (uint i = 0; i < objects; i++) { uint id = r.U32(); LosFrame f = LosFrame.Read(r); Place(solid, b, id, f, LosChunk.OutdoorObject); }
                        uint buildings = r.U16(); r.Skip(2);
                        for (uint i = 0; i < buildings; i++)
                        {
                            uint id = r.U32(); LosFrame f = LosFrame.Read(r);
                            r.Skip(4);
                            uint portals = r.U32();
                            for (uint p = 0; p < portals; p++) { r.Skip(6); uint stabs = r.U16(); r.Skip(stabs * 2); r.Align(); }
                            Place(solid, b, id, f, LosChunk.Building);
                            if (f.X >= 0 && f.Y >= 0 && f.X < 192 && f.Y < 192) buildingCells.Add((int)(f.X / 24) * 8 + (int)(f.Y / 24));
                        }
                    }
                    catch { b.Failed++; }
                    _buildingCells = buildingCells;
                    if (cells > 0xFE00) cells = 0xFE00;
                    for (uint i = 0; i < cells; i++)
                    {
                        try { Cell(solid, doorways, b, lb | (0x100 + i)); } catch { b.Failed++; }
                    }
                }
                try { Ground(solid, b, lb, raw == null ? new HashSet<int>() : _buildingCells); } catch { b.Failed++; }
                b.Solid = solid.ToArray(); b.Doorways = doorways.ToArray();
                return b;
            }
        }

        private void Cell(List<LosChunk> solid, List<LosChunk> doorways, LosBlock b, uint id)
        {
            byte[] raw = _cell.Read(id);
            if (raw == null) return;
            var r = new LosRd(raw);
            r.Skip(4);
            uint flags = r.U32();
            r.Skip(4);
            int surfaces = r.U8(), portals = r.U8(), stabs = r.U16();
            r.Skip(surfaces * 2);
            uint env = 0x0D000000u | r.U16(); uint shape = r.U16();
            LosFrame f = LosFrame.Read(r);
            b.Cells++;
            LosMesh m = Shape(env, shape);
            if (m == null) { b.Failed++; }
            else if (m.T.Length > 0) solid.Add(new LosChunk(Moved(m.T, f, 1, 1, 1), LosChunk.Cell, id));
            for (int i = 0; i < portals; i++)
            {
                r.Skip(2); ushort poly = r.U16(); r.Skip(4);
                float[] t;
                if (m != null && m.Polys != null && m.Polys.TryGetValue(poly, out t) && t.Length > 0)
                    doorways.Add(new LosChunk(Moved(t, f, 1, 1, 1), LosChunk.Doorway, id));
            }
            r.Skip(stabs * 2);
            if ((flags & 2) != 0)
            {
                uint n = r.U32();
                for (uint i = 0; i < n; i++) { uint oid = r.U32(); LosFrame of = LosFrame.Read(r); Place(solid, b, oid, of, LosChunk.Object); }
            }
        }

        // ----- the dungeon's own layout, for the route maker (v0.5.277, NavMaker) -----

        /// <summary>One dungeon cell: its walkable floor (triangles facing up, landblock frame) and its doorways: the
        /// cell each leads to (full id; 0xFFFF in the low half = out to the land) and the opening's triangles.</summary>
        internal sealed class CellInfo
        {
            public uint Id;
            public float[] Floor = new float[0];
            public readonly List<KeyValuePair<uint, float[]>> Ways = new List<KeyValuePair<uint, float[]>>();
        }

        /// <summary>Every dungeon or building cell of a landblock with its floor and doorways (not cached: the route
        /// maker asks once a route).</summary>
        public List<CellInfo> Cells(int landblock)
        {
            var list = new List<CellInfo>();
            lock (_readLock)
            {
                if (_closed) return list;
                uint lb = (uint)(landblock & 0xFFFF) << 16;
                byte[] info = _cell.Read(lb | 0xFFFE);
                if (info == null || info.Length < 8) return list;
                uint cells = Math.Min(BitConverter.ToUInt32(info, 4), 0xFE00u);
                for (uint i = 0; i < cells; i++)
                {
                    try
                    {
                        uint id = lb | (0x100 + i);
                        byte[] raw = _cell.Read(id);
                        if (raw == null) continue;
                        var r = new LosRd(raw);
                        r.Skip(8);   // id, flags
                        r.Skip(4);
                        int surfaces = r.U8(), portals = r.U8(); r.U16();
                        r.Skip(surfaces * 2);
                        uint env = 0x0D000000u | r.U16(); uint shape = r.U16();
                        LosFrame f = LosFrame.Read(r);
                        LosMesh m = Shape(env, shape);
                        if (m == null) continue;
                        var c = new CellInfo { Id = id };
                        float[] all = Moved(m.T, f, 1, 1, 1);
                        var floor = new List<float>();
                        for (int t = 0; t + 8 < all.Length; t += 9)
                        {
                            double ux = all[t + 3] - all[t], uy = all[t + 4] - all[t + 1], uz = all[t + 5] - all[t + 2];
                            double vx = all[t + 6] - all[t], vy = all[t + 7] - all[t + 1], vz = all[t + 8] - all[t + 2];
                            double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx, len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                            if (len > 1e-6 && nz / len >= FloorUp) for (int k = 0; k < 9; k++) floor.Add(all[t + k]);
                        }
                        c.Floor = floor.ToArray();
                        for (int p = 0; p < portals; p++)
                        {
                            r.Skip(2); ushort poly = r.U16(); ushort other = r.U16(); r.Skip(2);
                            float[] t;
                            if (m.Polys != null && m.Polys.TryGetValue(poly, out t) && t.Length > 0)
                                c.Ways.Add(new KeyValuePair<uint, float[]>(other == 0xFFFF ? lb | 0xFFFF : lb | other, Moved(t, f, 1, 1, 1)));
                        }
                        list.Add(c);
                    }
                    catch { }
                }
            }
            return list;
        }

        /// <summary>The up-part of a walkable floor's normal (ACE's walkable slope, about 48 degrees), with the cell
        /// polygons wound so a floor faces up into the cell.</summary>
        public static double FloorUp = 0.66;

        private void Place(List<LosChunk> solid, LosBlock b, uint id, LosFrame f, byte kind)
        {
            LosMesh m;
            try { m = Model(id); } catch { m = null; }
            if (m == null) { b.Failed++; return; }
            if (m.T.Length > 0) solid.Add(new LosChunk(Moved(m.T, f, 1, 1, 1), kind, id));
        }

        private static float[] Moved(float[] t, LosFrame f, float sx, float sy, float sz)
        {
            var o = new float[t.Length];
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                float x = t[i] * sx, y = t[i + 1] * sy, z = t[i + 2] * sz;
                f.Apply(ref x, ref y, ref z);
                o[i] = x; o[i + 1] = y; o[i + 2] = z;
            }
            return o;
        }

        // ----- cell shapes (Environment 0x0D......) -----

        private LosMesh Shape(uint env, uint index)
        {
            Dictionary<uint, LosMesh> shapes;
            if (!_envs.TryGetValue(env, out shapes))
            {
                shapes = new Dictionary<uint, LosMesh>();
                _envs[env] = shapes;
                byte[] raw = _portal.Read(env);
                if (raw != null)
                {
                    try { ReadEnvironment(new LosRd(raw), shapes); } catch { }   // the shapes read before a bad one stay
                }
            }
            LosMesh m;
            return shapes.TryGetValue(index, out m) ? m : null;
        }

        /// <summary>Returns true when the whole file was consumed (tests).</summary>
        internal static bool ReadEnvironment(LosRd r, Dictionary<uint, LosMesh> shapes)
        {
            r.Skip(4);
            uint n = r.U32();
            for (uint i = 0; i < n; i++)
            {
                uint key = r.U32();
                shapes[key] = ReadCellStruct(r);
            }
            return r.P == r.B.Length;
        }

        private static LosMesh ReadCellStruct(LosRd r)
        {
            uint polys = r.U32(), physics = r.U32(), portals = r.U32();
            Dictionary<ushort, float[]> verts = Vertices(r);
            var all = new Dictionary<ushort, ushort[]>();
            for (uint i = 0; i < polys; i++) { ushort id = r.U16(); all[id] = Polygon(r); }
            var m = new LosMesh(); m.Polys = new Dictionary<ushort, float[]>();
            for (uint i = 0; i < portals; i++)
            {
                ushort id = r.U16(); ushort[] p;
                if (all.TryGetValue(id, out p)) { var t = new List<float>(); Triangles(t, verts, p); m.Polys[id] = t.ToArray(); }
            }
            r.Align();
            SkipBsp(r, BspCell, 0);
            var tris = new List<float>();
            for (uint i = 0; i < physics; i++) { r.Skip(2); Triangles(tris, verts, Polygon(r)); }
            SkipBsp(r, BspPhysics, 0);
            if (r.U32() != 0) SkipBsp(r, BspDrawing, 0);
            r.Align();
            m.T = tris.ToArray();
            return m;
        }

        private static Dictionary<ushort, float[]> Vertices(LosRd r)
        {
            int type = r.I32(); uint n = r.U32();
            if (type != 1 || n > 65536) throw new InvalidDataException("vertices");
            var d = new Dictionary<ushort, float[]>((int)n);
            for (uint i = 0; i < n; i++)
            {
                ushort id = r.U16(); int uvs = r.U16();
                float x = r.F32(), y = r.F32(), z = r.F32();
                r.Skip(12 + uvs * 8);
                d[id] = new[] { x, y, z };
            }
            return d;
        }

        private static ushort[] Polygon(LosRd r)
        {
            int n = r.U8(), stippling = r.U8(), sides = r.I32();
            r.Skip(4);
            var ids = new ushort[n];
            for (int i = 0; i < n; i++) ids[i] = r.U16();
            if ((stippling & 4) == 0) r.Skip(n);
            if (sides == 2 && (stippling & 8) == 0) r.Skip(n);
            return ids;
        }

        private static void Triangles(List<float> t, Dictionary<ushort, float[]> verts, ushort[] p)
        {
            float[] a, b, c;
            if (p.Length < 3 || !verts.TryGetValue(p[0], out a)) return;
            for (int i = 1; i + 1 < p.Length; i++)
            {
                if (!verts.TryGetValue(p[i], out b) || !verts.TryGetValue(p[i + 1], out c)) continue;
                t.Add(a[0]); t.Add(a[1]); t.Add(a[2]); t.Add(b[0]); t.Add(b[1]); t.Add(b[2]); t.Add(c[0]); t.Add(c[1]); t.Add(c[2]);
            }
        }

        private const int BspDrawing = 0, BspPhysics = 1, BspCell = 2;
        private const uint PORT = 0x504F5254, LEAF = 0x4C454146, BPnn = 0x42506E6E, BPIn = 0x4250496E, BpIN = 0x4270494E,
            BpnN = 0x42706E4E, BPIN = 0x4250494E, BPnN = 0x42506E4E;

        private static void SkipBsp(LosRd r, int kind, int depth)
        {
            if (depth > 1500) throw new InvalidDataException("bsp depth");
            uint tag = r.U32();
            if (tag == LEAF)
            {
                r.Skip(4);
                if (kind == BspPhysics) { r.Skip(4 + 16); uint n = r.U32(); r.Skip((long)n * 2); }
                return;
            }
            r.Skip(16);   // the splitting plane
            if (tag == PORT)
            {
                SkipBsp(r, kind, depth + 1); SkipBsp(r, kind, depth + 1);
                if (kind == BspDrawing) { r.Skip(16); uint np = r.U32(), nq = r.U32(); r.Skip((long)np * 2 + (long)nq * 4); }
                return;
            }
            if (tag == BPnn || tag == BPIn || tag == BpIN || tag == BpnN) SkipBsp(r, kind, depth + 1);
            else if (tag == BPIN || tag == BPnN) { SkipBsp(r, kind, depth + 1); SkipBsp(r, kind, depth + 1); }
            if (kind == BspCell) return;
            r.Skip(16);   // the bounding sphere
            if (kind == BspPhysics) return;
            uint m = r.U32(); r.Skip((long)m * 2);
        }

        // ----- models: a single shape (GfxObj 0x01......) or a setup of several (0x02......) -----

        private LosMesh Model(uint id)
        {
            LosMesh m;
            if (_models.TryGetValue(id, out m)) return m;
            m = null;
            _models[id] = null;   // a model that can't be read is not tried again
            byte[] raw = _portal.Read(id);
            if (raw != null)
            {
                uint type = id >> 24;
                if (type == 1) { m = new LosMesh(); bool whole; m.T = ReadGfxObj(new LosRd(raw), false, out whole); }
                else if (type == 2) m = ReadSetup(new LosRd(raw));
            }
            _models[id] = m;
            return m;
        }

        /// <summary>A GfxObj's solid triangles. <paramref name="all"/>: read to the end and say whether it all fit (tests).</summary>
        internal static float[] ReadGfxObj(LosRd r, bool all, out bool whole)
        {
            whole = false;
            r.Skip(4);
            uint flags = r.U32();
            uint surfaces = r.Packed(); r.Skip((long)surfaces * 4);
            Dictionary<ushort, float[]> verts = Vertices(r);
            var tris = new List<float>();
            if ((flags & 1) != 0)
            {
                uint n = r.Packed();
                for (uint i = 0; i < n; i++) { r.Skip(2); Triangles(tris, verts, Polygon(r)); }
                if (all) SkipBsp(r, BspPhysics, 0);
            }
            if (all)
            {
                r.Skip(12);
                if ((flags & 2) != 0)
                {
                    uint n = r.Packed();
                    for (uint i = 0; i < n; i++) { r.Skip(2); Polygon(r); }
                    SkipBsp(r, BspDrawing, 0);
                }
                if ((flags & 8) != 0) r.Skip(4);
                whole = r.P == r.B.Length;
            }
            return tris.ToArray();
        }

        // the parts in their resting placement (0x65, else 0, as the server's physics does)
        private LosMesh ReadSetup(LosRd r)
        {
            r.Skip(4);
            uint flags = r.U32(); uint n = r.U32();
            if (n > 512) throw new InvalidDataException("setup parts");
            var parts = new uint[n];
            for (uint i = 0; i < n; i++) parts[i] = r.U32();
            if ((flags & 1) != 0) r.Skip((long)n * 4);
            float[] scale = null;
            if ((flags & 2) != 0) { scale = new float[n * 3]; for (int i = 0; i < scale.Length; i++) scale[i] = r.F32(); }
            int holding = r.I32(); r.Skip((long)holding * 36);
            int connect = r.I32(); r.Skip((long)connect * 36);
            int placements = r.I32();
            LosFrame[] rest = null; int restKey = -1; bool hooks = false;
            for (int p = 0; p < placements; p++)
            {
                int key = r.I32();
                var fr = new LosFrame[n];
                for (uint i = 0; i < n; i++) fr[i] = LosFrame.Read(r);
                if (rest == null || key == 0x65 || (key == 0 && restKey != 0x65)) { rest = fr; restKey = key; }
                if (r.U32() != 0) { hooks = true; break; }   // animation hooks follow: can't be skipped, keep what was read
            }
            var m = new LosMesh();
            var tris = new List<float>();
            for (uint i = 0; i < n; i++)
            {
                if (parts[i] >> 24 != 1) continue;
                LosMesh g = Model(parts[i]);
                if (g == null || g.T.Length == 0) continue;
                LosFrame f = rest != null ? rest[i] : Identity;
                float sx = 1, sy = 1, sz = 1;
                if (scale != null) { sx = scale[i * 3]; sy = scale[i * 3 + 1]; sz = scale[i * 3 + 2]; }
                tris.AddRange(Moved(g.T, f, sx, sy, sz));
            }
            // v0.5.276: no part with solid polygons = the server collides with the setup's cylinders, else its spheres
            // (ACE PhysicsObj.FindObjCollisions): trees, rocks, pillars. Each as a solid of triangles. (Idea from
            // RynthSuite, which reads these too; this reader stops before them.)
            if (tris.Count == 0 && !hooks)
            {
                uint cyl = r.U32();
                if (cyl > 64) throw new InvalidDataException("setup cylinders");
                for (uint i = 0; i < cyl; i++) { float x = r.F32(), y = r.F32(), z = r.F32(), rad = r.F32(), h = r.F32(); Cylinder(tris, x, y, z, rad, h); }
                uint sph = r.U32();
                if (sph > 64) throw new InvalidDataException("setup spheres");
                for (uint i = 0; i < sph; i++) { float x = r.F32(), y = r.F32(), z = r.F32(), rad = r.F32(); if (cyl == 0) Ball(tris, x, y, z, rad); }
            }
            m.T = tris.ToArray();
            return m;
        }

        // an 8-sided upright prism standing on (x,y,z), closed top and bottom
        internal static void Cylinder(List<float> t, float x, float y, float z, float r, float h)
        {
            if (r <= 0.01f || h <= 0.01f) return;
            const int N = 8;
            for (int i = 0; i < N; i++)
            {
                double a0 = 2 * Math.PI * i / N, a1 = 2 * Math.PI * (i + 1) / N;
                float x0 = x + r * (float)Math.Cos(a0), y0 = y + r * (float)Math.Sin(a0), x1 = x + r * (float)Math.Cos(a1), y1 = y + r * (float)Math.Sin(a1);
                Tri(t, x0, y0, z, x1, y1, z, x1, y1, z + h); Tri(t, x0, y0, z, x1, y1, z + h, x0, y0, z + h);
                Tri(t, x, y, z + h, x0, y0, z + h, x1, y1, z + h); Tri(t, x, y, z, x1, y1, z, x0, y0, z);
            }
        }

        // a sphere as an octahedron (its 6 points on the sphere)
        internal static void Ball(List<float> t, float x, float y, float z, float r)
        {
            if (r <= 0.01f) return;
            float[] px = { r, 0, -r, 0 }, py = { 0, r, 0, -r };
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4;
                Tri(t, x + px[i], y + py[i], z, x + px[j], y + py[j], z, x, y, z + r);
                Tri(t, x + px[j], y + py[j], z, x + px[i], y + py[i], z, x, y, z - r);
            }
        }

        private static readonly LosFrame Identity = new LosFrame { W = 1 };

        // ----- how tall a creature is (the server aims a missile at a fraction of its height) -----

        private readonly Dictionary<uint, float> _setupHeight = new Dictionary<uint, float>();
        private readonly HashSet<uint> _heightAsked = new HashSet<uint>();

        /// <summary>A model's height in metres before its scale (a setup, 0x02......), or 0 while not known: read in
        /// the background the first time it is asked for.</summary>
        public float HeightOf(uint setup)
        {
            if (setup >> 24 != 2) return 0;
            lock (_lock)
            {
                float h;
                if (_setupHeight.TryGetValue(setup, out h)) return h;
                if (_closed || !_heightAsked.Add(setup)) return 0;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                float h = 0;
                try
                {
                    lock (_readLock)
                    {
                        byte[] raw = _closed ? null : _portal.Read(setup);
                        if (raw != null) h = ReadSetupHeight(new LosRd(raw));
                    }
                }
                catch { }
                lock (_lock) _setupHeight[setup] = h;
            });
            return 0;
        }

        internal static float ReadSetupHeight(LosRd r)
        {
            r.Skip(4);
            uint flags = r.U32(); uint n = r.U32();
            if (n > 512) throw new InvalidDataException("setup parts");
            r.Skip((long)n * 4);
            if ((flags & 1) != 0) r.Skip((long)n * 4);
            if ((flags & 2) != 0) r.Skip((long)n * 12);
            int holding = r.I32(); r.Skip((long)holding * 36);
            int connect = r.I32(); r.Skip((long)connect * 36);
            int placements = r.I32();
            for (int p = 0; p < placements; p++)
            {
                r.Skip(4 + (long)n * 28);
                if (r.U32() != 0) throw new InvalidDataException("setup hooks");
            }
            uint cyl = r.U32(); r.Skip((long)cyl * 20);
            uint sph = r.U32(); r.Skip((long)sph * 16);
            float h = r.F32();
            return h > 0 && h < 100 ? h : 0;
        }

        // ----- the ground: 8 x 8 squares of 24 m, each cut into two triangles the way the client cuts them -----

        private void Ground(List<LosChunk> solid, LosBlock b, uint lb, HashSet<int> buildingCells)
        {
            byte[] raw = _cell.Read(lb | 0xFFFF);
            if (raw == null || raw.Length < 8 + 162 + 81 || !Region()) return;
            var z = new float[81];
            for (int i = 0; i < 81; i++) z[i] = _heights[raw[8 + 162 + i]];
            uint bx = (lb >> 24) & 0xFF, by = (lb >> 16) & 0xFF;
            var t = new List<float>(64 * 18);
            for (uint x = 0; x < 8; x++)
                for (uint y = 0; y < 8; y++)
                {
                    float x0 = x * 24f, x1 = x0 + 24f, y0 = y * 24f, y1 = y0 + 24f;
                    float sw = z[x * 9 + y], se = z[(x + 1) * 9 + y], nw = z[x * 9 + y + 1], ne = z[(x + 1) * 9 + y + 1];
                    if (SplitSwNe(bx * 8 + x, by * 8 + y))
                    {
                        Tri(t, x0, y0, sw, x1, y0, se, x0, y1, nw); Tri(t, x1, y1, ne, x0, y1, nw, x1, y0, se);
                    }
                    else
                    {
                        Tri(t, x0, y0, sw, x1, y0, se, x1, y1, ne); Tri(t, x0, y0, sw, x1, y1, ne, x0, y1, nw);
                    }
                }
            solid.Add(new LosChunk(t.ToArray(), LosChunk.Ground, lb));
            try { Scenery(solid, b, raw, z, bx, by, buildingCells); } catch { b.Failed++; }
        }

        /// <summary>v0.5.322 (map): a model's solid triangles in its own space (setup 0x02… or gfx 0x01…), as the sight
        /// check uses them; null if it can't be read. Reads the dat: call it off the main thread.</summary>
        public float[] ModelShape(uint id)
        {
            lock (_readLock)
            {
                if (_closed) return null;
                LosMesh m;
                try { m = Model(id); } catch { m = null; }
                return m != null ? m.T : null;
            }
        }

        /// <summary>v0.5.321 (outdoor map): a landblock's 81 land points, x-major (i = x * 9 + y, 24 m apart): the
        /// terrain word (bits 0-1 road, 2-6 terrain type, 11-15 scene type) and the height in metres.</summary>
        public bool Land(int landblock, out ushort[] terrain, out float[] z)
        {
            terrain = null; z = null;
            lock (_readLock)
            {
                if (_closed) return false;
                byte[] raw = _cell.Read(((uint)(landblock & 0xFFFF) << 16) | 0xFFFF);
                if (raw == null || raw.Length < 8 + 162 + 81 || !Region()) return false;
                terrain = new ushort[81]; z = new float[81];
                for (int i = 0; i < 81; i++) { terrain[i] = BitConverter.ToUInt16(raw, 8 + i * 2); z[i] = _heights[raw[8 + 162 + i]]; }
                return true;
            }
        }

        // which way a 24 m land cell is cut into two triangles (the client's own formula)
        private static bool SplitSwNe(uint gx, uint gy)
        {
            unchecked
            {
                uint magicA = gx * 214614067u + 1813693831u, magicB = gx * 1109124029u;
                uint split = gy * magicA - magicB - 1369149221u;
                return split * 2.3283064e-10 < 0.5;
            }
        }

        // the ground's height and the up-part of its slope's normal at (x,y) in the landblock
        private static float GroundAt(float[] z, uint bx, uint by, float x, float y, out float normalZ, out float downhill)
        {
            int cx = Math.Max(0, Math.Min(7, (int)(x / 24))), cy = Math.Max(0, Math.Min(7, (int)(y / 24)));
            float u = x / 24f - cx, v = y / 24f - cy;
            float sw = z[cx * 9 + cy], se = z[(cx + 1) * 9 + cy], nw = z[cx * 9 + cy + 1], ne = z[(cx + 1) * 9 + cy + 1];
            float h, dzdx, dzdy;   // per metre
            if (SplitSwNe(bx * 8 + (uint)cx, by * 8 + (uint)cy))
            {
                if (u + v <= 1) { dzdx = (se - sw) / 24f; dzdy = (nw - sw) / 24f; h = sw + (se - sw) * u + (nw - sw) * v; }
                else { dzdx = (ne - nw) / 24f; dzdy = (ne - se) / 24f; h = ne + (nw - ne) * (1 - u) + (se - ne) * (1 - v); }
            }
            else
            {
                if (u >= v) { dzdx = (se - sw) / 24f; dzdy = (ne - se) / 24f; h = sw + (se - sw) * u + (ne - se) * v; }
                else { dzdx = (ne - nw) / 24f; dzdy = (nw - sw) / 24f; h = sw + (ne - nw) * u + (nw - sw) * v; }
            }
            normalZ = (float)(1 / Math.Sqrt(dzdx * dzdx + dzdy * dzdy + 1));
            // the compass heading of (dz/dx, dz/dy)
            downhill = dzdx * dzdx + dzdy * dzdy < 1e-8 ? 0 : (float)((450 - Math.Atan2(dzdy, dzdx) * 180 / Math.PI) % 360);
            return h;
        }

        // ----- scenery: the trees, rocks and bushes the client places by formula (v0.5.276) -----
        // The formula: Scenery.cs. Here: the objects it names, set on the ground, off roads, buildings and wrong slopes.

        internal struct SceneObj
        {
            public uint Id; public LosFrame Base; public float MinSlope, MaxSlope;
            public SceneItem Rule;
        }

        /// <summary>How many scenery objects the last landblock read placed (tests).</summary>
        public int LastScenery;

        private void Scenery(List<LosChunk> solid, LosBlock b, byte[] raw, float[] z, uint bx, uint by, HashSet<int> buildingCells)
        {
            LastScenery = 0;
            if (_terrainScenes == null || _sceneTypes == null) return;
            var terrain = new ushort[81];
            for (int i = 0; i < 81; i++) terrain[i] = BitConverter.ToUInt16(raw, 8 + i * 2);
            unchecked
            {
                for (uint i = 0; i < 81; i++)
                {
                    uint tt = (uint)(terrain[i] >> 2) & 0x1F, st = (uint)terrain[i] >> 11;
                    if (tt >= _terrainScenes.Length || st >= _terrainScenes[tt].Length) continue;
                    uint info = _terrainScenes[tt][st];
                    if (info >= _sceneTypes.Length) continue;
                    uint[] scenes = _sceneTypes[info];
                    if (scenes.Length == 0) continue;
                    uint cellX = i / 9, cellY = i % 9, gx = cellX + bx * 8, gy = cellY + by * 8;
                    SceneObj[] objs = Scene(scenes[SceneryRules.SceneIndex(gx, gy, scenes.Length)]);
                    for (uint j = 0; j < objs.Length; j++)
                    {
                        SceneObj o = objs[j];
                        float px, py;
                        if (!SceneryRules.Place(ref o.Rule, gx, gy, j, out px, out py)) continue;
                        float lx = cellX * 24f + px, ly = cellY * 24f + py;
                        if (lx < 0 || ly < 0 || lx >= 192 || ly >= 192 || SceneryRules.OnRoad(terrain, lx, ly)) continue;
                        if (buildingCells.Contains((int)(lx / 24) * 8 + (int)(ly / 24))) continue;
                        float nz, down, gz = GroundAt(z, bx, by, lx, ly, out nz, out down);
                        if (nz < o.MinSlope || nz > o.MaxSlope) continue;
                        LosFrame f = o.Base; f.X = lx; f.Y = ly; f.Z = gz;
                        double deg = SceneryRules.Heading(ref o.Rule, gx, gy, j, down);
                        if (!double.IsNaN(deg)) { double a = -deg * Math.PI / 180; f.W = (float)Math.Cos(a / 2); f.QX = 0; f.QY = 0; f.QZ = (float)Math.Sin(a / 2); }
                        float scale = SceneryRules.Scale(ref o.Rule, gx, gy, j);
                        LosMesh m;
                        try { m = Model(o.Id); } catch { m = null; }
                        if (m == null || m.T.Length == 0) continue;
                        solid.Add(new LosChunk(Moved(m.T, f, scale, scale, scale), LosChunk.Scenery, o.Id));
                        LastScenery++;
                    }
                }
            }
        }

        private SceneObj[] Scene(uint id)
        {
            SceneObj[] objs;
            if (_scenes.TryGetValue(id, out objs)) return objs;
            objs = new SceneObj[0];
            byte[] raw = _portal.Read(id);
            if (raw != null)
            {
                var r = new LosRd(raw);
                r.Skip(4);
                uint n = r.U32();
                if (n <= 4096)
                {
                    objs = new SceneObj[n];
                    for (uint i = 0; i < n; i++)
                    {
                        var o = new SceneObj();
                        o.Id = r.U32(); o.Base = LosFrame.Read(r); o.Rule.BaseX = o.Base.X; o.Rule.BaseY = o.Base.Y;
                        o.Rule.Freq = r.F32(); o.Rule.DisplaceX = r.F32(); o.Rule.DisplaceY = r.F32();
                        o.Rule.MinScale = r.F32(); o.Rule.MaxScale = r.F32(); o.Rule.MaxRotation = r.F32(); o.MinSlope = r.F32(); o.MaxSlope = r.F32();
                        o.Rule.Align = r.U32(); r.U32(); o.Rule.WeenieObj = r.U32();
                        objs[i] = o;
                    }
                }
            }
            _scenes[id] = objs;
            return objs;
        }

        /// <summary>RegionDesc (0x13000000), read once: the land height table and the scenery tables (ACE RegionDesc.Unpack;
        /// the sky and sound parts are stepped over). False when even the heights can't be read.</summary>
        private bool Region()
        {
            if (_regionRead) return _heights != null;
            _regionRead = true;
            byte[] region = _portal.Read(0x13000000);
            if (region == null) return false;
            var r = new LosRd(region);
            r.Skip(12); PStr(r);
            r.Skip(32);
            var h = new float[256];
            for (int i = 0; i < 256; i++) h[i] = r.F32();
            _heights = h;
            try
            {
                r.Skip(20); PStr(r);                                                   // GameTime
                uint n = r.U32(); for (uint i = 0; i < n; i++) { r.Skip(8); PStr(r); }   // times of day
                n = r.U32(); for (uint i = 0; i < n; i++) PStr(r);                     // days of the week
                n = r.U32(); for (uint i = 0; i < n; i++) { r.Skip(4); PStr(r); }      // seasons
                uint parts = r.U32();
                if ((parts & 0x10) != 0)                                               // SkyDesc
                {
                    r.Skip(16); r.Align();
                    uint groups = r.U32();
                    for (uint g = 0; g < groups; g++)
                    {
                        r.Skip(4); PStr(r);
                        uint objs = r.U32(); r.Skip((long)objs * 36);
                        uint times = r.U32();
                        for (uint t = 0; t < times; t++) { r.Skip(44); uint rep = r.U32(); r.Skip((long)rep * 24); }
                    }
                }
                if ((parts & 0x01) != 0)                                               // SoundDesc
                {
                    uint stbs = r.U32();
                    for (uint i = 0; i < stbs; i++) { r.Skip(4); uint snd = r.U32(); r.Skip((long)snd * 20); }
                }
                var sceneTypes = new uint[0][];
                if ((parts & 0x02) != 0)                                               // SceneDesc
                {
                    sceneTypes = new uint[r.U32()][];
                    for (int i = 0; i < sceneTypes.Length; i++) { r.Skip(4); sceneTypes[i] = U32s(r); }
                }
                var terrain = new uint[r.U32()][];                                     // TerrainDesc
                for (int i = 0; i < terrain.Length; i++) { PStr(r); r.Skip(4); terrain[i] = U32s(r); }
                _sceneTypes = sceneTypes; _terrainScenes = terrain;
            }
            catch { _sceneTypes = null; _terrainScenes = null; }   // no scenery, the rest stands
            return true;
        }

        private static void PStr(LosRd r) { int n = r.U16(); r.Skip(n); r.Align(); }
        private static uint[] U32s(LosRd r)
        {
            uint n = r.U32();
            if (n > 4096) throw new InvalidDataException("region list");
            var a = new uint[n];
            for (uint i = 0; i < n; i++) a[i] = r.U32();
            return a;
        }

        /// <summary>Tests: the scenery tables' sizes (terrain types, scene types), or 0,0 when not read.</summary>
        public void SceneryTables(out int terrainTypes, out int sceneTypes)
        {
            lock (_readLock) { Region(); }
            terrainTypes = _terrainScenes != null ? _terrainScenes.Length : 0;
            sceneTypes = _sceneTypes != null ? _sceneTypes.Length : 0;
        }

        private static void Tri(List<float> t, float ax, float ay, float az, float bx, float by, float bz, float cx, float cy, float cz)
        {
            t.Add(ax); t.Add(ay); t.Add(az); t.Add(bx); t.Add(by); t.Add(bz); t.Add(cx); t.Add(cy); t.Add(cz);
        }

    }

}
