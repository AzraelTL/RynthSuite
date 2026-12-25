using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.CreatureData;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginCore;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The monster location tracker (2026-12-11): CreatureData\MobLocationStore (one first-seen spot per
// place, caps, merge-on-save between clients, a file that doesn't parse moved aside, nothing written
// before the server is known), MobLocationGate, and the plugin's path from the object cache's
// classify queue to the store (RynthAiPlugin.MobLocations.cs). Files go to the scratch CreatureData.
internal static class MobLocationTests
{
    private static readonly BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly DateTime T0 = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
    private const uint OutdoorCell = 0xA9B4001Au;   // a landscape cell (low word < 0x100)

    public static void Register(Runner r)
    {
        r.Add("mobloc: the setting is off by default", DefaultOff);
        r.Add("mobloc: a known spot only moves last-seen (no write); a new spot is a sample", SameSpot);
        r.Add("mobloc: samples a monster are capped (the oldest go)", SampleCap);
        r.Add("mobloc: monsters a file are capped (the least recently seen go)", MobCap);
        r.Add("mobloc: saves are compact, samples only, at most once a minute", CompactAndThrottled);
        r.Add("mobloc: two clients on one server: a save merges the other's sightings", MergeOnSave);
        r.Add("mobloc: a file that doesn't parse is moved to .bad-<time>, never overwritten", CorruptFile);
        r.Add("mobloc: nothing is written before the server is known; a logout forgets it", ServerBuffering);
        r.Add("mobloc: outdoor samples cluster into hunt areas; dungeons by landblock", Clustering);
        r.Add("mobloc: an appraised level is kept, a write only when it changes", Level);
        r.Add("mobloc: the gate (players, NPCs, props, attackable, position, dungeon)", Gate);
        r.Add("mobloc: hunt types keep Human / Empyrean / unknown, drop props and critters", HuntTypes);
        r.Add("mobloc: plugin path: create/classify queues, health updates don't, NPCs skipped, server waited for", PluginPath);
    }

    // ── Fixtures ─────────────────────────────────────────────────────────

    private static string Server(string name)
    {
        string key = "mobloc-" + name;
        string dir = Path.Combine(CreatureProfileStore.Folder, key);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        return key;
    }

    private static MobLocationStore Store(string key, Func<long>? clock = null)
    {
        var s = new MobLocationStore();
        if (clock != null) s.Clock = clock;
        s.SetServer(key);
        return s;
    }

    private static MobSighting Seen(string name, uint wcid, double ns, double ew, DateTime? at = null, bool dungeon = false,
                                    uint cell = OutdoorCell, int type = 3, int level = 0) =>
        new(name, wcid, type, level, ns, ew, 10, cell, dungeon, at ?? T0);

    private static string Text(string key) => File.ReadAllText(MobLocationStore.FileFor(key));

    // ── Store ────────────────────────────────────────────────────────────

    private static void DefaultOff()
    {
        Check.False(new LegacyUiSettings().TrackMobLocations, "TrackMobLocations defaults off");
    }

    private static void SameSpot()
    {
        string key = Server("spot");
        var s = Store(key);
        Check.Eq(s.Record(Seen("Drudge Skulker", 7, 10.0, 20.0)), MobRecordResult.Added, "first sighting: a sample");
        Check.True(s.Save(), "written");
        Check.False(s.IsDirty, "clean after the save");
        Check.Eq(s.Record(Seen("Drudge Skulker", 7, 10.02, 20.01, T0.AddHours(1))), MobRecordResult.KnownSpot, "~5 yd off: the same spot");
        Check.False(s.IsDirty, "a later sighting at a known spot makes no write");
        Check.Eq(s.Get("Drudge Skulker", 7)!.LastSeenUnix, new DateTimeOffset(T0.AddHours(1)).ToUnixTimeSeconds(), "its last-seen moved (in memory)");
        Check.Eq(s.Get("Drudge Skulker", 7)!.Samples[0].Ns, 10.0, "the first-seen spot is kept");
        Check.Eq(s.Record(Seen("Drudge Skulker", 7, 10.3, 20.0)), MobRecordResult.Added, "~70 yd off: a new spot");
        Check.True(s.IsDirty, "a new spot is a write");
        Check.Eq(s.Record(Seen("Drudge Skulker", 8, 10.0, 20.0)), MobRecordResult.Added, "another wcid of the name is its own monster");
        Check.Eq(s.Record(Seen("Drudge Skulker", 7, 10.0, 20.0, dungeon: true, cell: 0x01830105u)), MobRecordResult.Added,
            "the same numbers in a dungeon are another spot");
        Check.Eq(s.Record(Seen("Drudge Skulker", 7, 10.0, 20.0, dungeon: true, cell: 0x01840105u)), MobRecordResult.Added,
            "...and in another dungeon another again");
        Check.Eq(s.Record(Seen("", 7, 1, 1)), MobRecordResult.Ignored, "no name: ignored");
        Check.Eq(s.Record(Seen("X", 0, 1, 1)), MobRecordResult.Ignored, "no wcid: ignored");
        Check.Eq(s.Record(Seen("Player", 1, 1, 1)), MobRecordResult.Ignored, "a player weenie: ignored");
        Check.Eq(s.Record(Seen("Wall", 99, 1, 1, type: 64)), MobRecordResult.Ignored, "a prop type: ignored");
    }

    private static void SampleCap()
    {
        string key = Server("cap");
        var s = Store(key);
        for (int i = 0; i < MobLocationStore.MaxSamplesPerMob + 10; i++)
            s.Record(Seen("Mosswart", 400, i * 0.1, 0, T0.AddMinutes(i)));
        var e = s.Get("Mosswart", 400)!;
        Check.Eq(e.Samples.Count, MobLocationStore.MaxSamplesPerMob, "at most MaxSamplesPerMob samples");
        Check.Eq(e.Samples.Min(x => x.Ns), 1.0, "the 10 oldest went");
    }

    private static void MobCap()
    {
        string key = Server("mobcap");
        var s = Store(key);
        for (int i = 0; i < MobLocationStore.MaxMobs; i++)
            s.Record(Seen("Mob " + i, (uint)(1000 + i), 0, 0, T0.AddSeconds(i)));
        Check.Eq(s.Count, MobLocationStore.MaxMobs, "full");
        s.Record(Seen("Mob 0", 1000, 5, 5, T0.AddDays(1)));   // seen again: no longer the oldest
        s.Record(Seen("Newcomer", 99999, 1, 1, T0.AddDays(2)));
        Check.Eq(s.Count, MobLocationStore.MaxMobs, "still at the cap");
        Check.True(s.Get("Newcomer", 99999) != null, "the new one is in");
        Check.True(s.Get("Mob 0", 1000) != null, "the one seen again stays");
        Check.True(s.Get("Mob 1", 1001) == null, "the least recently seen went");
    }

    private static void CompactAndThrottled()
    {
        string key = Server("compact");
        long now = 1_000_000;
        var s = Store(key, () => now);
        s.Record(Seen("Banderling", 2, 1, 2, type: 2));
        Check.False(s.SaveIfDue(), "not a minute since the server was set: not yet");
        now += MobLocationStore.SaveIntervalMs;
        Check.True(s.SaveIfDue(), "a minute on: saved");
        string json = Text(key);
        Check.False(json.Contains('\n'), "compact: one line");
        Check.False(json.Contains("Outdoors", StringComparison.OrdinalIgnoreCase) || json.Contains("Radius", StringComparison.OrdinalIgnoreCase),
            "no worked-out areas in the file");
        Check.True(json.Contains("\"samples\"") && json.Contains("\"ns\":1"), "the samples are");
        s.Record(Seen("Banderling", 2, 5, 5, type: 2));
        Check.False(s.SaveIfDue(), "right after a save: not again");
        Check.True(s.Save(), "a save at logout or unload goes now");
        Check.False(Directory.GetFiles(Path.GetDirectoryName(MobLocationStore.FileFor(key))!, "*.tmp").Any(), "no temp file left");

        var back = Store(key);
        var e = back.Get("Banderling", 2)!;
        Check.Eq(e.Samples.Count, 2, "reloaded: both spots");
        Check.Eq(e.Outdoors.Count, 2, "...and the areas are worked out again on load");
    }

    private static void MergeOnSave()
    {
        string key = Server("merge");
        var a = Store(key);
        var b = Store(key);
        a.Record(Seen("Tusker Guard", 8, 1, 1, type: 8));
        Check.True(a.Save(), "client A saves");
        b.Record(Seen("Grievver", 44, 5, 5, type: 44));
        b.Record(Seen("Tusker Guard", 8, 3, 3, T0.AddHours(2), type: 8));
        Check.True(b.Save(), "client B saves");
        var check = Store(key);
        Check.True(check.Get("Tusker Guard", 8)?.Samples.Count == 2 && check.Get("Grievver", 44) != null,
            "B's save kept A's sighting (union, not last writer wins)");
        a.Record(Seen("Mattekar", 23, 9, 9, type: 23));
        Check.True(a.Save(), "A saves again");
        var all = Store(key);
        Check.Eq(all.Count, 3, "everything from both");
        Check.Eq(all.Get("Tusker Guard", 8)!.Samples.Count, 2, "A's save kept B's new spot of the same monster");
    }

    private static void CorruptFile()
    {
        string key = Server("corrupt");
        string path = MobLocationStore.FileFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string broken = "{\"schema\":1,\"mobs\":[{\"name\":\"Drudge\",\"wcid\":7,";
        File.WriteAllText(path, broken);
        var s = new MobLocationStore();
        string? note = s.SetServer(key);
        Check.True(note != null && note.Contains("didn't parse"), $"the log says so ({note})");
        Check.Eq(s.Count, 0, "starts empty");
        string[] bad = Directory.GetFiles(Path.GetDirectoryName(path)!, "mob_locations.json.bad-*");
        Check.Eq(bad.Length, 1, "moved to .bad-<time>");
        Check.Eq(bad.Length == 1 ? File.ReadAllText(bad[0]) : "", broken, "the bad file is kept as it was");
        Check.False(File.Exists(path), "nothing in its place yet");
        s.Record(Seen("Drudge", 7, 1, 1));
        Check.True(s.Save() && File.Exists(path), "the next save starts a fresh file");

        // A file that goes bad while running is caught by the save's re-read, and kept too.
        var other = Store(key);
        File.WriteAllText(path, "not json");
        other.Record(Seen("Lugian", 5, 2, 2, type: 5));
        Check.True(other.Save(), "the save goes on");
        Check.Eq(Directory.GetFiles(Path.GetDirectoryName(path)!, "mob_locations.json.bad-*").Length, 2, "after moving that one aside too");
    }

    private static void ServerBuffering()
    {
        string key = Server("buffer");
        var s = new MobLocationStore();
        Check.Eq(s.Record(Seen("Olthoi Soldier", 1001, 1, 1, type: 1)), MobRecordResult.Buffered, "no server yet: kept in memory");
        Check.False(s.Save(), "nothing to write to");
        Check.False(File.Exists(Path.Combine(CreatureProfileStore.Folder, MobLocationStore.FileName)), "no shared or default file");
        Check.Eq(s.FilePath, "", "no path while the server isn't known");
        string? note = s.SetServer(key);
        Check.True(note != null && note.Contains("1 new spot"), $"filed once the server is known ({note})");
        Check.True(s.Save() && Text(key).Contains("Olthoi Soldier"), "into that server's file");
        s.ResetServer();
        Check.Eq(s.ServerKey, "", "a logout forgets the server");
        Check.Eq(s.Record(Seen("Virindi Profatrix", 19, 3, 3, type: 19)), MobRecordResult.Buffered, "the next sighting waits again");
        Check.False(Text(key).Contains("Virindi"), "...and never lands in the old server's file");
        string key2 = Server("buffer-2");
        s.SetServer(key2);
        s.Save();
        Check.True(Text(key2).Contains("Virindi") && !Text(key2).Contains("Olthoi"), "the next server gets its own");
    }

    private static void Clustering()
    {
        var pts = new List<MobLocationSample>
        {
            new() { Ns = 10, Ew = 10 }, new() { Ns = 10.5, Ew = 10.2 }, new() { Ns = 11.2, Ew = 10.6 },   // a chain within 1 degree
            new() { Ns = 30, Ew = -40 },                                                              // far away
        };
        var areas = MobLocationStore.Cluster(pts);
        Check.Eq(areas.Count, 2, "two areas");
        Check.Eq(areas[0].Count, 3, "the bigger first, linked through its middle point");
        Check.True(Math.Abs(areas[0].MinNs - 10) < 1e-9 && Math.Abs(areas[0].MaxNs - 11.2) < 1e-9, "its box");
        Check.True(Math.Abs(areas[1].CNs - 30) < 1e-9 && areas[1].Count == 1, "the lone one");

        string key = Server("cluster");
        var s = Store(key);
        s.Record(Seen("Sclavus", 26, 1, 1, type: 26));
        s.Record(Seen("Sclavus", 26, 1, 1, dungeon: true, cell: 0x02D40110u, type: 26));
        s.Record(Seen("Sclavus", 26, 1.2, 1, dungeon: true, cell: 0x02D40112u, type: 26));
        var e = s.Get("Sclavus", 26)!;
        Check.Eq(e.Outdoors.Count, 1, "the outdoor one is an area");
        Check.True(e.Dungeons.Count == 1 && e.Dungeons[0].Landblock == 0x02D4 && e.Dungeons[0].Count == 2, "the dungeon ones by landblock");
        var lines = s.Describe("sclavus");
        Check.True(lines.Count == 1 && lines[0].Contains("1.0N, 1.0E") && lines[0].Contains("0x02D4"), $"/ra mobwhere says both ({string.Join(" | ", lines)})");
    }

    private static void Level()
    {
        string key = Server("level");
        var s = Store(key);
        s.Record(Seen("Gromnie", 15, 1, 1, type: 15));
        s.Save();
        Check.False(s.NoteLevel("Unknown Beast", 77, 30), "no entry: nothing");
        Check.True(s.NoteLevel("Gromnie", 15, 12) && s.IsDirty, "a level: kept, a write");
        s.Save();
        Check.False(s.NoteLevel("Gromnie", 15, 12) || s.IsDirty, "the same level again: no write");
        Check.True(Text(key).Contains("\"level\":12"), "saved");
    }

    private static void Gate()
    {
        var ok = new MobSightFacts(true, true, false, true, MobLocationGate.BfAttackable, 2, 3, true, false);
        Check.Eq(MobLocationGate.Decide(ok), MobGateVerdict.Record, "an attackable monster outdoors: recorded");
        Check.Eq(MobLocationGate.Decide(ok with { InDungeon = true }), MobGateVerdict.Record, "in a known dungeon too");
        Check.Eq(MobLocationGate.Decide(ok with { HasName = false }), MobGateVerdict.Wait, "no name yet: wait");
        Check.Eq(MobLocationGate.Decide(ok with { HasWcid = false }), MobGateVerdict.Wait, "no wcid yet: wait");
        Check.Eq(MobLocationGate.Decide(ok with { IsPlayerOrPet = true }), MobGateVerdict.Skip, "a player or pet: skipped");
        Check.Eq(MobLocationGate.Decide(ok with { Bitfield = MobLocationGate.BfAttackable | MobLocationGate.BfVendor }), MobGateVerdict.Skip, "a vendor: skipped");
        Check.Eq(MobLocationGate.Decide(ok with { Bitfield = MobLocationGate.BfAttackable | MobLocationGate.BfPlayer }), MobGateVerdict.Skip, "the player flag: skipped");
        Check.Eq(MobLocationGate.Decide(ok with { Bitfield = 0x4u }), MobGateVerdict.Skip, "not attackable by its bitfield (an NPC): skipped");
        Check.Eq(MobLocationGate.Decide(ok with { Attackable = false }), MobGateVerdict.Skip, "the game says not attackable: skipped");
        Check.Eq(MobLocationGate.Decide(ok with { Attackable = null, Bitfield = null }), MobGateVerdict.Wait, "nothing can tell: wait");
        Check.Eq(MobLocationGate.Decide(ok with { Attackable = null }), MobGateVerdict.Record, "the bitfield alone is enough");
        Check.Eq(MobLocationGate.Decide(ok with { PkStatus = MobLocationGate.PkProtected }), MobGateVerdict.Skip, "PK status Protected (town people): skipped");
        Check.Eq(MobLocationGate.Decide(ok with { CreatureType = 12 }), MobGateVerdict.Skip, "a cow: skipped");
        Check.Eq(MobLocationGate.Decide(ok with { CreatureType = 0 }), MobGateVerdict.Record, "type not known: recorded");
        Check.Eq(MobLocationGate.Decide(ok with { HasPosition = false, InDungeon = null }), MobGateVerdict.Wait, "no position yet: wait");
        Check.Eq(MobLocationGate.Decide(ok with { InDungeon = null }), MobGateVerdict.Wait, "the cell data not loaded: wait, never guess a dungeon");
    }

    private static void HuntTypes()
    {
        foreach (int t in new[] { 0, 3, 31, 51, 63, 45, 500 })
            Check.True(CreatureTypeNames.IsHuntMobType(t), $"type {t} ({CreatureTypeNames.Name(t)}) is hunted");
        foreach (int t in new[] { 12, 25, 39, 41, 69, 72, 73, 74, 80, 40, 43, 64, 66, 68, 76, 87, 91, 93 })
            Check.False(CreatureTypeNames.IsHuntMobType(t), $"type {t} ({CreatureTypeNames.Name(t)}) is not");
    }

    // ── The plugin's path ────────────────────────────────────────────────

    private const uint Player = 0x50000D01, Drudge = 0x80000101, Guard = 0x80000102, Chased = 0x80000103, Indoors = 0x80000104;
    private const uint ItemTypeCreature = 0x10;

    private static void PluginPath()
    {
        FakeHost.Reset();
        FakeServerState.Reset();
        string world = "Mobloc World";
        string key = DifficultyTier.SafeKey(world);
        string dir = Path.Combine(CreatureProfileStore.Folder, key);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        FakeHost.WorldName = world;
        FakeHost.PlayerIdValue = Player;
        var host = FakeHost.Create(Player);
        var p = new RynthAiPlugin();
        typeof(RynthPluginBase).GetMethod("Attach", Any)!.Invoke(p, new object[] { FakeHost.LastApi });
        var dash = new LegacyDashboardRenderer(host);
        void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(p, v);
        Set("_dashboard", dash);
        var cache = new WorldObjectCache(host);
        cache.SetPlayerId(Player);
        Set("_objectCache", cache);
        Set("_playerId", Player);
        void Tick() => typeof(RynthAiPlugin).GetMethod("TickMobLocations", Any)!.Invoke(p, null);
        void Ra(string line)
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            typeof(RynthAiPlugin).GetMethod("DispatchRaCommand", Any)!.Invoke(p, new object[] { parts[1].ToLowerInvariant(), parts, 0 });
        }
        void Mob(uint id, string name, uint wcid, uint cell, float x)
        {
            FakeHost.Names[id] = name;
            FakeHost.Wcids[id] = wcid;
            FakeHost.ItemTypes[id] = ItemTypeCreature;
            FakeHost.Positions[id] = (cell, x, 50f, 10f);
        }

        Mob(Drudge, "Drudge Skulker", 7, OutdoorCell, 100f);
        cache.OnCreateObject(Drudge);
        cache.Tick();
        Tick();
        var buf = new List<uint>();
        cache.DrainSightings(buf);
        Check.Eq(buf.Count, 0, "tracking off (the default): the cache queues nothing");
        Check.Eq(p.MobLocations.PendingCount + p.MobLocations.Count, 0, "...and nothing is recorded");

        Ra("/ra mobwhere track on");
        Check.True(dash.Settings.TrackMobLocations, "/ra mobwhere track on turns the setting on");
        Tick();   // the cache starts queueing from here
        Mob(Guard, "Town Guard", 9, OutdoorCell, 120f);
        FakeHost.NotAttackable.Add(Guard);
        FakeHost.Positions[Drudge] = (OutdoorCell, 100f, 50f, 10f);
        cache.OnDeleteObject(Drudge);
        cache.OnCreateObject(Drudge);
        cache.OnCreateObject(Guard);
        cache.Tick();
        Tick();
        Check.Eq(p.MobLocations.PendingCount, 1, "before the server is known: the drudge waits in memory, the guard is skipped");
        Check.Eq(p.MobLocationsPathForEngine(), "", "no file path for the engine yet");

        // A creature first heard of through a health update (a chase): not a sighting.
        Mob(Chased, "Drudge Slinker", 11, OutdoorCell, 160f);
        cache.OnUpdateHealth(Chased, 0.5f);
        cache.Tick();
        // An indoor cell while the cell data isn't loaded: waits, never filed as a dungeon.
        Mob(Indoors, "Mosswart Mumu", 12, 0xA9B40105u, 20f);
        cache.OnCreateObject(Indoors);
        cache.Tick();

        p.DifficultyTier.Refresh(host, force: true);   // the server is known now
        Tick();
        Check.Eq(p.MobLocations.ServerKey, key, "the store follows the server key");
        Check.Eq(p.MobLocations.PendingCount, 0, "the waiting sighting is filed");
        Check.True(p.MobLocations.Get("Drudge Skulker", 7) != null, "the drudge is recorded");
        Check.True(p.MobLocations.Get("Town Guard", 9) == null, "the not-attackable guard isn't");
        Check.True(p.MobLocations.Get("Drudge Slinker", 11) == null, "the health-update creature isn't");
        Check.True(p.MobLocations.Get("Mosswart Mumu", 12) == null, "the indoor one waits (no dungeon guess)");
        Check.Eq(p.MobLocationsPathForEngine(), MobLocationStore.FileFor(key), "the engine gets this server's file");
        Check.False(File.Exists(MobLocationStore.FileFor(key)), "not written yet: at most once a minute");

        typeof(RynthAiPlugin).GetMethod("ResetMobLocations", Any)!.Invoke(p, null);   // logout
        Check.True(File.Exists(MobLocationStore.FileFor(key)) && Text(key).Contains("Drudge Skulker"), "the logout saves");
        Check.Eq(p.MobLocations.ServerKey, "", "and forgets the server");
    }
}
