using System.Numerics;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthNav.RouteEditor;

/// <summary>
/// The route being edited: RynthAi's own nav model (type + points, NS/EW/Z), with undo/redo.
/// Every change goes through <see cref="Change"/> so it can be undone.
/// </summary>
internal sealed class RouteDoc
{
    public NavRouteType Type { get; private set; } = NavRouteType.Circular;
    public List<NavPoint> Points { get; private set; } = new();
    public string? FilePath { get; set; }
    public bool Dirty { get; set; }
    public event Action? Changed;

    private readonly List<(NavRouteType, List<NavPoint>)> _undo = new(), _redo = new();
    private const int UndoLimit = 300;

    public string Name => FilePath == null ? "untitled" : Path.GetFileNameWithoutExtension(FilePath);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    private (NavRouteType, List<NavPoint>) Snapshot() => (Type, Points.Select(NavMath.Clone).ToList());

    /// <summary>Records the route as it is (for undo), then runs the change.</summary>
    public void Change(Action<RouteDoc> edit)
    {
        _undo.Add(Snapshot());
        if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
        _redo.Clear();
        edit(this);
        Dirty = true;
        Changed?.Invoke();
    }

    /// <summary>For a drag: one undo step for the whole move, taken when it starts.</summary>
    public void BeginLiveChange()
    {
        _undo.Add(Snapshot());
        if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
        _redo.Clear();
    }

    public void LiveChanged() { Dirty = true; Changed?.Invoke(); }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Add(Snapshot());
        (Type, Points) = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Dirty = true;
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        _undo.Add(Snapshot());
        (Type, Points) = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Dirty = true;
        Changed?.Invoke();
        return true;
    }

    public void SetType(NavRouteType t) => Type = t;

    /// <summary>Replaces everything (a new or opened file): no undo across it.</summary>
    public void Reset(NavRouteType type, List<NavPoint> points, string? path)
    {
        Type = type == NavRouteType.Follow ? NavRouteType.Circular : type;
        Points = points;
        FilePath = path;
        Dirty = false;
        _undo.Clear(); _redo.Clear();
        Changed?.Invoke();
    }

    public NavRouteParser ToParser() => new() { RouteType = Type, Points = Points.Select(NavMath.Clone).ToList() };

    /// <summary>
    /// Writes the route as a uTank2 NAV 1.2 file: to a temporary file, then moved into place. The
    /// file it replaces is kept as &lt;name&gt;.nav.bak (RynthAi lists only *.nav).
    /// </summary>
    public void Save(string path)
    {
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string tmp = full + ".tmp";
        File.WriteAllLines(tmp, ToParser().ToLines());
        // Read it back with RynthAi's reader before it replaces anything.
        var back = NavRouteParser.Load(tmp);
        if (back.LoadWarning != null || back.Points.Count != Points.Count)
        {
            try { File.Delete(tmp); } catch { }
            throw new IOException("the written route didn't read back: " + (back.LoadWarning ?? $"{back.Points.Count} of {Points.Count} points"));
        }
        if (File.Exists(full)) File.Copy(full, full + ".bak", overwrite: true);
        File.Move(tmp, full, overwrite: true);
        FilePath = full;
        Dirty = false;
        Changed?.Invoke();
    }

    /// <summary>Route length in metres along its points (and back to the start for a circular one).</summary>
    public double Length(uint lb)
    {
        double len = 0;
        for (int i = 1; i < Points.Count; i++) len += NavMath.Dist2D(NavMath.Local(lb, Points[i - 1]), NavMath.Local(lb, Points[i]));
        if (Type == NavRouteType.Circular && Points.Count > 2) len += NavMath.Dist2D(NavMath.Local(lb, Points[^1]), NavMath.Local(lb, Points[0]));
        return len;
    }

    public static NavPoint NewPoint(uint lb, Vector3 local, NavPointType type = NavPointType.Point)
    {
        var p = new NavPoint { Type = type };
        NavMath.Set(lb, p, local);
        if (type is NavPointType.PortalNPC or NavPointType.Npc)
        {
            p.ObjectClass = type == NavPointType.PortalNPC ? 14 : 37;
            p.IsTie = true;
            p.PortalExitNS = p.NS; p.PortalExitEW = p.EW; p.PortalExitZ = p.Z;
        }
        if (type == NavPointType.Pause) p.PauseTimeMs = 3000;
        if (type == NavPointType.Jump) p.JumpMs = 500;
        return p;
    }
}
