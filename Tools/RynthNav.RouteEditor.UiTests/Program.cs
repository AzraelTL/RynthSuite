using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthNav.RouteEditor;
using Point = Avalonia.Point;

// The Route Editor's real window, driven by mouse and keys on Avalonia's headless platform.
string temp = Path.Combine(Path.GetTempPath(), $"routeeditor-uitest-{Environment.ProcessId}");
string frames = args.Length > 0 ? args[0] : temp;
Directory.CreateDirectory(temp);
Directory.CreateDirectory(frames);
Environment.SetEnvironmentVariable("ROUTEEDITOR_HOME", Path.Combine(temp, "home"));   // never the real settings

AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();

int pass = 0, fail = 0;
void Check(bool ok, string what) { if (ok) pass++; else fail++; Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}"); }

void Pump(int ms = 60)
{
    var sw = Stopwatch.StartNew();
    do { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); } while (sw.ElapsedMilliseconds < ms);
}
bool PumpUntil(Func<bool> cond, int timeoutMs)
{
    var sw = Stopwatch.StartNew();
    while (!cond()) { if (sw.ElapsedMilliseconds > timeoutMs) return false; Dispatcher.UIThread.RunJobs(); Thread.Sleep(15); }
    return true;
}

var w = new MainWindow(null) { Width = 1500, Height = 950 };
w.Show();
Pump(200);
Check(PumpUntil(() => w.MapBox.ItemsSource != null, 30000), "the Atlas loads into the Map box");
Pump(300);
var map = (MapView)w.MapHost.Child!;
RouteDoc route = map.Route;

void Frame(string name)
{
    try
    {
        using var bmp = w.CaptureRenderedFrame();
        bmp?.Save(Path.Combine(frames, name + ".png"));
    }
    catch (Exception ex) { Console.WriteLine($"  (frame {name}: {ex.Message})"); }
}
Point OnWindow(Control c, Point p) => c.TranslatePoint(p, w) ?? p;
Point MapPt(Vector3 v) => OnWindow(map, map.ScreenOf(v));
void Click(Point p, MouseButton b = MouseButton.Left, RawInputModifiers m = RawInputModifiers.None)
{
    w.MouseMove(p, m); Pump(20);
    w.MouseDown(p, b, m); Pump(20);
    w.MouseUp(p, b, m); Pump(40);
}
void ClickControl(Control c) => Click(OnWindow(c, new Point(c.Bounds.Width / 2, c.Bounds.Height / 2)));
void Key(Key k, RawInputModifiers m = RawInputModifiers.None)
{
    w.KeyPress(k, m, PhysicalKey.None, null); Pump(20);
    w.KeyRelease(k, m, PhysicalKey.None, null); Pump(40);
}

Console.WriteLine("load a dungeon through the Map box");
w.MapBox.Text = "Rithwic Crypt";
ClickControl(w.LoadBtn);
Check(PumpUntil(() => map.Scene != null, 30000), "Load shows a map");
var s = map.Scene!;
Check(s.Kind == SceneKind.Dungeon && s.Landblock == 0x01CD, $"it's dungeon 01CD ({s.Title})");
Check(w.LevelBox.ItemCount == s.Levels.Count + 1 && w.LevelBox.IsEnabled, $"level picker: {w.LevelBox.ItemCount} rows");
Pump(200);
Frame("01-loaded");

Console.WriteLine("where the portal drops you in");
var arrival = s.Markers.FirstOrDefault(m => m.Type == "Arrival");
Check(arrival != null && arrival.Name.Contains("Rithwic Crypt"), $"an Arrive marker for the entrance portal ({arrival?.Name})");
if (arrival != null)
{
    string hovered = "";
    void OnHover(string t) => hovered = t;
    map.HoverText += OnHover;
    w.MouseMove(OnWindow(map, map.ScreenOf(arrival.Pos))); Pump(150);
    map.HoverText -= OnHover;
    Check(hovered.StartsWith("Arrival: from Rithwic Crypt"), $"hovering it names it: {hovered.Split("    ")[0]}");
    Frame("01b-arrival");
}

Console.WriteLine("draw: click five floors of the top level");
int top = s.Levels.Count - 1;
var floors = s.Floors.Where(f => f.Level == top && !f.Sloped && (f.MaxX - f.MinX) > 3 && (f.MaxY - f.MinY) > 3).ToList();
var start = floors.OrderBy(f => f.MinX + f.MinY).First();
Vector3 Mid(FloorPoly f) => new((f.MinX + f.MaxX) / 2, (f.MinY + f.MaxY) / 2, f.MinZ);
var targets = new List<Vector3> { Mid(start) };
while (targets.Count < 5)
{
    var last = targets[^1];
    var next = floors.Select(Mid).Where(v => targets.All(t => Vector3.Distance(t, v) > 4))
                     .Where(v => s.PickGround(v.X, v.Y, v.Z, top).OnFloor)
                     .OrderBy(v => Vector3.Distance(v, last)).First();
    targets.Add(next);
}
foreach (var t in targets) Click(MapPt(t));
Check(route.Points.Count == 5, $"5 clicks made {route.Points.Count} points");
Check(route.Points.All(p => { var v = NavMath.Local(0x01CD, p); return s.PickGround(v.X, v.Y, v.Z, -1).OnFloor; }), "every point stands on a floor");
Check(map.Selected == 4, $"the last one is selected ({map.Selected + 1})");
Check(route.Dirty, "the route is marked changed");
Check(w.Title?.Contains('*') == true, $"title shows unsaved: {w.Title}");
Check(w.PointList.ItemCount == 5, $"the list has {w.PointList.ItemCount} rows");
Pump(100);
Frame("02-drawn");

Console.WriteLine("drag point 3, then undo");
var before = NavMath.Local(0x01CD, route.Points[2]);
var p3 = MapPt(before);
w.MouseMove(p3); Pump(20);
w.MouseDown(p3, MouseButton.Left); Pump(20);
for (int k = 1; k <= 5; k++) { w.MouseMove(new Point(p3.X + 4 * k, p3.Y)); Pump(20); }
w.MouseUp(new Point(p3.X + 20, p3.Y), MouseButton.Left); Pump(60);
var after = NavMath.Local(0x01CD, route.Points[2]);
Check(after.X > before.X + 0.5f && route.Points.Count == 5, $"dragged {after.X - before.X:0.0} m east, still 5 points");
w.PointList.Focus();   // keys go to the window, not a text box
Key(Avalonia.Input.Key.Z, RawInputModifiers.Control);
var undone = NavMath.Local(0x01CD, route.Points[2]);
Check(Vector3.Distance(undone, before) < 0.01f, "Ctrl+Z puts it back (one undo for the whole drag)");

Console.WriteLine("select point 2, Delete, undo");
Click(MapPt(NavMath.Local(0x01CD, route.Points[1])));
Check(map.Selected == 1, $"clicking point 2 selects it ({map.Selected + 1})");
Key(Avalonia.Input.Key.Delete);
Check(route.Points.Count == 4, $"Delete removes it ({route.Points.Count} left)");
Key(Avalonia.Input.Key.Z, RawInputModifiers.Control);
Check(route.Points.Count == 5, "Ctrl+Z brings it back");
Key(Avalonia.Input.Key.Y, RawInputModifiers.Control);
Check(route.Points.Count == 4, "Ctrl+Y deletes it again");
Key(Avalonia.Input.Key.Z, RawInputModifiers.Control);

Console.WriteLine("Ctrl+click a leg inserts a point in it");
var a = NavMath.Local(0x01CD, route.Points[0]); var b = NavMath.Local(0x01CD, route.Points[1]);
Click(MapPt(Vector3.Lerp(a, b, 0.5f)), MouseButton.Left, RawInputModifiers.Control);
Check(route.Points.Count == 6 && map.Selected == 1, $"6 points, the new one is point 2 ({route.Points.Count}, selected {map.Selected + 1})");
var ins = NavMath.Local(0x01CD, route.Points[1]);
Check(Geo2(ins, a, b) < 0.3, "it lies on the leg");

Console.WriteLine("right click a point opens its menu");
Click(MapPt(NavMath.Local(0x01CD, route.Points[3])), MouseButton.Right);
Pump(150);
var menu = map.LastMenu;
Check(menu != null && menu.IsOpen, "a menu is open");
var headers = menu?.Items.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? "").ToList() ?? new();
Check(headers.Any(h => h.StartsWith("Point 4")) && headers.Contains("Delete point") && headers.Contains("Change to"), $"items: {string.Join(" | ", headers)}");
var change = menu?.Items.OfType<MenuItem>().FirstOrDefault(m => (m.Header as string) == "Change to");
var toPortal = change?.Items.OfType<MenuItem>().FirstOrDefault(m => (m.Header as string)?.StartsWith("Portal") == true);
toPortal?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
menu?.Close();
Pump(80);
Check(route.Points[3].Type == NavPointType.PortalNPC && route.Points[3].ObjectClass == 14, "Change to > Portal makes point 4 a portal step");
Check(map.Selected == 3 && w.PointEditor.Children.OfType<Control>().Any(c => c is Grid g && g.Children.OfType<TextBlock>().Any(t => t.Text == "Portal name")), "the point panel asks for the portal's name");
var nameRow = w.PointEditor.Children.OfType<Grid>().First(g => g.Children.OfType<TextBlock>().Any(t => t.Text == "Portal name"));
var nameBox = nameRow.Children.OfType<TextBox>().First();
nameBox.Focus(); Pump(20);
nameBox.Text = "Surface";
Key(Avalonia.Input.Key.Enter);
Check(route.Points[3].TargetName == "Surface", $"typing a name + Enter sets it ('{route.Points[3].TargetName}')");
Pump(100);
Frame("03-portal-step");

Console.WriteLine("levels, route type, auto-path");
w.PointList.Focus();
w.LevelBox.SelectedIndex = 2;   // the second row from the top
Pump(60);
Check(map.ActiveLevel == s.Levels.Count - 2, $"picking row 2 shows level index {map.ActiveLevel}");
Frame("04-level");
Key(Avalonia.Input.Key.Home);
Check(map.ActiveLevel == -1, "Home shows all levels");
// The legend on the map, and the floors spread side by side.
Click(OnWindow(map, map.LegendPoint(top - 1)));
Check(map.ActiveLevel == top - 1 && w.LevelBox.SelectedIndex == 2, $"a legend click looks at that level alone (box row {w.LevelBox.SelectedIndex})");
int shown = route.Points.Count;
Click(OnWindow(map, map.LegendPoint(top - 1)));
Check(map.ActiveLevel == -1 && route.Points.Count == shown, "clicking it again shows all levels, and adds no point");
Click(OnWindow(map, map.SpreadPoint));
Pump(60);
Check(map.Spread && w.SpreadBox.IsChecked == true, "the legend's Spread floors row spreads them (box ticked)");
var lower = s.Floors.Where(f => f.Level == top - 1 && !f.Sloped && (f.MaxX - f.MinX) > 3 && (f.MaxY - f.MinY) > 3).Select(Mid)
    .First(v => route.Points.All(p => Vector3.Distance(NavMath.Local(0x01CD, p), v) > 4));
map.Select(route.Points.Count - 1);
Pump(40);
Click(MapPt(lower));
var placed = NavMath.Local(0x01CD, route.Points[^1]);
Check(route.Points.Count == shown + 1 && Vector3.Distance(placed, lower) < 0.5f, $"a click on the lower plan puts the point on that floor ({placed} for {lower})");
Frame("04-spread");
Key(Avalonia.Input.Key.Z, RawInputModifiers.Control);
Key(Avalonia.Input.Key.X);
Check(!map.Spread && w.SpreadBox.IsChecked == false, "X puts them back");
w.SpreadBox.IsChecked = true;
Pump(40);
w.LevelBox.SelectedIndex = 1;
Pump(40);
Check(!map.Spread && map.ActiveLevel == top && w.SpreadBox.IsChecked == false, "picking a level leaves the spread view");
Key(Avalonia.Input.Key.Home);
w.RouteTypeBox.SelectedIndex = 1;
Pump(40);
Check(route.Type == NavRouteType.Linear, "route type box sets Linear");
Key(Avalonia.Input.Key.Z, RawInputModifiers.Control);
Check(route.Type == NavRouteType.Circular && w.RouteTypeBox.SelectedIndex == 0, "and undo puts Circular back (box too)");
if (s.Pathing != null)
{
    w.AutoPathBox.IsChecked = true;
    Pump(30);
    map.Select(route.Points.Count - 1);
    var far = s.Floors.Where(f => f.Level == top && !f.Sloped).Select(Mid)
        .Where(v => s.PickGround(v.X, v.Y, v.Z, top).OnFloor)
        .OrderByDescending(v => Vector3.Distance(v, NavMath.Local(0x01CD, route.Points[^1]))).First();
    int n0 = route.Points.Count;
    Click(MapPt(far));
    int added = route.Points.Count - n0;
    Check(added >= 2, $"Auto-path: one click far away added {added} points (the corners on the way)");
    var iss = RouteCheck.Run(s, route.Type, route.Points);
    int blocked = 0;
    for (int i = n0 - 1; i < route.Points.Count - 1; i++) if (iss.Legs[i] != null) blocked++;
    Check(blocked == 0, $"the auto-path legs run into nothing ({blocked} blocked)");
    w.AutoPathBox.IsChecked = false;
    Pump(100);
    Frame("05-autopath");
}

Console.WriteLine("save");
string file = Path.Combine(temp, "uitest.nav");
route.Save(file);
Pump(40);
var back = NavRouteParser.Load(file);
Check(back.LoadWarning == null && back.Points.Count == route.Points.Count, $"saved and read back: {back.Points.Count} points");
Check(back.Points[3].Type == NavPointType.PortalNPC && back.Points[3].TargetName == "Surface", "the portal step survives the file");
Check(!route.Dirty && w.Title?.Contains('*') == false, $"title is clean after saving: {w.Title}");

Console.WriteLine("patrol, pause and chat");
w.PointList.Focus();
route.Reset(NavRouteType.Linear, new(), null);
map.Select(-1);
Pump(60);
T Dialog<T>(Func<T, bool> match) where T : Control => Dialogs.LastDialog!.GetVisualDescendants().OfType<T>().First(match);
void Press(string text)
{
    var btn = Dialog<Button>(x => (x.Content as string) == text);
    btn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    Pump(80);
}
ClickControl(w.PatrolBtn);
Pump(60);
Check(Dialogs.LastDialog != null, "with an empty route and nothing selected, Patrol opens its options at once");
Press("Cancel");
Check(Dialogs.LastDialog == null && route.Points.Count == 0, "Cancel builds nothing");
ClickControl(w.PatrolBtn);
Check(PumpUntil(() => Dialogs.LastDialog != null, 5000), "and again");
Frame("06-patrol-options");
Press("Build patrol");
Check(PumpUntil(() => route.Points.Count > 20, 60000), $"a patrol is built: {route.Points.Count} points");
Pump(300);
int lap = route.Points.Count, doorway = route.Points.Count(p => p.Doorway);
Check(route.Type == NavRouteType.Circular, "it's a Circular route");
Check(doorway > 0, $"{doorway} doorway points");
var piss = RouteCheck.Run(s, route.Type, route.Points);
Check(piss.Legs.Count(l => l != null) == 0, $"no leg of it runs into a wall or object ({piss.Legs.Count(l => l != null)})");
Frame("07-patrol");

map.Select(2); Pump(60);
ClickControl(w.PauseBtn);
Check(PumpUntil(() => Dialogs.LastDialog != null, 5000), "+ Pause asks for the seconds");
Dialog<TextBox>(_ => true).Text = "7.5";
Press("OK");
Check(route.Points.Count == lap + 1 && route.Points[3].Type == NavPointType.Pause && route.Points[3].PauseTimeMs == 7500, "a 7.5 s pause goes in after point 3");
ClickControl(w.ChatBtn);
Check(PumpUntil(() => Dialogs.LastDialog != null, 5000), "+ Chat command asks for the line");
Dialog<TextBox>(_ => true).Text = "/ra nav stop";
Press("OK");
Check(route.Points.Count == lap + 2 && route.Points[4].Type == NavPointType.Chat && route.Points[4].ChatCommand == "/ra nav stop", "the chat command follows it");
Pump(100);
Frame("08-pause-chat");

map.Select(0); Pump(40);
ClickControl(w.PatrolBtn);
Check(PumpUntil(() => Dialogs.LastDialog != null, 5000), "Patrol with a selected point goes straight to the options");
Press("Build patrol");
Check(PumpUntil(() => Dialogs.LastDialog == null && w.PatrolBtn.IsEnabled, 60000), "rebuilt");
Pump(200);
Check(route.Points.Count(p => p.Type == NavPointType.Pause && p.PauseTimeMs == 7500) == 1 && route.Points.Count(p => p.Type == NavPointType.Chat && p.ChatCommand == "/ra nav stop") == 1, "the rebuild keeps the pause and the chat command");
int pi = route.Points.FindIndex(p => p.Type == NavPointType.Pause);
Check(pi > 0 && route.Points[pi + 1].Type == NavPointType.Chat, "still in their order");

string pfile = Path.Combine(temp, "patrol.nav");
route.FilePath = pfile;
w.PointList.Focus();
Key(Avalonia.Input.Key.S, RawInputModifiers.Control);
Pump(150);
var saved = NavRouteParser.Load(pfile);
Check(saved.Points.Count == route.Points.Count && saved.Points.Any(p => p.Type == NavPointType.Pause) && saved.Points.Any(p => p.Type == NavPointType.Chat), "pause and chat survive the file");
var entry = RynthCore.Plugin.RynthAi.DunRouteSidecar.Match(temp, pfile, saved, out _);
Check(entry != null && entry.Landblock == 0x01CD && entry.Doorways.Count == route.Points.Count(p => p.Doorway), $"RynthAi finds its doorway points beside it ({entry?.Doorways.Count})");

Console.WriteLine("clear all");
int had = route.Points.Count;
ClickControl(w.ClearBtn);
Check(PumpUntil(() => Dialogs.LastDialog != null, 5000), "Clear all asks first");
Press("Cancel");
Check(route.Points.Count == had, "Cancel keeps the points");
ClickControl(w.ClearBtn);
Check(PumpUntil(() => Dialogs.LastDialog != null, 5000), "and again");
Press("Clear");
Check(route.Points.Count == 0, $"Clear removes all {had} points");
Check(route.Undo() && route.Points.Count == had, "undo brings them back");
Pump(100);

Console.WriteLine("inside the walls, and the numbered ways between floors");
{
    w.PointList.Focus();
    route.Reset(NavRouteType.Linear, new(), null);
    map.Select(-1);
    Key(Avalonia.Input.Key.D); Key(Avalonia.Input.Key.Home); Key(Avalonia.Input.Key.F); Pump(150);
    // A spot on the map with no floor at any height, next to one with a floor.
    var inFloor = targets[0];
    Vector3 outsideSpot = default;
    for (float dx = 2; dx < 200 && outsideSpot == default; dx += 1)
    {
        var c = new Vector3(inFloor.X - dx, inFloor.Y, inFloor.Z);
        if (!s.FloorsAt(c.X, c.Y).Any() && !s.Mesh.Any(m => RynthNav.TownNet.Geo.InsideXY(m, c.X, c.Y)) && map.ScreenOf(c).X > 200) outsideSpot = c;
    }
    Check(outsideSpot != default, $"found a spot outside the walls ({outsideSpot.X:0.0}, {outsideSpot.Y:0.0})");
    Click(MapPt(outsideSpot));
    Check(route.Points.Count == 0, "a click outside the walls adds no point");
    Click(MapPt(inFloor));
    Check(route.Points.Count == 1, "a click on a floor adds one");
    var held = NavMath.Local(0x01CD, route.Points[0]);
    Point from = MapPt(held), to = MapPt(outsideSpot);
    w.MouseMove(from); Pump(20);
    w.MouseDown(from, MouseButton.Left); Pump(20);
    w.MouseMove(to); Pump(40);
    w.MouseUp(to, MouseButton.Left); Pump(60);
    var now = NavMath.Local(0x01CD, route.Points[0]);
    Check(s.PickGround(now.X, now.Y, now.Z, -1).OnFloor, $"dragging a point outside leaves it on a floor ({now.X:0.0}, {now.Y:0.0})");
    w.MiInside.IsChecked = false; map.KeepInside = false; map.Select(-1); Pump(40);
    int had2 = route.Points.Count;
    Click(MapPt(outsideSpot));
    Check(route.Points.Count == had2 + 1, "with the rule switched off it can go anywhere");
    map.KeepInside = true; w.MiInside.IsChecked = true;

    Check(s.Accesses.Count > 0, $"{s.Accesses.Count} numbered ways between floors: " + string.Join(", ", s.Accesses.Select(a => $"{a.Number} {a.Kind} {s.Levels.Count - a.Upper}-{s.Levels.Count - a.Lower}")));
    Check(s.Accesses.All(a => a.Upper > a.Lower && a.Top.Z > a.Bottom.Z), "each goes from a higher level to a lower one");
    route.Reset(NavRouteType.Linear, new(), null);
    map.Select(-1); w.PointList.Focus();
    Key(Avalonia.Input.Key.X); Pump(200);
    var way = s.Accesses[0];
    Check(map.BadgePoint(way.Number, true) != null && map.BadgePoint(way.Number, false) != null, "both ends of way 1 carry its number");
    if (map.BadgePoint(way.Number, true) is Point bp) { w.MouseMove(OnWindow(map, bp)); Pump(120); }
    Frame("09-ways-spread");
    Key(Avalonia.Input.Key.N); Pump(100);
    Check(map.BadgePoint(way.Number, true) == null, "N hides the numbers");
    Key(Avalonia.Input.Key.N); Key(Avalonia.Input.Key.X); Pump(150);
}

Console.WriteLine("beta");
Check(w.Title?.Contains("(beta)") == true, $"the title says beta: {w.Title}");
ClickControl(w.BetaBadge);
Check(PumpUntil(() => Dialogs.LastDialog != null, 5000), "the BETA badge explains it");
Frame("10-beta");
Press("OK");

Console.WriteLine("outdoor 3x3");
w.AreaBox.SelectedIndex = 1;
w.MapBox.Text = "C98C";
ClickControl(w.LoadBtn);
Check(PumpUntil(() => map.Scene is { Kind: SceneKind.Outdoor }, 30000), "C98C loads as outdoors");
Check(map.Scene?.Land.Count == 9, $"{map.Scene?.Land.Count} landblocks of land");
ClickControl(w.PatrolBtn);
Pump(80);
Check(Dialogs.LastDialog != null, "outdoors Patrol says why not");
Press("OK");
Check(Dialogs.LastDialog == null, "and builds nothing");
Pump(150);
Frame("06-outdoor");

w.Close();
Pump(100);
Console.WriteLine($"{pass} passed, {fail} failed; frames in {frames}");
try { Directory.Delete(Path.Combine(temp, "home"), true); } catch { }
return fail == 0 ? 0 : 1;

static double Geo2(Vector3 p, Vector3 a, Vector3 b)
{
    var d = new Vector2(b.X - a.X, b.Y - a.Y);
    float t = Math.Clamp(Vector2.Dot(new Vector2(p.X - a.X, p.Y - a.Y), d) / d.LengthSquared(), 0, 1);
    return Vector2.Distance(new Vector2(p.X, p.Y), new Vector2(a.X + d.X * t, a.Y + d.Y * t));
}
