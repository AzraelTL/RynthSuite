using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

namespace RynthNav.RouteEditor;

// "Spread floors": each level's plan moved to its own place, side by side, so no floor covers
// another. The route is drawn on the plans (a leg between floors is a dashed thread from one to
// the other), and drawing and dragging work on whichever plan the cursor is on. Only the view
// moves: every point keeps its real position.
internal sealed partial class MapView
{
    /// <summary>One level's plan: how far it's moved, and the area it takes (view metres).</summary>
    private readonly record struct Panel(Vector2 Offset, float X0, float Y0, float X1, float Y1);

    private const int SpreadHit = -3;
    private const float PanelMargin = 4, PanelGap = 10, PanelTitle = 8;

    public bool Spread { get; private set; }
    public event Action? SpreadChanged;

    private Panel[] _panels = Array.Empty<Panel>();

    public void SetSpread(bool on)
    {
        on &= Scene is { HasLevels: true };
        if (on == Spread) { SpreadChanged?.Invoke(); return; }
        Spread = on;
        _ghost = null;
        if (on && ActiveLevel >= 0) { ActiveLevel = -1; LevelPicked?.Invoke(); }
        _panels = Array.Empty<Panel>();
        Fit();
        SpreadChanged?.Invoke();
    }

    /// <summary>How far the plan holding this height is moved (nothing unless spread).</summary>
    private Vector2 OffsetAt(float z)
    {
        if (!Spread || Scene == null) return default;
        Layout();
        return _panels[Scene.LevelOf(z + 0.3f)].Offset;
    }

    /// <summary>Lays the plans out in rows, top level first, shaped to the window; returns the area they cover.</summary>
    private (float X0, float Y0, float X1, float Y1) Layout()
    {
        var s = Scene!;
        if (_panels.Length != s.Levels.Count)
        {
            var boxes = new (float X0, float Y0, float X1, float Y1)[s.Levels.Count];
            for (int l = 0; l < boxes.Length; l++)
            {
                var floors = s.Floors.Where(f => s.ReachesLevel(f, l)).ToList();
                boxes[l] = floors.Count == 0 ? (0, 0, 10, 10)
                    : (floors.Min(f => f.MinX) - PanelMargin, floors.Min(f => f.MinY) - PanelMargin,
                       floors.Max(f => f.MaxX) + PanelMargin, floors.Max(f => f.MaxY) + PanelMargin);
            }
            double aspect = Bounds.Height > 50 ? Math.Max(Bounds.Width - LegendWidth, 200) / Bounds.Height : 1.4;
            // Try each row width a run of plans could make; keep the one that can be drawn largest.
            float best = 0, bestScale = 0;
            for (int from = boxes.Length - 1; from >= 0; from--)
            {
                float width = 0;
                for (int l = from; l >= 0; l--)
                {
                    width += boxes[l].X1 - boxes[l].X0 + PanelGap;
                    var (w, h) = Arrange(boxes, width, null);
                    float scale = (float)Math.Min(aspect / w, 1.0 / h);
                    if (scale > bestScale) { bestScale = scale; best = width; }
                }
            }
            _panels = new Panel[boxes.Length];
            Arrange(boxes, best, _panels);
        }
        return (_panels.Min(p => p.X0), _panels.Min(p => p.Y0), _panels.Max(p => p.X1), _panels.Max(p => p.Y1));
    }

    private static (float W, float H) Arrange((float X0, float Y0, float X1, float Y1)[] boxes, float rowWidth, Panel[]? into)
    {
        float x = 0, top = 0, rowHeight = 0, widest = 0;
        for (int l = boxes.Length - 1; l >= 0; l--)
        {
            var b = boxes[l];
            float w = b.X1 - b.X0, h = b.Y1 - b.Y0 + PanelTitle;
            if (x > 0 && x + w > rowWidth) { x = 0; top -= rowHeight + PanelGap; rowHeight = 0; }
            if (into != null) into[l] = new Panel(new Vector2(x - b.X0, top - PanelTitle - b.Y1), x, top - h, x + w, top);
            widest = Math.Max(widest, x + w);
            x += w + PanelGap;
            rowHeight = Math.Max(rowHeight, h);
        }
        return (widest, rowHeight - top);
    }

    /// <summary>The map position under a control point, and the level it's to be drawn on. False between spread plans.</summary>
    private bool At(Point p, out float x, out float y, out int level)
    {
        (x, y) = ToScene(p);
        level = ActiveLevel;
        if (!Spread || Scene == null) return true;
        Layout();
        for (int l = 0; l < _panels.Length; l++)
        {
            var q = _panels[l];
            if (x < q.X0 || x > q.X1 || y < q.Y0 || y > q.Y1) continue;
            x -= q.Offset.X; y -= q.Offset.Y;
            level = l;
            return true;
        }
        return false;
    }

    private Vector3 MiddleOfView()
    {
        var mid = new Point(Bounds.Width / 2, Bounds.Height / 2);
        if (!At(mid, out float x, out float y, out int level))
        {
            level = Scene!.Levels.Count - 1;
            x = (Scene.MinX + Scene.MaxX) / 2; y = (Scene.MinY + Scene.MaxY) / 2;
        }
        return new Vector3(x, y, GroundAt(x, y, -1, level).Z);
    }

    private void DrawPanelNames(DrawingContext ctx, Scene s)
    {
        Layout();
        for (int l = 0; l < _panels.Length; l++)
        {
            var q = _panels[l];
            var c = LevelColor(s, l);
            Point a = ToScreen((double)q.X0, q.Y1), b = ToScreen((double)q.X1, q.Y0);
            ctx.DrawRectangle(null, new Pen(Fill(c.Line, 0x40), 1), new Rect(a, b), 4, 4);
            float z = MathF.Round(s.Levels[l].Z, 1) + 0f;
            DrawText(ctx, $"Level {s.Levels.Count - l}   {z.ToString("0.#", CultureInfo.InvariantCulture)} m", new Point(a.X + 6, a.Y + 3), 12.5, Fill(c.Line), FontWeight.SemiBold);
        }
    }
}
