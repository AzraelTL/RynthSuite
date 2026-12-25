using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using RynthCore.Plugin.RynthAi.LegacyUi;
using Point = Avalonia.Point;

namespace RynthNav.RouteEditor;

internal enum EditTool { Draw, Select }

/// <summary>
/// The map: the scene's floor plan seen from above (north up) and the route on it.
///   left click        add a point after the selected one (Draw), or select / drag a point
///   Ctrl + click      insert a point on the leg under the cursor
///   right click       menu (delete, change type, add a portal / NPC step at a marker...)
///   right / middle drag, or Space + drag: pan;  wheel: zoom at the cursor
/// </summary>
internal sealed partial class MapView : Control
{
    public Scene? Scene { get; private set; }
    public RouteDoc Route { get; set; } = new();
    public RouteIssues? Issues { get; set; }
    public int ActiveLevel { get; private set; } = -1;
    public int Selected { get; private set; } = -1;
    public EditTool Tool { get; set; } = EditTool.Draw;
    public bool AutoPath { get; set; }
    public bool ShowMesh { get; set; } = true;
    public bool ShowObjects { get; set; } = true;
    public bool ShowMarkers { get; set; } = true;
    public bool ShowGrid { get; set; } = true;
    public bool ShowDomes { get; set; }
    public bool ShowLabels { get; set; } = true;
    public bool SpaceDown { get; set; }

    public event Action? SelectionChanged;
    /// <summary>A level was picked on the map's legend.</summary>
    public event Action? LevelPicked;
    public event Action<string>? HoverText;
    public event Action<string>? Message;
    /// <summary>Right-click "Patrol from here" (dungeons).</summary>
    public event Action<Vector3>? PatrolFrom;
    /// <summary>Right-click "Pause..." / "Chat command...": the window asks for the value.</summary>
    public event Action<NavPointType>? StepWanted;
    /// <summary>The window asks the user for a value (chat text...): title, initial, callback.</summary>
    public Func<string, string, Task<string?>>? AskText { get; set; }

    // View: the scene point at the middle of the control, and pixels per metre.
    private double _cx = 96, _cy = 96, _scale = 3;
    private const double MinScale = 0.15, MaxScale = 80;

    // Geometry built once per scene, in scene metres, per level.
    private WriteableBitmap? _terrain;
    private StreamGeometry?[] _floors = Array.Empty<StreamGeometry?>(), _ramps = Array.Empty<StreamGeometry?>(),
        _walls = Array.Empty<StreamGeometry?>(), _objects = Array.Empty<StreamGeometry?>(), _mesh = Array.Empty<StreamGeometry?>(),
        _meshEdges = Array.Empty<StreamGeometry?>(), _doors = Array.Empty<StreamGeometry?>(), _exits = Array.Empty<StreamGeometry?>();

    // Interaction.
    private Point _press, _last;
    private bool _panning, _rightPress, _moved;
    private int _drag = -1;
    private bool _dragLive;
    private int _hover = -1;
    private List<Vector3>? _ghost;      // the leg (or auto-path) a click would add
    private bool _ghostBlocked;
    private static readonly Cursor NoCursor = new(StandardCursorType.No);
    private Vector3 _ghostFor;

    public MapView()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    // ── Scene ────────────────────────────────────────────────────────────

    public void SetScene(Scene? s)
    {
        Scene = s;
        ActiveLevel = -1;
        Selected = -1;
        _hover = -1;
        _ghost = null;
        _hoverAccess = null;
        _badges.Clear();
        if (Spread && s is not { HasLevels: true }) { Spread = false; SpreadChanged?.Invoke(); }
        BuildGeometry();
        Fit();
        SelectionChanged?.Invoke();
    }

    public void SetLevel(int level)
    {
        ActiveLevel = Scene != null && level >= 0 && level < Scene.Levels.Count ? level : -1;
        if (ActiveLevel >= 0 && Spread) { Spread = false; Fit(); SpreadChanged?.Invoke(); }   // one floor, or all spread out
        InvalidateVisual();
    }

    public void Select(int i)
    {
        Selected = i >= 0 && i < Route.Points.Count ? i : -1;
        // Follow the selected point to its level (a point on a ramp up to this one is already shown).
        if (Selected >= 0 && Scene is { HasLevels: true } && ActiveLevel >= 0 && !Scene.OnLevel(Local(Selected), ActiveLevel))
            ActiveLevel = Scene.LevelOf(Local(Selected).Z + 0.3f);
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void CenterOn(int i)
    {
        if (i < 0 || i >= Route.Points.Count) return;
        var p = Local(i);
        var o = OffsetAt(p.Z);
        _cx = p.X + o.X; _cy = p.Y + o.Y;
        InvalidateVisual();
    }

    public void Fit()
    {
        if (Scene == null) { InvalidateVisual(); return; }
        if (Spread) { _panels = Array.Empty<Panel>(); var r = Layout(); FitRect(r.X0, r.Y0, r.X1, r.Y1); return; }
        FitRect(Scene.MinX, Scene.MinY, Scene.MaxX, Scene.MaxY);
    }

    public void FitRoute()
    {
        if (Scene == null || Route.Points.Count == 0) { Fit(); return; }
        var pts = Route.Points.Select(p => NavMath.Local(Scene.Landblock, p))
            .Select(v => { var o = OffsetAt(v.Z); return new Vector3(v.X + o.X, v.Y + o.Y, v.Z); }).ToList();
        FitRect(pts.Min(p => p.X) - 15, pts.Min(p => p.Y) - 15, pts.Max(p => p.X) + 15, pts.Max(p => p.Y) + 15);
    }

    private void FitRect(float x0, float y0, float x1, float y1)
    {
        double inset = LegendShown ? LegendLeft + LegendWidth : 0;   // the map fits beside the legend
        double w = Math.Max(Bounds.Width, 400) - inset, h = Math.Max(Bounds.Height, 300);
        _scale = Math.Clamp(Math.Min(w / Math.Max(x1 - x0, 1) , h / Math.Max(y1 - y0, 1)) * 0.92, MinScale, MaxScale);
        _cx = (x0 + x1) / 2.0 - inset / 2 / _scale; _cy = (y0 + y1) / 2.0;
        InvalidateVisual();
    }

    private void BuildGeometry()
    {
        _terrain?.Dispose();
        _terrain = null;
        var s = Scene;
        int n = s?.Levels.Count ?? 0;
        _floors = new StreamGeometry?[n]; _ramps = new StreamGeometry?[n]; _walls = new StreamGeometry?[n];
        _objects = new StreamGeometry?[n]; _mesh = new StreamGeometry?[n]; _meshEdges = new StreamGeometry?[n]; _doors = new StreamGeometry?[n]; _exits = new StreamGeometry?[n];
        if (s == null) return;

        if (s.Terrain is { } img)
        {
            _terrain = new WriteableBitmap(new PixelSize(img.W, img.H), new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using var fb = _terrain.Lock();
            unsafe
            {
                fixed (uint* src = img.Px)
                    for (int y = 0; y < img.H; y++)
                        Buffer.MemoryCopy(src + y * img.W, (byte*)fb.Address + y * fb.RowBytes, fb.RowBytes, img.W * 4);
            }
        }

        for (int lv = 0; lv < n; lv++)
        {
            int l = lv;
            _floors[l] = Polys(s.Floors.Where(f => f.Level == l && !f.Sloped).Select(f => f.P), true);
            _ramps[l] = Polys(s.Floors.Where(f => f.Level == l && f.Sloped).Select(f => f.P), true);
            _walls[l] = Polys(s.Solids.Where(o => o.Level == l && !o.IsObject && o.P != null).Select(o => o.P!), false);
            _objects[l] = Polys(s.Solids.Where(o => o.Level == l && o.IsObject).Select(o => o.P ?? Disc(o)), true);
            _mesh[l] = Polys(s.Mesh.Where(m => s.LevelOf(m.Min(v => v.Z) + 0.3f) == l), true);
            _meshEdges[l] = Polys(s.MeshEdges.Where(e => s.LevelOf(MathF.Min(e.Item1.Z, e.Item2.Z) + 0.3f) == l).Select(e => new[] { e.Item1, e.Item2 }), false);
            _doors[l] = Lines(s.Doors.Where(d => d.Level == l && !d.Exit));
            _exits[l] = Lines(s.Doors.Where(d => d.Level == l && d.Exit));
        }
        BuildLevelArt();
        _panels = Array.Empty<Panel>();
    }

    private static Vector3[] Disc(Solid o)
    {
        var p = new Vector3[16];
        for (int i = 0; i < 16; i++)
        {
            double a = i * Math.PI / 8;
            p[i] = new Vector3(o.C.X + o.R * (float)Math.Cos(a), o.C.Y + o.R * (float)Math.Sin(a), o.MinZ);
        }
        return p;
    }

    private static StreamGeometry? Polys(IEnumerable<Vector3[]> polys, bool filled)
    {
        var g = new StreamGeometry();
        bool any = false;
        using (var c = g.Open())
        {
            c.SetFillRule(FillRule.NonZero);
            foreach (var p in polys)
            {
                if (p.Length < 2) continue;
                c.BeginFigure(new Point(p[0].X, p[0].Y), filled);
                for (int k = 1; k < p.Length; k++) c.LineTo(new Point(p[k].X, p[k].Y));
                c.EndFigure(true);
                any = true;
            }
        }
        return any ? g : null;
    }

    private static StreamGeometry? Lines(IEnumerable<Doorway> doors)
    {
        var g = new StreamGeometry();
        bool any = false;
        using (var c = g.Open())
            foreach (var d in doors)
            {
                c.BeginFigure(new Point(d.A.X, d.A.Y), false);
                c.LineTo(new Point(d.B.X, d.B.Y));
                c.EndFigure(false);
                any = true;
            }
        return any ? g : null;
    }

    // ── Coordinates ──────────────────────────────────────────────────────

    /// <summary>Where a scene point is drawn (control pixels): for the UI tests.</summary>
    internal Point ScreenOf(Vector3 v) => ToScreen(v);

    private Point ToScreen(double x, double y) => new((x - _cx) * _scale + Bounds.Width / 2, -(y - _cy) * _scale + Bounds.Height / 2);
    private Point ToScreen(Vector3 v) { var o = OffsetAt(v.Z); return ToScreen(v.X + o.X, v.Y + o.Y); }
    private (float X, float Y) ToScene(Point p) => ((float)((p.X - Bounds.Width / 2) / _scale + _cx), (float)(-(p.Y - Bounds.Height / 2) / _scale + _cy));
    private Vector3 Local(int i) => NavMath.Local(Scene!.Landblock, Route.Points[i]);
    private Matrix SceneMatrix => new(_scale, 0, 0, -_scale, Bounds.Width / 2 - _cx * _scale, Bounds.Height / 2 + _cy * _scale);

    // ── Drawing ──────────────────────────────────────────────────────────

    private static readonly IBrush Bg = new SolidColorBrush(Color.Parse("#0B1015"));
    private static readonly IBrush FloorB = new SolidColorBrush(Color.Parse("#2C4558"));
    private static readonly IBrush FloorOutB = new SolidColorBrush(Color.Parse("#C0384C5C"));
    private static readonly IBrush RampB = new SolidColorBrush(Color.Parse("#6E5B2C"));
    private static readonly IBrush DimFloorB = new SolidColorBrush(Color.Parse("#17212B"));
    private static readonly IBrush ObjB = new SolidColorBrush(Color.Parse("#8C5A6878"));
    private static readonly IBrush MeshB = new SolidColorBrush(Color.Parse("#3032B070"));
    private static readonly IBrush MeshEdgeB = new SolidColorBrush(Color.Parse("#C878F0A0"));
    private static readonly IBrush WallB = new SolidColorBrush(Color.Parse("#D3DEE8"));
    private static readonly IBrush DimWallB = new SolidColorBrush(Color.Parse("#2E3B47"));
    private static readonly IBrush DoorB = new SolidColorBrush(Color.Parse("#25C9AE"));
    private static readonly IBrush ExitB = new SolidColorBrush(Color.Parse("#F0A830"));
    private static readonly IBrush LegB = new SolidColorBrush(Color.Parse("#FFD23F"));
    private static readonly IBrush LegDimB = new SolidColorBrush(Color.Parse("#60FFD23F"));
    private static readonly IBrush BadB = new SolidColorBrush(Color.Parse("#FF4848"));
    private static readonly IBrush WarnB = new SolidColorBrush(Color.Parse("#FF9A30"));
    private static readonly IBrush StartB = new SolidColorBrush(Color.Parse("#4CD964"));
    private static readonly IBrush TextB = new SolidColorBrush(Color.Parse("#E8EEF2"));
    private static readonly IBrush MutedB = new SolidColorBrush(Color.Parse("#8C9BAA"));
    private static readonly IBrush LabelBg = new SolidColorBrush(Color.Parse("#C00B1015"));
    private static readonly IBrush GridB = new SolidColorBrush(Color.Parse("#16FFFFFF"));
    private static readonly IBrush GridMajorB = new SolidColorBrush(Color.Parse("#30FFFFFF"));
    private static readonly IBrush GhostB = new SolidColorBrush(Color.Parse("#A0FFFFFF"));
    private static readonly Typeface Face = new("Segoe UI");

    public override void Render(DrawingContext ctx)
    {
        var r = new Rect(Bounds.Size);
        ctx.FillRectangle(Bg, r);
        var s = Scene;
        if (s == null)
        {
            DrawText(ctx, "Load a dungeon or a landblock: type a name, a landblock (01CD) or a /loc above.", new Point(20, 20), 14, MutedB);
            return;
        }

        if (_terrain != null && s.Terrain is { } img)
        {
            var tl = ToScreen(img.X0, img.Y1);
            var br = ToScreen(img.X0 + img.W * img.MetresPerPixel, img.Y1 - img.H * img.MetresPerPixel);
            using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = _scale > 2.5 ? BitmapInterpolationMode.LowQuality : BitmapInterpolationMode.MediumQuality }))
                ctx.DrawImage(_terrain, new Rect(0, 0, img.W, img.H), new Rect(tl, br));
        }

        if (ShowGrid && !Spread) DrawGrid(ctx, s);

        double px = 1 / _scale;   // one screen pixel in metres
        int n = s.Levels.Count;
        using (ctx.PushTransform(SceneMatrix))
        {
            if (s.HasLevels) DrawLevels(ctx, s, px);
            else for (int l = 0; l < n; l++)
            {
                if (_floors[l] != null) ctx.DrawGeometry(s.Kind == SceneKind.Outdoor ? FloorOutB : FloorB, null, _floors[l]!);
                if (_ramps[l] != null) ctx.DrawGeometry(RampB, null, _ramps[l]!);
                if (l < _art.Length && _art[l].Steps != null) ctx.DrawGeometry(null, new Pen(StepB, px), _art[l].Steps!);
                if (ShowMesh && _mesh[l] != null) ctx.DrawGeometry(MeshB, null, _mesh[l]!);
                if (ShowMesh && _meshEdges[l] != null) ctx.DrawGeometry(null, new Pen(MeshEdgeB, px * 1.3), _meshEdges[l]!);
                if (ShowObjects && _objects[l] != null) ctx.DrawGeometry(ObjB, new Pen(MutedB, px * 0.7), _objects[l]!);
                if (_walls[l] != null) ctx.DrawGeometry(null, new Pen(WallB, px * 1.6, lineCap: PenLineCap.Round), _walls[l]!);
                // Doorways between cells aren't drawn (a room of several cells would be cut up by them); the
                // gaps in the walls show them. Ways out of the dungeon are.
                if (_exits[l] != null) ctx.DrawGeometry(null, new Pen(ExitB, px * 3.5, lineCap: PenLineCap.Round), _exits[l]!);
            }
        }

        if (Spread) DrawPanelNames(ctx, s);
        if (ShowDomes) DrawDomes(ctx, s);
        if (ShowMarkers) DrawMarkers(ctx, s);
        DrawAccesses(ctx, s);
        DrawRoute(ctx, s);
        DrawScaleBar(ctx);
        DrawLegend(ctx, s);
    }

    /// <summary>The ceiling domes left off the map, outlined in white dashes (to check what they are).</summary>
    private void DrawDomes(DrawingContext ctx, Scene s)
    {
        var pen = new Pen(GhostB, 1, new DashStyle(new double[] { 2, 3 }, 0));
        foreach (var f in s.Domes)
            for (int i = 0; i < f.Length; i++)
                ctx.DrawLine(pen, ToScreen(f[i]), ToScreen(f[(i + 1) % f.Length]));
    }

    private void DrawGrid(DrawingContext ctx, Scene s)
    {
        double step = s.Kind == SceneKind.Outdoor ? 24 : 10;
        if (step * _scale < 9) step *= s.Kind == SceneKind.Outdoor ? 8 : 5;
        if (step * _scale < 9) return;
        var (x0, y1) = ToScene(new Point(0, 0));
        var (x1, y0) = ToScene(new Point(Bounds.Width, Bounds.Height));
        var thin = new Pen(GridB, 1);
        var major = new Pen(GridMajorB, 1);
        for (double x = Math.Floor(x0 / step) * step; x <= x1; x += step)
        {
            bool m = s.Kind == SceneKind.Outdoor && Math.Abs(x % 192) < 0.01;
            double sx = Math.Round(ToScreen(x, 0).X) + 0.5;
            ctx.DrawLine(m ? major : thin, new Point(sx, 0), new Point(sx, Bounds.Height));
        }
        for (double y = Math.Floor(y0 / step) * step; y <= y1; y += step)
        {
            bool m = s.Kind == SceneKind.Outdoor && Math.Abs(y % 192) < 0.01;
            double sy = Math.Round(ToScreen(0, y).Y) + 0.5;
            ctx.DrawLine(m ? major : thin, new Point(0, sy), new Point(Bounds.Width, sy));
        }
    }

    private void DrawScaleBar(DrawingContext ctx)
    {
        double[] steps = { 1, 2, 5, 10, 20, 50, 100, 200, 500 };
        double metres = steps.FirstOrDefault(m => m * _scale >= 70, 500);
        double w = metres * _scale, x = 14, y = Bounds.Height - 18;
        var pen = new Pen(TextB, 2);
        ctx.DrawLine(pen, new Point(x, y), new Point(x + w, y));
        ctx.DrawLine(pen, new Point(x, y - 4), new Point(x, y + 4));
        ctx.DrawLine(pen, new Point(x + w, y - 4), new Point(x + w, y + 4));
        DrawText(ctx, $"{metres:0} m", new Point(x + w + 6, y - 9), 11, TextB);
        DrawText(ctx, "N ↑", new Point(Bounds.Width - 36, 10), 12, MutedB);
    }

    private void DrawMarkers(DrawingContext ctx, Scene s)
    {
        foreach (var m in s.Markers)
        {
            bool dim = ActiveLevel >= 0 && s.HasLevels && m.Level != ActiveLevel;
            var p = ToScreen(m.Pos);
            if (p.X < -50 || p.Y < -50 || p.X > Bounds.Width + 50 || p.Y > Bounds.Height + 50) continue;
            if (m.Type == "Arrival") { DrawArrival(ctx, m, p, dim); continue; }
            IBrush b = m.Type switch
            {
                "Portal" => new SolidColorBrush(Color.Parse(dim ? "#50B080FF" : "#B080FF")),
                "NPC" or "Vendor" => new SolidColorBrush(Color.Parse(dim ? "#5040C0FF" : "#40C0FF")),
                "Lifestone" or "Bindstone" => new SolidColorBrush(Color.Parse(dim ? "#5060F0F0" : "#60F0F0")),
                _ => dim ? DimWallB : MutedB,
            };
            if (m.Type == "Portal") ctx.DrawEllipse(null, new Pen(b, 3), p, 7, 7);
            else ctx.DrawRectangle(b, null, new Rect(p.X - 4, p.Y - 4, 8, 8));
            // Portals and towns are labelled from further out than people and landmarks.
            bool major = m.Type is "Portal" or "Town" or "Lifestone" or "Bindstone";
            if (!dim && ShowLabels && (s.Kind == SceneKind.Dungeon || _scale > (major ? 1.2 : 3.5)))
                DrawLabel(ctx, (m.Approx ? "≈ " : "") + m.Name, new Point(p.X + 9, p.Y - 8), b);
        }
    }

    private static readonly IBrush ArrivalB = new SolidColorBrush(Color.Parse("#7CF27C"));
    private static readonly IBrush ArrivalDimB = new SolidColorBrush(Color.Parse("#507CF27C"));

    /// <summary>Where a portal drops you: a green ring with a downward arrow in it, "Arrive from ...".</summary>
    private void DrawArrival(DrawingContext ctx, Marker m, Point p, bool dim)
    {
        var b = dim ? ArrivalDimB : ArrivalB;
        var pen = new Pen(b, 2.4);
        ctx.DrawEllipse(null, pen, p, 9, 9);
        ctx.DrawLine(pen, new Point(p.X, p.Y - 5), new Point(p.X, p.Y + 4));
        var head = new StreamGeometry();
        using (var g = head.Open())
        {
            g.BeginFigure(new Point(p.X - 4, p.Y + 1), true);
            g.LineTo(new Point(p.X + 4, p.Y + 1));
            g.LineTo(new Point(p.X, p.Y + 6));
            g.EndFigure(true);
        }
        ctx.DrawGeometry(b, null, head);
        if (!dim && ShowLabels)
            DrawLabel(ctx, (m.Approx ? "≈ " : "") + "Arrive " + m.Name, new Point(p.X + 12, p.Y - 8), b);
    }

    private void DrawRoute(DrawingContext ctx, Scene s)
    {
        var pts = Route.Points;
        int n = pts.Count;
        var sp = new Point[n];
        var lp = new Vector3[n];
        var on = new bool[n];
        for (int i = 0; i < n; i++) { lp[i] = Local(i); sp[i] = ToScreen(lp[i]); on[i] = ActiveLevel < 0 || !s.HasLevels || s.OnLevel(lp[i], ActiveLevel); }
        bool OnLevel(int i) => on[i];

        bool closed = Route.Type == NavRouteType.Circular && n > 2;
        int legs = n < 2 ? 0 : closed ? n : n - 1;
        for (int i = 0; i < legs; i++)
        {
            int j = (i + 1) % n;
            bool bad = Issues != null && i < Issues.Legs.Length && Issues.Legs[i] != null;
            bool tele = RouteCheck.Teleports(pts[i].Type);
            bool dim = !OnLevel(i) && !OnLevel(j);
            IBrush b = bad ? BadB : dim ? LegDimB : LegB;
            var pen = tele || (closed && i == n - 1)
                ? new Pen(tele ? MutedB : b, 2, new DashStyle(new double[] { 3, 3 }, 0))
                : new Pen(b, bad ? 3 : 2.2, lineCap: PenLineCap.Round);
            // Spread out, a leg from one floor's plan to another's is only a thread between them.
            if (Spread && s.LevelOf(lp[i].Z + 0.3f) != s.LevelOf(lp[j].Z + 0.3f))
            {
                ctx.DrawLine(new Pen(bad ? BadB : LegDimB, 1.4, new DashStyle(new double[] { 6, 5 }, 0)), sp[i], sp[j]);
                continue;
            }
            // Under the leg: the colour of the height it runs at.
            if (s.HasLevels && !tele && !(closed && i == n - 1))
                ctx.DrawLine(new Pen(Fill(ColorAt(s, (lp[i].Z + lp[j].Z) / 2f).Line, dim ? (byte)0x30 : (byte)0xC0), 6.5, lineCap: PenLineCap.Round), sp[i], sp[j]);
            ctx.DrawLine(pen, sp[i], sp[j]);
            double len = Dist(sp[i], sp[j]);
            if (!tele && len > 34) DrawArrow(ctx, sp[i], sp[j], b);
            if (bad && Issues!.LegHit[i] is Vector3 hit)
            {
                var h = ToScreen(hit);
                var xp = new Pen(BadB, 2.5);
                ctx.DrawLine(xp, new Point(h.X - 5, h.Y - 5), new Point(h.X + 5, h.Y + 5));
                ctx.DrawLine(xp, new Point(h.X - 5, h.Y + 5), new Point(h.X + 5, h.Y - 5));
            }
        }

        // The leg (or auto-path) the next click would add.
        if (_ghost != null && _ghost.Count >= 2 && Tool == EditTool.Draw && _drag < 0 && !_panning)
        {
            var gp = new Pen(_ghostBlocked ? BadB : GhostB, 1.5, new DashStyle(new double[] { 4, 3 }, 0));
            for (int k = 1; k < _ghost.Count; k++) ctx.DrawLine(gp, ToScreen(_ghost[k - 1]), ToScreen(_ghost[k]));
            for (int k = 1; k < _ghost.Count - 1; k++) ctx.DrawEllipse(GhostB, null, ToScreen(_ghost[k]), 2.5, 2.5);
        }

        // Numbers only when the points aren't crowded.
        double spacing = double.MaxValue;
        for (int i = 1; i < n && spacing > 18; i++) spacing = Math.Min(spacing, Dist(sp[i - 1], sp[i]) > 0.5 ? Dist(sp[i - 1], sp[i]) : spacing);
        bool numbers = ShowLabels && (n < 2 || spacing > 18);

        for (int i = 0; i < n; i++)
        {
            var p = sp[i];
            if (p.X < -20 || p.Y < -20 || p.X > Bounds.Width + 20 || p.Y > Bounds.Height + 20) continue;
            bool dim = !OnLevel(i);
            var t = pts[i].Type;
            IBrush fill = i == 0 ? StartB : t switch
            {
                NavPointType.Point => LegB,
                NavPointType.Checkpoint => new SolidColorBrush(Color.Parse("#FFA040")),
                NavPointType.PortalNPC => new SolidColorBrush(Color.Parse("#B080FF")),
                NavPointType.Npc or NavPointType.OpenVendor => new SolidColorBrush(Color.Parse("#40C0FF")),
                NavPointType.Recall => new SolidColorBrush(Color.Parse("#FF80C0")),
                NavPointType.Jump => new SolidColorBrush(Color.Parse("#80FF80")),
                _ => new SolidColorBrush(Color.Parse("#C8C8C8")),
            };
            if (dim) fill = new SolidColorBrush(((ISolidColorBrush)fill).Color, 0.35);
            double rad = i == 0 ? 6 : 4.5;
            if (t is NavPointType.Point or NavPointType.Checkpoint)
                ctx.DrawEllipse(fill, new Pen(Bg, 1.2), p, rad, rad);
            else
            {
                // Action steps: a square with a letter.
                var box = new Rect(p.X - 7, p.Y - 7, 14, 14);
                ctx.DrawRectangle(fill, new Pen(Bg, 1.2), box, 3, 3);
                string letter = t switch
                {
                    NavPointType.PortalNPC => "P", NavPointType.Npc => "N", NavPointType.OpenVendor => "V",
                    NavPointType.Recall => "R", NavPointType.Pause => "‖", NavPointType.Chat => "C", NavPointType.Jump => "J", _ => "?",
                };
                DrawText(ctx, letter, new Point(p.X - 4, p.Y - 8), 11, Bg, FontWeight.Bold);
            }
            if (s.HasLevels && t is NavPointType.Point or NavPointType.Checkpoint)
                ctx.DrawEllipse(null, new Pen(Fill(ColorAt(s, lp[i].Z).Line, dim ? (byte)0x50 : (byte)255), 2), p, rad + 1.6, rad + 1.6);
            if (Issues != null && i < Issues.Points.Length && Issues.Points[i] != null)
                ctx.DrawEllipse(null, new Pen(WarnB, 2), p, rad + 4, rad + 4);
            if (i == Selected) ctx.DrawEllipse(null, new Pen(TextB, 2), p, rad + 3.5, rad + 3.5);
            else if (i == _hover) ctx.DrawEllipse(null, new Pen(MutedB, 1.5), p, rad + 3, rad + 3);
            if (!dim && (numbers || i == Selected || i == _hover || t is not (NavPointType.Point or NavPointType.Checkpoint)))
            {
                string label = (i + 1).ToString(CultureInfo.InvariantCulture);
                string extra = StepText(pts[i]);
                if (extra.Length > 0) label += " " + extra;
                DrawLabel(ctx, label, new Point(p.X + 8, p.Y + 3), i == Selected ? TextB : MutedB);
            }
        }
    }

    /// <summary>Short text for an action step ("" for a plain point).</summary>
    public static string StepText(NavPoint p) => p.Type switch
    {
        NavPointType.PortalNPC => "Portal: " + p.TargetName,
        NavPointType.Npc => "NPC: " + p.TargetName,
        NavPointType.OpenVendor => "Vendor: " + p.TargetName,
        NavPointType.Recall => "Recall " + NavPoint.RecallName(p.SpellId),
        NavPointType.Pause => $"Pause {p.PauseTimeMs / 1000.0:0.#}s",
        NavPointType.Chat => "Chat: " + p.ChatCommand,
        NavPointType.Jump => $"Jump {p.JumpHeading:0}° {p.JumpMs:0}ms" + (p.JumpShift ? " shift" : ""),
        NavPointType.Checkpoint => "checkpoint",
        _ => "",
    };

    private static void DrawArrow(DrawingContext ctx, Point a, Point b, IBrush brush)
    {
        var mid = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        double ang = Math.Atan2(b.Y - a.Y, b.X - a.X);
        var pen = new Pen(brush, 2.2, lineCap: PenLineCap.Round);
        for (int k = -1; k <= 1; k += 2)
        {
            double t = ang + Math.PI + k * 0.5;
            ctx.DrawLine(pen, mid, new Point(mid.X + Math.Cos(t) * 7, mid.Y + Math.Sin(t) * 7));
        }
    }

    private static void DrawText(DrawingContext ctx, string text, Point at, double size, IBrush brush, FontWeight weight = FontWeight.Normal)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Face.FontFamily, FontStyle.Normal, weight), size, brush);
        ctx.DrawText(ft, at);
    }

    private static void DrawLabel(DrawingContext ctx, string text, Point at, IBrush brush)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 11, brush);
        ctx.FillRectangle(LabelBg, new Rect(at.X - 2, at.Y, ft.Width + 4, ft.Height), 3);
        ctx.DrawText(ft, at);
    }

    private static double Dist(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    // ── Hit tests ────────────────────────────────────────────────────────

    private int HitPoint(Point p, double within = 9)
    {
        if (Scene == null) return -1;
        int best = -1;
        double bd = within;
        for (int i = Route.Points.Count - 1; i >= 0; i--)
        {
            double d = Dist(ToScreen(Local(i)), p);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    private int HitLeg(Point p, out double t)
    {
        t = 0;
        if (Scene == null) return -1;
        int n = Route.Points.Count;
        bool closed = Route.Type == NavRouteType.Circular && n > 2;
        int legs = n < 2 ? 0 : closed ? n : n - 1;
        int best = -1;
        double bd = 8;
        for (int i = 0; i < legs; i++)
        {
            Point a = ToScreen(Local(i)), b = ToScreen(Local((i + 1) % n));
            double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
            double u = l2 < 1e-6 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / l2, 0, 1);
            double d = Dist(p, new Point(a.X + u * dx, a.Y + u * dy));
            if (d < bd) { bd = d; best = i; t = u; }
        }
        return best;
    }

    private Marker? HitMarker(Point p)
    {
        if (Scene == null || !ShowMarkers) return null;
        return Scene.Markers.Where(m => Dist(ToScreen(m.Pos), p) < 14).OrderBy(m => Dist(ToScreen(m.Pos), p)).FirstOrDefault();
    }

    // ── Editing ──────────────────────────────────────────────────────────

    /// <summary>Where a point added after <paramref name="after"/> at (x, y) would stand.</summary>
    private Vector3 GroundAt(float x, float y, int after, int level)
    {
        float prefer = after >= 0 && after < Route.Points.Count ? Local(after).Z : float.NaN;
        // Starting on another floor than the point before: stand on that floor, not at its height.
        if (level >= 0 && !float.IsNaN(prefer) && !Scene!.OnLevel(Local(after), level)) prefer = float.NaN;
        var g = Scene!.PickGround(x, y, prefer, level);
        return new Vector3(x, y, g.Z);
    }

    /// <summary>The points a click at <paramref name="target"/> adds after <paramref name="after"/> (auto-path corners, then the click).</summary>
    private List<Vector3> LegTo(int after, Vector3 target, out bool viaPath)
    {
        viaPath = false;
        var list = new List<Vector3>();
        if (AutoPath && after >= 0 && Scene?.Pathing != null)
        {
            var path = Scene.Pathing.FindPath(Local(after), target);
            if (path != null && path.Count >= 2)
            {
                viaPath = true;
                for (int k = 1; k < path.Count - 1; k++) list.Add(path[k]);
            }
        }
        list.Add(target);
        return list;
    }

    private void AddAt(float x, float y, int level)
    {
        if (Scene == null) return;
        int after = Selected >= 0 ? Selected : Route.Points.Count - 1;
        var target = GroundAt(x, y, after, level);
        _aim = new Vector2(x, y);
        if (!Standable(x, y, target.Z, level, out float standZ)) { Message?.Invoke(OutsideText(level)); return; }
        target.Z = standZ;
        var adds = LegTo(after, target, out bool via);
        if (AutoPath && after >= 0 && !via)
            Message?.Invoke(Scene.Pathing == null ? "Auto-path: no baked navmesh here, so a straight leg was added"
                                                  : "Auto-path: no way through the navmesh to there, so a straight leg was added");
        uint lb = Scene.Landblock;
        Route.Change(d =>
        {
            for (int k = 0; k < adds.Count; k++) d.Points.Insert(after + 1 + k, RouteDoc.NewPoint(lb, adds[k]));
        });
        Selected = after + adds.Count;
        SelectionChanged?.Invoke();
        _ghost = null;
    }

    public void InsertOnLeg(int leg, double t)
    {
        if (Scene == null) return;
        int n = Route.Points.Count;
        Vector3 a = Local(leg), b = Local((leg + 1) % n);
        var v = Vector3.Lerp(a, b, (float)t);
        _aim = new Vector2(v.X, v.Y);
        if (!Standable(v.X, v.Y, v.Z, -1, out float z)) { Message?.Invoke("That part of the leg is outside the walls: draw the points round it"); return; }
        v.Z = z;
        uint lb = Scene.Landblock;
        int at = leg + 1;
        Route.Change(d => d.Points.Insert(at, RouteDoc.NewPoint(lb, v)));
        Selected = at;
        SelectionChanged?.Invoke();
    }

    public void DeleteSelected()
    {
        if (Selected < 0 || Selected >= Route.Points.Count) return;
        int i = Selected;
        Route.Change(d => d.Points.RemoveAt(i));
        Selected = Math.Min(i, Route.Points.Count - 1);
        if (Route.Points.Count == 0) Selected = -1;
        SelectionChanged?.Invoke();
    }

    /// <summary>Adds an action step after the selected point (or the last), standing where that point is.</summary>
    public void AddStep(NavPointType type, Action<NavPoint>? setup = null, Vector3? at = null)
    {
        if (Scene == null) return;
        int after = Selected >= 0 ? Selected : Route.Points.Count - 1;
        Vector3 pos = at ?? (after >= 0 ? Local(after) : MiddleOfView());
        if (at == null && after < 0 && !Standable(pos.X, pos.Y, pos.Z, -1, out _)) pos = NearestFloorSpot(pos);
        var p = RouteDoc.NewPoint(Scene.Landblock, pos, type);
        setup?.Invoke(p);
        Route.Change(d => d.Points.Insert(after + 1, p));
        Selected = after + 1;
        SelectionChanged?.Invoke();
    }

    public void SetType(int i, NavPointType type)
    {
        if (i < 0 || i >= Route.Points.Count || Route.Points[i].Type == type) return;
        Route.Change(d =>
        {
            var old = d.Points[i];
            var p = RouteDoc.NewPoint(Scene!.Landblock, NavMath.Local(Scene.Landblock, old), type);
            if (type is NavPointType.PortalNPC or NavPointType.Npc or NavPointType.OpenVendor) p.TargetName = old.TargetName;
            d.Points[i] = p;
        });
        SelectionChanged?.Invoke();
    }

    /// <summary>Where a point dragged to (x, y) would stand. False: outside the walls, so it stays put.</summary>
    private bool CanMove(int i, float x, float y, int level, out float z)
    {
        float prefer = (float)(Route.Points[i].Z * NavMath.ZScale);
        if (level >= 0 && !Scene!.OnLevel(Local(i), level)) prefer = float.NaN;   // dragged onto another floor's plan
        _aim = new Vector2(x, y);
        return Standable(x, y, prefer, level, out z);
    }

    private void MovePoint(int i, float x, float y, float z)
    {
        var p = Route.Points[i];
        var v = new Vector3(x, y, z);
        bool objectAtPoint = p.Type is NavPointType.PortalNPC or NavPointType.Npc
            && Math.Abs(p.PortalExitNS - p.NS) < 1e-6 && Math.Abs(p.PortalExitEW - p.EW) < 1e-6;
        NavMath.Set(Scene!.Landblock, p, v);
        p.Doorway = false;   // moved by hand: no longer the patrol builder's doorway point
        if (objectAtPoint) { p.PortalExitNS = p.NS; p.PortalExitEW = p.EW; p.PortalExitZ = p.Z; }
    }

    // ── Input ────────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var cp = e.GetCurrentPoint(this);
        _press = _last = cp.Position;
        _moved = false;
        var props = cp.Properties;
        if (HitLegend(cp.Position) is int row)
        {
            if (props.IsLeftButtonPressed && row == SpreadHit) SetSpread(!Spread);
            else if (props.IsLeftButtonPressed && row >= -1) PickLevel(row);
            return;
        }
        if (props.IsMiddleButtonPressed || props.IsRightButtonPressed || (props.IsLeftButtonPressed && SpaceDown))
        {
            _panning = true;
            _rightPress = props.IsRightButtonPressed;
            e.Pointer.Capture(this);
            return;
        }
        if (!props.IsLeftButtonPressed || Scene == null) return;
        int hit = HitPoint(cp.Position);
        if (hit >= 0)
        {
            Select(hit);
            _drag = hit;
            _dragLive = false;
            e.Pointer.Capture(this);
            return;
        }
        if (Tool == EditTool.Draw)
        {
            if ((e.KeyModifiers & KeyModifiers.Control) != 0)
            {
                int leg = HitLeg(cp.Position, out double t);
                if (leg >= 0) InsertOnLeg(leg, t);
                else Message?.Invoke("Ctrl+click on a leg of the route to put a point in it");
            }
            else if (At(cp.Position, out float x, out float y, out int level)) AddAt(x, y, level);
            else Message?.Invoke("Click on one of the floor plans");
        }
        else Select(-1);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (Dist(p, _press) > 3) _moved = true;
        if (_panning)
        {
            _cx -= (p.X - _last.X) / _scale;
            _cy += (p.Y - _last.Y) / _scale;
            _last = p;
            InvalidateVisual();
            return;
        }
        _last = p;
        if (Scene == null) return;
        if (_drag < 0 && HitLegend(p) is int row)
        {
            _hover = -1;
            _ghost = null;
            InvalidateVisual();
            HoverText?.Invoke(row >= 0 ? $"{Scene.Levels[row].Label}: click to look at it alone (again for all levels)   PgUp / PgDn step through"
                : row == SpreadHit ? "Spread floors: each level's plan side by side, so none covers another   (X)" : "All levels   (Home)");
            return;
        }
        bool onMap = At(p, out float x, out float y, out int level);
        if (_drag >= 0)
        {
            if (!onMap || (!_dragLive && !_moved)) return;
            if (!CanMove(_drag, x, y, level, out float dz)) { Cursor = NoCursor; HoverText?.Invoke(OutsideText(level)); return; }
            Cursor = Cursor.Default;
            if (!_dragLive) { Route.BeginLiveChange(); _dragLive = true; }
            MovePoint(_drag, x, y, dz);
            Route.LiveChanged();
            InvalidateVisual();
            return;
        }
        int h = HitPoint(p);
        if (h != _hover) { _hover = h; InvalidateVisual(); }
        var way = h < 0 ? HitAccess(p) : null;
        if (way?.Way != _hoverAccess) { _hoverAccess = way?.Way; InvalidateVisual(); }
        if (!onMap)
        {
            Cursor = Cursor.Default;
            if (_ghost != null) { _ghost = null; InvalidateVisual(); }
            HoverText?.Invoke("");
            return;
        }
        _aim = new Vector2(x, y);
        bool outside = Tool == EditTool.Draw && h < 0 && !Standable(x, y, float.NaN, level, out _);
        Cursor = outside ? NoCursor : Cursor.Default;
        if (outside) { if (_ghost != null) { _ghost = null; InvalidateVisual(); } }
        else UpdateGhost(x, y, level);
        ReportHover(x, y, level, h);
        if (outside) HoverText?.Invoke(OutsideText(level));
        if (way is { } w) HoverText?.Invoke(AccessText(Scene, w.Way) + "   (right-click to go to the other end)");
    }

    private void UpdateGhost(float x, float y, int level)
    {
        if (Tool != EditTool.Draw || Scene == null || _hover >= 0) { if (_ghost != null) { _ghost = null; InvalidateVisual(); } return; }
        int after = Selected >= 0 ? Selected : Route.Points.Count - 1;
        if (after < 0) { _ghost = null; return; }
        var target = GroundAt(x, y, after, level);
        if (_ghost != null && Vector3.Distance(target, _ghostFor) < 0.25f / (float)Math.Min(_scale / 4, 1)) return;
        _ghostFor = target;
        var legs = LegTo(after, target, out _);
        _ghost = new List<Vector3> { Local(after) };
        _ghost.AddRange(legs);
        _ghostBlocked = false;
        for (int k = 1; k < _ghost.Count && !_ghostBlocked; k++)
            _ghostBlocked = RouteCheck.Blocked(Scene, _ghost[k - 1], _ghost[k], out _, out _);
        InvalidateVisual();
    }

    private void ReportHover(float x, float y, int level, int hover)
    {
        var s = Scene!;
        var g = s.PickGround(x, y, hover >= 0 ? Local(hover).Z : float.NaN, level);
        double ns = NavMath.Ns(s.Landblock, y), ew = NavMath.Ew(s.Landblock, x);
        string text = $"{NavMath.Loc(ns, ew)}    z {g.Z:0.0} m    local {x:0.0}, {y:0.0}";
        if (g.Cell != 0) text += $"    cell {g.Cell:X8}";
        else if (s.Kind == SceneKind.Dungeon) text += "    (no floor)";
        if (s.HasLevels) text += "    " + s.Levels[s.LevelOf(g.Z + 0.3f)].Label;
        if (hover >= 0)
        {
            var pt = Route.Points[hover];
            text = $"point {hover + 1}: {pt.Type} {StepText(pt)}    " + text;
            if (Issues != null && hover < Issues.Points.Length && Issues.Points[hover] != null) text += "    ⚠ " + Issues.Points[hover];
        }
        else if (HitMarker(_last) is Marker m) text = $"{m.Type}: {m.Name}{(m.Approx ? " (in this cell; the Atlas has no exact spot)" : "")}    " + text;
        else if (Issues != null && HitLeg(_last, out _) is int leg and >= 0 && leg < Issues.Legs.Length && Issues.Legs[leg] != null)
            text = $"leg {leg + 1}→{(leg + 1) % Route.Points.Count + 1}: {Issues.Legs[leg]}    " + text;
        HoverText?.Invoke(text);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var p = e.GetPosition(this);
        if (_panning)
        {
            _panning = false;
            e.Pointer.Capture(null);
            if (_rightPress && !_moved) OpenMenu(p);
            _rightPress = false;
            return;
        }
        if (_drag >= 0)
        {
            _drag = -1;
            _dragLive = false;
            Cursor = Cursor.Default;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _ghost = null;
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var p = e.GetPosition(this);
        var (x, y) = ToScene(p);
        double f = Math.Pow(1.2, e.Delta.Y);
        _scale = Math.Clamp(_scale * f, MinScale, MaxScale);
        // Keep the spot under the cursor where it is.
        _cx = x - (p.X - Bounds.Width / 2) / _scale;
        _cy = y + (p.Y - Bounds.Height / 2) / _scale;
        _ghost = null;
        InvalidateVisual();
    }

    public void Zoom(double f)
    {
        _scale = Math.Clamp(_scale * f, MinScale, MaxScale);
        InvalidateVisual();
    }

    // ── Right-click menu ────────────────────────────────────────────────

    private void OpenMenu(Point at)
    {
        if (Scene == null) return;
        var items = new List<Control>();
        int hit = HitPoint(at);
        bool onMap = At(at, out float x, out float y, out int level);
        var (vx, vy) = ToScene(at);
        bool inside = onMap && Standable(x, y, float.NaN, level, out _);
        MenuItem Item(string header, Action act, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => { act(); InvalidateVisual(); };
            return mi;
        }

        if (hit >= 0)
        {
            Select(hit);
            var pt = Route.Points[hit];
            items.Add(new MenuItem { Header = $"Point {hit + 1}: {pt.Type} {StepText(pt)}".TrimEnd(), IsEnabled = false });
            items.Add(Item("Delete point", DeleteSelected));
            var type = new MenuItem { Header = "Change to" };
            foreach (var (label, t) in TypeChoices)
                type.Items.Add(Item(label, () => SetType(hit, t), pt.Type != t));
            items.Add(type);
            var after = new MenuItem { Header = "Add after it" };
            after.Items.Add(Item("Pause...", () => StepWanted?.Invoke(NavPointType.Pause)));
            after.Items.Add(Item("Chat command...", () => StepWanted?.Invoke(NavPointType.Chat)));
            after.Items.Add(Item("Recall spell...", async () =>
            {
                string? id = AskText == null ? null : await AskText("Recall spell id (1635 = Lifestone Recall, 2645 = Portal Recall, 48 = Primary Portal Recall)", "1635");
                if (int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sid) && sid > 0) AddStep(NavPointType.Recall, p => p.SpellId = sid);
            }));
            after.Items.Add(Item("Jump", () => AddStep(NavPointType.Jump)));
            items.Add(after);
            if (Route.Type == NavRouteType.Circular && hit > 0)
                items.Add(Item("Start the route here", () =>
                {
                    int k = hit;
                    Route.Change(d => { var head = d.Points.GetRange(0, k); d.Points.RemoveRange(0, k); d.Points.AddRange(head); });
                    Select(0);
                }));
            if (Scene.Kind == SceneKind.Dungeon)
                items.Add(Item("Build a patrol from here...", () => PatrolFrom?.Invoke(Local(hit))));
            items.Add(Item("Center the view here", () => CenterOn(hit)));
        }
        else
        {
            items.Add(Item(onMap && !inside ? "Add point here (outside the walls)" : "Add point here", () => AddAt(x, y, level), inside));
            int leg = HitLeg(at, out double t);
            if (leg >= 0) items.Add(Item($"Insert a point in leg {leg + 1}", () => InsertOnLeg(leg, t)));
            foreach (var m in Scene.Markers.Where(m => Dist(ToScreen(m.Pos), at) < 18).Take(4))
            {
                var mm = m;
                if (m.Type == "Portal")
                    items.Add(Item($"Add Portal step: use \"{m.Name}\"", () => AddStep(NavPointType.PortalNPC, p => p.TargetName = mm.Name, PortalSpot(mm))));
                else if (m.Type is "NPC" or "Vendor")
                    items.Add(Item($"Add NPC step: talk to \"{m.Name}\"", () => AddStep(NavPointType.Npc, p => p.TargetName = mm.Name, PortalSpot(mm))));
            }
            items.Add(Item("Add Portal step here (name it on the right)", () => AddStep(NavPointType.PortalNPC, null, GroundAt(x, y, Selected, level)), inside));
            if (Scene.Kind == SceneKind.Dungeon)
                items.Add(Item("Build a patrol from here...", () => PatrolFrom?.Invoke(GroundAt(x, y, -1, level)), inside));
            items.Add(Item("Center the view here", () => { _cx = vx; _cy = vy; }));
        }
        if (HitAccess(at) is { } end)
        {
            var (a, top) = end;
            items.Insert(0, Item($"Go to the {(top ? "lower" : "upper")} end of {a.Number} (Level {Scene.Levels.Count - (top ? a.Lower : a.Upper)})", () => GoToEnd(a, !top)));
            items.Insert(1, new Separator());
        }
        items.Add(new Separator());
        items.Add(Item("Fit the map  (F)", Fit));
        items.Add(Item("Fit the route  (R)", FitRoute, Route.Points.Count > 0));

        var menu = new ContextMenu { ItemsSource = items, Placement = PlacementMode.Pointer };
        LastMenu = menu;
        menu.Open(this);
    }

    /// <summary>The right-click menu last opened (the UI tests look at it).</summary>
    internal ContextMenu? LastMenu { get; private set; }

    /// <summary>Where a portal / NPC step for a marker stands: on the marker (on its floor).</summary>
    private Vector3 PortalSpot(Marker m)
    {
        var g = Scene!.PickGround(m.Pos.X, m.Pos.Y, m.Pos.Z, -1);
        return new Vector3(m.Pos.X, m.Pos.Y, g.OnFloor ? g.Z : m.Pos.Z);
    }

    public static readonly (string, NavPointType)[] TypeChoices =
    {
        ("Point (walk here)", NavPointType.Point),
        ("Checkpoint", NavPointType.Checkpoint),
        ("Portal (use a portal by name)", NavPointType.PortalNPC),
        ("NPC (use an NPC by name)", NavPointType.Npc),
        ("Pause", NavPointType.Pause),
        ("Chat command", NavPointType.Chat),
        ("Recall spell", NavPointType.Recall),
        ("Jump", NavPointType.Jump),
    };
}
