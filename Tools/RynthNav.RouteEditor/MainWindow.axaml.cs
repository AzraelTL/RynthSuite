using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RynthCore.Install;
using RynthCore.Plugin.RynthAi.LegacyUi;
using DunRouteSidecar = RynthCore.Plugin.RynthAi.DunRouteSidecar;

namespace RynthNav.RouteEditor;

public partial class MainWindow : Window
{
    private readonly EditorSettings _settings = EditorSettings.Load();
    private readonly MapView _map = new();
    private readonly RouteDoc _route = new();
    private readonly string _navDir = Path.Combine(RynthInstallPaths.CoreDir, "NavData");
    // RynthAi's routes; with no Rynth on this PC, a folder in Documents.
    private readonly string _profilesDir = Directory.Exists(RynthInstallPaths.RynthAiDir)
        ? Path.Combine(RynthInstallPaths.RynthAiDir, "NavProfiles")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Rynth Routes");
    private DatSet? _dats;
    private AtlasIndex _atlas = new();
    private SceneLoader? _loader;
    private readonly PatrolBuilder _patrol = new();
    private bool _loading, _syncing, _closeOk;
    private DispatcherTimer? _messageTimer;

    public MainWindow() : this(null) { }

    public MainWindow(string? openFile)
    {
        InitializeComponent();
        MapHost.Child = _map;
        _map.Route = _route;
        Width = _settings.Width; Height = _settings.Height;
        if (_settings.Maximized) WindowState = WindowState.Maximized;

        _route.Changed += OnRouteChanged;
        _map.SelectionChanged += () => { SelectRow(); BuildPointEditor(); SyncLevelBox(); };
        _map.LevelPicked += SyncLevelBox;
        _map.SpreadChanged += () => { SpreadBox.IsChecked = _map.Spread; SyncLevelBox(); };
        _map.HoverText += t => StatusText.Text = t;
        _map.Message += Flash;
        _map.AskText = (title, init) => Dialogs.AskText(this, title, init);
        _map.PatrolFrom += async spot => await BuildPatrol(spot, "It starts at the spot you picked.");
        _map.StepWanted += async type => await AddStep(type);

        WireMenu();
        WireToolbar();
        KeyDown += OnKey;
        KeyUp += (_, e) => { if (e.Key == Key.Space) _map.SpaceDown = false; };
        Closing += OnClosing;
        Opened += async (_, _) => await StartUp(openFile);
        UpdateTitle();
        BuildPointEditor();
        OnRouteChanged();
    }

    // ── Start ────────────────────────────────────────────────────────────

    private async Task StartUp(string? openFile)
    {
        _atlas = await Task.Run(() => AtlasIndex.Load(Path.Combine(_navDir, "locations.json")));
        MapBox.ItemsSource = _atlas.Choices.Select(c => c.Text).ToList();
        string folder = _settings.DatFolder.Length > 0 && DatSet.HasDats(_settings.DatFolder)
            ? _settings.DatFolder
            : DatSet.CandidateFolders().FirstOrDefault(DatSet.HasDats) ?? "";
        if (!OpenDats(folder))
        {
            Flash("Choose the folder with client_cell_1.dat and client_portal.dat (File > AC dat folder)");
            return;
        }
        Flash(_atlas.Status);
        if (openFile != null) await OpenRoute(openFile);
        else if (_settings.LastMap.Length > 0)
        {
            MapBox.Text = _settings.LastMap;
            await LoadMap();
        }
    }

    private bool OpenDats(string folder)
    {
        if (folder.Length == 0) return false;
        var d = DatSet.Open(folder, out string err);
        if (d == null) { Flash(err); return false; }
        _dats?.Dispose();
        _dats = d;
        _loader = new SceneLoader(d, _atlas, _navDir);
        _settings.DatFolder = folder;
        return true;
    }

    // ── Menu, toolbar ────────────────────────────────────────────────────

    private void WireMenu()
    {
        MiNew.Click += async (_, _) => { if (await OkToDiscard()) { _route.Reset(NavRouteType.Circular, new(), null); _map.Select(-1); } };
        MiOpen.Click += async (_, _) => await OpenRouteDialog();
        MiSave.Click += async (_, _) => await Save(false);
        MiSaveAs.Click += async (_, _) => await Save(true);
        MiFolder.Click += (_, _) =>
        {
            try { Directory.CreateDirectory(_profilesDir); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_profilesDir}\"") { UseShellExecute = true }); }
            catch (Exception ex) { Flash(ex.Message); }
        };
        MiDats.Click += async (_, _) => await ChooseDatFolder();
        MiExit.Click += (_, _) => Close();
        MiUndo.Click += (_, _) => Undo();
        MiRedo.Click += (_, _) => Redo();
        MiDelete.Click += (_, _) => _map.DeleteSelected();
        MiReverse.Click += (_, _) => { if (_route.Points.Count > 1) _route.Change(d => d.Points.Reverse()); };
        MiThin.Click += (_, _) => Thin();
        MiSnap.Click += (_, _) => SnapAll();
        MiClear.Click += async (_, _) => await ClearRoute();
        ClearBtn.Click += async (_, _) => await ClearRoute();
        MiPatrol.Click += async (_, _) => await Patrol();
        MiPause.Click += async (_, _) => await AddStep(NavPointType.Pause);
        MiChat.Click += async (_, _) => await AddStep(NavPointType.Chat);
        MiFit.Click += (_, _) => _map.Fit();
        MiFitRoute.Click += (_, _) => _map.FitRoute();

        void Toggle(MenuItem mi, bool initial, Action<bool> set)
        {
            mi.IsChecked = initial;
            set(initial);
            mi.Click += (_, _) => { set(mi.IsChecked); _map.InvalidateVisual(); };
        }
        Toggle(MiMesh, _settings.ShowMesh, v => { _map.ShowMesh = v; _settings.ShowMesh = v; });
        Toggle(MiObjects, _settings.ShowObjects, v => { _map.ShowObjects = v; _settings.ShowObjects = v; });
        Toggle(MiDomes, false, v => _map.ShowDomes = v);
        Toggle(MiAccess, _settings.ShowAccess, v => { _map.ShowAccess = v; _settings.ShowAccess = v; });
        Toggle(MiInside, _settings.KeepInside, v => { _map.KeepInside = v; _settings.KeepInside = v; });
        Toggle(MiMarkers, _settings.ShowMarkers, v => { _map.ShowMarkers = v; _settings.ShowMarkers = v; });
        Toggle(MiGrid, _settings.ShowGrid, v => { _map.ShowGrid = v; _settings.ShowGrid = v; });
        Toggle(MiLabels, _settings.ShowLabels, v => { _map.ShowLabels = v; _settings.ShowLabels = v; });

        MiKeys.Click += async (_, _) => await Dialogs.Info(this, "Mouse and keys", KeysHelp);
        MiNotes.Click += async (_, _) => await Dialogs.Info(this, "What this map holds", MapNotes());
        MiBeta.Click += async (_, _) => await Dialogs.Info(this, "About this beta", BetaText());
        BetaBadge.Click += async (_, _) => await Dialogs.Info(this, "About this beta", BetaText());
    }

    private async Task ClearRoute()
    {
        if (_route.Points.Count > 0 && await Dialogs.Confirm(this, "Clear the route", $"Remove all {_route.Points.Count} points? (Undo brings them back.)", "Clear"))
        { _route.Change(d => d.Points.Clear()); _map.Select(-1); }
    }

    private static string BetaText() =>
        $"RynthNav Route Editor, beta {typeof(MainWindow).Assembly.GetName().Version}\n\n" +
        "This is new. Routes drawn or built here have had little testing in game:\n" +
        "watch a character walk a new route before you leave it on it.\n" +
        "Patrol here doesn't see doors, creatures or things the server places,\n" +
        "and portals are only approximately placed.\n\n" +
        "Saving over a route keeps the old one as <name>.nav.bak.\n\n" +
        "Using Rynth? Send problems with the report button in game,\n" +
        "and start the report with \"Route editor\".";

    private const string KeysHelp =
        "Map\n" +
        "  left click          add a point after the selected one (Draw)\n" +
        "                      (dungeons: only on a floor, inside the walls)\n" +
        "  click a point       select it; drag to move it\n" +
        "  Ctrl + click a leg  put a point in that leg\n" +
        "  right click         menu: delete, change type, portal / NPC step\n" +
        "                      at an Atlas place, pause, chat, recall, jump,\n" +
        "                      patrol from here\n" +
        "  right / middle drag or Space + drag   pan\n" +
        "  wheel               zoom at the cursor\n\n" +
        "Keys\n" +
        "  D / S       Draw / Select tool        A   Auto-path on/off\n" +
        "  Del         delete the selected point  Esc  select nothing\n" +
        "  Tab         next point (Shift: back)   Alt+Up / Alt+Down  move it\n" +
        "  PgUp/PgDn   dungeon level up / down    Home  all levels\n" +
        "              (or click a level in the legend on the map)\n" +
        "  X           spread the floors side by side\n" +
        "  U           outline the ceiling domes left off\n" +
        "  N           numbers on the stairs and drops between floors\n" +
        "              (right-click one to go to its other end)\n" +
        "  F / R       fit the map / the route    + / -  zoom\n" +
        "  T           build a patrol route (dungeons)\n" +
        "  W / C       add a pause / a chat command after the selected point\n" +
        "  M O K G L   navmesh, objects, places, grid, labels\n" +
        "              (places include the green \"Arrive\" rings: where\n" +
        "              portals drop you into the dungeon)\n" +
        "  Ctrl+Z / Ctrl+Y undo / redo   Ctrl+S save   Ctrl+O open   Ctrl+N new\n\n" +
        "Drawing\n" +
        "  New points stand on the floor under the cursor: the selected dungeon\n" +
        "  level's (or, with all levels shown, the floor nearest the previous\n" +
        "  point's height); outdoors the land, or a building's floor.\n" +
        "  Red legs run into a wall or object; an orange ring marks a point off\n" +
        "  the floor or off RynthNav's walkable ground. Hover for the reason.\n\n" +
        "Files\n" +
        "  uTank2 NAV 1.2 (.nav), as RynthAi reads them from RynthAi\\NavProfiles.\n" +
        "  Saving over a file keeps the old one as <name>.nav.bak.";

    private string MapNotes()
    {
        var s = _map.Scene;
        if (s == null) return "No map loaded.";
        var lines = new List<string> { s.Title, $"{s.Kind}, landblock {s.Landblock:X4}", "" };
        lines.AddRange(s.Notes);
        lines.Add($"{s.Floors.Count} floor polygons, {s.Solids.Count(o => !o.IsObject)} wall polygons, {s.Solids.Count(o => o.IsObject)} object shapes, {s.Doors.Count} doorways, {s.Markers.Count} Atlas places");
        if (s.HasLevels) lines.Add("levels: " + string.Join(", ", s.Levels.Select(l => $"{l.Label} [{l.Floors} floors]")));
        lines.Add("");
        lines.Add($"dats: {_dats?.Folder}");
        lines.Add($"navmesh tiles: {_navDir}");
        lines.Add($"routes: {_profilesDir}");
        return string.Join("\n", lines);
    }

    private void WireToolbar()
    {
        KindBox.SelectedIndex = Math.Clamp(_settings.Kind, 0, 2);
        AreaBox.SelectedIndex = Math.Clamp(_settings.Area, 0, 2);
        AutoPathBox.IsChecked = _settings.AutoPath;
        _map.AutoPath = _settings.AutoPath;
        LoadBtn.Click += async (_, _) => await LoadMap();
        MapBox.KeyUp += async (_, e) => { if (e.Key == Key.Enter) await LoadMap(); };
        MapBox.DropDownClosed += async (_, _) =>
        {
            if (MapBox.SelectedItem is string s && s.Length > 0 && !_loading) { MapBox.Text = s; await LoadMap(); }
        };
        KindBox.SelectionChanged += (_, _) => _settings.Kind = KindBox.SelectedIndex;
        AreaBox.SelectionChanged += (_, _) => _settings.Area = AreaBox.SelectedIndex;
        DrawBtn.Click += (_, _) => SetTool(EditTool.Draw);
        SelectBtn.Click += (_, _) => SetTool(EditTool.Select);
        AutoPathBox.IsCheckedChanged += (_, _) =>
        {
            _map.AutoPath = AutoPathBox.IsChecked == true;
            _settings.AutoPath = _map.AutoPath;
            if (_map.AutoPath && _map.Scene is { Pathing: null }) Flash("Auto-path needs RynthNav's baked navmesh, and this map has none");
        };
        LevelBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _map.Scene == null) return;
            int k = LevelBox.SelectedIndex;
            _map.SetLevel(k <= 0 ? -1 : _map.Scene.Levels.Count - k);
        };
        SpreadBox.IsCheckedChanged += (_, _) => { if ((SpreadBox.IsChecked == true) != _map.Spread) _map.SetSpread(SpreadBox.IsChecked == true); };
        RouteTypeBox.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            var t = RouteTypeBox.SelectedIndex switch { 1 => NavRouteType.Linear, 2 => NavRouteType.Once, _ => NavRouteType.Circular };
            if (t != _route.Type) _route.Change(d => d.SetType(t));
        };
        PointList.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            int i = PointList.SelectedIndex;
            _map.Select(i);
            if (i >= 0) EnsureVisible(i);
        };
        PointList.DoubleTapped += (_, _) => { if (PointList.SelectedIndex >= 0) _map.CenterOn(PointList.SelectedIndex); };
        UpBtn.Click += (_, _) => MoveSelected(-1);
        DownBtn.Click += (_, _) => MoveSelected(+1);
        DelBtn.Click += (_, _) => _map.DeleteSelected();
        NextIssueBtn.Click += (_, _) => NextIssue();
        PatrolBtn.Click += async (_, _) => await Patrol();
        PauseBtn.Click += async (_, _) => await AddStep(NavPointType.Pause);
        ChatBtn.Click += async (_, _) => await AddStep(NavPointType.Chat);
    }

    private void SetTool(EditTool t)
    {
        _map.Tool = t;
        DrawBtn.IsChecked = t == EditTool.Draw;
        SelectBtn.IsChecked = t == EditTool.Select;
    }

    private void EnsureVisible(int i) { /* the map keeps its view; double-click a row to center on it */ }

    // ── Loading a map ────────────────────────────────────────────────────

    private SceneKind? ForcedKind => KindBox.SelectedIndex switch { 1 => SceneKind.Outdoor, 2 => SceneKind.Dungeon, _ => null };

    private async Task LoadMap()
    {
        if (_loading) return;
        if (_loader == null) { Flash("No AC dats open: File > AC dat folder"); return; }
        string text = MapBox.Text ?? "";
        var req = MapGuess.FromText(text, _atlas, _loader, ForcedKind, out string err);
        if (req == null) { Flash(err); return; }
        if (await LoadScene(req.Value)) _settings.LastMap = text.Trim();
    }

    private async Task<bool> LoadScene(MapRequest req)
    {
        if (_loader == null) return false;
        _loading = true;
        LoadBtn.IsEnabled = false;
        Flash($"Loading {req.Why}...", 0);
        try
        {
            int radius = AreaBox.SelectedIndex;
            var loader = _loader;
            var sw = Stopwatch.StartNew();
            var scene = await Task.Run(() => loader.Load(req.Landblock, req.Kind, radius));
            _map.SetScene(scene);
            FillLevels(scene);
            OnRouteChanged();
            UpdateTitle();
            Flash($"{scene.Title}: {string.Join("; ", scene.Notes)} ({sw.ElapsedMilliseconds} ms)");
            OutsideCheck();
            return true;
        }
        catch (Exception ex)
        {
            Program.Log($"load {req.Landblock:X4} {req.Kind}: {ex}");
            Flash($"Couldn't load {req.Landblock:X4}: {ex.Message}");
            return false;
        }
        finally
        {
            _loading = false;
            LoadBtn.IsEnabled = true;
        }
    }

    private void FillLevels(Scene s)
    {
        _syncing = true;
        var items = new List<string> { s.HasLevels ? $"All levels ({s.Levels.Count})" : "One level" };
        // The picker lists the top level first (row k is level Count - k); the scene keeps them bottom up.
        if (s.HasLevels) items.AddRange(Enumerable.Reverse(s.Levels).Select(l => l.Label));
        LevelBox.ItemsSource = items;
        LevelBox.SelectedIndex = 0;
        LevelBox.IsEnabled = s.HasLevels;
        SpreadBox.IsEnabled = s.HasLevels;
        _syncing = false;
    }

    /// <summary>A route whose points are mostly off this map: say so (it may be from another one).</summary>
    private void OutsideCheck()
    {
        var s = _map.Scene;
        if (s == null || _route.Points.Count == 0) return;
        int outside = _route.Points.Count(p =>
        {
            var v = NavMath.Local(s.Landblock, p);
            return v.X < s.MinX - 30 || v.X > s.MaxX + 30 || v.Y < s.MinY - 30 || v.Y > s.MaxY + 30;
        });
        if (outside > _route.Points.Count / 2) Flash($"{outside} of the route's {_route.Points.Count} points are off this map: it may belong to another one");
    }

    private async Task ChooseDatFolder()
    {
        var start = await StorageProvider.TryGetFolderFromPathAsync(_dats?.Folder ?? @"C:\");
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "The folder with client_cell_1.dat and client_portal.dat", SuggestedStartLocation = start, AllowMultiple = false,
        });
        string? path = picked.FirstOrDefault()?.TryGetLocalPath();
        if (path == null) return;
        if (!DatSet.HasDats(path)) { Flash($"No client_cell_1.dat + client_portal.dat in {path}"); return; }
        if (OpenDats(path)) { Flash($"Dats: {path}"); _settings.Save(); }
    }

    // ── Route files ──────────────────────────────────────────────────────

    private async Task<bool> OkToDiscard()
    {
        if (!_route.Dirty || _route.Points.Count == 0) return true;
        return await Dialogs.Confirm(this, "Unsaved route", $"'{_route.Name}' has changes that aren't saved. Discard them?", "Discard");
    }

    private async Task OpenRouteDialog()
    {
        if (!await OkToDiscard()) return;
        Directory.CreateDirectory(_profilesDir);
        var start = await StorageProvider.TryGetFolderFromPathAsync(_route.FilePath != null ? Path.GetDirectoryName(_route.FilePath)! : _profilesDir);
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a nav route", AllowMultiple = false, SuggestedStartLocation = start,
            FileTypeFilter = new[] { new FilePickerFileType("Nav routes (*.nav)") { Patterns = new[] { "*.nav" } }, FilePickerFileTypes.All },
        });
        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path != null) await OpenRoute(path);
    }

    private async Task OpenRoute(string path)
    {
        NavRouteParser nav;
        try { nav = NavRouteParser.Load(path); }
        catch (Exception ex) { Flash($"Can't read {path}: {ex.Message}"); return; }
        if (nav.RouteType == NavRouteType.Follow) { Flash("That's a Follow nav (follow a character): it has no points to edit"); return; }
        if (nav.Points.Count == 0 && nav.LoadWarning != null) { Flash(nav.LoadWarning); return; }
        // The doorway points RynthAi keeps beside the patrols it saved: put back, so saving keeps them.
        var doors = DunRouteSidecar.Match(Path.GetDirectoryName(Path.GetFullPath(path))!, path, nav, out _);
        if (doors != null) DunRouteSidecar.Apply(nav, doors);

        // Keep the map if the route is on it; else find the map it was made in.
        var s = _map.Scene;
        bool fits = s != null && nav.Points.Count > 0 && nav.Points.Count(p =>
        {
            var v = NavMath.Local(s.Landblock, p);
            bool inBox = v.X >= s.MinX - 20 && v.X <= s.MaxX + 20 && v.Y >= s.MinY - 20 && v.Y <= s.MaxY + 20;
            return inBox && (s.Kind == SceneKind.Outdoor || s.PickGround(v.X, v.Y, v.Z, -1).OnFloor);
        }) >= nav.Points.Count * 0.6;
        if (!fits && _dats != null && _loader != null && nav.Points.Count > 0)
        {
            var dats = _dats; var loader = _loader; var pts = nav.Points;
            Flash("Finding the map this route was made in...", 0);
            var req = await Task.Run(() => MapGuess.ForRoute(pts, dats, loader));
            MapBox.Text = req.Kind == SceneKind.Dungeon && _atlas.DungeonName(req.Landblock) is { Length: > 0 } dn ? dn : $"{req.Landblock:X4}";
            await LoadScene(req);
        }
        _route.Reset(nav.RouteType, nav.Points, Path.GetFullPath(path));
        _map.Select(-1);
        _map.FitRoute();
        UpdateTitle();
        Flash(nav.LoadWarning ?? $"Opened {Path.GetFileName(path)}: {nav.Points.Count} points ({nav.RouteType})");
    }

    private async Task<bool> Save(bool askName)
    {
        string? path = _route.FilePath;
        if (askName || path == null)
        {
            Directory.CreateDirectory(_profilesDir);
            var start = await StorageProvider.TryGetFolderFromPathAsync(path != null ? Path.GetDirectoryName(path)! : _profilesDir);
            string suggested = path != null ? Path.GetFileName(path) : SafeName(_map.Scene?.Title ?? "route") + ".nav";
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save the nav route", SuggestedStartLocation = start, SuggestedFileName = suggested, DefaultExtension = "nav",
                ShowOverwritePrompt = true,
                FileTypeChoices = new[] { new FilePickerFileType("Nav route (*.nav)") { Patterns = new[] { "*.nav" } } },
            });
            path = file?.TryGetLocalPath();
            if (path == null) return false;
            if (!path.EndsWith(".nav", StringComparison.OrdinalIgnoreCase)) path += ".nav";
        }
        try
        {
            _route.Save(path);
            UpdateTitle();
            string? doorProblem = RecordDoorways(path);
            Flash($"Saved {_route.Points.Count} points to {path}" + (File.Exists(path + ".bak") ? " (the old file is <name>.nav.bak)" : "")
                  + (doorProblem != null ? $". {doorProblem}" : ""));
            return true;
        }
        catch (Exception ex)
        {
            Program.Log($"save {path}: {ex}");
            Flash($"Not saved: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// A .nav has no field for RynthAi's doorway points (walked straight, on a short reach): RynthAi
    /// lists them in .rynthai-routes.json beside the routes it saves. A dungeon route saved here that
    /// carries any (a patrol) goes in that list the same way. Returns what went wrong, if anything.
    /// </summary>
    private string? RecordDoorways(string path)
    {
        string full = Path.GetFullPath(path), folder = Path.GetDirectoryName(full)!, name = Path.GetFileName(full);
        var s = _map.Scene;
        if (s is not { Kind: SceneKind.Dungeon }) return null;
        bool has = _route.Points.Any(p => p.Doorway);
        if (!has && !DunRouteSidecar.Read(folder, out _).Any(e => e.File.Equals(name, StringComparison.OrdinalIgnoreCase))) return null;
        return DunRouteSidecar.Record(folder, name, File.ReadAllBytes(full), s.Landblock, _route.ToParser(), out string? problem) ? null : problem;
    }

    // ── Patrol, pause, chat ──────────────────────────────────────────────

    private bool OnThisMap(NavPoint p)
    {
        var s = _map.Scene;
        if (s == null) return false;
        var v = NavMath.Local(s.Landblock, p);
        return v.X >= s.MinX - 20 && v.X <= s.MaxX + 20 && v.Y >= s.MinY - 20 && v.Y <= s.MaxY + 20 && s.PickGround(v.X, v.Y, v.Z, -1).OnFloor;
    }

    /// <summary>Patrol from the selected point, else the route's first one, else the dungeon's main part.
    /// The options open at once: pressing the button always shows something.</summary>
    private async Task Patrol()
    {
        var s = _map.Scene;
        if (s == null) { await Dialogs.Info(this, "Patrol", "Load a dungeon first (type its name or landblock in the Map box)."); return; }
        int i = _map.Selected >= 0 ? _map.Selected : 0;
        Vector3? start = i < _route.Points.Count && OnThisMap(_route.Points[i]) ? NavMath.Local(s.Landblock, _route.Points[i]) : null;
        await BuildPatrol(start, start != null ? $"It starts at point {i + 1}." : null);
    }

    private async Task BuildPatrol(Vector3? start, string? startText)
    {
        var s = _map.Scene;
        if (s == null || _dats == null || _loading) return;
        if (s.Kind != SceneKind.Dungeon) { await Dialogs.Info(this, "Patrol", "Patrol is RynthAi's Dungeon Patrol: it works in dungeons. Load one first."); return; }
        if (start is { } at && !s.PickGround(at.X, at.Y, at.Z, -1).OnFloor) { await Dialogs.Info(this, "Patrol", "There's no floor there: pick a spot on the dungeon's floor."); return; }

        bool sameMap = _route.Points.Count > 0 && _route.Points.Count(OnThisMap) > _route.Points.Count / 2;
        // A route from another map isn't part of this one: its patrol starts a new route.
        if (_route.Points.Count > 0 && !sameMap && !await OkToDiscard()) return;
        int steps = sameMap ? _route.Points.Count(p => p.Type is NavPointType.Pause or NavPointType.Chat) : 0;
        string about = "The lap RynthAi's Dungeon Patrol walks, as a Circular route. "
            + (startText ?? "It starts in the main part of the dungeon (to choose: select a point, or right-click the floor > Build a patrol from here).")
            + (sameMap ? $"\nReplaces the {_route.Points.Count} points here (Undo brings them back)." : "")
            + (steps > 0 ? $" Your {steps} pause / chat step{(steps == 1 ? " is" : "s are")} kept." : "");
        var options = await Dialogs.Patrol(this, _settings, about);
        if (options == null) { Flash("No patrol built"); return; }
        _settings.Save();

        _loading = true;
        LoadBtn.IsEnabled = PatrolBtn.IsEnabled = false;
        Flash("Building the patrol...", 0);
        try
        {
            string folder = _dats.Folder;
            bool avoidPortals = _settings.PatrolAvoidPortals;
            var sw = Stopwatch.StartNew();
            var r = await Task.Run(() => _patrol.Build(folder, s, start, options, avoidPortals));
            if (!r.Ok) { Flash(r.Error, 20); await Dialogs.Info(this, "No patrol", r.Error); return; }
            if (_map.Scene != s) return;
            int kept = 0;
            if (sameMap)
            {
                kept = PatrolBuilder.CarrySteps(s.Landblock, _route.Points, r.Points);
                _route.Change(d => { d.SetType(NavRouteType.Circular); d.Points.Clear(); d.Points.AddRange(r.Points); });
            }
            else
            {
                _route.Reset(NavRouteType.Circular, new(), null);
                _route.Change(d => d.Points.AddRange(r.Points));
            }
            _map.Select(-1);
            _map.FitRoute();
            Flash($"Patrol: {r.Points.Count} points, {_route.Length(s.Landblock):0} m a lap"
                  + (kept > 0 ? $", {kept} pause / chat step(s) kept" : "")
                  + (r.Notes.Count > 0 ? "; " + string.Join("; ", r.Notes) : "") + $" ({sw.ElapsedMilliseconds} ms)", 20);
        }
        finally
        {
            _loading = false;
            LoadBtn.IsEnabled = PatrolBtn.IsEnabled = true;
        }
    }

    /// <summary>Asks for the pause's length or the chat command, and adds the step after the selected point.</summary>
    private async Task AddStep(NavPointType type)
    {
        if (_map.Scene == null) { Flash("Load a map first"); return; }
        if (type == NavPointType.Pause)
        {
            string? text = await Dialogs.AskText(this, "Pause for how many seconds?", _settings.PauseSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            if (text == null) return;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) || sec <= 0 || sec > 86400) { Flash($"'{text}' isn't a number of seconds"); return; }
            _settings.PauseSeconds = sec;
            _map.AddStep(NavPointType.Pause, p => p.PauseTimeMs = (int)Math.Round(sec * 1000));
        }
        else
        {
            string? cmd = await Dialogs.AskText(this, "Chat command, as typed in game (e.g. /ra start, or something to say)", _settings.LastChat);
            if (string.IsNullOrWhiteSpace(cmd)) return;
            _settings.LastChat = cmd.Trim();
            _map.AddStep(NavPointType.Chat, p => p.ChatCommand = cmd.Trim());
        }
    }

    private static string SafeName(string text)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(text.Select(c => bad.Contains(c) ? ' ' : c).ToArray()).Trim();
        return s.Length == 0 ? "route" : s.Length > 60 ? s[..60].TrimEnd() : s;
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        _settings.Maximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal) { _settings.Width = Width; _settings.Height = Height; }
        _settings.Save();
        if (_closeOk || !_route.Dirty || _route.Points.Count == 0) { _patrol.Dispose(); _dats?.Dispose(); return; }
        e.Cancel = true;
        if (await Dialogs.Confirm(this, "Unsaved route", $"'{_route.Name}' has changes that aren't saved. Close anyway?", "Close"))
        {
            _closeOk = true;
            Close();
        }
    }

    // ── Route changes ────────────────────────────────────────────────────

    private void OnRouteChanged()
    {
        var s = _map.Scene;
        _map.Issues = s != null ? RouteCheck.Run(s, _route.Type, _route.Points) : null;
        if (_map.Selected >= _route.Points.Count) _map.Select(_route.Points.Count - 1);
        _syncing = true;
        RouteTypeBox.SelectedIndex = _route.Type switch { NavRouteType.Linear => 1, NavRouteType.Once => 2, _ => 0 };
        _syncing = false;
        SyncList();
        BuildPointEditor();
        UpdateTitle();
        _map.InvalidateVisual();

        RouteName.Text = _route.Name + (_route.Dirty ? " *" : "");
        if (s == null) { RouteStats.Text = $"{_route.Points.Count} points · load a map to see them"; IssueBox.IsVisible = false; return; }
        int actions = _route.Points.Count(p => !NavRouteParser.IsPlainWaypoint(p.Type));
        RouteStats.Text = $"{_route.Points.Count} points{(actions > 0 ? $" ({actions} actions)" : "")} · {_route.Length(s.Landblock):0} m · {_route.Type}"
                        + (_route.FilePath != null ? $"\n{_route.FilePath}" : "\nnot saved yet");
        var iss = _map.Issues!;
        int legs = iss.Legs.Count(l => l != null), pts = iss.Points.Count(p => p != null);
        IssueBox.IsVisible = legs + pts > 0;
        if (legs + pts > 0)
        {
            var parts = new List<string>();
            if (legs > 0) parts.Add($"{legs} leg{(legs == 1 ? "" : "s")} run into a wall or object (red)");
            if (pts > 0) parts.Add($"{pts} point{(pts == 1 ? "" : "s")} off the floor or the walkable ground (orange)");
            IssueText.Text = string.Join("\n", parts);
        }
    }

    private readonly System.Collections.ObjectModel.ObservableCollection<string> _rows = new();

    /// <summary>The list shows the map's selected point.</summary>
    private void SelectRow()
    {
        _syncing = true;
        PointList.SelectedIndex = _map.Selected;
        if (_map.Selected >= 0) PointList.ScrollIntoView(_map.Selected);
        _syncing = false;
    }

    /// <summary>The point rows, updated in place (only rows that changed are replaced).</summary>
    private void SyncList()
    {
        _syncing = true;
        if (PointList.ItemsSource != _rows) PointList.ItemsSource = _rows;
        var iss = _map.Issues;
        var rows = new List<string>(_route.Points.Count);
        for (int i = 0; i < _route.Points.Count; i++)
        {
            var p = _route.Points[i];
            string warn = iss != null && ((i < iss.Points.Length && iss.Points[i] != null) || (i < iss.Legs.Length && iss.Legs[i] != null)) ? "!" : " ";
            string kind = p.Type switch
            {
                NavPointType.Point => "", NavPointType.Checkpoint => "chk ",
                _ => MapView.StepText(p) + "  ",
            };
            // Which floor, as the map's legend numbers them.
            string floor = _map.Scene is { HasLevels: true } sc ? $"L{sc.Levels.Count - sc.LevelOf((float)(p.Z * NavMath.ZScale) + 0.3f),-3}" : "";
            rows.Add($"{warn}{i + 1,4}  {floor}{kind}{NavMath.Loc(p.NS, p.EW)}  z{p.Z * NavMath.ZScale,6:0.0}");
        }
        while (_rows.Count > rows.Count) _rows.RemoveAt(_rows.Count - 1);
        for (int i = 0; i < rows.Count; i++)
        {
            if (i >= _rows.Count) _rows.Add(rows[i]);
            else if (_rows[i] != rows[i]) _rows[i] = rows[i];
        }
        _syncing = false;
        SelectRow();
    }

    private void MoveSelected(int by)
    {
        int i = _map.Selected, j = i + by;
        if (i < 0 || j < 0 || j >= _route.Points.Count) return;
        _route.Change(d => (d.Points[i], d.Points[j]) = (d.Points[j], d.Points[i]));
        _map.Select(j);
    }

    private void NextIssue()
    {
        var iss = _map.Issues;
        if (iss == null) return;
        int n = _route.Points.Count, start = _map.Selected;
        for (int k = 1; k <= n; k++)
        {
            int i = ((start < 0 ? -1 : start) + k + n) % n;
            if ((i < iss.Points.Length && iss.Points[i] != null) || (i < iss.Legs.Length && iss.Legs[i] != null))
            {
                _map.Select(i);
                _map.CenterOn(i);
                Flash($"point {i + 1}: " + (iss.Points[i] ?? $"the leg after it {iss.Legs[i]}"));
                return;
            }
        }
    }

    /// <summary>Drops plain points that sit on the straight line between their neighbours (within 0.4 m, same height).</summary>
    private void Thin()
    {
        var s = _map.Scene;
        if (s == null || _route.Points.Count < 3) return;
        int before = _route.Points.Count;
        _route.Change(d =>
        {
            for (int i = d.Points.Count - 2; i >= 1; i--)
            {
                var p = d.Points[i];
                if (p.Type != NavPointType.Point || d.Points[i - 1].Type != NavPointType.Point || d.Points[i + 1].Type != NavPointType.Point) continue;
                Vector3 a = NavMath.Local(s.Landblock, d.Points[i - 1]), b = NavMath.Local(s.Landblock, d.Points[i + 1]), v = NavMath.Local(s.Landblock, p);
                float off = TownNet.Geo.DistToSegXY(a.X, a.Y, b.X, b.Y, v.X, v.Y);
                float zLine = a.Z + (b.Z - a.Z) * 0.5f;
                if (off < 0.4f && MathF.Abs(v.Z - zLine) < 0.75f && NavMath.Dist2D(a, b) < 60 && !RouteCheck.Blocked(s, a, b, out _, out _))
                    d.Points.RemoveAt(i);
            }
        });
        Flash($"Thinned: {before - _route.Points.Count} points dropped (undo brings them back)");
    }

    /// <summary>Every walked point onto the floor under it (nearest its own height).</summary>
    private void SnapAll()
    {
        var s = _map.Scene;
        if (s == null || _route.Points.Count == 0) return;
        int moved = 0;
        _route.Change(d =>
        {
            foreach (var p in d.Points)
            {
                if (RouteCheck.IsInPlace(p.Type)) continue;
                var v = NavMath.Local(s.Landblock, p);
                var g = s.PickGround(v.X, v.Y, v.Z, -1);
                if (g.OnFloor && MathF.Abs(g.Z - v.Z) > 0.01f) { v.Z = g.Z; NavMath.Set(s.Landblock, p, v); moved++; }
            }
        });
        Flash($"{moved} points put on their floor");
    }

    // ── Point editor ─────────────────────────────────────────────────────

    private void BuildPointEditor()
    {
        PointEditor.Children.Clear();
        int i = _map.Selected;
        if (i < 0 || i >= _route.Points.Count)
        {
            PointEditor.Children.Add(new TextBlock
            {
                Text = _map.Scene == null ? "Load a map, then click on it to draw the route."
                     : "Click on the map to add points (Draw). Click a point to edit it here.",
                TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray,
            });
            return;
        }
        var p = _route.Points[i];
        PointEditor.Children.Add(new TextBlock { Text = $"Point {i + 1} of {_route.Points.Count}", FontWeight = FontWeight.SemiBold });

        var type = new ComboBox { ItemsSource = MapView.TypeChoices.Select(t => t.Item1).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
        int ti = Array.FindIndex(MapView.TypeChoices, t => t.Item2 == p.Type);
        type.SelectedIndex = ti;
        if (ti < 0) type.PlaceholderText = p.Type.ToString();
        type.SelectionChanged += (_, _) => { if (type.SelectedIndex >= 0) _map.SetType(i, MapView.TypeChoices[type.SelectedIndex].Item2); };
        PointEditor.Children.Add(Row("Type", type));

        PointEditor.Children.Add(Row("Loc", Field(NavMath.Loc(p.NS, p.EW), v =>
        {
            if (!NavMath.TryParseLoc(v, out double ns, out double ew)) { Flash("type it as 12.345N, 67.890E"); return false; }
            _route.Change(d => { d.Points[i].NS = ns; d.Points[i].EW = ew; });
            return true;
        })));
        PointEditor.Children.Add(Row("Height (m)", Field((p.Z * NavMath.ZScale).ToString("0.00", CultureInfo.InvariantCulture), v =>
        {
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double z)) return false;
            _route.Change(d => d.Points[i].Z = z / NavMath.ZScale);
            return true;
        })));
        var s = _map.Scene;
        if (s != null)
        {
            var local = NavMath.Local(s.Landblock, p);
            var g = s.PickGround(local.X, local.Y, local.Z, -1);
            var floorBtn = new Button { Content = g.OnFloor ? $"Put on the floor (z {g.Z:0.0})" : "No floor under it", IsEnabled = g.OnFloor && MathF.Abs(g.Z - local.Z) > 0.01f };
            floorBtn.Click += (_, _) => _route.Change(d => { var v = local; v.Z = g.Z; NavMath.Set(s.Landblock, d.Points[i], v); });
            PointEditor.Children.Add(new TextBlock
            {
                Text = $"local {local.X:0.0}, {local.Y:0.0}" + (g.Cell != 0 ? $"   cell {g.Cell:X8}" : "") + (s.HasLevels ? $"   {s.Levels[s.LevelOf(local.Z + 0.3f)].Label}" : ""),
                Foreground = Brushes.Gray, FontSize = 11,
            });
            PointEditor.Children.Add(floorBtn);
        }

        switch (p.Type)
        {
            case NavPointType.Pause:
                PointEditor.Children.Add(Row("Seconds", Field((p.PauseTimeMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture), v =>
                {
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) || sec < 0) return false;
                    _route.Change(d => d.Points[i].PauseTimeMs = (int)Math.Round(sec * 1000));
                    return true;
                })));
                break;
            case NavPointType.Chat:
                PointEditor.Children.Add(Row("Command", Field(p.ChatCommand, v => { _route.Change(d => d.Points[i].ChatCommand = v); return true; })));
                break;
            case NavPointType.Recall:
                PointEditor.Children.Add(Row("Spell id", Field(p.SpellId.ToString(CultureInfo.InvariantCulture), v =>
                {
                    if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id <= 0) return false;
                    _route.Change(d => d.Points[i].SpellId = id);
                    return true;
                })));
                PointEditor.Children.Add(new TextBlock { Text = "1635 Lifestone Recall · 2645 Portal Recall · 48 Primary Portal Recall", Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap });
                break;
            case NavPointType.Jump:
                PointEditor.Children.Add(Row("Heading °", Field(p.JumpHeading.ToString("0.#", CultureInfo.InvariantCulture), v =>
                {
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double h)) return false;
                    _route.Change(d => d.Points[i].JumpHeading = ((h % 360) + 360) % 360);
                    return true;
                })));
                PointEditor.Children.Add(Row("Hold (ms)", Field(p.JumpMs.ToString("0", CultureInfo.InvariantCulture), v =>
                {
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) || ms < 0 || ms > 1000) return false;
                    _route.Change(d => d.Points[i].JumpMs = ms);
                    return true;
                })));
                var shift = new CheckBox { Content = "Shift (walk) jump", IsChecked = p.JumpShift };
                shift.IsCheckedChanged += (_, _) => _route.Change(d => d.Points[i].JumpShift = shift.IsChecked == true);
                PointEditor.Children.Add(shift);
                if (i + 1 < _route.Points.Count && s != null)
                {
                    var face = new Button { Content = "Face the next point" };
                    face.Click += (_, _) =>
                    {
                        var a = NavMath.Local(s.Landblock, _route.Points[i]);
                        var b = NavMath.Local(s.Landblock, _route.Points[i + 1]);
                        double h = (Math.Atan2(b.X - a.X, b.Y - a.Y) * 180 / Math.PI + 360) % 360;
                        _route.Change(d => d.Points[i].JumpHeading = Math.Round(h, 1));
                    };
                    PointEditor.Children.Add(face);
                }
                break;
            case NavPointType.PortalNPC:
            case NavPointType.Npc:
            case NavPointType.OpenVendor:
                PointEditor.Children.Add(Row(p.Type == NavPointType.PortalNPC ? "Portal name" : "NPC name", Field(p.TargetName, v =>
                {
                    _route.Change(d => d.Points[i].TargetName = v.Trim());
                    return true;
                })));
                if (p.Type != NavPointType.OpenVendor)
                {
                    PointEditor.Children.Add(Row("Object class", Field(p.ObjectClass.ToString(CultureInfo.InvariantCulture), v =>
                    {
                        if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int c)) return false;
                        _route.Change(d => d.Points[i].ObjectClass = c);
                        return true;
                    })));
                    bool atPoint = Math.Abs(p.PortalExitNS - p.NS) < 1e-6 && Math.Abs(p.PortalExitEW - p.EW) < 1e-6;
                    PointEditor.Children.Add(new TextBlock
                    {
                        Text = $"Object at {NavMath.Loc(p.PortalExitNS, p.PortalExitEW)}" + (atPoint ? " (this point)" : "") +
                               "\nRynthAi uses the nearest object with this name; the spot only tells same-named ones apart.",
                        Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap,
                    });
                    if (!atPoint)
                    {
                        var same = new Button { Content = "Object is at this point" };
                        same.Click += (_, _) => _route.Change(d => { var q = d.Points[i]; q.PortalExitNS = q.NS; q.PortalExitEW = q.EW; q.PortalExitZ = q.Z; });
                        PointEditor.Children.Add(same);
                    }
                    if (string.IsNullOrWhiteSpace(p.TargetName))
                        PointEditor.Children.Add(new TextBlock { Text = "Give it a name: without one RynthAi has nothing to use.", Foreground = Brushes.OrangeRed, FontSize = 11, TextWrapping = TextWrapping.Wrap });
                }
                break;
        }

        var iss = _map.Issues;
        if (iss != null && i < iss.Points.Length && iss.Points[i] is string pw)
            PointEditor.Children.Add(new TextBlock { Text = "⚠ " + pw, Foreground = Brushes.Orange, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        if (iss != null && i < iss.Legs.Length && iss.Legs[i] is string lw)
            PointEditor.Children.Add(new TextBlock { Text = "⚠ the leg to the next point " + lw, Foreground = Brushes.OrangeRed, FontSize = 11, TextWrapping = TextWrapping.Wrap });
    }

    private static Control Row(string label, Control field)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("92,*") };
        var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Gray };
        g.Children.Add(t);
        Grid.SetColumn(field, 1);
        g.Children.Add(field);
        return g;
    }

    /// <summary>A text box that commits on Enter or when it loses focus; a refused value goes back.</summary>
    private TextBox Field(string value, Func<string, bool> commit)
    {
        var box = new TextBox { Text = value };
        string committed = value;
        void Commit()
        {
            string v = box.Text ?? "";
            if (v == committed) return;
            if (commit(v)) committed = v;
            else { Flash($"'{v}' isn't a value that fits here"); box.Text = committed; }
        }
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } else if (e.Key == Key.Escape) { box.Text = committed; e.Handled = true; } };
        box.LostFocus += (_, _) => Commit();
        return box;
    }

    // ── Keys ─────────────────────────────────────────────────────────────

    private void Undo() { if (_route.Undo()) Flash("Undone"); }
    private void Redo() { if (_route.Redo()) Flash("Redone"); }

    private async void OnKey(object? sender, KeyEventArgs e)
    {
        bool ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0, shift = (e.KeyModifiers & KeyModifiers.Shift) != 0, alt = (e.KeyModifiers & KeyModifiers.Alt) != 0;
        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.Z when !shift: Undo(); e.Handled = true; return;
                case Key.Y: case Key.Z when shift: Redo(); e.Handled = true; return;
                case Key.S: e.Handled = true; await Save(shift); return;
                case Key.O: e.Handled = true; await OpenRouteDialog(); return;
                case Key.N: e.Handled = true; MiNew.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); return;
            }
            return;
        }
        // Typing in a box (the map search, a point field): its keys are its own.
        if (e.Source is TextBox || FocusManager?.GetFocusedElement() is TextBox) return;
        if (alt)
        {
            if (e.Key == Key.Up) { MoveSelected(-1); e.Handled = true; }
            else if (e.Key == Key.Down) { MoveSelected(+1); e.Handled = true; }
            return;
        }
        switch (e.Key)
        {
            case Key.Delete: case Key.Back: _map.DeleteSelected(); break;
            case Key.Escape: _map.Select(-1); break;
            case Key.T: e.Handled = true; await Patrol(); return;
            case Key.W: e.Handled = true; await AddStep(NavPointType.Pause); return;
            case Key.C: e.Handled = true; await AddStep(NavPointType.Chat); return;
            case Key.D: SetTool(EditTool.Draw); break;
            case Key.S: SetTool(EditTool.Select); break;
            case Key.A: AutoPathBox.IsChecked = AutoPathBox.IsChecked != true; break;
            case Key.F: _map.Fit(); break;
            case Key.R: _map.FitRoute(); break;
            case Key.M: MiMesh.IsChecked = !MiMesh.IsChecked; _map.ShowMesh = MiMesh.IsChecked; _settings.ShowMesh = MiMesh.IsChecked; _map.InvalidateVisual(); break;
            case Key.O: MiObjects.IsChecked = !MiObjects.IsChecked; _map.ShowObjects = MiObjects.IsChecked; _settings.ShowObjects = MiObjects.IsChecked; _map.InvalidateVisual(); break;
            case Key.K: MiMarkers.IsChecked = !MiMarkers.IsChecked; _map.ShowMarkers = MiMarkers.IsChecked; _settings.ShowMarkers = MiMarkers.IsChecked; _map.InvalidateVisual(); break;
            case Key.G: MiGrid.IsChecked = !MiGrid.IsChecked; _map.ShowGrid = MiGrid.IsChecked; _settings.ShowGrid = MiGrid.IsChecked; _map.InvalidateVisual(); break;
            case Key.L: MiLabels.IsChecked = !MiLabels.IsChecked; _map.ShowLabels = MiLabels.IsChecked; _settings.ShowLabels = MiLabels.IsChecked; _map.InvalidateVisual(); break;
            case Key.OemPlus: case Key.Add: _map.Zoom(1.25); break;
            case Key.OemMinus: case Key.Subtract: _map.Zoom(0.8); break;
            case Key.Tab:
                if (_route.Points.Count > 0)
                {
                    int n = _route.Points.Count, i = _map.Selected;
                    _map.Select(shift ? (i <= 0 ? n - 1 : i - 1) : (i + 1) % n);
                }
                break;
            case Key.X: _map.SetSpread(!_map.Spread); break;
            case Key.N: MiAccess.IsChecked = !MiAccess.IsChecked; _map.ShowAccess = MiAccess.IsChecked; _settings.ShowAccess = MiAccess.IsChecked; _map.InvalidateVisual(); break;
            case Key.U: MiDomes.IsChecked = !MiDomes.IsChecked; _map.ShowDomes = MiDomes.IsChecked; _map.InvalidateVisual(); break;
            case Key.PageUp: StepLevel(-1); break;     // the picker lists the top level first
            case Key.PageDown: StepLevel(+1); break;
            case Key.Home: LevelBox.SelectedIndex = 0; break;
            case Key.Space: _map.SpaceDown = true; break;
            default: return;
        }
        e.Handled = true;
    }

    private void StepLevel(int by)
    {
        if (!LevelBox.IsEnabled) return;
        int count = LevelBox.ItemCount;
        int i = LevelBox.SelectedIndex <= 0 ? 1 : LevelBox.SelectedIndex + by;
        LevelBox.SelectedIndex = Math.Clamp(i, 1, count - 1);
    }

    /// <summary>The picker shows the level the map is on (it follows a selected point to its level).</summary>
    private void SyncLevelBox()
    {
        var s = _map.Scene;
        if (s == null || !s.HasLevels) return;
        int want = _map.ActiveLevel < 0 ? 0 : s.Levels.Count - _map.ActiveLevel;
        if (LevelBox.SelectedIndex == want) return;
        _syncing = true;
        LevelBox.SelectedIndex = want;
        _syncing = false;
    }

    // ── Bits ─────────────────────────────────────────────────────────────

    private void UpdateTitle()
    {
        string map = _map.Scene?.Title ?? "no map";
        Title = $"RynthNav Route Editor (beta) — {_route.Name}{(_route.Dirty ? " *" : "")} — {map}";
    }

    /// <summary>A message on the right of the status bar, cleared after a while (0 = until the next one).</summary>
    private void Flash(string text) => Flash(text, 8);

    private void Flash(string text, int seconds)
    {
        MessageText.Text = text;
        _messageTimer?.Stop();
        if (seconds <= 0) return;
        _messageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        _messageTimer.Tick += (_, _) => { MessageText.Text = ""; _messageTimer?.Stop(); };
        _messageTimer.Start();
    }
}
