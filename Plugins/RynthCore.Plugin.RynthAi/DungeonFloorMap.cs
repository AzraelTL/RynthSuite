// DungeonFloorMap: where a character can stand in a dungeon, and how it gets from one spot to another (2026-12-15).
//
// Why: the patrol was laid on the list of cells that share an opening, at the cells' own origins. Neither says what can
// be walked: an opening can lie over a 6 m shaft, an origin can hang over the floor, several cells can share one origin,
// a cell can be nothing but air over a pit. Of 190 dungeons walked from where their portal drops you (the laps driven by
// the real NavigationEngine through the game's own collision rules), one lap in three was never finished, nearly always at
// a waypoint 6 or 12 m up or down with no way there. Each such place had been answered with a rule of its own.
//
// This is one answer, from what the client itself collides with (the cells' physics polygons and the objects the cells
// place): a lattice of spots 0.5 m apart on every floor flat enough to stand on (any number of floors over each other),
// each with how far the nearest wall, object or drop is. Two spots next to each other are joined when the step between
// them is one the character takes (StepUp) and their cells touch. Ramps, stairs, hills, bridges and the tunnel under a
// bridge need no rules of their own: they are floor like any other. The patrol, "is the straight walk clear" and the way
// back after a fight all ask this map, so they can't disagree.
//
// World metres throughout (x east, y north, z up); the lattice is kept landblock-local. Read-only once built.

using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.Plugin.RynthAi;

internal sealed class DungeonFloorMap
{
    /// <summary>The lattice spacing.</summary>
    internal const double Spacing = 0.5;
    /// <summary>The steepest floor a character stands on (PhysicsGlobals.FloorZ).</summary>
    private const double WalkableNz = 0.664;
    /// <summary>The highest step taken walking (the human setup's 0.6 m), and the same over a diagonal of the lattice
    /// (a 48 degree slope rises 0.80 m over it).</summary>
    private const double StepUp = 0.62, StepUpDiagonal = 0.85;
    /// <summary>The body over the floor it stands on: what is in this band is in its way.</summary>
    private const double BodyLow = 0.45, BodyHigh = 1.80;
    /// <summary>A spot this near a wall isn't one to stand on (the body's radius is 0.48 m).</summary>
    internal const double BodyRadius = 0.45;
    /// <summary>The room a body needs on the way: its radius, and a hair (a wall's corner grazed stops it dead).</summary>
    private const double BodyFits = 0.50;
    /// <summary>The clearance of a spot beside a drop: the character stands there, the edge is half a step on.</summary>
    private const double EdgeClear = 0.35;
    /// <summary>Walls are measured exactly this far out; farther out, over the lattice.</summary>
    private const double WallReach = 0.8;
    internal const double MaxClear = 4.0;
    private const double WallSample = 0.2;
    private const int MaxColumns = 24_000_000;

    private readonly double _ox, _oy;        // the landblock's corner, world
    private readonly double _x0, _y0;        // column (0, 0), landblock-local
    private readonly int _nx, _ny;
    private int[] _head;                     // column -> its first spot, -1 none
    private int[] _next = new int[4096], _col = new int[4096];
    private float[] _z = new float[4096], _clear = new float[4096];
    private uint[] _cell = new uint[4096];
    private int _count;
    private readonly Dictionary<uint, HashSet<uint>> _touch = new();   // cell -> the cells it shares an opening with

    /// <summary>How many spots the map has.</summary>
    public int Count => _count;

    // ── Building ────────────────────────────────────────────────────────────

    /// <summary>
    /// The floor map of a landblock: <paramref name="cellPolys"/> the cells' collision polygons (any facing),
    /// <paramref name="objects"/> the triangles of what the cells place (three vertices each), <paramref name="openings"/>
    /// the cells that share an opening. Null when there is no floor or the dungeon is too spread out for it.
    /// </summary>
    internal static DungeonFloorMap? Build(uint landblock, IEnumerable<(uint Cell, Vector3[] Verts)> cellPolys,
                                           IEnumerable<(uint Cell, Vector3[] Triangles)>? objects,
                                           IEnumerable<(uint A, uint B)> openings)
    {
        double ox = ((landblock >> 8) & 0xFF) * 192.0, oy = (landblock & 0xFF) * 192.0;
        var polys = new List<Poly>();
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        void Add(uint cell, Vector3[] v, int from, int n)
        {
            var p = Poly.Of(cell, v, from, n, ox, oy);
            if (p == null) return;
            polys.Add(p);
            minX = Math.Min(minX, p.MinX); maxX = Math.Max(maxX, p.MaxX); minY = Math.Min(minY, p.MinY); maxY = Math.Max(maxY, p.MaxY);
        }
        foreach (var (cell, v) in cellPolys) if (v is { Length: >= 3 }) Add(cell, v, 0, v.Length);
        if (objects != null)
            foreach (var (cell, t) in objects)
                for (int i = 0; t != null && i + 2 < t.Length; i += 3) Add(cell, t, i, 3);
        if (polys.Count == 0) return null;

        // Columns halfway between the half metres: the cells' walls and seams are on whole ones.
        double x0 = Math.Floor(minX) - 1 + Spacing / 2, y0 = Math.Floor(minY) - 1 + Spacing / 2;
        long nx = (long)((maxX - x0) / Spacing) + 3, ny = (long)((maxY - y0) / Spacing) + 3;
        if (nx * ny > MaxColumns) return null;
        var m = new DungeonFloorMap(ox, oy, x0, y0, (int)nx, (int)ny);
        foreach (var (a, b) in openings) { m.TouchOf(a).Add(b); m.TouchOf(b).Add(a); }
        m.FindNear();

        foreach (var p in polys) if (p.Nz >= WalkableNz) m.AddFloor(p);
        if (m._count == 0) return null;
        for (int i = 0; i < m._count; i++) m._clear[i] = (float)MaxClear;
        m.DropCovered();
        foreach (var p in polys) if (p.Nz < WalkableNz) m.AddWall(p);
        m.SpreadClearance();
        return m;
    }

    private DungeonFloorMap(double ox, double oy, double x0, double y0, int nx, int ny)
    {
        _ox = ox; _oy = oy; _x0 = x0; _y0 = y0; _nx = nx; _ny = ny;
        _head = new int[nx * ny];
        Array.Fill(_head, -1);
    }

    private HashSet<uint> TouchOf(uint cell)
    {
        if (!_touch.TryGetValue(cell, out var s)) _touch[cell] = s = new HashSet<uint>();
        return s;
    }

    /// <summary>One collision polygon, landblock-local in doubles.</summary>
    private sealed class Poly
    {
        public uint Cell;
        public double[] X = null!, Y = null!, Z = null!;
        public double Nx, Ny, Nz, D;      // unit normal, plane n.p = D
        public double MinX, MinY, MaxX, MaxY;

        public static Poly? Of(uint cell, Vector3[] v, int from, int n, double ox, double oy)
        {
            var p = new Poly { Cell = cell, X = new double[n], Y = new double[n], Z = new double[n],
                               MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue };
            double nx = 0, ny = 0, nz = 0, cx = 0, cy = 0, cz = 0;
            for (int i = 0; i < n; i++)
            {
                double x = v[from + i].X - ox, y = v[from + i].Y - oy, z = v[from + i].Z;
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) return null;
                p.X[i] = x; p.Y[i] = y; p.Z[i] = z;
                cx += x; cy += y; cz += z;
                p.MinX = Math.Min(p.MinX, x); p.MaxX = Math.Max(p.MaxX, x); p.MinY = Math.Min(p.MinY, y); p.MaxY = Math.Max(p.MaxY, y);
            }
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                nx += (p.Y[i] - p.Y[j]) * (p.Z[i] + p.Z[j]);
                ny += (p.Z[i] - p.Z[j]) * (p.X[i] + p.X[j]);
                nz += (p.X[i] - p.X[j]) * (p.Y[i] + p.Y[j]);
            }
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-6) return null;
            p.Nx = nx / len; p.Ny = ny / len; p.Nz = nz / len;
            p.D = p.Nx * cx / n + p.Ny * cy / n + p.Nz * cz / n;
            return p;
        }

        public double HeightAt(double x, double y) => (D - Nx * x - Ny * y) / Nz;

        /// <summary>The x range of the polygon at y (it is convex); false when y is outside it.</summary>
        public bool Span(double y, out double lo, out double hi)
        {
            lo = double.MaxValue; hi = double.MinValue;
            int n = X.Length;
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                double ya = Y[i], yb = Y[j];
                if ((y < Math.Min(ya, yb)) || (y > Math.Max(ya, yb))) continue;
                if (Math.Abs(yb - ya) < 1e-9) { lo = Math.Min(lo, Math.Min(X[i], X[j])); hi = Math.Max(hi, Math.Max(X[i], X[j])); continue; }
                double x = X[i] + (X[j] - X[i]) * (y - ya) / (yb - ya);
                lo = Math.Min(lo, x); hi = Math.Max(hi, x);
            }
            return lo <= hi;
        }
    }

    private int Cx(double x) => (int)Math.Floor((x - _x0) / Spacing + 0.5);
    private int Cy(double y) => (int)Math.Floor((y - _y0) / Spacing + 0.5);
    private double Px(int col) => _x0 + (col % _nx) * Spacing;
    private double Py(int col) => _y0 + (col / _nx) * Spacing;

    private void AddFloor(Poly p)
    {
        const double eps = 2e-3;
        for (int j = Math.Max(0, Cy(p.MinY)); j <= Math.Min(_ny - 1, Cy(p.MaxY)); j++)
        {
            double y = _y0 + j * Spacing;
            if (!p.Span(y, out double lo, out double hi)) continue;
            for (int i = Math.Max(0, (int)Math.Ceiling((lo - eps - _x0) / Spacing)); i < _nx; i++)
            {
                double x = _x0 + i * Spacing;
                if (x > hi + eps) break;
                AddSpot(j * _nx + i, p.HeightAt(x, y), p.Cell);
            }
        }
    }

    private void AddSpot(int col, double z, uint cell)
    {
        for (int k = _head[col]; k >= 0; k = _next[k])
            if (_cell[k] == cell && Math.Abs(_z[k] - z) < 0.1) { if (z > _z[k]) _z[k] = (float)z; return; }
        if (_count == _z.Length)
        {
            int n = _count * 2;
            Array.Resize(ref _next, n); Array.Resize(ref _col, n); Array.Resize(ref _z, n); Array.Resize(ref _clear, n); Array.Resize(ref _cell, n);
        }
        _z[_count] = (float)z; _cell[_count] = cell; _col[_count] = col; _next[_count] = _head[col];
        _head[col] = _count++;
    }

    // Floor with more floor over it, too low to stand under (under a dais, inside a stair): nowhere to be.
    private const float Covered = -1f;

    private void DropCovered()
    {
        for (int col = 0; col < _head.Length; col++)
            for (int k = _head[col]; k >= 0; k = _next[k])
                for (int n = _head[col]; n >= 0; n = _next[n])
                    if (_z[n] - _z[k] > 0.1 && _z[n] - _z[k] < BodyHigh && Touches(_cell[k], _cell[n])) { _clear[k] = Covered; break; }
    }

    // A wall, a ceiling, a slope too steep to stand on: spots whose body band it reaches get their distance to it. Only
    // the cells it belongs to or touches: the game tests a body against the cells it is in.
    private void AddWall(Poly p)
    {
        double h = Math.Sqrt(p.Nx * p.Nx + p.Ny * p.Ny);
        if (h > 0.97)
        {
            // Upright: along its foot, with its height range there.
            double ux = -p.Ny / h, uy = p.Nx / h, sLo = double.MaxValue, sHi = double.MinValue, bx = p.X[0], by = p.Y[0];
            int n = p.X.Length;
            Span<double> s = n <= 64 ? stackalloc double[n] : new double[n];
            for (int i = 0; i < n; i++) { s[i] = (p.X[i] - bx) * ux + (p.Y[i] - by) * uy; sLo = Math.Min(sLo, s[i]); sHi = Math.Max(sHi, s[i]); }
            int steps = Math.Max(1, (int)Math.Ceiling((sHi - sLo) / WallSample));
            for (int k = 0; k <= steps; k++)
            {
                double at = sLo + (sHi - sLo) * k / steps, lo = double.MaxValue, hi = double.MinValue;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    double a = s[i], b = s[j];
                    if (at < Math.Min(a, b) - 1e-6 || at > Math.Max(a, b) + 1e-6) continue;
                    if (Math.Abs(b - a) < 1e-9) { lo = Math.Min(lo, Math.Min(p.Z[i], p.Z[j])); hi = Math.Max(hi, Math.Max(p.Z[i], p.Z[j])); continue; }
                    double z = p.Z[i] + (p.Z[j] - p.Z[i]) * (at - a) / (b - a);
                    lo = Math.Min(lo, z); hi = Math.Max(hi, z);
                }
                if (lo <= hi) Near(bx + ux * at, by + uy * at, lo, hi, p.Cell);
            }
            return;
        }
        // Leaning: the spots under (or in) it, and its edges.
        if (Math.Abs(p.Nz) > 0.05)
            for (int j = Math.Max(0, Cy(p.MinY)); j <= Math.Min(_ny - 1, Cy(p.MaxY)); j++)
            {
                double y = _y0 + j * Spacing;
                if (!p.Span(y, out double lo, out double hi)) continue;
                for (int i = Math.Max(0, (int)Math.Ceiling((lo - _x0) / Spacing)); i < _nx; i++)
                {
                    double x = _x0 + i * Spacing;
                    if (x > hi) break;
                    double z = p.HeightAt(x, y);
                    // how far on, level, the leaning face is met: the body is stopped beside it, not only under it
                    for (int k = _head[j * _nx + i]; k >= 0; k = _next[k])
                    {
                        if (!Touches(_cell[k], p.Cell)) continue;
                        double over = z - _z[k], slope = h / Math.Max(0.05, Math.Abs(p.Nz));   // rise a metre on
                        double gap = over < BodyLow ? (BodyLow - over) / slope : over > BodyHigh ? (over - BodyHigh) / slope : 0;
                        if (gap < WallReach && _clear[k] > gap) _clear[k] = (float)gap;
                    }
                }
            }
        for (int i = 0; i < p.X.Length; i++)
        {
            int j = (i + 1) % p.X.Length;
            double len = Math.Sqrt((p.X[j] - p.X[i]) * (p.X[j] - p.X[i]) + (p.Y[j] - p.Y[i]) * (p.Y[j] - p.Y[i]) + (p.Z[j] - p.Z[i]) * (p.Z[j] - p.Z[i]));
            int steps = Math.Max(1, (int)Math.Ceiling(len / WallSample));
            for (int k = 0; k <= steps; k++)
            {
                double t = (double)k / steps, z = p.Z[i] + (p.Z[j] - p.Z[i]) * t;
                Near(p.X[i] + (p.X[j] - p.X[i]) * t, p.Y[i] + (p.Y[j] - p.Y[i]) * t, z, z, p.Cell);
            }
        }
    }

    // Something solid from height lo to hi at (x, y).
    private void Near(double x, double y, double lo, double hi, uint cell)
    {
        for (int j = Math.Max(0, Cy(y - WallReach)); j <= Math.Min(_ny - 1, Cy(y + WallReach)); j++)
            for (int i = Math.Max(0, Cx(x - WallReach)); i <= Math.Min(_nx - 1, Cx(x + WallReach)); i++)
            {
                int k = _head[j * _nx + i];
                if (k < 0) continue;
                double dx = _x0 + i * Spacing - x, dy = _y0 + j * Spacing - y, d = Math.Sqrt(dx * dx + dy * dy);
                if (d >= WallReach) continue;
                for (; k >= 0; k = _next[k])
                {
                    if (d >= _clear[k] || lo >= _z[k] + BodyHigh || hi <= _z[k] + LowLip || !Touches(_cell[k], cell)) continue;
                    if (hi > _z[k] + BodyLow) { _clear[k] = (float)d; continue; }
                    // Lower than the body, no floor on its top to step onto (a root, a sharp edge): it can stop a walk and may
                    // not, so the spot stays, as one to go round where there is room.
                    if (_clear[k] > BodyRadius + 0.01 && !FloorAt(x, y, hi)) _clear[k] = (float)Math.Max(d, BodyRadius + 0.01);
                }
            }
    }

    /// <summary>Anything this low is walked over.</summary>
    private const double LowLip = 0.12;

    // Floor at height z by (x, y): the tread over a stair's riser.
    private bool FloorAt(double x, double y, double z)
    {
        for (int j = Math.Max(0, Cy(y - 0.4)); j <= Math.Min(_ny - 1, Cy(y + 0.4)); j++)
            for (int i = Math.Max(0, Cx(x - 0.4)); i <= Math.Min(_nx - 1, Cx(x + 0.4)); i++)
                for (int k = _head[j * _nx + i]; k >= 0; k = _next[k])
                    if (Math.Abs(_z[k] - z) <= 0.15) return true;
        return false;
    }

    // Cells near enough to share floor or have a wall in each other's way: joined by openings within TouchSteps of each other. A
    // hall's floor belongs to the cells under it, so from one to the next goes down, over and up again through the air above.
    private const int TouchSteps = 3;
    private readonly Dictionary<uint, HashSet<uint>> _near = new();

    private bool Touches(uint a, uint b)
    {
        if (a == b) return true;
        return _near.TryGetValue(a, out var near) && near.Contains(b);
    }

    private void FindNear()
    {
        foreach (uint c in _touch.Keys)
        {
            var near = new HashSet<uint> { c };
            var edge = new List<uint> { c };
            for (int step = 0; step < TouchSteps; step++)
            {
                var next = new List<uint>();
                foreach (uint e in edge) foreach (uint n in _touch[e]) if (near.Add(n)) next.Add(n);
                edge = next;
            }
            _near[c] = near;
        }
    }

    private static readonly int[] Di = { 1, -1, 0, 0, 1, 1, -1, -1 }, Dj = { 0, 0, 1, -1, 1, -1, 1, -1 };

    /// <summary>The spot next to <paramref name="k"/> in direction <paramref name="d"/> (0-3 straight, 4-7 diagonal) that is
    /// one step away, -1 when there is none (a wall's far side is another matter: see <see cref="Open"/>).</summary>
    private int Beside(int k, int d)
    {
        int col = _col[k], i = col % _nx + Di[d], j = col / _nx + Dj[d];
        if (i < 0 || j < 0 || i >= _nx || j >= _ny) return -1;
        double lim = d < 4 ? StepUp : StepUpDiagonal, best = double.MaxValue;
        int at = -1;
        for (int n = _head[j * _nx + i]; n >= 0; n = _next[n])
        {
            double dz = Math.Abs(_z[n] - _z[k]);
            if (dz > lim || _clear[n] < 0 || !Touches(_cell[k], _cell[n])) continue;
            if (_cell[n] != _cell[k]) dz += 0.05;   // two cells' floors at one height: each goes on in its own
            if (dz < best) { best = dz; at = n; }
        }
        return at;
    }

    private bool Open(int k) => _clear[k] >= BodyRadius || _clear[k] == (float)EdgeClear;

    // From the walls (exact up to WallReach) and the drops outwards over the lattice.
    private void SpreadClearance()
    {
        var queue = new PriorityQueue<int, float>();
        for (int k = 0; k < _count; k++)
        {
            if (_clear[k] < 0) continue;
            if (_clear[k] >= WallReach)
            {
                _clear[k] = (float)MaxClear;
                for (int d = 0; d < 4; d++)
                    if (Beside(k, d) < 0) { _clear[k] = (float)EdgeClear; break; }
            }
            if (_clear[k] < MaxClear) queue.Enqueue(k, _clear[k]);
        }
        while (queue.TryDequeue(out int k, out float c))
        {
            if (c > _clear[k]) continue;
            for (int d = 0; d < 8; d++)
            {
                int n = Beside(k, d);
                if (n < 0) continue;
                float nc = c + (float)(d < 4 ? Spacing : Spacing * 1.41421356);
                if (nc >= _clear[n]) continue;
                _clear[n] = nc;
                queue.Enqueue(n, nc);
            }
        }
    }

    // ── What a walk must keep out of ────────────────────────────────────────

    /// <summary>What a walk keeps out of besides walls: cells (lava, acid), circles (portals, spots it got stuck at), openings
    /// closed for now (a locked door, something in the way that isn't on the map).</summary>
    internal sealed class Avoid
    {
        public IReadOnlySet<uint>? Cells;
        public List<(double X, double Y, double Z, double R)> Circles = new();   // world
        public HashSet<ulong>? Openings;                                         // EdgeKey of the two cells
        public const double LevelBand = 3.0;
    }

    internal static ulong PairKey(uint a, uint b) => a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;

    private bool Kept(Avoid? v, int k)
    {
        if (v == null) return false;
        if (v.Cells != null && v.Cells.Contains(_cell[k])) return true;
        if (v.Circles.Count == 0) return false;
        double x = Px(_col[k]) + _ox, y = Py(_col[k]) + _oy;
        foreach (var c in v.Circles)
            if (Math.Abs(_z[k] - c.Z) <= Avoid.LevelBand && (x - c.X) * (x - c.X) + (y - c.Y) * (y - c.Y) < c.R * c.R) return true;
        return false;
    }

    private bool Passes(Avoid? v, int a, int b)
        => v?.Openings == null || _cell[a] == _cell[b] || !v.Openings.Contains(PairKey(_cell[a], _cell[b]));

    // ── Asking it ───────────────────────────────────────────────────────────

    internal uint CellOf(int spot) => _cell[spot];
    internal double ClearOf(int spot) => _clear[spot];
    internal (double X, double Y, double Z) At(int spot) => (Px(_col[spot]) + _ox, Py(_col[spot]) + _oy, _z[spot]);

    /// <summary>The spot a character at (x, y, z) stands on: the nearest one it fits on within <paramref name="reach"/>, its
    /// own level first; -1 when there is none.</summary>
    internal int Stand(double x, double y, double z, double reach = 2.0, double band = 1.5)
    {
        double lx = x - _ox, ly = y - _oy, best = double.MaxValue;
        int at = -1;
        for (int j = Math.Max(0, Cy(ly - reach)); j <= Math.Min(_ny - 1, Cy(ly + reach)); j++)
            for (int i = Math.Max(0, Cx(lx - reach)); i <= Math.Min(_nx - 1, Cx(lx + reach)); i++)
                for (int k = _head[j * _nx + i]; k >= 0; k = _next[k])
                {
                    double dz = Math.Abs(_z[k] - z);
                    if (dz > band || !Open(k)) continue;
                    double dx = _x0 + i * Spacing - lx, dy = _y0 + j * Spacing - ly, d = Math.Sqrt(dx * dx + dy * dy) + dz;
                    if (d < best) { best = d; at = k; }
                }
        return at;
    }

    /// <summary>Every spot a character can walk to from <paramref name="start"/>.</summary>
    internal bool[] Reach(int start, Avoid? avoid = null)
    {
        var seen = new bool[_count];
        if (start < 0) return seen;
        var stack = new Stack<int>();
        seen[start] = true; stack.Push(start);
        while (stack.Count > 0)
        {
            int k = stack.Pop();
            for (int d = 0; d < 8; d++)
            {
                int n = Walk(k, d);
                if (n < 0 || seen[n] || Kept(avoid, n) || !Passes(avoid, k, n)) continue;
                seen[n] = true; stack.Push(n);
            }
        }
        return seen;
    }

    // One step of a walk: the spot beside k, when a body gets there and back (a diagonal only between two open sides). A step
    // that only goes one way (off something onto what is under it) is no part of a walk: the lap has to come back.
    private int Walk(int k, int d)
    {
        int n = Half(k, d);
        return n >= 0 && Half(n, Back[d]) == k ? n : -1;
    }

    private static readonly int[] Back = { 1, 0, 3, 2, 7, 6, 5, 4 };

    private int Half(int k, int d)
    {
        int n = Beside(k, d);
        if (n < 0 || !Open(n)) return -1;
        if (d < 4) return n;
        int a = Beside(k, Di[d] > 0 ? 0 : 1), b = Beside(k, Dj[d] > 0 ? 2 : 3);
        return a >= 0 && b >= 0 && Open(a) && Open(b) ? n : -1;
    }

    /// <summary>One cell's part of the floor walked to: its best spot to stand (the clearest, then the middle), its size in spots.</summary>
    internal readonly record struct CellFloor(int Spot, int Size);

    /// <summary>The cells with floor in <paramref name="reached"/>, and which of them join: the walk from one to the next
    /// stays on the floor. What the cells' own openings only suggest.</summary>
    internal (Dictionary<uint, CellFloor> Cells, Dictionary<uint, HashSet<uint>> Joins) CellsOf(bool[] reached, Avoid? avoid = null)
    {
        var sum = new Dictionary<uint, (double X, double Y, int N)>();
        var joins = new Dictionary<uint, HashSet<uint>>();
        for (int k = 0; k < _count; k++)
        {
            if (!reached[k]) continue;
            uint c = _cell[k];
            sum.TryGetValue(c, out var s);
            sum[c] = (s.X + Px(_col[k]), s.Y + Py(_col[k]), s.N + 1);
            for (int d = 0; d < 8; d++)   // as Reach walks: some cells are only entered at a slant
            {
                int n = Walk(k, d);
                if (n < 0 || !reached[n] || _cell[n] == c || !Passes(avoid, k, n)) continue;
                if (!joins.TryGetValue(c, out var set)) joins[c] = set = new HashSet<uint>();
                set.Add(_cell[n]);
            }
        }
        var best = new Dictionary<uint, (int K, double Score)>();
        for (int k = 0; k < _count; k++)
        {
            if (!reached[k]) continue;
            uint c = _cell[k];
            var s = sum[c];
            double dx = Px(_col[k]) - s.X / s.N, dy = Py(_col[k]) - s.Y / s.N;
            double score = Math.Min(_clear[k], 2.5) * 2 - Math.Sqrt(dx * dx + dy * dy);
            if (!best.TryGetValue(c, out var b) || score > b.Score) best[c] = (k, score);
        }
        var cells = new Dictionary<uint, CellFloor>(best.Count);
        foreach (var (c, b) in best) cells[c] = new CellFloor(b.K, sum[c].N);
        return (cells, joins);
    }

    /// <summary>
    /// The straight walk from (x0, y0, z0) to (x1, y1): followed over the floor spot by spot, every step one the character
    /// takes, <paramref name="clear"/> from walls and drops all the way (the first and last half metre only where a body
    /// fits). False when it leaves the floor or meets something. <paramref name="endZ"/>: the floor it ends on, which is how
    /// a point on a bridge overhead or in a tunnel underneath is told from one walked to.
    /// </summary>
    internal bool StraightWalk(double x0, double y0, double z0, double x1, double y1, double clear, out double endZ, Avoid? avoid = null)
    {
        endZ = z0;
        double dx = x1 - x0, dy = y1 - y0, len = Math.Sqrt(dx * dx + dy * dy);
        int at = SpotAt(x0, y0, z0, 1.5);
        if (at < 0) return false;
        endZ = _z[at];
        int steps = Math.Max(1, (int)Math.Ceiling(len / (Spacing / 2)));
        double before = RoomAt(x0, y0, z0);
        for (int s = 1; s <= steps; s++)
        {
            double t = (double)s / steps, along = len * t;
            int n = SpotAt(x0 + dx * t, y0 + dy * t, _z[at], StepUpDiagonal);
            if (n < 0 || Kept(avoid, n)) return false;
            if (n != at && (!Touches(_cell[at], _cell[n]) || !Passes(avoid, at, n))) return false;
            bool end = along < 0.5 || len - along < 0.5;
            if (end ? !Open(n) && !(s < 3 && _clear[n] >= _clear[at]) : _clear[n] < clear || !Open(n)) return false;   // a body fits all the way, not only the room asked for
            // Between the spots too: a wall's corner standing out between two of them. From beside one it may be walked away.
            double room = RoomAt(x0 + dx * t, y0 + dy * t, _z[n]);
            if (room < BodyFits && _clear[n] != (float)EdgeClear && !(along < 0.5 && room > before)) return false;
            before = room;
            at = n;
        }
        endZ = _z[at];
        return true;
    }

    /// <summary>
    /// Where a character too near a wall for the straight walk to (x1, y1) steps to first: walked straight to from (x, y, z), the walk on
    /// from it clear, with room to miss it by half a metre where there is such a spot, the shortest way round. -1: none within 2 m.
    /// </summary>
    internal int StepAside(double x, double y, double z, double x1, double y1, Avoid? avoid = null)
    {
        const double reach = 2.0, roomy = 0.95;
        int best = -1; double least = double.MaxValue;
        for (int j = Cy(y - _oy - reach); j <= Cy(y - _oy + reach); j++)
            for (int i = Cx(x - _ox - reach); i <= Cx(x - _ox + reach); i++)
            {
                double sx = _x0 + i * Spacing + _ox, sy = _y0 + j * Spacing + _oy;
                int k = SpotAt(sx, sy, z, 1.0);
                if (k < 0 || !Open(k)) continue;
                double a = Math.Sqrt((sx - x) * (sx - x) + (sy - y) * (sy - y));
                double cost = a + Math.Sqrt((x1 - sx) * (x1 - sx) + (y1 - sy) * (y1 - sy)) + 3.0 * Math.Max(0.0, roomy - _clear[k]);
                if (a > reach || cost >= least) continue;
                if (!StraightWalk(x, y, z, sx, sy, 0.0, out _, avoid) || !StraightWalk(sx, sy, _z[k], x1, y1, 0.0, out _, avoid)) continue;
                least = cost; best = k;
            }
        return best;
    }

    // The room at (x, y) itself, from the four spots round it (a spot in a wall has none).
    private double RoomAt(double x, double y, double z)
    {
        double fx = (x - _ox - _x0) / Spacing, fy = (y - _oy - _y0) / Spacing;
        int i = (int)Math.Floor(fx), j = (int)Math.Floor(fy);
        fx -= i; fy -= j;
        double Room(int di, int dj)
        {
            int k = SpotAt(_x0 + (i + di) * Spacing + _ox, _y0 + (j + dj) * Spacing + _oy, z, StepUpDiagonal);
            return k < 0 ? 0.0 : _clear[k];
        }
        return (Room(0, 0) * (1 - fx) + Room(1, 0) * fx) * (1 - fy) + (Room(0, 1) * (1 - fx) + Room(1, 1) * fx) * fy;
    }

    /// <summary>The spot of (x, y)'s column nearest in height to z, stood on or not (looking at the map offline); -1 none.</summary>
    internal int SpotNear(double x, double y, double z) => SpotAt(x, y, z, double.MaxValue);

    // The spot under (x, y): its column's, nearest in height to z.
    private int SpotAt(double x, double y, double z, double band)
    {
        int i = Cx(x - _ox), j = Cy(y - _oy);
        if (i < 0 || j < 0 || i >= _nx || j >= _ny) return -1;
        double best = band; int at = -1;
        for (int k = _head[j * _nx + i]; k >= 0; k = _next[k])
        {
            double dz = Math.Abs(_z[k] - z);
            if (dz <= best && _clear[k] >= 0) { best = dz; at = k; }
        }
        return at;
    }

    // A search's own numbers for every spot, kept between searches (a lap is some hundred of them).
    private sealed class Search
    {
        public float[] G = Array.Empty<float>();
        public int[] From = Array.Empty<int>(), Round = Array.Empty<int>();
        public int Now;
    }
    [ThreadStatic] private static Search? _search;

    /// <summary>
    /// The walk from spot <paramref name="from"/> to spot <paramref name="to"/>, spot by spot: the shortest, but keeping
    /// <paramref name="want"/> metres from walls and drops where there is room (nearer costs more, so a corridor is walked
    /// down its middle and a corner is taken wide). Null when there is none.
    /// </summary>
    internal List<int>? Path(int from, int to, double want, Avoid? avoid = null)
    {
        if (from < 0 || to < 0) return null;
        var s = _search ??= new Search();
        if (s.G.Length < _count) { s.G = new float[_count]; s.From = new int[_count]; s.Round = new int[_count]; s.Now = 0; }
        int now = ++s.Now;
        double tx = Px(_col[to]), ty = Py(_col[to]);
        float H(int k) { double dx = Px(_col[k]) - tx, dy = Py(_col[k]) - ty; return (float)Math.Sqrt(dx * dx + dy * dy); }
        var open = new PriorityQueue<int, float>();
        s.G[from] = 0; s.From[from] = -1; s.Round[from] = now;
        open.Enqueue(from, H(from));
        while (open.TryDequeue(out int k, out float f))
        {
            if (k == to)
            {
                var path = new List<int>();
                for (int at = to; at >= 0; at = s.From[at]) path.Add(at);
                path.Reverse();
                return path;
            }
            if (f > s.G[k] + H(k) + 1e-3f) continue;
            for (int d = 0; d < 8; d++)
            {
                int n = Walk(k, d);
                if (n < 0 || (n != to && Kept(avoid, n)) || !Passes(avoid, k, n)) continue;
                double step = d < 4 ? Spacing : Spacing * 1.41421356, short_ = Math.Max(0, want - _clear[n]) / Math.Max(want, 0.1);
                float g = s.G[k] + (float)(step * (1 + 4 * short_) + Math.Abs(_z[n] - _z[k]) * 0.25);
                if (s.Round[n] == now && g >= s.G[n]) continue;
                s.Round[n] = now; s.G[n] = g; s.From[n] = k;
                open.Enqueue(n, g + H(n));
            }
        }
        return null;
    }

    /// <summary>
    /// <paramref name="path"/> pulled straight: the fewest spots whose straight walks stay on the floor and keep
    /// <paramref name="want"/> from walls and drops, or as much as the path itself had there. First and last included.
    /// </summary>
    internal List<int> Pull(List<int> path, double want, Avoid? avoid = null)
    {
        var kept = new List<int> { path[0] };
        int at = 0;
        while (at < path.Count - 1)
        {
            int best = at + 1;
            double least = want;
            // As far on as the walk stays straight; a little past a miss too (a corner's spots come and go with the lattice).
            int misses = 0;
            for (int j = at + 1; j < path.Count && misses < 24; j++)
            {
                least = Math.Min(least, Math.Max(BodyRadius, _clear[path[j]]));
                var a = At(path[at]); var b = At(path[j]);
                bool ok = StraightWalk(a.X, a.Y, a.Z, b.X, b.Y, Math.Min(want, least) - 0.1 < BodyRadius ? EdgeClear : Math.Min(want, least) - 0.1, out double z, avoid)
                          && Math.Abs(z - b.Z) < 0.1;
                if (ok) { best = j; misses = 0; } else misses++;
            }
            kept.Add(path[best]);
            at = best;
        }
        return kept;
    }
}
