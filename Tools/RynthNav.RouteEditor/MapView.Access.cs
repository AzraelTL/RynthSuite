using Avalonia;
using Avalonia.Media;

namespace RynthNav.RouteEditor;

// The numbered ways between floors on the map: "3 ▼" where you go down, "3 ▲" where you come up from,
// the same number at both ends. Spread out, a line joins the two; hovering one end picks the pair out.
internal sealed partial class MapView
{
    public bool ShowAccess { get; set; } = true;

    private FloorAccess? _hoverAccess;
    private readonly List<(Rect Box, FloorAccess Way, bool AtTop)> _badges = new();

    private static readonly Color WayColor = Color.Parse("#5FF2DC");
    private static readonly IBrush WayLineB = new SolidColorBrush(Color.Parse("#905FF2DC"));
    private static readonly IBrush WayB = new SolidColorBrush(WayColor);

    private void DrawAccesses(DrawingContext ctx, Scene s)
    {
        _badges.Clear();
        if (!ShowAccess || s.Accesses.Count == 0) return;
        bool Shown(int level) => Spread || ActiveLevel < 0 || ActiveLevel == level;

        // The lines first, so every number sits on top of them.
        foreach (var a in s.Accesses)
        {
            bool hot = a == _hoverAccess;
            if (!Spread && !hot) continue;      // stacked, the two ends are already beside each other
            var pen = new Pen(hot ? WayB : WayLineB, hot ? 2.6 : 1.3, new DashStyle(new double[] { 2, 3 }, 0));
            ctx.DrawLine(pen, ToScreen(a.Top), ToScreen(a.Bottom));
        }

        foreach (var a in s.Accesses)
        {
            if (Shown(a.Upper)) Badge(ctx, s, a, true);
            if (Shown(a.Lower)) Badge(ctx, s, a, false);
        }
    }

    private void Badge(DrawingContext ctx, Scene s, FloorAccess a, bool atTop)
    {
        var at = ToScreen(atTop ? a.Top : a.Bottom);
        if (at.X < -40 || at.Y < -40 || at.X > Bounds.Width + 40 || at.Y > Bounds.Height + 40) return;
        string text = $"{a.Number} {(atTop ? "▼" : "▲")}" + (a.Kind == AccessKind.Drop ? " drop" : "");
        var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(Face.FontFamily, FontStyle.Normal, FontWeight.Bold), 11.5, TextB);
        var box = new Rect(at.X - ft.Width / 2 - 4, at.Y - ft.Height / 2 - 1, ft.Width + 8, ft.Height + 2);
        // Two ends on one spot (a drop seen from above, stacked): the lower one steps down.
        while (_badges.Any(b => b.Box.Intersects(box))) box = box.Translate(new Avalonia.Vector(0, box.Height + 1));
        // The box is edged in the colour of the floor it leads to.
        var to = LevelColor(s, atTop ? a.Lower : a.Upper);
        ctx.DrawRectangle(Fill(to.Floor), new Pen(a == _hoverAccess ? WayB : Fill(to.Line), a == _hoverAccess ? 2.5 : 1.5), box, 4, 4);
        ctx.DrawText(ft, new Point(box.X + 4, box.Y + 1));
        _badges.Add((box, a, atTop));
    }

    private (FloorAccess Way, bool AtTop)? HitAccess(Point p)
    {
        foreach (var b in _badges)
            if (b.Box.Contains(p)) return (b.Way, b.AtTop);
        return null;
    }

    private static string AccessText(Scene s, FloorAccess a)
    {
        string upper = $"Level {s.Levels.Count - a.Upper}", lower = $"Level {s.Levels.Count - a.Lower}";
        return a.Kind == AccessKind.Stairs ? $"{a.Number}: stairs / ramp between {upper} and {lower}"
            : $"{a.Number}: a drop from {upper} down to {lower} (one way)";
    }

    /// <summary>Brings the other end of a way into view (on its level, when one level is shown alone).</summary>
    private void GoToEnd(FloorAccess a, bool top)
    {
        int level = top ? a.Upper : a.Lower;
        if (ActiveLevel >= 0) PickLevelAlone(level);
        var v = top ? a.Top : a.Bottom;
        var o = OffsetAt(v.Z);
        _cx = v.X + o.X; _cy = v.Y + o.Y;
        _hoverAccess = a;
        InvalidateVisual();
    }

    private void PickLevelAlone(int level)
    {
        SetLevel(level);
        LevelPicked?.Invoke();
    }

    /// <summary>Where a way's end is drawn (control pixels): for the UI tests.</summary>
    internal Point? BadgePoint(int number, bool top)
        => _badges.Where(b => b.Way.Number == number && b.AtTop == top).Select(b => (Point?)b.Box.Center).FirstOrDefault();
}
