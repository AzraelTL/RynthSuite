using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace RynthCore.Plugin.RynthNav;

// Vendors the Atlas doesn't have (CustomVendors.cs, 2026-12-21): learned when their shop opens, and put into the
// Atlas this client searches (_atlas = the world data's, _baseAtlas, with this server's own). Tick thread.
//   /rnav vendors on|off | list | forget <name> | clear confirm
public sealed partial class RynthNavPlugin
{
    private const string CustomVendorsFile = "custom-vendors.txt";
    private const long VendorFileCheckMs = 10_000;
    private const long VendorReadForMs = 5_000;

    private volatile Atlas? _baseAtlas;                 // locations.json alone
    private CustomVendorStore _vendors = new();
    private volatile CustomVendorStore? _loadedVendors;
    private bool _vendorsLoaded, _learnVendors = true;  // rynthnav.json learnVendors
    private int _savedVendorsVersion = -1;
    private Atlas? _mergedBase;
    private string _mergedKey = "";
    private DateTime _vendorFileUtc;
    private long _nextVendorFileMs;
    private readonly ConcurrentQueue<uint> _openedVendors = new();
    private uint _vendorToRead;
    private long _vendorToReadUntil;

    public override void OnVendorOpen(uint vendorId)
    {
        if (vendorId != 0) _openedVendors.Enqueue(vendorId);
    }

    private void LoadCustomVendors()
    {
        _learnVendors = NavDataConfig.ReadSwitch("learnVendors", true);
        string path = NavFile(CustomVendorsFile);
        Task.Run(() =>
        {
            CustomVendorStore s = new();
            try { if (File.Exists(path)) s = CustomVendorStore.Parse(File.ReadAllText(path)); }
            catch (Exception ex) { Host.Log($"[RynthNav] {CustomVendorsFile}: {ex.Message}"); }
            _loadedVendors = s;
        });
    }

    /// <summary>Every tick: the shop that opened, other clients' changes, the Atlas with this server's vendors, the save.</summary>
    private void TickCustomVendors(long now, bool save)
    {
        if (!_vendorsLoaded && _loadedVendors is CustomVendorStore loaded)
        {
            _vendors = loaded; _vendorsLoaded = true; _savedVendorsVersion = loaded.Version;
        }
        while (_openedVendors.TryDequeue(out uint id)) { _vendorToRead = id; _vendorToReadUntil = now + VendorReadForMs; }
        if (_vendorToRead != 0 && (now > _vendorToReadUntil || LearnVendor(_vendorToRead))) _vendorToRead = 0;
        if (_vendorsLoaded && save && _vendors.Version != _savedVendorsVersion) SaveCustomVendors();
        else if (_vendorsLoaded && now >= _nextVendorFileMs) { _nextVendorFileMs = now + VendorFileCheckMs; TakeInVendorFile(); }

        Atlas? atlas = _baseAtlas;
        if (atlas == null) return;
        string key = $"{_server}|{_vendors.Version}";
        if (ReferenceEquals(atlas, _mergedBase) && key == _mergedKey) return;
        _mergedBase = atlas; _mergedKey = key;
        List<AtlasLocation> mine = _server.Length > 0 ? _vendors.Locations(_server) : new();
        _atlas = mine.Count > 0 ? atlas.With(mine) : atlas;
        if (mine.Count > 0) Host.Log($"[RynthNav] Atlas: {mine.Count} learned vendor(s) for {_server} added");
    }

    /// <summary>The vendor whose shop opened: true when done with it (learned, known, or not to be learned).</summary>
    private bool LearnVendor(uint id)
    {
        if (!_learnVendors) return true;
        // Not yet: the files are loading, the server isn't known, or the client hasn't placed the vendor. Tried again next tick.
        if (!_vendorsLoaded || _baseAtlas is not Atlas atlas || _server.Length == 0) return false;
        if (!Host.TryGetObjectName(id, out string name) || name.Trim().Length == 0) return false;
        if (!Host.TryGetObjectPosition(id, out uint cell, out float x, out float y, out float z) || cell >> 16 == 0) return false;
        Host.TryGetObjectWcid(id, out uint wcid);
        bool onMap = IsOnMap(cell);
        double ns = NavCoords.NsFromWorld(((cell >> 16) & 0xFF) * 192.0 + y), ew = NavCoords.EwFromWorld(((cell >> 24) & 0xFF) * 192.0 + x);
        VendorSeen r = _vendors.Saw(_server, name, wcid, cell, x, y, z, onMap, ns, ew, atlas, DateTime.UtcNow, out CustomVendor? v);
        if (r == VendorSeen.Added)
        {
            Host.Log($"[RynthNav] vendor learned: {v!.Name} {v.Where}, cell {v.Cell:X8} ({_server})");
            Say($"learned vendor {v.Name}, {v.Where}: /rnav go {v.Name}");
        }
        return true;
    }

    private void TakeInVendorFile()
    {
        try
        {
            string path = NavFile(CustomVendorsFile);
            if (!File.Exists(path)) return;
            DateTime t = File.GetLastWriteTimeUtc(path);
            if (t == _vendorFileUtc) return;
            _vendorFileUtc = t;
            bool clean = _vendors.Version == _savedVendorsVersion;
            _vendors.MergeFrom(CustomVendorStore.Parse(File.ReadAllText(path)));
            if (clean) _savedVendorsVersion = _vendors.Version;   // only what the file already has
        }
        catch (Exception ex) { Host.Log($"[RynthNav] {CustomVendorsFile}: {ex.Message}"); }
    }

    private void SaveCustomVendors()
    {
        _vendorFileUtc = default;
        TakeInVendorFile();
        _savedVendorsVersion = _vendors.Version;
        WriteLater(CustomVendorsFile, _vendors.Serialize());
    }

    private void OnLogoutVendors()
    {
        if (_vendorsLoaded && _vendors.Version != _savedVendorsVersion) SaveCustomVendors();
        _vendorToRead = 0; _openedVendors.Clear();
    }

    private void CmdVendors(string rest)
    {
        const string usage = "/rnav vendors on|off | list | forget <name> | clear confirm";
        string[] a = rest.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string verb = a.Length > 0 ? a[0].ToLowerInvariant() : "", arg = a.Length > 1 ? a[1] : "";
        if (verb is "on" or "off")
        {
            _learnVendors = verb == "on";
            NavDataConfig.WriteSwitch("learnVendors", _learnVendors);
            Say($"learning vendors: {(_learnVendors ? "ON — a shop you open that isn't on the map is added" : "OFF (the ones already learned stay)")}");
            return;
        }
        if (verb is not ("" or "list" or "forget" or "clear")) { SayFail(usage); return; }
        if (!_vendorsLoaded) { SayFail($"vendors: {CustomVendorsFile} isn't loaded yet"); return; }
        if (_server.Length == 0) { SayFail("vendors: not logged in to a server yet"); return; }
        List<CustomVendor> list = _vendors.For(_server);
        switch (verb)
        {
            case "":
                Say($"learning vendors: {(_learnVendors ? "ON" : "OFF")}; {list.Count} learned on {_server} — {usage}");
                return;
            case "forget":
                if (arg.Length == 0) { SayFail("/rnav vendors forget <name>"); return; }
                int n = _vendors.Forget(_server, arg, DateTime.UtcNow);
                if (n == 0) SayFail($"vendors: no learned vendor called {arg} on {_server}");
                else Say($"vendors: forgot {n} called {arg} on {_server}");
                return;
            case "clear":
                if (!arg.Equals("confirm", StringComparison.OrdinalIgnoreCase)) SayFail($"vendors: /rnav vendors clear confirm forgets all {list.Count} learned on {_server}");
                else Say($"vendors: forgot all {_vendors.Clear(_server, DateTime.UtcNow)} learned on {_server}");
                return;
        }
        if (list.Count == 0) { Say($"vendors: none learned on {_server} yet — open the shop of one the map doesn't have"); return; }
        bool hasPos = PlayerMapPos(out double pns, out double pew);
        double Far(CustomVendor v) => hasPos && v.OnMap ? NavCoords.Distance(pns, pew, v.Ns, v.Ew) : double.MaxValue;
        list.Sort((p, q) => Far(p).CompareTo(Far(q)));
        Say($"vendors: {list.Count} learned on {_server}:");
        for (int i = 0; i < list.Count; i++)
        {
            if (i == 20) { Say($"  … and {list.Count - 20} more"); break; }
            CustomVendor v = list[i];
            Say($"  {v.Name}, {v.Where}{(hasPos && v.OnMap ? ", " + NavCoords.FmtDistance(Far(v)) : "")}");
        }
    }
}
