using System.Globalization;
using Avalonia;
using Avalonia.Media.Imaging;
using RynthCore.Install;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthNav.RouteEditor;

/// <summary>
/// /render &lt;map&gt; &lt;out.png&gt; [/nav file.nav] [/level n] [/area r] [/size WxH] [/ac folder] [/autopath a,b]
/// draws a map (and a route) exactly as the editor does, to a picture, without a window.
/// &lt;map&gt; is anything the Map box takes, or "auto" with /nav (the map the route was made in).
/// /spread: the floors side by side. /level n: 1 = the top level. /autopath a,b: adds RynthNav's path between route points a and b (1-based) as a route of its own.
/// </summary>
internal static class RenderCli
{
    public static int Run(string[] args)
    {
        int at = Array.FindIndex(args, a => a.Equals("/render", StringComparison.OrdinalIgnoreCase) || a.Equals("--render", StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at + 2 >= args.Length) { Console.WriteLine("usage: /render <map> <out.png> [/nav file] [/level n] [/area r] [/size WxH]"); return 2; }
        string query = args[at + 1], outPng = args[at + 2];
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();

        string folder = Program.Arg(args, "ac") ?? DatSet.CandidateFolders().FirstOrDefault(DatSet.HasDats) ?? "";
        using var dats = DatSet.Open(folder, out string err);
        if (dats == null) { Console.WriteLine(err); return 1; }
        string navDir = Path.Combine(RynthInstallPaths.CoreDir, "NavData");
        var atlas = AtlasIndex.Load(Path.Combine(navDir, "locations.json"));
        var loader = new SceneLoader(dats, atlas, navDir);

        var doc = new RouteDoc();
        string? navPath = Program.Arg(args, "nav");
        NavRouteParser? nav = navPath != null ? NavRouteParser.Load(navPath) : null;
        MapRequest? req = query.Equals("auto", StringComparison.OrdinalIgnoreCase) && nav != null
            ? MapGuess.ForRoute(nav.Points, dats, loader)
            : MapGuess.FromText(query, atlas, loader, null, out err);
        if (req == null) { Console.WriteLine(err); return 1; }
        int radius = int.TryParse(Program.Arg(args, "area"), out int r) ? r : 0;
        var scene = loader.Load(req.Value.Landblock, req.Value.Kind, radius);
        Console.WriteLine($"{scene.Title} ({req.Value.Why}): {string.Join("; ", scene.Notes)}");
        if (scene.HasLevels || scene.Kind == SceneKind.Dungeon)
            foreach (var (l, i) in scene.Levels.Select((l, i) => (l, i)).Reverse())
                Console.WriteLine($"  {(l.Label.Length > 0 ? l.Label : "one level")}: flat floors at " + string.Join(", ",
                    scene.Floors.Where(f => !f.Sloped && f.Level == i).GroupBy(f => MathF.Round(f.MinZ, 1)).OrderBy(g => g.Key).Select(g => $"{g.Key} x{g.Count()}")));

        int w = 1600, h = 1100;
        if (Program.Arg(args, "size") is string sz && sz.Split('x') is [var sw, var sh]) { w = int.Parse(sw, CultureInfo.InvariantCulture); h = int.Parse(sh, CultureInfo.InvariantCulture); }
        var view = new MapView { Route = doc, Width = w, Height = h };
        view.Measure(new Size(w, h));
        view.Arrange(new Rect(0, 0, w, h));
        view.SetScene(scene);
        if (nav != null)
        {
            var pts = nav.Points;
            if (Program.Arg(args, "autopath") is string ap && ap.Split(',') is [var a, var b] && scene.Pathing != null)
            {
                int ia = int.Parse(a, CultureInfo.InvariantCulture) - 1, ib = int.Parse(b, CultureInfo.InvariantCulture) - 1;
                var path = scene.Pathing.FindPath(NavMath.Local(scene.Landblock, pts[ia]), NavMath.Local(scene.Landblock, pts[ib]));
                Console.WriteLine($"auto-path {ia + 1} -> {ib + 1}: {path?.Count ?? 0} corners");
                pts = path?.Select(v => RouteDoc.NewPoint(scene.Landblock, v)).ToList() ?? new List<NavPoint>();
            }
            doc.Reset(nav.RouteType, pts, navPath);
            view.Issues = RouteCheck.Run(scene, doc.Type, doc.Points);
            Console.WriteLine($"route: {doc.Points.Count} points, {view.Issues.Legs.Count(l => l != null)} blocked legs, {view.Issues.Points.Count(p => p != null)} point warnings");
            view.FitRoute();
        }
        // /patrol "x,y,z": the Dungeon Patrol from that scene spot ("first" = the first floor), drawn (and /save file.nav).
        if (Program.Arg(args, "patrol") is string from)
        {
            System.Numerics.Vector3 spot;
            var c = from.Split(',');
            if (c.Length == 3) spot = new(float.Parse(c[0], CultureInfo.InvariantCulture), float.Parse(c[1], CultureInfo.InvariantCulture), float.Parse(c[2], CultureInfo.InvariantCulture));
            else { var fl = scene.Floors.First(f => !f.Sloped); spot = new((fl.MinX + fl.MaxX) / 2, (fl.MinY + fl.MaxY) / 2, fl.MinZ); }
            int cover = int.TryParse(Program.Arg(args, "coverage"), out int cv) ? cv : 0;
            using var builder = new PatrolBuilder();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var built = builder.Build(folder, scene, spot, new RynthCore.Plugin.RynthAi.DungeonPatrolOptions { Coverage = (RynthCore.Plugin.RynthAi.PatrolCoverage)cover }, true);
            if (!built.Ok) { Console.WriteLine(built.Error); return 1; }
            doc.Reset(NavRouteType.Circular, built.Points, null);
            view.Issues = RouteCheck.Run(scene, doc.Type, doc.Points);
            Console.WriteLine($"patrol: {doc.Points.Count} points ({doc.Points.Count(p => p.Doorway)} doorway), {doc.Length(scene.Landblock):0} m, " +
                $"{view.Issues.Legs.Count(l => l != null)} blocked legs, {view.Issues.Points.Count(p => p != null)} point warnings [{timer.ElapsedMilliseconds} ms]; {string.Join("; ", built.Notes)}");
            if (Program.Arg(args, "save") is string save) { doc.Save(save); Console.WriteLine("saved " + save); }
            view.FitRoute();
        }
        if (int.TryParse(Program.Arg(args, "level"), out int lv) && scene.HasLevels) view.SetLevel(scene.Levels.Count - lv);
        if (args.Any(a => a.TrimStart('-', '/').Equals("spread", StringComparison.OrdinalIgnoreCase))) { view.SetSpread(true); if (nav != null) view.FitRoute(); }
        if (Program.Arg(args, "select") is string sel && int.TryParse(sel, out int si)) view.Select(si - 1);

        if (scene.Accesses.Count > 0)
            Console.WriteLine($"ways between floors: " + string.Join("; ", scene.Accesses.Select(a => $"{a.Number} {a.Kind} L{scene.Levels.Count - a.Upper}->L{scene.Levels.Count - a.Lower} at {a.Top.X:0},{a.Top.Y:0}")));
        using var rtb = new RenderTargetBitmap(new PixelSize(w, h));
        rtb.Render(view);
        rtb.Save(outPng);
        Console.WriteLine($"wrote {Path.GetFullPath(outPng)}");
        return 0;
    }
}
