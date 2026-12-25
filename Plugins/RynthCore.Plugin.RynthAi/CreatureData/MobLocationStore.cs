// ============================================================================
//  Monster location tracker (2026-12-11): where each monster was first seen, per server.
//
//    CreatureData\<server>\mob_locations.json   <server> = DifficultyTier.ServerKey, the folder the
//                                               server's creatures.json lives in (CreatureProfileStore)
//
//  Rules:
//    * Nothing is written until the server is known. Sightings that arrive first (the login burst)
//      wait in memory (MaxPending) and go into that server's file once SetServer names it; a logout
//      (ResetServer) saves and forgets the server, so the next login - maybe another server - starts
//      clean. There is no shared or default file.
//    * One sample per spot: a monster seen again within SameSpot of a spot it already has only moves
//      its last-seen time in memory. That alone never makes a write; a new spot, a new creature type
//      or level does. At most MaxSamplesPerMob samples a monster (the oldest go) and MaxMobs monsters
//      a file (the least recently seen go).
//    * Saves: at most every SaveIntervalMs (SaveIfDue), plus at logout and unload (Save). Several
//      clients on one server share the file: a save first reads the file again when it changed since
//      this client last read or wrote it, and merges it in (the union of the samples), under a named
//      mutex, then writes a temp file of this process's own and moves it over the file in one step.
//    * A file that doesn't parse is never overwritten: it is renamed to .bad-<UTC time> and the
//      store starts empty. A file that can't be read at all (locked) holds the save back.
//    * The hunt areas (MobLocationEntry.Outdoors / Dungeons) are worked out from the samples on load
//      and after each change; the file has the samples only.
//  Thread-safe (one lock); RynthAi calls it from its tick, the /ra mobwhere command and the export.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace RynthCore.Plugin.RynthAi.CreatureData;

/// <summary>One sighting, as the plugin's gate passed it (MobLocationGate).</summary>
internal readonly record struct MobSighting(
    string Name, uint Wcid, int CreatureType, int Level,
    double Ns, double Ew, double Z, uint Cell, bool InDungeon, DateTime Utc);

internal enum MobRecordResult
{
    /// <summary>Not a monster the tracker keeps (no name or wcid, a player weenie, a prop or critter type).</summary>
    Ignored,
    /// <summary>The server isn't known yet: kept in memory until it is.</summary>
    Buffered,
    /// <summary>A spot this monster already has (only its last-seen time moved).</summary>
    KnownSpot,
    /// <summary>A new sample.</summary>
    Added,
}

internal sealed class MobLocationStore
{
    public const string FileName = "mob_locations.json";
    public const int MaxSamplesPerMob = 64;
    public const int MaxMobs = 3000;
    /// <summary>Sightings kept while the server isn't known yet.</summary>
    public const int MaxPending = 2000;
    /// <summary>Map degrees (~12 yd) within which a sighting is the same spot.</summary>
    public const double SameSpot = 0.05;
    /// <summary>Map degrees (240 yd) of gap that still joins outdoor samples into one hunt area.</summary>
    public const double ClusterGap = 1.0;
    public const long SaveIntervalMs = 60_000;

    /// <summary>The CreatureData folder (CreatureProfileStore's; the offline tests point that at a scratch folder).</summary>
    internal static string Folder => CreatureProfileStore.Folder;

    /// <summary>Milliseconds, monotonic (the tests set their own).</summary>
    internal Func<long> Clock = static () => Environment.TickCount64;

    private readonly object _lock = new();
    private readonly Dictionary<string, MobLocationEntry> _mobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MobSighting> _pending = new();
    private string _serverKey = string.Empty;
    private bool _dirty;
    private long _lastSaveMs;
    /// <summary>The file as this client last read or wrote it (length, write time); (0, 0) = not read.</summary>
    private (long Len, long Ticks) _diskStamp;
    private string _lastProblem = string.Empty;

    public string ServerKey { get { lock (_lock) return _serverKey; } }
    /// <summary>This server's file; "" while the server isn't known.</summary>
    public string FilePath { get { lock (_lock) return FileFor(_serverKey); } }
    public bool IsDirty { get { lock (_lock) return _dirty; } }
    public int Count { get { lock (_lock) return _mobs.Count; } }
    public int PendingCount { get { lock (_lock) return _pending.Count; } }
    /// <summary>The last load or save problem, for the log ("" = none). Read clears it.</summary>
    public string TakeProblem() { lock (_lock) { string p = _lastProblem; _lastProblem = string.Empty; return p; } }

    public static string FileFor(string serverKey) =>
        string.IsNullOrEmpty(serverKey) ? string.Empty : Path.Combine(Folder, serverKey, FileName);

    // ── Server ───────────────────────────────────────────────────────────

    /// <summary>
    /// Use <paramref name="serverKey"/>'s file: saves the current server's first, loads this one, and
    /// files the sightings that waited for it. "" or the same server: nothing. Returns a line for the
    /// log, or null.
    /// </summary>
    public string? SetServer(string serverKey)
    {
        serverKey = serverKey?.Trim() ?? string.Empty;
        lock (_lock)
            if (serverKey.Length == 0 || string.Equals(serverKey, _serverKey, StringComparison.OrdinalIgnoreCase)) return null;
        Save();
        lock (_lock)
        {
            _serverKey = serverKey;
            _mobs.Clear();
            _dirty = false;
            _diskStamp = default;
            string? note = LoadLocked();
            _lastSaveMs = Clock();
            int added = 0;
            foreach (MobSighting s in _pending)
                if (ApplyLocked(s) == MobRecordResult.Added) added++;
            _pending.Clear();
            string line = $"{_mobs.Count} monster(s) known";
            if (added > 0) line += $", {added} new spot(s) from before the server was known";
            return note != null ? line + "; " + note : line;
        }
    }

    /// <summary>Logout or character switch: save, then forget the server and everything waiting for it.</summary>
    public void ResetServer()
    {
        Save();
        lock (_lock)
        {
            _serverKey = string.Empty;
            _mobs.Clear();
            _pending.Clear();
            _dirty = false;
            _diskStamp = default;
        }
    }

    // ── Recording ────────────────────────────────────────────────────────

    /// <summary>Files one sighting (see <see cref="MobRecordResult"/>).</summary>
    public MobRecordResult Record(in MobSighting s)
    {
        if (string.IsNullOrWhiteSpace(s.Name) || s.Wcid == 0 || PlayerWeenies.IsPlayerWcid(s.Wcid)
            || !CreatureTypeNames.IsHuntMobType(s.CreatureType))
            return MobRecordResult.Ignored;
        lock (_lock)
        {
            if (_serverKey.Length == 0)
            {
                if (_pending.Count >= MaxPending) return MobRecordResult.Ignored;
                _pending.Add(s);
                return MobRecordResult.Buffered;
            }
            return ApplyLocked(s);
        }
    }

    /// <summary>An appraised monster's level: kept on its entry (a write only when it changed). False when it has no entry.</summary>
    public bool NoteLevel(string name, uint wcid, int level)
    {
        if (level <= 0 || string.IsNullOrWhiteSpace(name)) return false;
        lock (_lock)
        {
            if (!_mobs.TryGetValue(MakeKey(name, wcid), out MobLocationEntry? e)) return false;
            if (e.Level == level) return false;
            e.Level = level;
            _dirty = true;
            return true;
        }
    }

    private MobRecordResult ApplyLocked(in MobSighting s)
    {
        string name = s.Name.Trim();
        string key = MakeKey(name, s.Wcid);
        long t = ToUnix(s.Utc);
        if (!_mobs.TryGetValue(key, out MobLocationEntry? e))
        {
            EvictLocked(MaxMobs - 1);
            e = new MobLocationEntry { Name = name, Wcid = s.Wcid };
            _mobs[key] = e;
        }
        bool changed = false;
        if (s.CreatureType > 0 && e.CreatureType <= 0) { e.CreatureType = s.CreatureType; changed = true; }
        if (s.Level > 0 && e.Level != s.Level) { e.Level = s.Level; changed = true; }
        if (t > e.LastSeenUnix) e.LastSeenUnix = t;   // memory only: never a write on its own

        ushort lb = (ushort)(s.Cell >> 16);
        if (FindSpot(e.Samples, s.InDungeon, lb, s.Ns, s.Ew) >= 0)
        {
            if (changed) _dirty = true;
            return MobRecordResult.KnownSpot;
        }
        e.Samples.Add(new MobLocationSample
        {
            Ns = Math.Round(s.Ns, 4), Ew = Math.Round(s.Ew, 4), Z = Math.Round(s.Z, 2),
            Cell = s.Cell, InDungeon = s.InDungeon, SeenUnix = t,
        });
        TrimSamples(e);
        Recompute(e);
        _dirty = true;
        return MobRecordResult.Added;
    }

    /// <summary>Drops the least recently seen monsters until at most <paramref name="keep"/> are left.</summary>
    private void EvictLocked(int keep)
    {
        while (_mobs.Count > keep && _mobs.Count > 0)
        {
            string? oldest = null;
            long at = long.MaxValue;
            foreach (var kv in _mobs)
                if (kv.Value.LastSeenUnix < at) { at = kv.Value.LastSeenUnix; oldest = kv.Key; }
            if (oldest == null) break;
            _mobs.Remove(oldest);
            _dirty = true;
        }
    }

    private static void TrimSamples(MobLocationEntry e)
    {
        if (e.Samples.Count <= MaxSamplesPerMob) return;
        e.Samples.Sort(static (a, b) => a.SeenUnix.CompareTo(b.SeenUnix));
        e.Samples.RemoveRange(0, e.Samples.Count - MaxSamplesPerMob);
    }

    private static int FindSpot(List<MobLocationSample> samples, bool inDungeon, ushort lb, double ns, double ew)
    {
        for (int i = 0; i < samples.Count; i++)
        {
            MobLocationSample s = samples[i];
            if (s.InDungeon != inDungeon) continue;
            if (inDungeon && s.Landblock != lb) continue;
            double dn = s.Ns - ns, de = s.Ew - ew;
            if (dn * dn + de * de <= SameSpot * SameSpot) return i;
        }
        return -1;
    }

    // ── Files ────────────────────────────────────────────────────────────

    /// <summary>Saves when there is something new and the last save is SaveIntervalMs old.</summary>
    public bool SaveIfDue()
    {
        lock (_lock)
            if (!_dirty || _serverKey.Length == 0 || Clock() - _lastSaveMs < SaveIntervalMs) return false;
        return Save();
    }

    /// <summary>Saves now when there is something new (logout, unload, a server change). True when written.</summary>
    public bool Save()
    {
        lock (_lock)
        {
            if (!_dirty || _serverKey.Length == 0) return false;
            string path = FileFor(_serverKey);
            string tmp = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
            using var gate = new FileGate(path);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var stamp = StampOf(path);
                if (stamp.Len >= 0 && stamp != _diskStamp)
                {
                    // Another client wrote it since we last read or wrote it: take its sightings too.
                    switch (TryRead(path, out MobLocationFile? disk, out string why))
                    {
                        case ReadResult.Ok:
                            MergeLocked(disk!.Mobs);
                            break;
                        case ReadResult.Corrupt:
                            if (!Quarantine(path, why)) return false;   // never overwrite what we couldn't read
                            break;
                        default:
                            _lastProblem = $"monster locations not saved: {path} can't be read ({why}); trying again later";
                            return false;
                    }
                }
                var file = new MobLocationFile { Schema = 1, Mobs = new List<MobLocationEntry>(_mobs.Values) };
                file.Mobs.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                string json = JsonSerializer.Serialize(file, MobLocationJsonContext.Default.MobLocationFile);
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
                _diskStamp = StampOf(path);
                _dirty = false;
                _lastSaveMs = Clock();
                return true;
            }
            catch (Exception ex)
            {
                _lastProblem = $"monster locations not saved to {path}: {ex.Message}";
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return false;
            }
        }
    }

    /// <summary>Reads this server's file into memory (caller holds the lock). A note for the log, or null.</summary>
    private string? LoadLocked()
    {
        string path = FileFor(_serverKey);
        var stamp = StampOf(path);
        if (stamp.Len < 0) { _diskStamp = stamp; return null; }
        switch (TryRead(path, out MobLocationFile? file, out string why))
        {
            case ReadResult.Ok:
                _diskStamp = stamp;
                int dropped = 0;
                foreach (MobLocationEntry e in file!.Mobs)
                {
                    if (!Normalise(e)) { dropped++; continue; }
                    string key = MakeKey(e.Name, e.Wcid);
                    if (_mobs.TryGetValue(key, out MobLocationEntry? have)) Union(have, e);
                    else _mobs[key] = e;
                }
                bool wasDirty = _dirty;
                EvictLocked(MaxMobs);
                _dirty = wasDirty || dropped > 0 || _dirty;
                return dropped > 0 ? $"{dropped} unusable row(s) left out" : null;
            case ReadResult.Corrupt:
                return Quarantine(path, why)
                    ? $"{FileName} didn't parse ({why}): kept as {Path.GetFileName(_lastQuarantine)}, starting empty"
                    : $"{FileName} didn't parse ({why}) and couldn't be moved aside: nothing is saved over it";
            default:
                // Locked or unreadable: (0, 0) never matches a real file, so the first save reads it again.
                _diskStamp = default;
                return $"{FileName} can't be read now ({why}); it is read again before the first save";
        }
    }

    private void MergeLocked(List<MobLocationEntry> disk)
    {
        foreach (MobLocationEntry d in disk)
        {
            if (!Normalise(d)) continue;
            string key = MakeKey(d.Name, d.Wcid);
            if (_mobs.TryGetValue(key, out MobLocationEntry? have)) Union(have, d);
            else _mobs[key] = d;
        }
        EvictLocked(MaxMobs);
    }

    /// <summary>Adds <paramref name="from"/>'s spots, times, type and level to <paramref name="into"/>.</summary>
    private static void Union(MobLocationEntry into, MobLocationEntry from)
    {
        foreach (MobLocationSample s in from.Samples)
        {
            int at = FindSpot(into.Samples, s.InDungeon, s.Landblock, s.Ns, s.Ew);
            if (at < 0) into.Samples.Add(s);
            else if (s.SeenUnix > 0 && (into.Samples[at].SeenUnix == 0 || s.SeenUnix < into.Samples[at].SeenUnix))
                into.Samples[at].SeenUnix = s.SeenUnix;   // the first sighting of the spot
        }
        if (from.LastSeenUnix > into.LastSeenUnix) into.LastSeenUnix = from.LastSeenUnix;
        if (into.CreatureType <= 0 && from.CreatureType > 0) into.CreatureType = from.CreatureType;
        if (into.Level <= 0 && from.Level > 0) into.Level = from.Level;
        TrimSamples(into);
        Recompute(into);
    }

    /// <summary>A row read from a file: usable (and tidied, its areas worked out) or not.</summary>
    private static bool Normalise(MobLocationEntry? e)
    {
        if (e == null || string.IsNullOrWhiteSpace(e.Name) || e.Wcid == 0 || PlayerWeenies.IsPlayerWcid(e.Wcid)
            || !CreatureTypeNames.IsHuntMobType(e.CreatureType))
            return false;
        e.Name = e.Name.Trim();
        e.Samples ??= new List<MobLocationSample>();
        e.Samples.RemoveAll(static s => s == null || !double.IsFinite(s.Ns) || !double.IsFinite(s.Ew));
        if (e.Samples.Count == 0) return false;
        TrimSamples(e);
        Recompute(e);
        return true;
    }

    private enum ReadResult { Ok, Corrupt, Unreadable }

    private static ReadResult TryRead(string path, out MobLocationFile? file, out string why)
    {
        file = null;
        why = string.Empty;
        string json;
        try { json = File.ReadAllText(path); }
        catch (FileNotFoundException) { file = new MobLocationFile(); return ReadResult.Ok; }
        catch (Exception ex) { why = ex.Message; return ReadResult.Unreadable; }
        if (string.IsNullOrWhiteSpace(json)) { file = new MobLocationFile(); return ReadResult.Ok; }
        try
        {
            file = JsonSerializer.Deserialize(json, MobLocationJsonContext.Default.MobLocationFile);
            if (file == null) { why = "empty document"; return ReadResult.Corrupt; }
            file.Mobs ??= new List<MobLocationEntry>();
            return ReadResult.Ok;
        }
        catch (Exception ex) { why = ex.Message.Length > 120 ? ex.Message[..120] : ex.Message; return ReadResult.Corrupt; }
    }

    private string _lastQuarantine = string.Empty;

    /// <summary>Renames a file that didn't parse to .bad-&lt;UTC time&gt;. False when it couldn't be moved.</summary>
    private bool Quarantine(string path, string why)
    {
        try
        {
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string bad = path + ".bad-" + stamp;
            for (int n = 2; File.Exists(bad); n++) bad = path + ".bad-" + stamp + "-" + n.ToString(CultureInfo.InvariantCulture);
            File.Move(path, bad);
            _lastQuarantine = bad;
            _diskStamp = (-1, 0);
            _lastProblem = $"{path} didn't parse ({why}): renamed to {Path.GetFileName(bad)}";
            return true;
        }
        catch (Exception ex)
        {
            _lastProblem = $"{path} didn't parse ({why}) and couldn't be renamed ({ex.Message}): not saved over";
            _diskStamp = default;
            return false;
        }
    }

    private static (long Len, long Ticks) StampOf(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? (fi.Length, fi.LastWriteTimeUtc.Ticks) : (-1, 0);
        }
        catch { return (0, -1); }   // can't tell: never matches, so a save reads the file (and stops if it can't)
    }

    /// <summary>A named mutex per file, so clients on one server don't read-merge-write at the same time. Never throws.</summary>
    private sealed class FileGate : IDisposable
    {
        private readonly Mutex? _mutex;
        private readonly bool _held;

        public FileGate(string path)
        {
            try
            {
                uint h = 2166136261;
                foreach (char c in path.ToLowerInvariant()) { h ^= c; h *= 16777619; }
                _mutex = new Mutex(false, @"Local\RynthAi.MobLocations." + h.ToString("X8", CultureInfo.InvariantCulture));
                try { _held = _mutex.WaitOne(2000); }
                catch (AbandonedMutexException) { _held = true; }
            }
            catch { _mutex = null; }
        }

        public void Dispose()
        {
            try { if (_held) _mutex?.ReleaseMutex(); } catch { }
            try { _mutex?.Dispose(); } catch { }
        }
    }

    // ── Areas ────────────────────────────────────────────────────────────

    /// <summary>Works out <paramref name="e"/>'s outdoor hunt areas and dungeons from its samples.</summary>
    internal static void Recompute(MobLocationEntry e)
    {
        var outdoor = new List<MobLocationSample>();
        var dungeons = new Dictionary<ushort, int>();
        foreach (MobLocationSample s in e.Samples)
        {
            if (!s.InDungeon) outdoor.Add(s);
            else dungeons[s.Landblock] = dungeons.TryGetValue(s.Landblock, out int n) ? n + 1 : 1;
        }
        e.Outdoors = Cluster(outdoor);
        e.Dungeons = new List<MobDungeonArea>(dungeons.Count);
        foreach (var kv in dungeons) e.Dungeons.Add(new MobDungeonArea { Landblock = kv.Key, Count = kv.Value });
        e.Dungeons.Sort(static (a, b) => b.Count != a.Count ? b.Count.CompareTo(a.Count) : a.Landblock.CompareTo(b.Landblock));
    }

    /// <summary>
    /// Single-linkage clusters: samples within <see cref="ClusterGap"/> of each other (directly or through
    /// others) are one area; a monster seen in two places far apart gets two. Most samples first.
    /// </summary>
    internal static List<MobOutdoorArea> Cluster(IReadOnlyList<MobLocationSample> pts)
    {
        var areas = new List<MobOutdoorArea>();
        int n = pts.Count;
        if (n == 0) return areas;
        int[] parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        double gap2 = ClusterGap * ClusterGap;
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
            {
                double dn = pts[i].Ns - pts[j].Ns, de = pts[i].Ew - pts[j].Ew;
                if (dn * dn + de * de <= gap2) { int a = Find(i), b = Find(j); if (a != b) parent[b] = a; }
            }
        var byRoot = new Dictionary<int, MobOutdoorArea>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            MobLocationSample s = pts[i];
            if (!byRoot.TryGetValue(r, out MobOutdoorArea? a))
                byRoot[r] = a = new MobOutdoorArea { MinNs = s.Ns, MaxNs = s.Ns, MinEw = s.Ew, MaxEw = s.Ew };
            a.MinNs = Math.Min(a.MinNs, s.Ns); a.MaxNs = Math.Max(a.MaxNs, s.Ns);
            a.MinEw = Math.Min(a.MinEw, s.Ew); a.MaxEw = Math.Max(a.MaxEw, s.Ew);
            a.CNs += s.Ns; a.CEw += s.Ew; a.Count++;
        }
        foreach (MobOutdoorArea a in byRoot.Values)
        {
            a.CNs /= a.Count; a.CEw /= a.Count;
            areas.Add(a);
        }
        areas.Sort(static (a, b) => b.Count != a.Count ? b.Count.CompareTo(a.Count) : b.Radius.CompareTo(a.Radius));
        return areas;
    }

    // ── Lookup ───────────────────────────────────────────────────────────

    /// <summary>
    /// /ra mobwhere: the lines that say where <paramref name="name"/> was seen (every wcid of that
    /// name), or an empty list when it never was.
    /// </summary>
    public List<string> Describe(string name, int maxAreas = 4)
    {
        var lines = new List<string>();
        name = name?.Trim() ?? string.Empty;
        if (name.Length == 0) return lines;
        lock (_lock)
        {
            var hits = new List<MobLocationEntry>();
            foreach (MobLocationEntry e in _mobs.Values)
                if (e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) hits.Add(e);
            if (hits.Count == 0)
                foreach (MobLocationEntry e in _mobs.Values)
                    if (e.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) hits.Add(e);
            hits.Sort(static (a, b) => b.Samples.Count.CompareTo(a.Samples.Count));
            for (int h = 0; h < hits.Count && h < 5; h++)
            {
                MobLocationEntry e = hits[h];
                var sb = new StringBuilder();
                sb.Append(e.Name).Append(" (wcid ").Append(e.Wcid.ToString(CultureInfo.InvariantCulture));
                if (e.CreatureType > 0) sb.Append(", ").Append(CreatureTypeNames.Name(e.CreatureType));
                if (e.Level > 0) sb.Append(", level ").Append(e.Level.ToString(CultureInfo.InvariantCulture));
                sb.Append("): ").Append(e.Samples.Count.ToString(CultureInfo.InvariantCulture)).Append(" spot(s)");
                for (int i = 0; i < e.Outdoors.Count && i < maxAreas; i++)
                {
                    MobOutdoorArea a = e.Outdoors[i];
                    sb.Append(i == 0 ? "; outdoors " : ", ").Append(FormatCoords(a.CNs, a.CEw));
                    if (a.Count > 1) sb.Append(" (").Append(a.Count.ToString(CultureInfo.InvariantCulture)).Append(" spots, ")
                        .Append(Math.Round(a.Radius * 240).ToString(CultureInfo.InvariantCulture)).Append(" yd across)");
                }
                if (e.Outdoors.Count > maxAreas) sb.Append(", and ").Append((e.Outdoors.Count - maxAreas).ToString(CultureInfo.InvariantCulture)).Append(" more areas");
                for (int i = 0; i < e.Dungeons.Count && i < maxAreas; i++)
                    sb.Append(i == 0 ? "; dungeons " : ", ").Append("landblock 0x").Append(e.Dungeons[i].Landblock.ToString("X4", CultureInfo.InvariantCulture))
                        .Append(" (").Append(e.Dungeons[i].Count.ToString(CultureInfo.InvariantCulture)).Append(')');
                lines.Add(sb.ToString());
            }
            if (hits.Count > 5) lines.Add($"...and {hits.Count - 5} more monsters matching '{name}'.");
        }
        return lines;
    }

    /// <summary>A copy of one entry (tests, diagnostics); null when unknown.</summary>
    internal MobLocationEntry? Get(string name, uint wcid)
    {
        lock (_lock)
        {
            if (!_mobs.TryGetValue(MakeKey(name, wcid), out MobLocationEntry? e)) return null;
            var copy = new MobLocationEntry
            {
                Name = e.Name, Wcid = e.Wcid, CreatureType = e.CreatureType, Level = e.Level, LastSeenUnix = e.LastSeenUnix,
            };
            foreach (MobLocationSample s in e.Samples)
                copy.Samples.Add(new MobLocationSample { Ns = s.Ns, Ew = s.Ew, Z = s.Z, Cell = s.Cell, InDungeon = s.InDungeon, SeenUnix = s.SeenUnix });
            Recompute(copy);
            return copy;
        }
    }

    public static string FormatCoords(double ns, double ew) =>
        string.Format(CultureInfo.InvariantCulture, "{0:0.0}{1}, {2:0.0}{3}",
            Math.Abs(ns), ns >= 0 ? "N" : "S", Math.Abs(ew), ew >= 0 ? "E" : "W");

    private static long ToUnix(DateTime utc)
    {
        if (utc.Kind == DateTimeKind.Unspecified) utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return new DateTimeOffset(utc.ToUniversalTime()).ToUnixTimeSeconds();
    }

    private static string MakeKey(string name, uint wcid) => name.Trim() + "|" + wcid.ToString(CultureInfo.InvariantCulture);
}
