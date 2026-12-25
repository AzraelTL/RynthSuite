using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using DungeonPatrolOptions = RynthCore.Plugin.RynthAi.DungeonPatrolOptions;
using PatrolCoverage = RynthCore.Plugin.RynthAi.PatrolCoverage;

namespace RynthNav.RouteEditor;

/// <summary>Small modal dialogs: yes/no, and one line of text.</summary>
internal static class Dialogs
{
    public static async Task<bool> Confirm(Window owner, string title, string text, string yes = "Yes", string no = "Cancel")
    {
        bool result = false;
        var w = Shell(title, 440);
        var ok = new Button { Content = yes, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = no, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => { result = true; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Content = Body(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, ok, cancel);
        LastDialog = w;
        await w.ShowDialog(owner);
        LastDialog = null;
        return result;
    }

    public static async Task<string?> AskText(Window owner, string title, string initial)
    {
        string? result = null;
        var w = Shell("RynthNav Route Editor (beta)", 480);
        var box = new TextBox { Text = initial, MinWidth = 400 };
        var ok = new Button { Content = "OK", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = true };
        ok.Click += (_, _) => { result = box.Text; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { result = box.Text; w.Close(); } };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        w.Content = Body(panel, ok, cancel);
        w.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        LastDialog = w;
        await w.ShowDialog(owner);
        LastDialog = null;
        return result;
    }

    /// <summary>The Dungeon Patrol's options (RynthAi's own, with its limits). Null = cancelled.</summary>
    public static async Task<DungeonPatrolOptions?> Patrol(Window owner, EditorSettings st, string about)
    {
        DungeonPatrolOptions? result = null;
        var w = Shell("Build a patrol route", 500);
        var inv = CultureInfo.InvariantCulture;
        var coverage = new ComboBox
        {
            ItemsSource = new[] { "Whole dungeon", "Loops only", "Everything (every dead end)", "Sweep (near enough to see it all)" },
            SelectedIndex = Math.Clamp(st.PatrolCoverage, 0, 3), HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        TextBox Num(double v) => new() { Text = v.ToString("0.##", inv) };
        var dead = Num(st.PatrolDeadEnds);
        var wall = Num(st.PatrolWall);
        var look = Num(st.PatrolLookIn);
        var sight = Num(st.PatrolSight);
        var hazards = new CheckBox { Content = "Avoid lava / acid floors", IsChecked = st.PatrolAvoidHazards };
        var portals = new CheckBox { Content = "Keep clear of portals (Atlas: at their cell's middle)", IsChecked = st.PatrolAvoidPortals };
        sight.IsEnabled = coverage.SelectedIndex == 3;
        coverage.SelectionChanged += (_, _) => sight.IsEnabled = coverage.SelectedIndex == 3;

        Control Line(string label, Control field)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("210,*") };
            g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(field, 1);
            g.Children.Add(field);
            return g;
        }
        var panel = new StackPanel { Spacing = 7 };
        panel.Children.Add(new TextBlock { Text = about, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(Line("Coverage", coverage));
        panel.Children.Add(Line("Skip dead ends of up to (cells)", dead));
        panel.Children.Add(Line("Keep from walls (m)", wall));
        panel.Children.Add(Line("Look into rooms at least (m)", look));
        panel.Children.Add(Line("Sweep: sight distance (m)", sight));
        panel.Children.Add(hazards);
        panel.Children.Add(portals);

        var ok = new Button { Content = "Build patrol", MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = true };
        ok.Click += (_, _) =>
        {
            double Read(TextBox b, double fallback) => double.TryParse(b.Text, NumberStyles.Float, inv, out double v) && double.IsFinite(v) ? v : fallback;
            var o = new DungeonPatrolOptions
            {
                Coverage = (PatrolCoverage)Math.Max(coverage.SelectedIndex, 0),
                MaxDeadEndCells = (int)Math.Round(Math.Clamp(Read(dead, st.PatrolDeadEnds), 0, 1000)),
                WallClearance = Read(wall, st.PatrolWall),
                LookInRoomMeters = Read(look, st.PatrolLookIn),
                SightMeters = Read(sight, st.PatrolSight),
                AvoidHazardFloors = hazards.IsChecked == true,
            }.Clamped();
            st.PatrolCoverage = (int)o.Coverage; st.PatrolDeadEnds = o.MaxDeadEndCells; st.PatrolWall = o.WallClearance;
            st.PatrolLookIn = o.LookInRoomMeters; st.PatrolSight = o.SightMeters; st.PatrolAvoidHazards = o.AvoidHazardFloors;
            st.PatrolAvoidPortals = portals.IsChecked == true;
            result = o;
            w.Close();
        };
        cancel.Click += (_, _) => w.Close();
        w.Content = Body(panel, ok, cancel);
        LastDialog = w;
        await w.ShowDialog(owner);
        LastDialog = null;
        return result;
    }

    /// <summary>The patrol or text dialog now open (the UI tests press its buttons).</summary>
    internal static Window? LastDialog { get; private set; }

    public static async Task Info(Window owner, string title, string text)
    {
        var w = Shell(title, 520);
        var ok = new Button { Content = "OK", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true };
        ok.Click += (_, _) => w.Close();
        w.Content = Body(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas,monospace") }, ok);
        LastDialog = w;
        await w.ShowDialog(owner);
        LastDialog = null;
    }

    private static Window Shell(string title, double width) => new()
    {
        Title = title, Width = width, SizeToContent = SizeToContent.Height, CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
    };

    private static Control Body(Control content, params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) row.Children.Add(b);
        var p = new StackPanel { Margin = new Thickness(16), Spacing = 14 };
        p.Children.Add(content);
        p.Children.Add(row);
        return p;
    }
}

/// <summary>The editor's own settings (%LOCALAPPDATA%\RynthNav.RouteEditor\settings.json).</summary>
internal sealed class EditorSettings
{
    public string DatFolder { get; set; } = "";
    public string LastMap { get; set; } = "";
    public int Kind { get; set; }           // 0 auto, 1 outdoor, 2 dungeon
    public int Area { get; set; }           // radius: 0 one landblock, 1 3x3, 2 5x5
    public bool AutoPath { get; set; }
    public bool ShowMesh { get; set; } = true;
    public bool ShowObjects { get; set; } = true;
    public bool ShowMarkers { get; set; } = true;
    public bool ShowGrid { get; set; } = true;
    public bool ShowLabels { get; set; } = true;
    public bool ShowAccess { get; set; } = true;
    public bool KeepInside { get; set; } = true;
    public double Width { get; set; } = 1480;
    public double Height { get; set; } = 920;
    public bool Maximized { get; set; }
    public double PauseSeconds { get; set; } = 3;
    public string LastChat { get; set; } = "";
    public int PatrolCoverage { get; set; }
    public int PatrolDeadEnds { get; set; } = 10;
    public double PatrolWall { get; set; } = 1.0;
    public double PatrolLookIn { get; set; } = 10;
    public double PatrolSight { get; set; } = 20;
    public bool PatrolAvoidHazards { get; set; } = true;
    public bool PatrolAvoidPortals { get; set; } = true;

    private static string File => Path.Combine(Program.SettingsDir, "settings.json");

    public static EditorSettings Load()
    {
        try
        {
            if (System.IO.File.Exists(File))
                return JsonSerializer.Deserialize<EditorSettings>(System.IO.File.ReadAllText(File)) ?? new EditorSettings();
        }
        catch (Exception ex) { Program.Log("settings unreadable: " + ex.Message); }
        return new EditorSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Program.SettingsDir);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Program.Log("settings not saved: " + ex.Message); }
    }
}
