using System.Diagnostics;
using System.Numerics;
using RynthCore.Install;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthNav.RouteEditor;

/// <summary>
/// /selftest: the editor's data side against the real dats and Atlas, no window. Reads only
/// (a saved route goes to the temp folder). Exit 0 when every check passes.
/// </summary>
internal static class SelfTest
{
    private static int _fail, _pass;

    private static void Check(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
    }

    /// <summary>An Atlas whose portal destination carries x/y/z: read as an exact spot; one with only a cell: not.</summary>
    private static void CheckArrivalSpot()
    {
        string path = Path.Combine(Path.GetTempPath(), $"routeeditor-atlas-{Environment.ProcessId}.json");
        File.WriteAllText(path, """
            {"locations":[
              {"name":"Exact Portal","type":"Portal","cell":"C9900000","place":"outdoor","ns":1,"ew":1,
               "dest":{"cell":"01CD0144","place":"dungeon","x":10.5,"y":-20.25,"z":-6}},
              {"name":"Cell Portal","type":"Portal","cell":"C9900000","place":"outdoor","ns":1,"ew":1,
               "dest":{"cell":"01CD0144","place":"dungeon"}}]}
            """);
        try
        {
            var a = AtlasIndex.Load(path);
            var exact = a.Places.FirstOrDefault(p => p.Name == "Exact Portal");
            var cell = a.Places.FirstOrDefault(p => p.Name == "Cell Portal");
            Check(exact is { DestCell: 0x01CD0144, HasDestSpot: true, DestX: 10.5f, DestY: -20.25f, DestZ: -6f }
                  && cell is { DestCell: 0x01CD0144, HasDestSpot: false },
                  "Atlas dest: exact spot read when given, cell only otherwise");
        }
        finally { File.Delete(path); }
        Check(SceneLoader.ArrivalName(new() { "B", "a", "C", "D" }) == "from a, B +2 more", "arrival name lists two portals, then a count");
    }

    public static int Run(string? datFolder)
    {
        var sw = Stopwatch.StartNew();
        string folder = datFolder ?? DatSet.CandidateFolders().FirstOrDefault(DatSet.HasDats) ?? "";
        Console.WriteLine($"dats: {folder}");
        using var dats = DatSet.Open(folder, out string err);
        if (dats == null) { Console.WriteLine("FAIL " + err); return 1; }
        string navDir = Path.Combine(RynthInstallPaths.CoreDir, "NavData");
        var atlas = AtlasIndex.Load(Path.Combine(navDir, "locations.json"));
        Console.WriteLine(atlas.Status);
        var loader = new SceneLoader(dats, atlas, navDir);
        if (typeof(AtlasIndex).Assembly.GetManifestResourceInfo("locations.json") != null)
        {
            var built = AtlasIndex.Load(Path.Combine(Path.GetTempPath(), "no-such-folder", "locations.json"));
            Check(built.DungeonLandblocks.Count > 100 && built.Status.Contains("built in"), "the built-in " + built.Status);
        }
        else Console.WriteLine("  (this build has no built-in Atlas)");

        Console.WriteLine("coordinates");
        foreach (uint lb in new uint[] { 0x01CD, 0xC98C, 0x0007 })
            foreach (var v in new[] { new Vector3(40, -41.7f, 0), new Vector3(100, 100, 55.5f), new Vector3(-350, 390, -24) })
            {
                var p = RouteDoc.NewPoint(lb, v);
                var back = NavMath.Local(lb, p);
                Check(Vector3.Distance(back, v) < 1e-3f, $"{lb:X4} {v} -> {NavMath.Loc(p.NS, p.EW)} z {p.Z:0.####} -> back");
            }
        // A point of the real Rithwic Crypt route: EW -100.98333, NS 61.87638 is landblock 01CD at (40, -41.7).
        Check(Math.Abs(NavMath.X(0x01CD, -100.98333333333333) - 40.0) < 0.01 && Math.Abs(NavMath.Y(0x01CD, 61.87638346354167) + 41.67) < 0.01,
              "Rithwic Crypt's first waypoint is (40, -41.7) in 01CD");

        Console.WriteLine("search");
        var q = MapGuess.FromText("Rithwic Crypt", atlas, loader, null, out _);
        Check(q is { Landblock: 0x01CD, Kind: SceneKind.Dungeon }, $"'Rithwic Crypt' -> {q?.Landblock:X4} {q?.Kind}");
        q = MapGuess.FromText("01cd", atlas, loader, null, out _);
        Check(q is { Landblock: 0x01CD, Kind: SceneKind.Dungeon }, $"'01cd' -> {q?.Landblock:X4} {q?.Kind}");
        q = MapGuess.FromText("C98C", atlas, loader, null, out _);
        Check(q is { Landblock: 0xC98C, Kind: SceneKind.Outdoor }, $"'C98C' -> {q?.Landblock:X4} {q?.Kind}");
        q = MapGuess.FromText("10.8N, 59.3E", atlas, loader, null, out _);
        Check(q is { Landblock: 0xC98C, Kind: SceneKind.Outdoor }, $"'10.8N, 59.3E' -> {q?.Landblock:X4} {q?.Kind}");
        q = MapGuess.FromText("Rithwic", atlas, loader, null, out _);
        Check(q is { Kind: SceneKind.Outdoor }, $"'Rithwic' -> {q?.Landblock:X4} {q?.Kind} ({q?.Why})");

        Console.WriteLine("dungeon 01CD");
        var t = Stopwatch.StartNew();
        var dun = loader.LoadDungeon(0x01CD);
        Console.WriteLine($"  {dun.Title}: {string.Join("; ", dun.Notes)} [{t.ElapsedMilliseconds} ms]");
        Check(dun.Floors.Count > 50, $"{dun.Floors.Count} floor polygons");
        Check(dun.Solids.Count > 50, $"{dun.Solids.Count} walls and objects");
        Check(dun.Doors.Count > 10, $"{dun.Doors.Count} doorways");
        Check(dun.Levels.Count >= 1, $"levels: {string.Join(", ", dun.Levels.Select(l => l.Label.Length > 0 ? l.Label : "one"))}");
        Check(dun.Markers.Any(m => m.Type == "Portal"), $"markers: {string.Join(", ", dun.Markers.Select(m => m.Name).Take(6))}");
        var arrive = dun.Markers.Where(m => m.Type == "Arrival").ToList();
        Check(arrive.Any(m => m.Name.Contains("Rithwic Crypt") && dun.PickGround(m.Pos.X, m.Pos.Y, m.Pos.Z, -1).OnFloor),
              $"arrival: {string.Join("; ", arrive.Select(m => $"{m.Name} at {m.Pos.X:0.0}, {m.Pos.Y:0.0}, {m.Pos.Z:0.0}"))}");
        CheckArrivalSpot();

        string navFile = Path.Combine(RynthInstallPaths.RynthAiDir, "NavProfiles", "Rithwic Crypt.nav");
        if (File.Exists(navFile))
        {
            Console.WriteLine("route: Rithwic Crypt.nav (read only)");
            var route = NavRouteParser.Load(navFile);
            Check(route.LoadWarning == null && route.Points.Count > 0, $"{route.Points.Count} points, {route.RouteType}");
            t.Restart();
            var guess = MapGuess.ForRoute(route.Points, dats, loader);
            Check(guess is { Landblock: 0x01CD, Kind: SceneKind.Dungeon }, $"belongs to {guess.Landblock:X4} {guess.Kind}: {guess.Why} [{t.ElapsedMilliseconds} ms]");
            int on = route.Points.Count(p => dun.PickGround(NavMath.Local(0x01CD, p).X, NavMath.Local(0x01CD, p).Y, NavMath.Local(0x01CD, p).Z, -1).OnFloor);
            Check(on >= route.Points.Count * 0.9, $"{on} of {route.Points.Count} points over a floor");
            var issues = RouteCheck.Run(dun, route.RouteType, route.Points);
            Console.WriteLine($"  check: {issues.Legs.Count(l => l != null)} blocked legs, {issues.Points.Count(p => p != null)} point warnings (a recorded route: few expected)");
            for (int i = 0; i < issues.Legs.Length; i++) if (issues.Legs[i] != null) Console.WriteLine($"    leg {i + 1}: {issues.Legs[i]}");
            Check(issues.Legs.Count(l => l != null) <= route.Points.Count / 10, "a route walked in game runs into little");
            if (dun.Pathing != null && route.Points.Count > 20)
            {
                var a = NavMath.Local(0x01CD, route.Points[0]);
                var b = NavMath.Local(0x01CD, route.Points[20]);
                var path = dun.Pathing.FindPath(a, b);
                Check(path != null && path.Count >= 2, $"auto-path point 1 -> 21: {path?.Count ?? 0} corners");
            }
        }
        else Console.WriteLine($"  (no {navFile}: route checks skipped)");

        Console.WriteLine("patrol 01CD");
        t.Restart();
        using (var builder = new PatrolBuilder())
        {
            var floor = dun.Floors.First(f => !f.Sloped);
            var spot = new Vector3((floor.MinX + floor.MaxX) / 2, (floor.MinY + floor.MaxY) / 2, floor.MinZ);
            var lap = builder.Build(folder, dun, spot, new RynthCore.Plugin.RynthAi.DungeonPatrolOptions(), true);
            Check(lap.Ok && lap.Points.Count > 20, $"{lap.Points.Count} points {lap.Error} [{t.ElapsedMilliseconds} ms]");
            Check(lap.Points.Any(p => p.Doorway), $"{lap.Points.Count(p => p.Doorway)} doorway points");
            var li = RouteCheck.Run(dun, NavRouteType.Circular, lap.Points);
            Check(li.Legs.Count(l => l != null) == 0 && li.Points.Count(p => p != null) == 0, $"{li.Legs.Count(l => l != null)} blocked legs, {li.Points.Count(p => p != null)} point warnings");
            var old = new List<NavPoint> { RouteDoc.NewPoint(0x01CD, NavMath.Local(0x01CD, lap.Points[5]), NavPointType.Pause) };
            int n = lap.Points.Count;
            Check(PatrolBuilder.CarrySteps(0x01CD, old, lap.Points) == 1 && lap.Points.Count == n + 1 && lap.Points.FindIndex(p => p.Type == NavPointType.Pause) > 0, "a pause is carried into a new lap");
            Check(!builder.Build(folder, loader.LoadOutdoor(0xC98C, 0), spot, new RynthCore.Plugin.RynthAi.DungeonPatrolOptions(), true).Ok, "no patrol outdoors");
        }

        Console.WriteLine("outdoor C98C + 8 around");
        t.Restart();
        var outd = loader.LoadOutdoor(0xC98C, 1);
        Console.WriteLine($"  {outd.Title}: {string.Join("; ", outd.Notes)} [{t.ElapsedMilliseconds} ms]");
        Check(outd.Land.Count == 9, $"{outd.Land.Count} landblocks of land");
        Check(outd.Terrain is { W: 1152, H: 1152 }, $"terrain picture {outd.Terrain?.W}x{outd.Terrain?.H}");
        Check(outd.Floors.Count > 0 && outd.Solids.Count > 0, $"{outd.Floors.Count} building floors, {outd.Solids.Count} solids");
        float tz = outd.TerrainZ(96, 96);
        Check(!float.IsNaN(tz) && tz > 0 && tz < 1000, $"terrain z at the middle: {tz:0.0}");
        var g = outd.PickGround(96, 96, float.NaN, -1);
        Check(!float.IsNaN(g.Z), $"ground pick at the middle: z {g.Z:0.0} cell {g.Cell:X8}");
        Check(outd.Markers.Count > 0, $"{outd.Markers.Count} markers: {string.Join(", ", outd.Markers.Select(m => m.Name).Distinct().Take(5))}");

        Console.WriteLine("save + read back");
        var doc = new RouteDoc();
        var pts = new List<NavPoint>
        {
            RouteDoc.NewPoint(0xC98C, new Vector3(90, 90, tz)),
            RouteDoc.NewPoint(0xC98C, new Vector3(100, 95, tz), NavPointType.Pause),
            RouteDoc.NewPoint(0xC98C, new Vector3(120, 95, tz), NavPointType.PortalNPC),
            RouteDoc.NewPoint(0xC98C, new Vector3(130, 80, tz), NavPointType.Jump),
        };
        pts[2].TargetName = "Rithwic Crypt";
        pts[3].JumpHeading = 90; pts[3].JumpShift = true;
        doc.Reset(NavRouteType.Linear, pts, null);
        string tmp = Path.Combine(Path.GetTempPath(), $"routeeditor-selftest-{Environment.ProcessId}.nav");
        try
        {
            doc.Save(tmp);
            var back = NavRouteParser.Load(tmp);
            Check(back.RouteType == NavRouteType.Linear && back.Points.Count == 4, $"{back.Points.Count} points, {back.RouteType}");
            Check(back.Points[2].TargetName == "Rithwic Crypt" && back.Points[2].ObjectClass == 14, "portal step keeps its name and class");
            Check(back.Points[3].JumpShift && Math.Abs(back.Points[3].JumpHeading - 90) < 1e-9, "jump keeps heading and shift");
            Check(Vector3.Distance(NavMath.Local(0xC98C, back.Points[0]), new Vector3(90, 90, tz)) < 1e-3f, "position survives the file");
            doc.Save(tmp);
            Check(File.Exists(tmp + ".bak"), "saving over a file keeps a .bak");
            doc.Change(d => d.Points.RemoveAt(0));
            Check(doc.Points.Count == 3 && doc.Undo() && doc.Points.Count == 4 && doc.Redo() && doc.Points.Count == 3, "undo / redo");
        }
        finally
        {
            try { File.Delete(tmp); File.Delete(tmp + ".bak"); } catch { }
        }

        Console.WriteLine($"{_pass} passed, {_fail} failed [{sw.ElapsedMilliseconds} ms]");
        return _fail == 0 ? 0 : 1;
    }
}
