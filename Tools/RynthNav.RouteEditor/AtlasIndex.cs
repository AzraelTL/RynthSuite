using System.Globalization;
using System.Text.Json;

namespace RynthNav.RouteEditor;

/// <summary>One place from RynthCore\NavData\locations.json (the Atlas RynthNav plans with).</summary>
internal sealed class AtlasPlace
{
    public string Name = "", Type = "", Place = "";
    public uint Cell;              // full cell id 0xLLLLCCCC (0 when unknown)
    public double Ns = double.NaN, Ew = double.NaN;
    public uint DungeonLb;         // a Dungeon entry: the dungeon's own landblock (its "lb")
    /// <summary>A portal's destination cell (0 when it has none), and the landblock-local spot in
    /// it when the Atlas gives one (NaN otherwise: older Atlases only name the cell).</summary>
    public uint DestCell;
    public float DestX = float.NaN, DestY = float.NaN, DestZ = float.NaN;
    public bool HasLoc => !double.IsNaN(Ns) && !double.IsNaN(Ew);
    public bool HasDestSpot => !float.IsNaN(DestX) && !float.IsNaN(DestY) && !float.IsNaN(DestZ);
}

/// <summary>A row of the map search box.</summary>
internal sealed class MapChoice
{
    public string Text = "";
    public uint Landblock;
    public bool Dungeon;
    public override string ToString() => Text;
}

/// <summary>The Atlas, read once: dungeon names to landblocks, places to search, markers to draw.</summary>
internal sealed class AtlasIndex
{
    public List<AtlasPlace> Places { get; } = new();
    public List<MapChoice> Choices { get; } = new();
    public HashSet<uint> DungeonLandblocks { get; } = new();
    public string Status { get; private set; } = "";

    public static readonly string[] MarkerTypes = { "Portal", "NPC", "Vendor", "Lifestone", "Bindstone", "Landmark", "Town" };

    public static AtlasIndex Load(string path)
    {
        var a = new AtlasIndex();
        // Rynth's own copy when there is one (it's the newer); else the one built into the program.
        bool onDisk = File.Exists(path);
        Stream? source = onDisk ? null : typeof(AtlasIndex).Assembly.GetManifestResourceStream("locations.json");
        if (!onDisk && source == null) { a.Status = $"no Atlas ({path})"; return a; }
        try
        {
            using var fs = source ?? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("locations", out var locs)) { a.Status = "Atlas has no locations"; return a; }
            foreach (var e in locs.EnumerateArray())
            {
                var p = new AtlasPlace
                {
                    Name = Str(e, "name"), Type = Str(e, "type"), Place = Str(e, "place"),
                    Cell = Hex(Str(e, "cell")),
                };
                if (e.TryGetProperty("ns", out var ns) && ns.ValueKind == JsonValueKind.Number) p.Ns = ns.GetDouble();
                if (e.TryGetProperty("ew", out var ew) && ew.ValueKind == JsonValueKind.Number) p.Ew = ew.GetDouble();
                if (p.Type == "Dungeon") p.DungeonLb = Hex(Str(e, "lb")) & 0xFFFF;
                if (e.TryGetProperty("dest", out var dest) && dest.ValueKind == JsonValueKind.Object)
                {
                    p.DestCell = Hex(Str(dest, "cell"));
                    p.DestX = Num(dest, "x"); p.DestY = Num(dest, "y"); p.DestZ = Num(dest, "z");
                }
                if (p.Name.Length == 0) continue;
                a.Places.Add(p);
            }
        }
        catch (Exception ex) { a.Status = $"Atlas unreadable: {ex.Message}"; return a; }

        foreach (var p in a.Places)
        {
            if (p.Type == "Dungeon" && p.DungeonLb != 0) a.DungeonLandblocks.Add(p.DungeonLb);
            else if (p.Place == "dungeon" && p.Cell != 0) a.DungeonLandblocks.Add(p.Cell >> 16);
        }
        // Outdoor places can sit in a landblock that also has cellars and such: not a dungeon.
        foreach (var p in a.Places)
            if (p.Place == "outdoor" && p.Cell != 0) a.DungeonLandblocks.Remove(p.Cell >> 16);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in a.Places.Where(p => p.Type == "Dungeon" && p.DungeonLb != 0).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            string text = $"{p.Name}  — dungeon {p.DungeonLb:X4}";
            if (seen.Add(text)) a.Choices.Add(new MapChoice { Text = text, Landblock = p.DungeonLb, Dungeon = true });
        }
        foreach (var p in a.Places.Where(p => p.HasLoc && p.Type is "Town" or "Landmark" or "Lifestone" or "Bindstone" && p.Place != "dungeon")
                                  .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            uint lb = NavMath.LandblockAt(p.Ns, p.Ew);
            string text = $"{p.Name}  — {p.Type.ToLowerInvariant()} {lb:X4} ({NavMath.LocShort(p.Ns, p.Ew)})";
            if (seen.Add(text)) a.Choices.Add(new MapChoice { Text = text, Landblock = lb, Dungeon = false });
        }
        a.Status = $"Atlas{(onDisk ? "" : " (built in)")}: {a.Places.Count} places, {a.DungeonLandblocks.Count} dungeon landblocks";
        return a;
    }

    /// <summary>The dungeon names the Atlas has for a landblock ("" when none).</summary>
    public string DungeonName(uint lb)
    {
        var names = Places.Where(p => p.Type == "Dungeon" && p.DungeonLb == lb).Select(p => p.Name).Distinct().Take(3).ToList();
        return string.Join(" / ", names);
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static float Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : float.NaN;

    private static uint Hex(string s) => uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v) ? v : 0;
}
