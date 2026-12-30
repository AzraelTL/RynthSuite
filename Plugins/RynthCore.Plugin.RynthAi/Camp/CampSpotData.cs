// ============================================================================
//  RynthAi - Camp/CampSpotData.cs
//  Camp (2026-11-01): what RynthAi knows about one dungeon's camp spots, and the
//  file it is kept in.
//
//  Some dungeons hold players to one spot: the monsters come back in the same
//  places and routing the dungeon isn't allowed. Camp picks a free spot, walks to
//  it once and holds it. A spot is
//    marked   one the player stood on and pressed "Mark this spot" for, or
//    learned  a group of spawn points: where monsters were first seen in this
//             dungeon, again and again (CampPlanner groups them).
//  A forgotten spot leaves a "forget" line, so a learned group there isn't
//  offered again.
//
//  One file per server and dungeon landblock, beside the other RynthAi data:
//    RynthAi\CampSpots\<world>\<landblock>.txt
//  Tab separated, invariant culture, world metres (x east, y north, z up, as
//  DungeonGeometry: landblock X * 192 + local x), the cell in hex:
//    marked  <x> <y> <z> <cell> [name]
//    spawn   <x> <y> <z> <cell> <sightings>
//    forget  <x> <y> <z>
//  Pure data and maths, no host: the tests drive it with plain numbers.
// ============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace RynthCore.Plugin.RynthAi.Camp;

/// <summary>A point in a dungeon, world metres.</summary>
internal readonly record struct CampPoint(double X, double Y, double Z)
{
    public double DistanceTo(CampPoint o)
    {
        double dx = X - o.X, dy = Y - o.Y, dz = Z - o.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    public double FlatDistanceTo(CampPoint o)
    {
        double dx = X - o.X, dy = Y - o.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>World metres from a cell id and the landblock-local x/y the client reports.</summary>
    public static CampPoint FromLocal(uint cell, float x, float y, float z)
        => new(((cell >> 24) & 0xFF) * 192.0 + x, ((cell >> 16) & 0xFF) * 192.0 + y, z);
}

/// <summary>Where monsters were first seen: one spawn point and how often.</summary>
internal sealed class CampSpawnPoint
{
    public double X, Y, Z;
    public uint Cell;
    public int Sightings;
    public CampPoint At => new(X, Y, Z);
}

/// <summary>A spot the player marked (stood on it, "Mark this spot").</summary>
internal sealed class CampMarkedSpot
{
    public double X, Y, Z;
    public uint Cell;
    public string Name = "";
    public CampPoint At => new(X, Y, Z);
}

internal sealed class CampSpotData
{
    /// <summary>A sighting this close to a known spawn point is that spawn point (it is moved to the running mean).</summary>
    public const double SpawnMergeMeters = 3.0;
    /// <summary>A spawn point's count stops here: an old one can't outweigh everything new forever.</summary>
    public const int MaxSightings = 999;
    /// <summary>Spawn points kept per dungeon (the least seen go first past this).</summary>
    public const int MaxSpawnPoints = 400;
    /// <summary>A marked spot this close to another is the same spot (marking it again renames nothing, adds nothing).</summary>
    public const double MarkMergeMeters = 2.0;
    /// <summary>A learned group whose centre is this close to a "forget" point is not offered.</summary>
    public const double ForgetMeters = 8.0;

    public readonly List<CampMarkedSpot> Marked = new();
    public readonly List<CampSpawnPoint> Spawns = new();
    public readonly List<CampPoint> Forgotten = new();

    /// <summary>Bumped on every change (the plugin rebuilds its spot list, the file is saved).</summary>
    public int Version { get; private set; }

    private void Changed() => Version++;

    /// <summary>A monster first seen at (x, y, z) in <paramref name="cell"/>: counted at the spawn point there, or a new one.</summary>
    public void AddSighting(double x, double y, double z, uint cell)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) return;
        CampSpawnPoint? best = null;
        double bestD = SpawnMergeMeters;
        var at = new CampPoint(x, y, z);
        foreach (var s in Spawns)
        {
            double d = s.At.DistanceTo(at);
            if (d <= bestD) { bestD = d; best = s; }
        }
        if (best != null)
        {
            // Running mean, weighted by how often it was seen (capped, so it can still drift a little).
            int n = Math.Min(best.Sightings, 20);
            best.X = (best.X * n + x) / (n + 1);
            best.Y = (best.Y * n + y) / (n + 1);
            best.Z = (best.Z * n + z) / (n + 1);
            if (best.Sightings < MaxSightings) best.Sightings++;
            Changed();
            return;
        }
        Spawns.Add(new CampSpawnPoint { X = x, Y = y, Z = z, Cell = cell, Sightings = 1 });
        if (Spawns.Count > MaxSpawnPoints)
        {
            int drop = 0;
            for (int i = 1; i < Spawns.Count - 1; i++)   // never the one just added
                if (Spawns[i].Sightings < Spawns[drop].Sightings) drop = i;
            Spawns.RemoveAt(drop);
        }
        Changed();
    }

    /// <summary>The player marked where they stand. False when a marked spot is already there.</summary>
    public bool Mark(double x, double y, double z, uint cell, string name = "")
    {
        var at = new CampPoint(x, y, z);
        foreach (var m in Marked)
            if (m.At.DistanceTo(at) <= MarkMergeMeters) return false;
        Marked.Add(new CampMarkedSpot { X = x, Y = y, Z = z, Cell = cell, Name = Clean(name) });
        // Marking a spot that was forgotten takes the forget back.
        Forgotten.RemoveAll(f => f.DistanceTo(at) <= ForgetMeters);
        Changed();
        return true;
    }

    /// <summary>Forgets a marked spot (by its index).</summary>
    public bool ForgetMarked(int index)
    {
        if (index < 0 || index >= Marked.Count) return false;
        Marked.RemoveAt(index);
        Changed();
        return true;
    }

    /// <summary>Forgets a learned spot: a "forget" point at its centre, so it isn't offered again.</summary>
    public void ForgetLearned(CampPoint centre)
    {
        foreach (var f in Forgotten)
            if (f.DistanceTo(centre) <= 0.5) return;
        Forgotten.Add(centre);
        Changed();
    }

    public bool IsForgotten(CampPoint centre)
    {
        foreach (var f in Forgotten)
            if (f.DistanceTo(centre) <= ForgetMeters) return true;
        return false;
    }

    // ── The file ────────────────────────────────────────────────────────────

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string Clean(string s) => (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string F(double v) => v.ToString("0.00", Inv);

    public List<string> ToLines(string world, uint landblock)
    {
        var lines = new List<string>
        {
            $"# RynthAi camp spots: server '{Clean(world)}', dungeon landblock 0x{landblock:X4}.",
            "# Tab separated, world metres (x east, y north, z up), cell in hex:",
            "#   marked <x> <y> <z> <cell> [name]  |  spawn <x> <y> <z> <cell> <sightings>  |  forget <x> <y> <z>",
        };
        foreach (var m in Marked)
            lines.Add(string.Join("\t", "marked", F(m.X), F(m.Y), F(m.Z), m.Cell.ToString("X8", Inv), m.Name));
        foreach (var s in Spawns)
            lines.Add(string.Join("\t", "spawn", F(s.X), F(s.Y), F(s.Z), s.Cell.ToString("X8", Inv), s.Sightings.ToString(Inv)));
        foreach (var f in Forgotten)
            lines.Add(string.Join("\t", "forget", F(f.X), F(f.Y), F(f.Z)));
        return lines;
    }

    /// <summary>Reads the lines back; a line it can't read is skipped (a hand edit gone wrong costs that line only).</summary>
    public static CampSpotData Parse(IEnumerable<string> lines)
    {
        var d = new CampSpotData();
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            string[] p = line.Split('\t');
            if (p.Length < 4) continue;
            if (!Num(p[1], out double x) || !Num(p[2], out double y) || !Num(p[3], out double z)) continue;
            switch (p[0].Trim().ToLowerInvariant())
            {
                case "marked":
                    d.Marked.Add(new CampMarkedSpot { X = x, Y = y, Z = z, Cell = p.Length > 4 ? Hex(p[4]) : 0, Name = p.Length > 5 ? Clean(p[5]) : "" });
                    break;
                case "spawn":
                    int n = p.Length > 5 && int.TryParse(p[5].Trim(), NumberStyles.Integer, Inv, out int c) ? Math.Clamp(c, 1, MaxSightings) : 1;
                    d.Spawns.Add(new CampSpawnPoint { X = x, Y = y, Z = z, Cell = p.Length > 4 ? Hex(p[4]) : 0, Sightings = n });
                    break;
                case "forget":
                    d.Forgotten.Add(new CampPoint(x, y, z));
                    break;
            }
        }
        return d;
    }

    private static bool Num(string s, out double v)
        => double.TryParse(s.Trim(), NumberStyles.Float, Inv, out v) && double.IsFinite(v);

    private static uint Hex(string s)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return uint.TryParse(s, NumberStyles.HexNumber, Inv, out uint v) ? v : 0;
    }
}

/// <summary>Where each server's and dungeon's camp spots are kept (RynthAi\CampSpots\&lt;world&gt;\&lt;landblock&gt;.txt).</summary>
internal static class CampSpotFile
{
    /// <summary>Settable so the host tests point it at their scratch folder.</summary>
    internal static string Folder = Path.Combine(RynthCore.Install.RynthInstallPaths.RynthAiDir, "CampSpots");

    /// <summary>The world name as a folder name: letters, digits, ' and - kept, the rest '_' (as the settings' server folders).</summary>
    public static string WorldFolder(string world)
    {
        world = (world ?? "").Trim();
        if (world.Length == 0) return "Unknown";
        var sb = new StringBuilder(world.Length);
        foreach (char c in world)
            sb.Append(char.IsLetterOrDigit(c) || c == '\'' || c == '-' ? c : '_');
        return sb.ToString();
    }

    /// <param name="landblock">The landblock key (cell &gt;&gt; 16, e.g. 0x0083); a whole cell id or 0xXXYY0000 is taken too.</param>
    public static string PathFor(string world, uint landblock)
        => Path.Combine(Folder, WorldFolder(world), $"{(landblock > 0xFFFF ? landblock >> 16 : landblock):X4}.txt");

    /// <summary>The spots on disk, or none. Never throws.</summary>
    public static CampSpotData Load(string world, uint landblock)
    {
        try
        {
            string path = PathFor(world, landblock);
            if (File.Exists(path)) return CampSpotData.Parse(File.ReadAllLines(path));
        }
        catch { }
        return new CampSpotData();
    }

    /// <summary>Writes the spots (to a temp file, then over the old one). False and the reason when it couldn't.</summary>
    public static bool Save(string world, uint landblock, CampSpotData data, out string error)
    {
        error = "";
        try
        {
            string path = PathFor(world, landblock);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllLines(tmp, data.ToLines(world, landblock));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
