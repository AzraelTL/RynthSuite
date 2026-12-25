using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RynthCore.Plugin.RynthNav;

// Vendors the Atlas (locations.json) doesn't have (2026-12-21, players on custom servers): opening a vendor's shop
// writes down who and where it is. This server's learned vendors then join the Atlas (Atlas.With), so a name search,
// go / route / arrow and the Atlas tab find them like any other vendor. Kept per server, like its own portals
// (CustomPortals.cs), in NavData\custom-vendors.txt: one tab-separated line per vendor, the server first. The
// engine's Atlas tab reads the same file (RynthCore UI/Data/RynthNavLearnedVendors.cs).
// Every client writes the one file, so a forgotten vendor stays in it marked "-": whichever happened last, the shop
// opened or the vendor forgotten, wins when files are merged. No host calls: the route tests compile this file.

/// <summary>One server's vendor that the Atlas doesn't have.</summary>
internal sealed class CustomVendor
{
    public string Server = "", Name = "";
    public uint Wcid, Cell;
    /// <summary>Landblock-local position, and the map coordinates (when <see cref="OnMap"/>).</summary>
    public double X, Y, Z, Ns, Ew;
    /// <summary>False in a dungeon: no map position, found by its cell.</summary>
    public bool OnMap;
    /// <summary>Forgotten by the player (kept so another client's copy doesn't bring it back).</summary>
    public bool Forgotten;
    /// <summary>When it was last opened, moved or forgotten.</summary>
    public DateTime WhenUtc;

    public string Where => OnMap ? NavCoords.Fmt(Ns, Ew) : string.Create(CultureInfo.InvariantCulture, $"in a dungeon (landblock {Cell >> 16:X4})");

    public AtlasLocation ToLocation(int id) => new()
    {
        Id = id, Name = Name, Type = "Vendor", Desc = "Learned on this server.", Wcid = Wcid,
        Cell = Cell.ToString("X8", CultureInfo.InvariantCulture),
        Lb = (Cell >> 16).ToString("X4", CultureInfo.InvariantCulture),
        Place = !OnMap ? "dungeon" : (Cell & 0xFFFF) >= 0x100 ? "building" : "outdoor",
        OnMap = OnMap, Ns = Ns, Ew = Ew,
    };
}

internal enum VendorSeen { Added, Known, BuiltIn }

internal sealed class CustomVendorStore
{
    /// <summary>A vendor of the same name this close (yards) is the same one, in the file and in the Atlas.</summary>
    public const double SameUnits = 30.0;
    public const int MaxPerServer = 2000;
    /// <summary>Learned vendors' Atlas ids start here (the world data's are far below).</summary>
    public const int FirstId = 1_000_000;

    private readonly List<CustomVendor> _all = new();

    /// <summary>Moves with every change worth saving.</summary>
    public int Version { get; private set; }

    /// <summary>This server's vendors, forgotten ones left out.</summary>
    public List<CustomVendor> For(string server)
    {
        string k = CustomPortalStore.Server(server);
        return _all.FindAll(v => !v.Forgotten && v.Server.Equals(k, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>This server's vendors as Atlas places.</summary>
    public List<AtlasLocation> Locations(string server)
    {
        var list = new List<AtlasLocation>();
        foreach (CustomVendor v in For(server)) list.Add(v.ToLocation(FirstId + list.Count));
        return list;
    }

    private static bool SameSpot(bool onMap1, double ns1, double ew1, uint cell1, bool onMap2, double ns2, double ew2, uint cell2) =>
        onMap1 == onMap2 && (onMap1 ? NavCoords.Distance(ns1, ew1, ns2, ew2) <= SameUnits : cell1 >> 16 == cell2 >> 16);

    private CustomVendor? Find(CustomVendor o)
    {
        foreach (CustomVendor v in _all)
            if (v.Server.Equals(o.Server, StringComparison.OrdinalIgnoreCase) && v.Name.Equals(o.Name, StringComparison.OrdinalIgnoreCase)
                && SameSpot(v.OnMap, v.Ns, v.Ew, v.Cell, o.OnMap, o.Ns, o.Ew, o.Cell)) return v;
        return null;
    }

    /// <summary>The Atlas has this vendor there already: its name or its wcid, at that spot (a dungeon: that landblock).</summary>
    public static bool IsBuiltIn(Atlas atlas, string name, uint wcid, bool onMap, double ns, double ew, uint cell)
    {
        foreach (AtlasLocation l in atlas.Locations)
        {
            if (l.Type.Equals("Portal", StringComparison.Ordinal)) continue;
            if (!l.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && (wcid == 0 || l.Wcid != wcid)) continue;
            Atlas.TryCell(l.Cell, out uint lc);
            if (SameSpot(l.OnMap, l.Ns, l.Ew, lc, onMap, ns, ew, cell)) return true;
        }
        return false;
    }

    /// <summary>A vendor's shop opened: written down when neither the Atlas nor the file has it there.</summary>
    public VendorSeen Saw(string server, string name, uint wcid, uint cell, double x, double y, double z,
        bool onMap, double ns, double ew, Atlas builtIn, DateTime nowUtc, out CustomVendor? vendor)
    {
        vendor = null;
        name = CustomPortalStore.Clean(name);
        if (IsBuiltIn(builtIn, name, wcid, onMap, ns, ew, cell)) return VendorSeen.BuiltIn;
        var seen = new CustomVendor
        {
            Server = CustomPortalStore.Server(server), Name = name, Wcid = wcid, Cell = cell,
            X = Math.Round(x, 2), Y = Math.Round(y, 2), Z = Math.Round(z, 2), OnMap = onMap,
            Ns = onMap ? Math.Round(ns, 3) : 0, Ew = onMap ? Math.Round(ew, 3) : 0, WhenUtc = nowUtc,
        };
        CustomVendor? old = Find(seen);
        vendor = seen;
        if (old is { Forgotten: false } && old.Cell == cell && Math.Abs(old.X - seen.X) + Math.Abs(old.Y - seen.Y) < 1.0)
        {
            vendor = old;
            return VendorSeen.Known;   // nothing written: opening a known shop says nothing new
        }
        bool wasKnown = old is { Forgotten: false };
        if (old != null) _all.Remove(old);
        else if (For(server).Count >= MaxPerServer) return VendorSeen.Known;
        _all.Add(seen);
        Version++;
        return wasKnown ? VendorSeen.Known : VendorSeen.Added;
    }

    /// <summary>Forgets this server's vendors called <paramref name="name"/> (with none exact, whose name contains it). How many.</summary>
    public int Forget(string server, string name, DateTime nowUtc)
    {
        string n = name.Trim();
        if (n.Length == 0) return 0;
        List<CustomVendor> mine = For(server);
        List<CustomVendor> hit = mine.FindAll(v => v.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
        if (hit.Count == 0) hit = mine.FindAll(v => v.Name.Contains(n, StringComparison.OrdinalIgnoreCase));
        return Forget(hit, nowUtc);
    }

    public int Clear(string server, DateTime nowUtc) => Forget(For(server), nowUtc);

    private int Forget(List<CustomVendor> hit, DateTime nowUtc)
    {
        foreach (CustomVendor v in hit) { v.Forgotten = true; v.WhenUtc = nowUtc; }
        if (hit.Count > 0) Version++;
        return hit.Count;
    }

    /// <summary>Takes in what other clients saved: for each vendor, whichever change is newer.</summary>
    public void MergeFrom(CustomVendorStore disk)
    {
        foreach (CustomVendor d in disk._all)
        {
            CustomVendor? mine = Find(d);
            if (mine != null && mine.WhenUtc >= d.WhenUtc) continue;
            if (mine != null) _all.Remove(mine);
            _all.Add(d);
            Version++;
        }
    }

    // ── custom-vendors.txt ───────────────────────────────────────────────
    // server, name, wcid, cell (hex), x, y, z, "map" | "dungeon", ns, ew, "+" | "-" (forgotten), when (UTC, round-trip)

    public string Serialize()
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("# RynthNav: vendors the Atlas doesn't have (server, name, wcid, cell, x, y, z, map|dungeon, ns, ew, +|- forgotten, when)\n");
        foreach (CustomVendor v in _all)
            sb.Append(ci, $"{v.Server}\t{v.Name}\t{v.Wcid}\t{v.Cell:X8}\t{v.X:0.##}\t{v.Y:0.##}\t{v.Z:0.##}\t")
              .Append(ci, $"{(v.OnMap ? "map" : "dungeon")}\t{v.Ns:0.###}\t{v.Ew:0.###}\t{(v.Forgotten ? '-' : '+')}\t{v.WhenUtc:o}\n");
        return sb.ToString();
    }

    public static CustomVendorStore Parse(string text)
    {
        var store = new CustomVendorStore();
        var ci = CultureInfo.InvariantCulture;
        const NumberStyles num = NumberStyles.Float;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#') continue;
            string[] f = line.Split('\t');
            if (f.Length < 12) continue;
            var v = new CustomVendor { Server = CustomPortalStore.Server(f[0]), Name = CustomPortalStore.Clean(f[1]), OnMap = f[7] == "map", Forgotten = f[10] == "-" };
            if (v.Name.Length == 0
                || !uint.TryParse(f[2], NumberStyles.Integer, ci, out v.Wcid) || !uint.TryParse(f[3], NumberStyles.HexNumber, ci, out v.Cell)
                || !double.TryParse(f[4], num, ci, out v.X) || !double.TryParse(f[5], num, ci, out v.Y) || !double.TryParse(f[6], num, ci, out v.Z)
                || !double.TryParse(f[8], num, ci, out v.Ns) || !double.TryParse(f[9], num, ci, out v.Ew)) continue;
            DateTime.TryParse(f[11], ci, DateTimeStyles.RoundtripKind, out v.WhenUtc);
            if (store.Find(v) == null) store._all.Add(v);
        }
        return store;
    }
}
