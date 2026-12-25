using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Media;

namespace RynthNav.RouteEditor;

// Telling a dungeon's floors apart (only when it has more than one):
//   every level has its own colour (floor and walls), and casts a shadow on the ones under it;
//   ramps and stairs blend from one level's colour to the next, with a line at every metre of height;
//   route points and legs carry the colour of the height they're at;
//   a legend on the map names the levels: click one to look at it alone (the ones below stay as a
//   faint fill, the ones above as a dashed outline).
internal sealed partial class MapView
{
    /// <summary>(floor, wall) colours, from the top level down; round again after eight.</summary>
    private static readonly (Color Floor, Color Line)[] LevelColors =
    {
        (Color.Parse("#27528A"), Color.Parse("#A8CCFF")),   // blue
        (Color.Parse("#7E3658"), Color.Parse("#FFB0D2")),   // rose
        (Color.Parse("#2A6A3C"), Color.Parse("#A4EDB4")),   // green
        (Color.Parse("#544092"), Color.Parse("#CDB9FF")),   // violet
        (Color.Parse("#14707C"), Color.Parse("#98EDF5")),   // cyan
        (Color.Parse("#7A5230"), Color.Parse("#F4C79C")),   // brown
        (Color.Parse("#4C5868"), Color.Parse("#E0E8F0")),   // slate
        (Color.Parse("#626A24"), Color.Parse("#E2EC94")),   // olive
    };

    private const int Blends = 8;   // colour steps up a ramp between two levels

    private static (Color Floor, Color Line) LevelColor(Scene s, int level) => LevelColors[(s.Levels.Count - 1 - level) % LevelColors.Length];

    /// <summary>A height as a place between levels: the level at or under it, and how far to the next (0..1, in steps).</summary>
    private static (int Level, int Step) Between(Scene s, float z)
    {
        int a = 0;
        while (a + 1 < s.Levels.Count && s.Levels[a + 1].Z <= z + 0.05f) a++;
        if (a + 1 >= s.Levels.Count) return (a, 0);
        float t = Math.Clamp((z - s.Levels[a].Z) / Math.Max(s.Levels[a + 1].Z - s.Levels[a].Z, 0.1f), 0f, 1f);
        return (a, (int)MathF.Round(t * Blends));
    }

    private static (Color Floor, Color Line) ColorAt(Scene s, float z)
    {
        var (a, step) = Between(s, z);
        var c = LevelColor(s, a);
        if (step == 0) return c;
        var d = LevelColor(s, a + 1);
        float t = step / (float)Blends;
        return (Mix(c.Floor, d.Floor, t), Mix(c.Line, d.Line, t));
    }

    private static Color Mix(Color a, Color b, float t)
        => Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private static IBrush Fill(Color c, byte alpha = 255) => new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));

    private sealed class LevelArt
    {
        public IBrush Floor = null!, Solid = null!, Wall = null!, FaintFloor = null!, FaintWall = null!, AboveWall = null!;
        public StreamGeometry? Shadow;
        /// <summary>This level's ramps by colour, and the height lines across them.</summary>
        public List<(IBrush Fill, IBrush Faint, StreamGeometry Shape)> Ramps = new();
        public StreamGeometry? Steps;
        /// <summary>Ramps from lower levels climbing up to this one: shown with it.</summary>
        public List<(IBrush Fill, IBrush Faint, StreamGeometry Shape)> Links = new();
        public StreamGeometry? LinkSteps;
    }

    private LevelArt[] _art = Array.Empty<LevelArt>();

    private static readonly IBrush ShadowB = new SolidColorBrush(Color.Parse("#90000000"));
    private static readonly IBrush StepB = new SolidColorBrush(Color.Parse("#60FFFFFF"));
    private static readonly IBrush LevelMeshEdgeB = new SolidColorBrush(Color.Parse("#7078F0A0"));
    private static readonly IBrush LegendBg = new SolidColorBrush(Color.Parse("#E6080C10"));
    private static readonly IBrush LegendPickB = new SolidColorBrush(Color.Parse("#30FFFFFF"));

    private void BuildLevelArt()
    {
        var s = Scene;
        if (s is not { Kind: SceneKind.Dungeon }) { _art = Array.Empty<LevelArt>(); return; }
        _art = new LevelArt[s.Levels.Count];
        for (int lv = 0; lv < _art.Length; lv++)
        {
            int l = lv;
            var c = LevelColor(s, l);
            var own = s.Floors.Where(f => f.Level == l).ToList();
            var links = s.Floors.Where(f => f.Level != l && s.ReachesLevel(f, l)).ToList();
            _art[l] = new LevelArt
            {
                Floor = Fill(c.Floor, 0xE8), Solid = Fill(c.Floor), Wall = Fill(c.Line),
                FaintFloor = Fill(c.Floor, 0x50), FaintWall = Fill(c.Line, 0x38), AboveWall = Fill(c.Line, 0x78),
                Shadow = s.HasLevels && l > 0 ? Polys(own.Select(f => f.P), true) : null,
                Ramps = RampTints(s, own.Where(f => f.Sloped)),
                Steps = HeightLines(own.Where(f => f.Sloped)),
                Links = RampTints(s, links),
                LinkSteps = HeightLines(links),
            };
        }
    }

    private static List<(IBrush, IBrush, StreamGeometry)> RampTints(Scene s, IEnumerable<FloorPoly> ramps)
    {
        var list = new List<(IBrush, IBrush, StreamGeometry)>();
        if (!s.HasLevels) return list;
        foreach (var g in ramps.GroupBy(f => Between(s, (f.MinZ + f.MaxZ) / 2f)).OrderBy(g => g.Key))
        {
            var c = ColorAt(s, (g.First().MinZ + g.First().MaxZ) / 2f);
            if (Polys(g.Select(f => f.P), true) is { } shape) list.Add((Fill(c.Floor, 0xE8), Fill(c.Floor, 0x50), shape));
        }
        return list;
    }

    /// <summary>Contour lines: where each whole metre of height crosses a sloped floor (they read as stairs).</summary>
    private static StreamGeometry? HeightLines(IEnumerable<FloorPoly> ramps)
    {
        var lines = new List<Vector3[]>();
        var cut = new List<Vector3>(4);
        foreach (var f in ramps)
            for (float z = MathF.Floor(f.MinZ + 0.05f) + 1f; z < f.MaxZ - 0.05f; z += 1f)
            {
                cut.Clear();
                for (int i = 0; i < f.P.Length; i++)
                {
                    Vector3 a = f.P[i], b = f.P[(i + 1) % f.P.Length];
                    if (a.Z < z != b.Z < z) cut.Add(Vector3.Lerp(a, b, (z - a.Z) / (b.Z - a.Z)));
                }
                if (cut.Count == 2) lines.Add(new[] { cut[0], cut[1] });
            }
        return Polys(lines, false);
    }

    /// <summary>A dungeon of several levels, in scene coordinates (the caller has the transform pushed).</summary>
    private void DrawLevels(DrawingContext ctx, Scene s, double px)
    {
        int n = Math.Min(s.Levels.Count, _art.Length);
        if (Spread)
        {
            Layout();
            for (int l = 0; l < n; l++)
                using (ctx.PushTransform(Matrix.CreateTranslation(_panels[l].Offset.X, _panels[l].Offset.Y)))
                {
                    DrawLinks(ctx, l, px);
                    DrawFullLevel(ctx, l, px, true);
                }
            return;
        }
        if (ActiveLevel < 0)
        {
            // Bottom up, each level over the ones below it, with its shadow on them (down and right on screen).
            for (int l = 0; l < n; l++)
            {
                if (_art[l].Shadow != null)
                    using (ctx.PushTransform(Matrix.CreateTranslation(5 * px, -5 * px)))
                        ctx.DrawGeometry(ShadowB, null, _art[l].Shadow!);
                DrawFullLevel(ctx, l, px);
            }
            return;
        }
        // Every other floor goes underneath, so nothing is drawn across the one being looked at.
        for (int l = 0; l < ActiveLevel; l++)
        {
            if (_floors[l] != null) ctx.DrawGeometry(_art[l].FaintFloor, null, _floors[l]!);
            foreach (var r in _art[l].Ramps) ctx.DrawGeometry(r.Faint, null, r.Shape);
            if (_walls[l] != null) ctx.DrawGeometry(null, new Pen(_art[l].FaintWall, px), _walls[l]!);
        }
        for (int l = ActiveLevel + 1; l < n; l++)
            if (_walls[l] != null) ctx.DrawGeometry(null, new Pen(_art[l].AboveWall, px, new DashStyle(new double[] { 5, 4 }, 0)), _walls[l]!);
        DrawLinks(ctx, ActiveLevel, px);
        DrawFullLevel(ctx, ActiveLevel, px, true);
    }

    private void DrawLinks(DrawingContext ctx, int l, double px)
    {
        foreach (var r in _art[l].Links) ctx.DrawGeometry(r.Fill, null, r.Shape);
        if (_art[l].LinkSteps != null) ctx.DrawGeometry(null, new Pen(StepB, px), _art[l].LinkSteps!);
    }

    private void DrawFullLevel(DrawingContext ctx, int l, double px, bool solid = false)
    {
        var a = _art[l];
        if (_floors[l] != null) ctx.DrawGeometry(solid ? a.Solid : a.Floor, null, _floors[l]!);
        foreach (var r in a.Ramps) ctx.DrawGeometry(r.Fill, null, r.Shape);
        if (a.Steps != null) ctx.DrawGeometry(null, new Pen(StepB, px), a.Steps);
        // The navmesh as edges only: its green fill would wash the level colours together.
        if (ShowMesh && _meshEdges[l] != null) ctx.DrawGeometry(null, new Pen(LevelMeshEdgeB, px), _meshEdges[l]!);
        if (ShowObjects && _objects[l] != null) ctx.DrawGeometry(ObjB, new Pen(MutedB, px * 0.7), _objects[l]!);
        if (_walls[l] != null) ctx.DrawGeometry(null, new Pen(a.Wall, px * 1.8, lineCap: PenLineCap.Round), _walls[l]!);
        if (_exits[l] != null) ctx.DrawGeometry(null, new Pen(ExitB, px * 3.5, lineCap: PenLineCap.Round), _exits[l]!);
    }

    // ── Legend ───────────────────────────────────────────────────────────

    private const double LegendLeft = 10, LegendTop = 10, LegendWidth = 172;

    private bool LegendShown => Scene is { HasLevels: true };

    /// <summary>Row 0 is "All levels", then the levels from the top.</summary>
    private double LegendRowHeight => Math.Clamp((Bounds.Height - 110) / (Scene!.Levels.Count + 2), 12, 21);

    private Rect LegendRow(int row) => new(LegendLeft + 4, LegendTop + 4 + row * LegendRowHeight, LegendWidth - 8, LegendRowHeight);

    private Rect LegendBox => new(LegendLeft, LegendTop, LegendWidth,
        (Scene!.Levels.Count + 2) * LegendRowHeight + 8 + (ActiveLevel >= 0 ? 32 : 0));

    /// <summary>Where a legend row is (-1 = "All levels"): for the UI tests.</summary>
    internal Point LegendPoint(int level) => LegendRow(level < 0 ? 0 : Scene!.Levels.Count - level).Center;

    private int SpreadRowIndex => Scene!.Levels.Count + 1;

    /// <summary>Where the legend's "Spread floors" row is: for the UI tests.</summary>
    internal Point SpreadPoint => LegendRow(SpreadRowIndex).Center;

    /// <summary>The level whose legend row is under <paramref name="p"/> (-1 = all), <see cref="SpreadHit"/> = the spread row,
    /// -2 = the legend's other parts, null = not the legend.</summary>
    private int? HitLegend(Point p)
    {
        if (!LegendShown || !LegendBox.Contains(p)) return null;
        if (LegendRow(SpreadRowIndex).Contains(p)) return SpreadHit;
        for (int row = 0; row <= Scene!.Levels.Count; row++)
            if (LegendRow(row).Contains(p)) return row == 0 ? -1 : Scene.Levels.Count - row;
        return -2;
    }

    private void PickLevel(int level)
    {
        SetLevel(level == ActiveLevel ? -1 : level);
        LevelPicked?.Invoke();
    }

    private void DrawLegend(DrawingContext ctx, Scene s)
    {
        if (!LegendShown) return;
        var box = LegendBox;
        ctx.DrawRectangle(LegendBg, new Pen(GridMajorB, 1), box, 4, 4);
        double h = LegendRowHeight, size = Math.Min(11.5, h - 3);
        var counts = new int[s.Levels.Count];
        for (int i = 0; i < Route.Points.Count; i++) counts[s.LevelOf(Local(i).Z + 0.3f)]++;
        for (int row = 0; row <= s.Levels.Count; row++)
        {
            var r = LegendRow(row);
            int l = row == 0 ? -1 : s.Levels.Count - row;
            bool picked = l == ActiveLevel && !Spread;
            if (picked) ctx.DrawRectangle(LegendPickB, null, r, 3, 3);
            double ty = r.Y + (h - size * 1.35) / 2;
            if (l < 0) { DrawText(ctx, "All levels", new Point(r.X + 6, ty), size, picked ? TextB : MutedB, picked ? FontWeight.SemiBold : FontWeight.Normal); continue; }
            var c = LevelColor(s, l);
            ctx.DrawRectangle(Fill(c.Floor), new Pen(Fill(c.Line), 1.5), new Rect(r.X + 6, r.Y + 2.5, 18, h - 5), 2, 2);
            var text = picked || ActiveLevel < 0 ? TextB : MutedB;
            float z = MathF.Round(s.Levels[l].Z, 1) + 0f;
            DrawText(ctx, $"Level {s.Levels.Count - l}", new Point(r.X + 30, ty), size, text, picked ? FontWeight.SemiBold : FontWeight.Normal);
            DrawText(ctx, z.ToString("0.#", CultureInfo.InvariantCulture) + " m", new Point(r.X + 88, ty), size, MutedB);
            if (counts[l] > 0) DrawText(ctx, $"● {counts[l]}", new Point(r.X + 130, ty), size, LegB);
        }
        var sr = LegendRow(SpreadRowIndex);
        if (Spread) ctx.DrawRectangle(LegendPickB, null, sr, 3, 3);
        ctx.DrawLine(new Pen(GridMajorB, 1), new Point(sr.X, sr.Y), new Point(sr.Right, sr.Y));
        DrawText(ctx, (Spread ? "☑" : "☐") + " Spread floors  (X)", new Point(sr.X + 6, sr.Y + (h - size * 1.35) / 2), size, TextB);
        if (ActiveLevel >= 0)
        {
            double y = sr.Bottom + 3;
            DrawText(ctx, "faint fill = floors below", new Point(box.X + 10, y), 10.5, MutedB);
            DrawText(ctx, "dashed line = floors above", new Point(box.X + 10, y + 14), 10.5, MutedB);
        }
    }
}
