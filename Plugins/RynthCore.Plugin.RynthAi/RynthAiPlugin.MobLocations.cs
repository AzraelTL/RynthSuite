// ============================================================================
//  RynthAiPlugin.MobLocations.cs - the monster location tracker (2026-12-11).
//
//  With Track Monster Locations on (Settings > Navigation > Monster Locations, /ra mobwhere track
//  on|off; off by default), every monster the client classifies is looked at once per login: the
//  object cache queues its id when it is first filed as a creature (WorldObjectCache.QueueSighting,
//  never from a health update, which arrives mid-chase), this tick takes the queue, the gate
//  (CreatureData\MobLocationGate) decides from what the engine says about it, and the store
//  (CreatureData\MobLocationStore) keeps its first-seen spot for this server. An object the gate
//  can't decide yet (no name, wcid or position, the dungeon cell data not loaded) is asked again
//  every half second for 30 s.
//
//  The store follows DifficultyTier.ServerKey (the per-server creature data folder); until the
//  server is known its sightings wait in memory. The engine's World Map (Show > Mobs) and Atlas
//  (type Mob) read this server's file, whose path RynthPluginGetMobLocationsPath hands them.
// ============================================================================

using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.CreatureData;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private const long MobGateRetryMs = 500, MobGateGiveUpMs = 30_000;
    private const int MobGatePerTick = 64, MaxMobWaiting = 4096, MaxMobDecided = 50_000;
    private const uint PropIntCreatureType = 2, PropIntLevel = 25, PropIntPkStatus = 134;

    private readonly MobLocationStore _mobLocations = new();
    internal MobLocationStore MobLocations => _mobLocations;
    // The tick's own (one thread): ids taken from the cache, ids waiting on the gate (first seen,
    // next try), and ids decided this login (recorded or skipped: never looked at again).
    private readonly List<uint> _mobSightBuf = new();
    private readonly Dictionary<uint, (long First, long Next)> _mobWaiting = new();
    private readonly HashSet<uint> _mobDecided = new();
    private readonly List<uint> _mobDone = new();

    private bool TrackMobLocationsOn => _dashboard?.Settings?.TrackMobLocations == true;

    /// <summary>The engine's World Map / Atlas: this server's mob_locations.json, "" while the server isn't known. Any thread.</summary>
    internal string MobLocationsPathForEngine() => MobLocationStore.FileFor(_tier.ServerKey);

    /// <summary>Once a tick in world, after the object cache and the server (TickDifficultyTier).</summary>
    private void TickMobLocations()
    {
        WorldObjectCache? cache = _objectCache;
        if (cache == null) return;
        bool on = TrackMobLocationsOn;
        cache.CaptureSightings = on;
        if (!on)
        {
            if (_mobWaiting.Count > 0) _mobWaiting.Clear();
            cache.DrainSightings(_mobSightBuf);   // anything queued before it was turned off
            _mobSightBuf.Clear();
            SaveMobLocations(due: true);           // what was learned before it was turned off
            return;
        }

        SyncMobLocationServer();
        cache.DrainSightings(_mobSightBuf);
        long now = Environment.TickCount64;
        foreach (uint id in _mobSightBuf)
            if (!_mobDecided.Contains(id) && !_mobWaiting.ContainsKey(id) && _mobWaiting.Count < MaxMobWaiting)
                _mobWaiting[id] = (now, now);
        _mobSightBuf.Clear();

        if (_mobWaiting.Count > 0)
        {
            int budget = MobGatePerTick;
            _mobDone.Clear();
            foreach (var (id, at) in _mobWaiting)
            {
                if (at.Next > now) continue;
                if (budget-- <= 0) break;
                MobGateVerdict v = MobSightingFor(id, out MobSighting s);
                if (v == MobGateVerdict.Record) _mobLocations.Record(s);
                if (v != MobGateVerdict.Wait || now - at.First >= MobGateGiveUpMs) _mobDone.Add(id);
            }
            foreach (uint id in _mobDone)
            {
                _mobWaiting.Remove(id);
                if (_mobDecided.Count >= MaxMobDecided) _mobDecided.Clear();   // ids are reused; a repeat spot is a no-op anyway
                _mobDecided.Add(id);
            }
            // The ones still waiting: next try in half a second.
            if (_mobWaiting.Count > 0)
            {
                _mobDone.Clear();
                foreach (var (id, at) in _mobWaiting) if (at.Next <= now) _mobDone.Add(id);
                foreach (uint id in _mobDone) _mobWaiting[id] = (_mobWaiting[id].First, now + MobGateRetryMs);
            }
        }
        SaveMobLocations(due: true);
    }

    /// <summary>The store follows the server key (the per-server creature data folder).</summary>
    private void SyncMobLocationServer()
    {
        string key = _tier.ServerKey;
        if (key.Length == 0 || string.Equals(_mobLocations.ServerKey, key, StringComparison.OrdinalIgnoreCase)) return;
        string? note = _mobLocations.SetServer(key);
        Log($"RynthAi: monster locations for server '{key}'" + (note != null ? $" - {note}" : ""));
        LogMobLocationProblem();
    }

    /// <summary>due: at most once a minute (the tick); else now (logout, unload).</summary>
    private void SaveMobLocations(bool due)
    {
        try
        {
            if (due) _mobLocations.SaveIfDue(); else _mobLocations.Save();
        }
        catch (Exception ex) { Host.Log($"[RynthAi] monster locations save: {ex.Message}"); }
        LogMobLocationProblem();
    }

    private void LogMobLocationProblem()
    {
        string p = _mobLocations.TakeProblem();
        if (p.Length > 0) Log("RynthAi: " + p);
    }

    /// <summary>Logout, character switch or unload: save, forget the server and this login's objects.</summary>
    private void ResetMobLocations()
    {
        try { _mobLocations.ResetServer(); } catch (Exception ex) { Host.Log($"[RynthAi] monster locations: {ex.Message}"); }
        LogMobLocationProblem();
        _mobWaiting.Clear();
        _mobDecided.Clear();
        _mobSightBuf.Clear();
        if (_objectCache != null)
        {
            _objectCache.DrainSightings(_mobSightBuf);   // the old session's queue
            _mobSightBuf.Clear();
        }
    }

    /// <summary>An appraised monster's level (CaptureCreatureSample): kept with its sightings.</summary>
    private void NoteMobLevel(uint objectId, string name, uint wcid)
    {
        if (!Host.HasGetObjectIntProperty || !Host.TryGetObjectIntProperty(objectId, PropIntLevel, out int level) || level <= 0) return;
        _mobLocations.NoteLevel(name, wcid, level);
    }

    /// <summary>The gate's facts for <paramref name="id"/>, its verdict, and on Record the sighting.</summary>
    private MobGateVerdict MobSightingFor(uint id, out MobSighting sighting)
    {
        sighting = default;
        string name = string.Empty;
        if (Host.HasGetObjectName) Host.TryGetObjectName(id, out name);
        name = (name ?? string.Empty).Trim();
        uint wcid = 0;
        if (Host.HasGetObjectWcid) Host.TryGetObjectWcid(id, out wcid);
        if (name.Length == 0 || wcid == 0)
            return MobLocationGate.Decide(new MobSightFacts(name.Length > 0, wcid != 0, false, null, null, null, 0, false, null));

        bool? attackable = Host.HasObjectIsAttackable ? Host.ObjectIsAttackable(id) : null;
        uint? bitfield = Host.HasGetObjectBitfield && Host.TryGetObjectBitfield(id, out uint bf) ? bf : null;
        int? pk = Host.HasGetObjectIntProperty && Host.TryGetObjectIntProperty(id, PropIntPkStatus, out int pks) ? pks : null;
        int ctype = _combatManager != null ? _combatManager.RecordedCreatureType(wcid, name, unchecked((int)id))
            : Host.HasGetObjectIntProperty && Host.TryGetObjectIntProperty(id, PropIntCreatureType, out int ct) ? ct
            : CreatureWeakness.TableCreatureType(wcid, name);
        bool hasPos = Host.TryGetObjectPosition(id, out uint cell, out float x, out float y, out float z);
        bool? inDungeon = hasPos ? InDungeonKnown(cell) : null;
        var facts = new MobSightFacts(true, true, IsPlayerOrPet(id, wcid), attackable, bitfield, pk, ctype, hasPos, inDungeon);
        MobGateVerdict v = MobLocationGate.Decide(facts);
        if (v != MobGateVerdict.Record) return v;

        int level = Host.HasGetObjectIntProperty && Host.TryGetObjectIntProperty(id, PropIntLevel, out int lv) && lv > 0 ? lv : 0;
        // World to map coordinates (as RynthNav's and the Atlas's).
        double wx = ((cell >> 24) & 0xFF) * 192.0 + x, wy = ((cell >> 16) & 0xFF) * 192.0 + y;
        double ns = (wy / 24.0 - 1019.5) / 10.0, ew = (wx / 24.0 - 1019.5) / 10.0;
        sighting = new MobSighting(name, wcid, ctype, level, ns, ew, z, cell, inDungeon == true, DateTime.UtcNow);
        return v;
    }

    /// <summary>/ra mobwhere [name] | /ra mobwhere track [on|off]: where a monster was seen, or the switch.</summary>
    private void HandleMobWhereCommand(string[] parts)
    {
        string arg = parts.Length > 2 ? string.Join(" ", parts, 2, parts.Length - 2).Trim() : string.Empty;
        var s = _dashboard?.Settings;
        string[] words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 1 && words.Length <= 2 && words[0].Equals("track", StringComparison.OrdinalIgnoreCase))
        {
            if (s == null) { ReplyFail("[RynthAi] Settings not ready."); return; }
            string w = words.Length > 1 ? words[1].ToLowerInvariant() : "";
            if (w is "on" or "off")
            {
                s.TrackMobLocations = w == "on";
                ReplyOk(s.TrackMobLocations
                    ? "[RynthAi] Monster locations: tracking on. Where each monster is first seen is kept for this server (World Map > Show > Mobs, Atlas type Mob, /ra mobwhere <name>)."
                    : "[RynthAi] Monster locations: tracking off. What was learned stays on the map and in /ra mobwhere.");
                return;
            }
            if (w.Length > 0) { ReplyFail("[RynthAi] Usage: /ra mobwhere track [on|off]"); return; }
            ReplyOk(MobTrackStatus(s.TrackMobLocations));
            return;
        }

        string name = arg;
        if (name.Length == 0)
        {
            uint sel = Host.HasGetSelectedItemId ? Host.GetSelectedItemId() : 0;
            if (sel != 0 && Host.HasGetObjectName && Host.TryGetObjectName(sel, out string selName)) name = (selName ?? "").Trim();
        }
        if (name.Length == 0)
        {
            ReplyOk(MobTrackStatus(s?.TrackMobLocations == true) + " Usage: /ra mobwhere <monster name> (or select one) | /ra mobwhere track [on|off]");
            return;
        }
        // Tracking off: the store isn't following the server; read this server's file for the answer.
        SyncMobLocationServer();
        if (_mobLocations.ServerKey.Length == 0) { ReplyFail("[RynthAi] Monster locations: the server isn't known yet (log in first)."); return; }
        List<string> lines = _mobLocations.Describe(name);
        if (lines.Count == 0)
        {
            ReplyFail($"[RynthAi] No locations for '{name}' on this server yet" + (s?.TrackMobLocations == true ? "." : " (tracking is off: /ra mobwhere track on)."));
            return;
        }
        for (int i = 0; i < lines.Count; i++)
            if (i == 0) ReplyOk("[RynthAi] " + lines[i]); else ChatLine("[RynthAi] " + lines[i]);
    }

    private string MobTrackStatus(bool on)
    {
        string server = _tier.ServerKey.Length > 0 ? $"server '{_tier.ServerKey}'" : "the server isn't known yet";
        string known = _mobLocations.ServerKey.Length > 0 ? $", {_mobLocations.Count} monster(s) known" : "";
        string waiting = _mobLocations.PendingCount > 0 ? $", {_mobLocations.PendingCount} sighting(s) waiting for the server" : "";
        return $"[RynthAi] Monster locations: tracking {(on ? "on" : "off (default)")}; {server}{known}{waiting}.";
    }
}
