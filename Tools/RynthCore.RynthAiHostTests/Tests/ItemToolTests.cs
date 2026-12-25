using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.ItemTool;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Loot;
using RynthCore.PluginCore;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The Item Tool (2026-10-17): the chest looter ("pick a chest, pick a key, it loots the chest with
// the current loot profile until it is out of keys") and Quick give (a rapid give of one picked
// item to one picked player or NPC). The state machines run here on a fake environment with a
// clock the test moves; the plugin glue (commands, who may start Quick give, the loot hand-over,
// the give path) runs on the fake host. The existing profile give (GiveTests, ExpressionTests) is
// untouched: Quick give shares nothing with it.
internal static class ItemToolTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        // Chest looter state machine
        r.Add("chest looter: key, open, loot, wait for the re-lock, repeat until the key is used up", ChestHappyPath);
        r.Add("chest looter: the next cycle waits for the chest's regen timer", ChestWaitsForRegen);
        r.Add("chest looter: the main pack full -> no key spent; room again in time -> it goes on; full 30 s -> stops with the reason (#rynth-issues 2026-11-24)", ChestStopsWhenPackFull);
        r.Add("chest looter: a chest that was unlocked is opened without spending the key; later 'already unlocked' answers are probes, bounded", ChestAlreadyUnlockedProbes);
        r.Add("chest looter: a second key of the same name takes over when the first is gone", ChestSwitchesKey);
        r.Add("chest looter: wrong key, not a lock, chest open elsewhere -> stops with the reason", ChestKeyErrors);
        r.Add("chest looter: chest gone, no answer, chest won't open, looter never starts -> bounded, says why", ChestBoundedFailures);
        r.Add("chest looter: combat/busy holds every send, then the run stops after the cap", ChestHoldsThenStops);
        r.Add("chest looter: can't start without a chest, a key, a loaded near chest; Stop always works and ends the loot session", ChestStartRefusalsAndStop);
        r.Add("chest looter: a key that never runs out is cut off at MaxCycles", ChestMaxCycles);
        r.Add("chest looter: keys that are spent go past 300 chests until they are gone; the two-line uses-left message is read (2026-11-28 'after 300 keys it stops')", ChestSpentKeysPastMaxCycles);
        r.Add("chest looter: a chest seen re-locking (unlocked after the key, locked again, shown closed) is keyed again at once, whatever the wait; a stale locked read is not (2026-11-28 'the 5s ... is way too long')", ChestRelockSeenGoesAtOnce);
        r.Add("chest looter: 3 chests in a row with wanted loot and nothing picked up stop the run with the item and why (2026-11-28)", ChestStopsWhenNothingTaken);
        r.Add("chest looter: the re-lock wait is the 'Chest re-lock wait (s)' setting, clamped 1..600; after the loot it waits for the close seen (or 2 s); a change applies to the wait running", ChestRelockSetting);
        r.Add("chest looter: after a short re-lock wait the asks follow it (never under 5 s apart), bounded; a long wait still ends when the chest reads locked", ChestRelockProbes);
        // Quick give state machine
        r.Add("quick give: one give at a time, each on the tick the last landed; done when none is left", GiveOneAtATime);
        r.Add("quick give: an NPC that takes one per give: each stack is given again until it is gone (R-20261125-205340-1218)", GiveOnePerStack);
        r.Add("quick give: a refused item is left out; three refusals in a row stop it", GiveRefusals);
        r.Add("quick give: stops when the target vanishes, changes, moves away or a fight starts", GiveStopConditions);
        r.Add("quick give: refuses to start with the target far, unloaded, no item or in a fight; busy client waits", GiveStartRefusals);
        r.Add("quick give Amount: a round gives that many units, splitting a bigger stack (the rest stays in the pack)", GiveAmountSplits);
        r.Add("quick give Amount: with an NPC that takes one per give, the round still stops at the amount", GiveAmountOnePerGive);
        r.Add("quick give Every: rounds repeat after the interval until Stop; none left, out of range or a fight only hold the next round", GiveEveryRounds);
        r.Add("quick give Every: a fight or the target leaving mid-round ends the round, not the run; a changed target ends the run", GiveEveryMidRound);
        // Plugin glue
        r.Add("item tool: the chest looter picks the selected chest and key, unlocks, opens and loots with the macro off, stops when out of keys", PluginChestRun);
        r.Add("item tool: chest/key picks refuse the wrong things (a pack item as chest, a world object as key, house storage)", PluginChestPicks);
        r.Add("item tool: a full main pack holds no key while a side pack has room (loot goes straight into it, 2026-11-30); every pack full, the 2-slot reserve, or no raw move holds it (2026-11-28)", PluginNoRoomOnlyWhenAllFull);
        r.Add("item tool: Quick give hands over exactly the picked item to the picked NPC, never worn gear or other names", PluginQuickGive);
        r.Add("item tool: Quick give starts only from the panel or a typed line, never from a meta, a script or a remote line; stop works from anywhere", PluginGiveTrust);
        r.Add("item tool: Quick give targets are players or NPCs only", PluginGiveTargets);
        r.Add("item tool: /ra itemtool giveamount / giveevery set, clamp and answer (any source); the panel's data carries them", PluginGiveAmountEvery);
        r.Add("item tool: /ra itemtool relock sets, clamps and saves the re-lock wait and always answers with the value; refused before the profile loads", PluginRelockCommand);
        r.Add("item tool: the re-lock wait is saved in the profile and loaded (old profiles: 125 s), sent to the engine and left alone by an engine without it", RelockSavedAndLoaded);
    }

    // ── Fake environments ────────────────────────────────────────────────────

    private sealed class ChestEnv : IChestKeyEnv
    {
        public long T = 1_000_000;
        public long Now => T;
        public bool Loaded = true;
        public double Meters = 3;
        public bool Unlimited;                         // FindKey always finds the key
        public readonly HashSet<int> Keys = new() { 11 };
        public string KeyName = "Aged Key";
        public string? Hold;
        public bool HasUseDone { get; set; } = true;
        public int Seq;
        public uint LastErr;
        public readonly List<string> Said = new(), Logs = new(), Sent = new();
        public long OpenedAt;
        public bool LootingNow, LootPending;
        public int LootStarts, Aborts;
        public bool? Locked;
        public bool SendFails;
        /// <summary>> 0: the corpse looter is played: it takes a requested chest and lets go this long after.</summary>
        public long AutoLootMs;
        public bool IgnoreStart;               // StartLooting does nothing (the looter never takes the chest)
        public bool RelockOnClose;             // the loot's end sets Locked = true (a chest that resets as it closes)
        private long _lootEnd;

        // The server's script for the next key use / open: filled by the test, run on send.
        public Func<int, uint?>? OnKey;               // returns an error to answer with (null = no answer)
        public Func<bool>? OnOpen;                    // true = the chest opens

        public ChestKeyLooter Looter = null!;

        public string NameOf(int id) => "x";
        public bool ChestLoaded(int chestId, out double meters) { meters = Meters; return Loaded; }
        public int FindKey(int keyId, string keyName, int excludeId)
        {
            if (Unlimited) return keyId != 0 ? keyId : 11;
            if (keyId != 0 && keyId != excludeId && Keys.Contains(keyId)) return keyId;
            foreach (int k in Keys) if (k != excludeId && k != keyId) return k;
            return 0;
        }
        public string? HoldReason() => Hold;
        public string? NoRoom;
        public string? NoRoomReason() => NoRoom;
        public int UseDoneSeq() => Seq;
        public bool LastUseDone(out int seq, out uint error) { seq = Seq; error = LastErr; return true; }
        public bool SendKey(int keyId, int chestId)
        {
            if (SendFails) return false;
            Sent.Add("key " + keyId);
            uint? ans = OnKey?.Invoke(keyId);
            if (ans != null) { LastErr = ans.Value; Seq++; }
            return true;
        }
        public bool SendOpen(int chestId)
        {
            if (SendFails) return false;
            Sent.Add("open");
            bool opens = OnOpen?.Invoke() ?? true;
            if (opens) OpenedAt = T + 1;
            LastErr = 0; Seq++;
            return true;
        }
        public long ChestOpenedAt(int chestId) => OpenedAt;
        public void StartLooting(int chestId) { LootStarts++; if (!IgnoreStart) LootPending = true; }
        public bool Looting(int chestId) => LootPending || LootingNow;
        public void AbortLooting(int chestId) { Aborts++; LootPending = LootingNow = false; }
        public bool? ChestLockedHint(int chestId) => Locked;
        public bool? ShownOpen;
        public bool? ChestShownOpen(int chestId) => ShownOpen;
        // The corpse looter's tally of the last session (null = not known).
        public Func<(int Wanted, int Taken)>? Tally;
        public bool LastLootTally(int chestId, out int wanted, out int taken, out string firstWanted)
        {
            wanted = taken = 0; firstWanted = "";
            if (Tally == null) return false;
            (wanted, taken) = Tally();
            firstWanted = "Olthoi Breastplate";
            return true;
        }
        public void Say(string text) => Said.Add(text);
        public void Log(string text) => Logs.Add(text);

        /// <summary>Advances the clock in 100 ms steps, ticking, until done or the time is up.</summary>
        public void Run(long ms, Func<bool>? until = null)
        {
            long end = T + ms;
            while (T < end && (until == null || !until()))
            {
                T += 100;
                if (AutoLootMs > 0)
                {
                    if (LootPending) { LootPending = false; LootingNow = true; _lootEnd = T + AutoLootMs; }
                    else if (LootingNow && T >= _lootEnd)
                    {
                        LootingNow = false;
                        if (RelockOnClose) Locked = true;   // ChestRegenOnClose: the close resets it (Locked=true)
                    }
                }
                Looter.Tick();
            }
        }
    }

    private static ChestEnv NewChest(out ChestKeyLooter looter)
    {
        var env = new ChestEnv();
        looter = new ChestKeyLooter(env);
        env.Looter = looter;
        looter.SetChest(500, "Mana Forge Chest");
        looter.SetKey(11, "Aged Key");
        return env;
    }

    /// <summary>A server for the chest: the key unlocks (and chats), the chest opens, the loot session runs a little and ends.</summary>
    private static void Serve(ChestEnv env, ChestKeyLooter looter, int usesPerKey = 1, bool spendKey = true)
    {
        int uses = usesPerKey;
        env.OnKey = key =>
        {
            looter.OnChat("The Mana Forge Chest has been unlocked.");
            if (spendKey)
            {
                uses--;
                if (uses <= 0) { looter.OnChat("Your key is used up."); env.Keys.Remove(key); uses = usesPerKey; }
                else looter.OnChat($"Your key has {uses} uses left.");
            }
            return 0u;
        };
    }

    private static string Said(ChestEnv env) => string.Join(" | ", env.Said);

    // ── Chest looter ─────────────────────────────────────────────────────────

    private static void ChestHappyPath()
    {
        var env = NewChest(out var ck);
        env.Keys.Clear(); env.Keys.Add(11);
        Serve(env, ck);
        env.AutoLootMs = 1000;
        Check.True(ck.Start(out _), "starts with a chest, a key and the chest near");
        Check.True(env.Said.Any(s => s.Contains("starting on Mana Forge Chest with Aged Key")), "says what it will do");

        env.Run(60_000, () => !ck.Running);
        Check.Eq(string.Join(",", env.Sent), "key 11,open", "the key goes on the chest, then the chest is opened");
        Check.Eq(env.LootStarts, 1, "the open chest is handed to the looter once");

        // The loot session ran and ended; the key was the last use, so the run ends out of keys.
        Check.False(ck.Running, "stopped");
        Check.Eq(ck.Looted, 1, "one chest looted");
        Check.True(Said(env).Contains("out of keys after 1 chest(s)"), "says it is out of keys (" + Said(env) + ")");
        Check.Eq(env.Sent.Count, 2, "nothing more sent");
    }

    private static void ChestWaitsForRegen()
    {
        var env = NewChest(out var ck);
        env.Keys.Clear(); env.Keys.Add(11); env.Keys.Add(12);   // two keys of the same name
        Serve(env, ck);
        env.AutoLootMs = 1000;
        ck.Start(out _);
        env.Run(5000, () => env.LootStarts > 0);
        env.Run(3000, () => ck.State == ChestKeyLooter.Phase.Waiting);
        Check.True(ck.Running, "a second key is carried: the run goes on");
        Check.Eq(ck.State, ChestKeyLooter.Phase.Waiting, "waiting for the chest to re-lock");
        Check.True(ck.Status.Contains("Waiting for Mana Forge Chest to re-lock"), "the status says so: " + ck.Status);
        int sentBefore = env.Sent.Count;
        long openedAt = env.OpenedAt;

        env.Run(ChestKeyLooter.RegenWaitMs - 20_000);
        Check.Eq(env.Sent.Count, sentBefore, "nothing sent while the regen timer runs");
        env.Run(40_000, () => env.Sent.Count > sentBefore);
        Check.True(env.Sent.Count > sentBefore, "the next key goes after the wait");
        Check.True(env.T - openedAt >= ChestKeyLooter.RegenWaitMs - 1000, $"not before {ChestKeyLooter.RegenWaitMs} ms after the open ({env.T - openedAt})");

        env.Run(60_000, () => !ck.Running);
        // The second key is spent too -> out of keys.
        Check.False(ck.Running, "out of keys after the second chest");
        Check.Eq(ck.Looted, 2, "two chests looted");
    }

    // #rynth-issues 2026-11-24: "when the pack is full it keeps unlocking chests and using keys but fails to loot them".
    private static void ChestStopsWhenPackFull()
    {
        var env = NewChest(out var ck);
        env.Keys.Clear(); env.Keys.Add(11); env.Keys.Add(12);
        Serve(env, ck);
        env.AutoLootMs = 1000;
        env.NoRoom = "the main pack is full";
        ck.Start(out _);
        env.Run(10_000);
        Check.Eq(env.Sent.Count, 0, "the main pack full: no key used");
        Check.True(ck.Running, "10 s: still waiting for room");
        Check.True(env.Logs.Any(l => l.Contains("waits before the next key - the main pack is full")), "the wait is logged");

        env.NoRoom = null;   // Auto Cram made room
        env.Run(5000, () => env.Sent.Count > 0);
        Check.Eq(env.Sent.FirstOrDefault(), "key 11", "room again: the key goes on the chest");
        env.Run(5000, () => ck.State == ChestKeyLooter.Phase.Waiting);

        env.NoRoom = "the main pack is full";
        int sent = env.Sent.Count;
        env.Run(ChestKeyLooter.RegenWaitMs + ChestKeyLooter.NoRoomMaxMs + 5000, () => !ck.Running);
        Check.False(ck.Running, "full for 30 s before the next key: the run stops");
        Check.Eq(env.Sent.Count, sent, "no second key spent");
        Check.True(Said(env).Contains("stopped before the next key: the main pack is full"), "says why: " + Said(env));
    }

    private static void ChestAlreadyUnlockedProbes()
    {
        var env = NewChest(out var ck);
        env.Unlimited = true;
        env.AutoLootMs = 1000;
        bool unlocked = false;
        env.OnKey = _ => unlocked ? ChestKeyLooter.ErrLockAlreadyUnlocked : 0u;   // first: unlocks; later: the chest never re-locks
        ck.Start(out _);
        env.Run(3000, () => env.LootStarts > 0);
        unlocked = true;
        env.Run(3000, () => ck.State == ChestKeyLooter.Phase.Waiting);
        Check.Eq(env.Sent.Where(s => s.StartsWith("key")).Count(), 1, "one key use so far");
        env.Run(ChestKeyLooter.RegenWaitMs + 2000);
        Check.True(env.Sent.Count(s => s.StartsWith("key")) >= 2, "after the regen wait the key is tried again");
        Check.Eq(env.Sent.Count(s => s == "open"), 1, "'already unlocked' on a later cycle does NOT open the empty chest again");
        env.Run(ChestKeyLooter.ProbeMs * (ChestKeyLooter.MaxProbes + 2));
        Check.False(ck.Running, "gave up after the probes");
        Check.Eq(env.Sent.Count(s => s.StartsWith("key")), 1 + ChestKeyLooter.MaxProbes + 1, "bounded: first use + one per probe");
        Check.True(Said(env).Contains("hasn't re-locked"), "says the chest never re-locked: " + Said(env));

        // First cycle on a chest that was never locked: opened, no key spent.
        var env2 = NewChest(out var ck2);
        env2.AutoLootMs = 1000;
        env2.OnKey = _ => ChestKeyLooter.ErrLockAlreadyUnlocked;
        ck2.Start(out _);
        env2.Run(3000, () => env2.LootStarts > 0);
        Check.Eq(string.Join(",", env2.Sent), "key 11,open", "'already unlocked' on the first cycle -> opens it");
    }

    private static void ChestSwitchesKey()
    {
        var env = NewChest(out var ck);
        env.Keys.Clear(); env.Keys.Add(11); env.Keys.Add(12);
        Serve(env, ck);
        env.AutoLootMs = 1000;
        ck.Start(out _);
        env.Run(3000, () => env.LootStarts > 0);
        Check.Eq(ck.KeyId, 11, "starts with the picked key");
        env.Run(3000, () => ck.State == ChestKeyLooter.Phase.Waiting);
        env.Run(ChestKeyLooter.RegenWaitMs + 5000, () => env.Sent.Count(s => s.StartsWith("key")) >= 2);
        Check.Eq(env.Sent.Last(s => s.StartsWith("key")), "key 12", "the other key of the same name is used once the first is gone");
        Check.Eq(ck.KeyId, 12, "remembered");
    }

    private static void ChestKeyErrors()
    {
        foreach (var (err, text) in new[]
        {
            (ChestKeyLooter.ErrKeyDoesntFit, "doesn't fit"),
            (ChestKeyLooter.ErrCannotLockOrUnlock, "can't be unlocked with a key"),
        })
        {
            var env = NewChest(out var ck);
            env.OnKey = _ => err;
            ck.Start(out _);
            env.Run(5000, () => !ck.Running);
            Check.False(ck.Running, $"error 0x{err:X} stops the run");
            Check.True(Said(env).Contains(text), $"says why ({text}): " + Said(env));
            Check.Eq(env.Sent.Count, 1, "one try, no retry of a hopeless key");
        }

        // The chest is open elsewhere: three waits, then it stops.
        var e3 = NewChest(out var c3);
        e3.OnKey = _ => ChestKeyLooter.ErrCannotLockWhatIsOpen;
        c3.Start(out _);
        e3.Run(60_000, () => !c3.Running);
        Check.False(c3.Running, "a chest that stays open ends the run");
        Check.Eq(e3.Sent.Count, ChestKeyLooter.MaxOpenElsewhere, "bounded tries");

        // 'Too busy' backs off and is bounded.
        var e4 = NewChest(out var c4);
        e4.OnKey = _ => ChestKeyLooter.ErrTooBusy;
        c4.Start(out _);
        e4.Run(120_000, () => !c4.Running);
        Check.False(c4.Running, "endless 'too busy' ends the run");
        Check.Eq(e4.Sent.Count, ChestKeyLooter.MaxBusy, "bounded tries");
    }

    private static void ChestBoundedFailures()
    {
        // The chest goes out of view.
        var env = NewChest(out var ck);
        env.OnKey = _ => null;
        ck.Start(out _);
        env.Run(500);
        env.Loaded = false;
        env.Run(ChestKeyLooter.GoneMs + 1000, () => !ck.Running);
        Check.False(ck.Running, "stopped when the chest is gone");
        Check.True(Said(env).Contains("is gone"), "says so");

        // The server never answers the key use.
        var e2 = NewChest(out var c2);
        e2.OnKey = _ => null;
        c2.Start(out _);
        e2.Run(120_000, () => !c2.Running);
        Check.False(c2.Running, "no answer ends the run");
        Check.Eq(e2.Sent.Count, ChestKeyLooter.MaxTimeouts, "after that many tries");
        Check.True(Said(e2).Contains("no answer"), "says why: " + Said(e2));

        // The chest never opens.
        var e3 = NewChest(out var c3);
        Serve(e3, c3, usesPerKey: 99);
        e3.Keys.Add(12);
        e3.OnOpen = () => false;
        c3.Start(out _);
        e3.Run(120_000, () => !c3.Running);
        Check.False(c3.Running, "a chest that won't open ends the run");
        Check.True(Said(e3).Contains("wouldn't open"), "says why: " + Said(e3));
        Check.Eq(e3.Sent.Count(s => s == "open"), ChestKeyLooter.MaxOpenFails, "bounded opens");

        // The looter never takes the chest.
        var e4 = NewChest(out var c4);
        Serve(e4, c4);
        e4.IgnoreStart = true;   // the corpse looter refused it
        c4.Start(out _);
        e4.Run(ChestKeyLooter.LootStartMs + 8000, () => !c4.Running);
        Check.False(c4.Running, "stopped");
        Check.True(Said(e4).Contains("never took"), "says why: " + Said(e4));

        // The loot session never ends.
        var e5 = NewChest(out var c5);
        Serve(e5, c5);
        c5.Start(out _);
        e5.Run(3000, () => e5.LootStarts > 0);
        e5.LootPending = false; e5.LootingNow = true;
        e5.Run(ChestKeyLooter.LootMaxMs + 5000, () => !c5.Running);
        Check.False(c5.Running, "a stuck loot session is cut off");
        Check.Eq(e5.Aborts, 1, "and the session is ended");
    }

    private static void ChestHoldsThenStops()
    {
        var env = NewChest(out var ck);
        Serve(env, ck);
        env.Hold = "combat";
        ck.Start(out _);
        env.Run(ChestKeyLooter.HoldMaxMs - 5000);
        Check.Eq(env.Sent.Count, 0, "nothing is sent while combat holds");
        Check.True(ck.Status.Contains("combat"), "the status says why it waits: " + ck.Status);
        env.Hold = null;
        env.Run(3000, () => env.Sent.Count > 0);
        Check.True(env.Sent.Count > 0, "it goes on when the hold ends");

        var e2 = NewChest(out var c2);
        e2.Hold = "the client is busy (1)";
        c2.Start(out _);
        e2.Run(ChestKeyLooter.HoldMaxMs + 5000, () => !c2.Running);
        Check.False(c2.Running, "a hold that never ends stops the run");
        Check.Eq(e2.Sent.Count, 0, "without sending anything");
        Check.True(Said(e2).Contains("waited"), "says why: " + Said(e2));
    }

    private static void ChestStartRefusalsAndStop()
    {
        var env = new ChestEnv();
        var ck = new ChestKeyLooter(env);
        env.Looter = ck;
        Check.False(ck.Start(out string why), "no chest");
        Check.True(why.Contains("pick a chest"), why);
        ck.SetChest(500, "Chest");
        Check.False(ck.Start(out why), "no key");
        Check.True(why.Contains("pick a key"), why);
        ck.SetKey(11, "Aged Key");
        env.Meters = 40;
        Check.False(ck.Start(out why), "chest too far");
        Check.True(why.Contains("40 m away"), why);
        env.Meters = 3; env.Loaded = false;
        Check.False(ck.Start(out why), "chest not loaded");
        env.Loaded = true; env.Keys.Clear();
        Check.False(ck.Start(out why), "key gone");
        Check.True(why.Contains("no 'Aged Key'"), why);
        Check.True(env.Said.Count(s => s.Contains("can't start")) == 5, "each refusal is said in chat");

        // Stop works in every phase and ends a loot session.
        env.Keys.Add(11);
        Serve(env, ck);
        ck.Start(out _);
        env.Run(3000, () => env.LootStarts > 0);
        env.LootPending = false; env.LootingNow = true;
        env.Run(300);
        Check.Eq(ck.State, ChestKeyLooter.Phase.Looting, "looting");
        ck.Stop("stopped by you");
        Check.False(ck.Running, "stopped");
        Check.Eq(env.Aborts, 1, "the loot session is ended and the chest closed");
        Check.True(Said(env).Contains("stopped by you"), "says it stopped");
        ck.Stop();   // already stopped
        Check.True(Said(env).Contains("not running"), "stopping a stopped looter says so");
        Check.False(ck.Running, "and does nothing");
    }

    private static void ChestMaxCycles()
    {
        var env = NewChest(out var ck);
        env.Unlimited = true;
        env.AutoLootMs = 300;
        env.Locked = true;   // the client reads the chest locked again at once; MinRelockMs still applies
        Serve(env, ck, spendKey: false);
        ck.Start(out _);
        env.Run(60_000_000, () => !ck.Running);
        Check.False(ck.Running, "ended");
        Check.Eq(ck.Looted, ChestKeyLooter.MaxCycles, "after MaxCycles chests with no key use spent");
        string said = Said(env);
        Check.True(said.Contains($"{ChestKeyLooter.MaxCycles} chests in a row without a key use spent"), "says why: " + said.Substring(Math.Max(0, said.Length - 200)));
    }

    // "after 300 keys it stops" (2026-11-28): keys that are spent run on until they are gone.
    private static void ChestSpentKeysPastMaxCycles()
    {
        const int uses = ChestKeyLooter.MaxCycles + 50;
        var env = NewChest(out var ck);
        env.Keys.Clear(); env.Keys.Add(11);
        env.AutoLootMs = 300;
        // ACE's one two-line message per unlock: "The X has been unlocked.\nYour key has N uses left."
        int left = uses;
        env.OnKey = key =>
        {
            left--;
            ck.OnChat(left > 0 ? $"The Mana Forge Chest has been unlocked.\nYour key has {left} use{(left == 1 ? "" : "s")} left." : "The Mana Forge Chest has been unlocked.\nYour key is used up.");
            if (left <= 0) env.Keys.Remove(key);
            env.Locked = false;
            return 0u;
        };
        env.OnOpen = () => true;
        ck.RelockWaitSec = 1;
        ck.Start(out _);
        env.Run(3000, () => env.LootStarts > 0);
        Check.Eq(ck.UsesLeft, uses - 1, "the uses-left line inside the two-line message is read (" + ck.UsesLeft + ")");
        env.Run(60_000_000, () => !ck.Running);
        Check.False(ck.Running, "ended");
        Check.Eq(ck.Looted, uses, $"all {uses} uses looted, past {ChestKeyLooter.MaxCycles}");
        Check.True(Said(env).Contains($"out of keys after {uses} chest(s)"), "ends out of keys: " + Said(env).Substring(Math.Max(0, Said(env).Length - 200)));

        // A key that is used up and replaced by another of the same name counts as spent too, even with no chat line.
        var e2 = NewChest(out var c2);
        e2.Keys.Clear();
        for (int k = 0; k < ChestKeyLooter.MaxCycles + 20; k++) e2.Keys.Add(100 + k);
        c2.SetKey(100, "Aged Key");
        e2.AutoLootMs = 300;
        e2.OnKey = key => { e2.Keys.Remove(key); return 0u; };   // one use per key, no chat
        c2.RelockWaitSec = 1;
        c2.Start(out _);
        e2.Run(60_000_000, () => !c2.Running);
        Check.Eq(c2.Looted, ChestKeyLooter.MaxCycles + 20, "one-use keys with no chat line: every key used, past the cap");
    }

    // 2026-11-28: a chest that re-locks as it closes is keyed again as soon as the client sees that,
    // whatever the wait (the server's Locked=false on the unlock, Locked=true on the reset).
    private static void ChestRelockSeenGoesAtOnce()
    {
        var env = NewChest(out var ck);
        env.Unlimited = true;
        env.AutoLootMs = 1000;
        env.ShownOpen = false;
        env.RelockOnClose = true;
        var keyAt = new List<long>();
        env.Locked = true;
        env.OnKey = _ => { keyAt.Add(env.T); env.Locked = false; return 0u; };   // the unlock's Locked=false
        ck.Start(out _);
        Check.Eq(ck.RelockWaitSec, ChestKeyLooter.DefaultRelockWaitSec, "the default 125 s wait");
        env.Run(5000, () => ck.State == ChestKeyLooter.Phase.Waiting);
        Check.Eq(ck.State, ChestKeyLooter.Phase.Waiting, "looted, waiting");
        long lootDone = env.T;
        env.Run(10_000, () => keyAt.Count >= 2);
        Check.Eq(keyAt.Count, 2, "the next key went");
        Check.True(env.T - lootDone < 1_000, $"within a second of the re-lock, not 125 s ({env.T - lootDone} ms)");
        Check.True(env.Logs.Any(l => l.Contains("re-locked")), "the re-lock is logged");
        Check.True(ck.RelockSeen, "the run knows the chest re-locks as it closes (the panel hides the wait)");
        Check.Eq(env.Said.Count(s => s.Contains("re-locks as it closes")), 1, "said in chat once");
        env.Run(5000, () => ck.State == ChestKeyLooter.Phase.Waiting);
        Check.True(ck.Status.Contains("it re-locks as it closes") && !ck.Status.Contains(" s) -"), "no countdown in the status: " + ck.Status);

        // A whole cycle on such a chest takes ~the loot time plus a little, not the 5 s floor of before.
        env.Run(60_000, () => keyAt.Count >= 12);
        long per = (keyAt[11] - keyAt[1]) / 10;
        Check.True(per < 3_000, $"a cycle takes {per} ms (loot 1 s + open + settle)");

        // The re-lock waits for the close: shown open, the key does not go.
        var e2 = NewChest(out var c2);
        e2.Unlimited = true; e2.AutoLootMs = 1000; e2.ShownOpen = true;
        int keys2 = 0;
        e2.OnKey = _ => { keys2++; e2.Locked = false; return 0u; };
        c2.Start(out _);
        e2.Run(5000, () => c2.State == ChestKeyLooter.Phase.Waiting);
        e2.Locked = true;
        e2.Run(1_500);
        Check.Eq(keys2, 1, "the client still shows the chest open: no key yet");
        e2.ShownOpen = false;
        e2.Run(2_000, () => keys2 >= 2);
        Check.Eq(keys2, 2, "shown closed: it goes");

        // A locked read never preceded by an unlocked one (stale) does not cut the wait short.
        var e3 = NewChest(out var c3);
        e3.Unlimited = true; e3.AutoLootMs = 1000; e3.ShownOpen = false; e3.Locked = true;
        int keys3 = 0;
        e3.OnKey = _ => { keys3++; return 0u; };   // no Locked=false ever arrives
        c3.Start(out _);
        e3.Run(5000, () => c3.State == ChestKeyLooter.Phase.Waiting);
        e3.Run(ChestKeyLooter.MinRelockMs - 3000);
        Check.Eq(keys3, 1, "a stale locked read: no key before MinRelockMs");
    }

    // "after a certain amount of time it stops picking up items, chest opens, but items don't get picked up" (2026-11-28).
    private static void ChestStopsWhenNothingTaken()
    {
        var env = NewChest(out var ck);
        env.Unlimited = true;
        env.AutoLootMs = 300;
        Serve(env, ck, spendKey: false);
        int chest = 0;
        env.Tally = () => chest switch { 1 => (2, 1), 2 => (0, 0), _ => (2, 0) };   // 1: took 1 of 2; 2: nothing wanted; then: wanted, none taken
        env.OnOpen = () => { chest++; return true; };
        ck.RelockWaitSec = 1;
        ck.Start(out _);
        env.Run(600_000, () => !ck.Running);
        Check.False(ck.Running, "stopped");
        Check.Eq(ck.Looted, 2 + ChestKeyLooter.MaxStarvedChests, $"after {ChestKeyLooter.MaxStarvedChests} chests in a row with wanted loot and none taken");
        string said = Said(env);
        Check.True(said.Contains("none of it could be picked up") && said.Contains("Olthoi Breastplate") && said.Contains("no more keys spent"), "says why and names the item: " + said);
        Check.True(said.Contains("took 1 of 2 wanted"), "each chest says what it took: " + said);

        // One chest that gives something resets the count.
        var e2 = NewChest(out var c2);
        e2.Unlimited = true; e2.AutoLootMs = 300;
        Serve(e2, c2, spendKey: false);
        int n2 = 0;
        e2.Tally = () => n2 % 2 == 0 ? (1, 1) : (1, 0);   // every other chest gives nothing
        e2.OnOpen = () => { n2++; return true; };
        c2.RelockWaitSec = 1;
        c2.Start(out _);
        e2.Run(200_000, () => c2.Looted >= 20 || !c2.Running);
        Check.True(c2.Running && c2.Looted >= 20, $"no {ChestKeyLooter.MaxStarvedChests} in a row: it keeps going ({c2.Looted})");
        c2.Stop();
    }

    /// <summary>Runs one cycle on two same-named keys and returns how long after the open the second key went.</summary>
    private static long NextKeyAfterOpen(int relockSec, Action<ChestEnv, ChestKeyLooter>? duringWait = null, bool? shownOpen = null)
    {
        var env = NewChest(out var ck);
        env.ShownOpen = shownOpen;
        env.Keys.Clear(); env.Keys.Add(11); env.Keys.Add(12);
        Serve(env, ck);
        env.AutoLootMs = 1000;
        ck.RelockWaitSec = relockSec;
        ck.Start(out _);
        env.Run(5000, () => env.LootStarts > 0);
        env.Run(3000, () => ck.State == ChestKeyLooter.Phase.Waiting);
        Check.Eq(ck.State, ChestKeyLooter.Phase.Waiting, $"waiting for the re-lock ({relockSec} s)");
        long openedAt = env.OpenedAt;
        int sent = env.Sent.Count;
        duringWait?.Invoke(env, ck);
        env.Run(700_000, () => env.Sent.Count > sent);
        Check.True(env.Sent.Count > sent, $"the next key goes after the wait ({relockSec} s)");
        return env.T - openedAt;
    }

    private static void ChestRelockSetting()
    {
        // The setting, clamped.
        NewChest(out var c0);
        Check.Eq(c0.RelockWaitSec, ChestKeyLooter.DefaultRelockWaitSec, "default 125 s (the wait before the setting)");
        Check.Eq(ChestKeyLooter.RegenWaitMs, 125_000L, "the default is the old wait");
        c0.RelockWaitSec = 0;
        Check.Eq(c0.RelockWaitSec, ChestKeyLooter.MinRelockWaitSec, "0 s is raised to the least, 1 s");
        c0.RelockWaitSec = -40;
        Check.Eq(c0.RelockWaitSec, 1, "a negative value too");
        c0.RelockWaitSec = 100_000;
        Check.Eq(c0.RelockWaitSec, ChestKeyLooter.MaxRelockWaitSec, "100000 s is cut to the most, 600 s");
        Check.Eq(ChestKeyLooter.ClampRelockWaitSec(45), 45, "in range: kept");

        // The wait uses it: the next key goes that long after the open, not 125 s.
        long at = NextKeyAfterOpen(20);
        Check.True(at >= 20_000 && at < 22_000, $"20 s: the next key ~20 s after the open ({at} ms)");
        at = NextKeyAfterOpen(ChestKeyLooter.DefaultRelockWaitSec);
        Check.True(at >= 125_000 && at < 127_000, $"default: ~125 s after the open, as before ({at} ms)");
        at = NextKeyAfterOpen(5);
        Check.True(at >= 5_000 && at < 7_000, $"5 s: ~5 s after the open ({at} ms)");
        // 1 s: the loot (1 s here) ends after that; with no close seen the old 2 s after the loot holds.
        at = NextKeyAfterOpen(1);
        Check.True(at >= 1_000 + ChestKeyLooter.AfterLootMaxMs && at < 1_000 + ChestKeyLooter.AfterLootMaxMs + 1_500, $"1 s, close not seen: ~2 s after the loot ({at} ms)");
        // ... and with the close seen (the client shows the chest shut at once), CloseSettleMs after it.
        at = NextKeyAfterOpen(1, (env, _) => { }, shownOpen: false);
        Check.True(at >= 1_000 + ChestKeyLooter.CloseSettleMs && at < 1_000 + ChestKeyLooter.CloseSettleMs + 1_000, $"1 s, close seen: ~{ChestKeyLooter.CloseSettleMs} ms after the loot ({at} ms)");
        // A close that isn't seen in time: AfterLootMaxMs still ends the wait.
        at = NextKeyAfterOpen(1, (env, _) => { }, shownOpen: true);
        Check.True(at >= 1_000 + ChestKeyLooter.AfterLootMaxMs && at < 1_000 + ChestKeyLooter.AfterLootMaxMs + 1_500, $"1 s, the client still shows it open: ~2 s after the loot ({at} ms)");

        // Changed while the wait runs (the panel, mid-run): the running wait follows.
        at = NextKeyAfterOpen(ChestKeyLooter.DefaultRelockWaitSec, (env, ck) => { env.Run(10_000); ck.RelockWaitSec = 30; });
        Check.True(at >= 30_000 && at < 32_000, $"125 -> 30 s during the wait: the key goes ~30 s after the open ({at} ms)");
        at = NextKeyAfterOpen(20, (env, ck) => { env.Run(5_000); ck.RelockWaitSec = 60; });
        Check.True(at >= 60_000 && at < 62_000, $"20 -> 60 s during the wait: it waits the longer time ({at} ms)");
    }

    private static void ChestRelockProbes()
    {
        foreach (int sec in new[] { 20, 5, 1, ChestKeyLooter.DefaultRelockWaitSec })
        {
            var env = NewChest(out var ck);
            env.Unlimited = true;
            env.AutoLootMs = 1000;
            ck.RelockWaitSec = sec;
            bool unlocked = false;
            var keyAt = new List<long>();
            env.OnKey = _ => { keyAt.Add(env.T); return unlocked ? ChestKeyLooter.ErrLockAlreadyUnlocked : 0u; };   // the chest never re-locks
            ck.Start(out _);
            env.Run(3000, () => env.LootStarts > 0);
            unlocked = true;
            env.Run(2_000_000, () => !ck.Running);
            Check.False(ck.Running, $"{sec} s: gave up on a chest that never re-locks");
            long every = Math.Clamp(sec * 1000L, ChestKeyLooter.MinProbeMs, ChestKeyLooter.ProbeMs);
            int limit = (int)((ChestKeyLooter.MaxProbes * ChestKeyLooter.ProbeMs + every - 1) / every);
            Check.Eq(ck.ProbeLimit, limit, $"{sec} s: the asks fit in {ChestKeyLooter.MaxProbes * ChestKeyLooter.ProbeMs / 1000} s");
            Check.Eq(keyAt.Count, 1 + limit + 1, $"{sec} s: bounded: the first use, the one after the wait, one per ask");
            for (int i = 2; i < keyAt.Count; i++)
                Check.True(keyAt[i] - keyAt[i - 1] >= every, $"{sec} s: ask {i} came {keyAt[i] - keyAt[i - 1]} ms after the last (at least {every})");
            Check.True(keyAt.Skip(1).Zip(keyAt.Skip(2), (a, b) => b - a).All(d => d >= ChestKeyLooter.MinProbeMs), $"{sec} s: never two asks under 5 s apart");
            Check.Eq(env.Sent.Count(s => s == "open"), 1, $"{sec} s: the empty chest is not opened again");
            Check.True(Said(env).Contains("hasn't re-locked"), $"{sec} s: says why: " + Said(env));
        }
        Check.Eq(new ChestKeyLooter(new ChestEnv()).ProbeLimit, ChestKeyLooter.MaxProbes, "the default wait asks MaxProbes times, as before");

        // A long wait still ends when the client reads the chest locked again (ACE's Reset sends Locked=true).
        long at = NextKeyAfterOpen(ChestKeyLooter.MaxRelockWaitSec, (env, _) => env.Locked = true);
        Check.True(at >= ChestKeyLooter.MinRelockMs && at < ChestKeyLooter.MinRelockMs + 2000, $"600 s, the chest reads locked: the key goes at ~{ChestKeyLooter.MinRelockMs / 1000} s ({at} ms)");
        at = NextKeyAfterOpen(ChestKeyLooter.MaxRelockWaitSec, (env, _) => env.Locked = false);
        Check.True(at >= 600_000, $"600 s, the chest reads unlocked: the whole wait ({at} ms)");
    }

    // ── Quick give state machine ─────────────────────────────────────────────

    private sealed class GiveEnv : IQuickGiveEnv
    {
        public long T = 5_000_000;
        public long Now => T;
        public string TargetName = "Town Crier";
        public bool Loaded = true;
        public double Meters = 2;
        public bool Combat;
        public string? Hold;
        public readonly List<int> Items = new() { 1, 2, 3 };       // carried, in order
        public readonly Dictionary<int, int> Counts = new();
        public readonly List<(long At, int Item)> Sent = new();
        public readonly HashSet<int> Takes = new();                 // items the server accepts (empty = all)
        public readonly HashSet<int> Refuses = new();               // items it refuses with an error
        public bool Silent;                                         // never answers
        public int Refusals;
        public readonly List<string> Said = new(), Logs = new();
        public QuickGive Gv = null!;
        public int PendingLand;                                     // item in flight, lands after LandMs
        public long LandAt;
        public long LandMs = 200;

        public bool TargetLoaded(int targetId, out string name, out double meters) { name = TargetName; meters = Meters; return Loaded; }
        public bool InCombat() => Combat;
        public string? HoldReason() => Hold;
        public bool NextItem(GiveItemKey key, ISet<int> skip, out int itemId, out int count)
        {
            foreach (int i in Items)
                if (!skip.Contains(i)) { itemId = i; count = Counts.TryGetValue(i, out int c) ? c : 1; return true; }
            itemId = 0; count = 0; return false;
        }
        public int CountCarried(GiveItemKey key) => Items.Count;
        public bool TakesOneAtATime;                                // the NPC takes one unit of a stack per give
        public bool Landed(int itemId, int count, out int left)
        {
            left = Items.Contains(itemId) ? (Counts.TryGetValue(itemId, out int c) ? c : 1) : 0;
            return !Items.Contains(itemId) || left < count;
        }
        public readonly List<int> Amounts = new();                  // each give's amount (0 = the whole object)
        public int PendingAmount;
        public bool Send(int itemId, int targetId, int amount)
        {
            Sent.Add((T, itemId));
            Amounts.Add(amount);
            if (Silent) return true;
            if (Refuses.Contains(itemId)) { Refusals++; return true; }
            PendingLand = itemId; PendingAmount = amount; LandAt = T + LandMs;
            return true;
        }
        public int RefusalSeq() => Refusals;
        public void Say(string text) => Said.Add(text);
        public void Log(string text) => Logs.Add(text);

        public void Run(long ms, Func<bool>? until = null)
        {
            long end = T + ms;
            while (T < end && (until == null || !until()))
            {
                T += 50;
                if (PendingLand != 0 && T >= LandAt)
                {
                    int have = Counts.TryGetValue(PendingLand, out int c) ? c : 1;
                    int take = TakesOneAtATime ? 1 : PendingAmount > 0 ? PendingAmount : have;   // a split give takes its amount
                    if (take < have) Counts[PendingLand] = have - take;
                    else Items.Remove(PendingLand);
                    PendingLand = 0;
                }
                Gv.Tick();
            }
        }
    }

    private static GiveEnv NewGive(out QuickGive qg)
    {
        var env = new GiveEnv();
        qg = new QuickGive(env);
        env.Gv = qg;
        qg.SetItem(1, new GiveItemKey(0x1234, "Mana Mote"));
        qg.SetTarget(900, "Town Crier");
        return env;
    }

    private static void GiveOneAtATime()
    {
        var env = NewGive(out var qg);
        Check.True(qg.Start(out _), "starts");
        Check.True(env.Said[0].Contains("Town Crier") && env.Said[0].Contains("Mana Mote"), "the start line names the target and the item: " + env.Said[0]);
        env.Run(20_000, () => !qg.Running);
        Check.Eq(string.Join(",", env.Sent.Select(s => s.Item)), "1,2,3", "each item once, in order");
        for (int i = 1; i < env.Sent.Count; i++)
        {
            long gap = env.Sent[i].At - env.Sent[i - 1].At;
            Check.True(gap >= env.LandMs, $"give {i + 1} waited for the last to land ({gap} ms)");
            // As fast as UtilityBelt's giver: the next give goes on the tick the last landed, with no
            // extra pace (it was 350 ms more, plus a 50 ms think, until 2026-12-10).
            Check.True(gap <= env.LandMs, $"give {i + 1} went on the landing tick, no extra wait ({gap} ms, landing {env.LandMs} ms)");
        }
        Check.Eq(QuickGive.PaceMs, 0L, "no pace after a landing");
        Check.Eq(qg.Given, 3, "three given");
        Check.False(qg.Running, "done");
        Check.True(env.Said.Last().Contains("done"), "says it is done: " + env.Said.Last());
        Check.True(qg.Status.Contains("3 item(s)"), "the status keeps the result: " + qg.Status);
    }

    // DreamWeave: a Collector took one Kirit Zefir Wing per give; the run gave one from each of 6 stacks and stopped.
    private static void GiveOnePerStack()
    {
        var env = NewGive(out var qg);
        env.Items.Clear(); env.Items.Add(1); env.Items.Add(2);
        env.Counts[1] = 3; env.Counts[2] = 2;
        env.TakesOneAtATime = true;
        qg.Start(out _);
        env.Run(60_000, () => !qg.Running);
        Check.Eq(string.Join(",", env.Sent.Select(s => s.Item)), "1,1,1,2,2", "each stack given again until it is gone");
        Check.Eq(qg.Given, 5, "five gives");
        Check.Eq(qg.Units, 5, "five units (not the stacks' sizes added up)");
        Check.True(env.Said.Last().Contains("done"), "done when none is left: " + env.Said.Last());
    }

    private static void GiveRefusals()
    {
        // One refused item is skipped; the others go.
        var env = NewGive(out var qg);
        env.Refuses.Add(2);
        qg.Start(out _);
        env.Run(30_000, () => !qg.Running);
        Check.Eq(string.Join(",", env.Sent.Select(s => s.Item)), "1,2,3", "item 2 refused once, not retried; item 3 given");
        Check.Eq(qg.Given, 2, "two given");
        Check.False(qg.Running, "it ends when only the refused one is left");

        // Three in a row stop it.
        var e2 = NewGive(out var q2);
        e2.Items.Clear(); e2.Items.AddRange(new[] { 1, 2, 3, 4, 5 });
        foreach (int i in e2.Items) e2.Refuses.Add(i);
        q2.Start(out _);
        e2.Run(60_000, () => !q2.Running);
        Check.False(q2.Running, "stopped");
        Check.Eq(e2.Sent.Count, QuickGive.MaxRefusals, "after that many refusals in a row, not the whole pack");
        Check.True(e2.Said.Last().Contains("refusals in a row"), "says why: " + e2.Said.Last());

        // No answer at all counts as a refusal after the confirm timeout.
        var e3 = NewGive(out var q3);
        e3.Silent = true;
        q3.Start(out _);
        e3.Run(120_000, () => !q3.Running);
        Check.False(q3.Running, "stopped");
        Check.Eq(e3.Sent.Count, QuickGive.MaxRefusals, "unanswered gives are bounded the same way");
        Check.True(e3.Sent[1].At - e3.Sent[0].At >= QuickGive.ConfirmMs, "each waited the confirm time before the next");
    }

    private static void GiveStopConditions()
    {
        void Case(string name, Action<GiveEnv> change, string expect)
        {
            var env = NewGive(out var qg);
            env.Items.Clear(); env.Items.AddRange(Enumerable.Range(1, 30));
            qg.Start(out _);
            env.Run(600);
            Check.True(qg.Running, name + ": running before");
            change(env);
            env.Run(5000, () => !qg.Running);
            Check.False(qg.Running, name + ": stops");
            Check.True(env.Said.Last().Contains(expect), $"{name}: says '{expect}' ({env.Said.Last()})");
        }
        Case("vanishes", e => e.Loaded = false, "is gone");
        Case("renamed", e => e.TargetName = "Somebody Else", "the target changed");
        Case("moves away", e => e.Meters = 30, "out of give range");
        Case("fight", e => e.Combat = true, "a fight started");

        // A target that comes back within the grace is fine.
        var env2 = NewGive(out var q2);
        env2.Items.Clear(); env2.Items.AddRange(Enumerable.Range(1, 30));
        q2.Start(out _);
        env2.Run(300);
        env2.Loaded = false; env2.Run(500); env2.Loaded = true; env2.Run(500);
        Check.True(q2.Running, "a flicker shorter than the grace doesn't stop it");
        q2.Stop("stopped by you");
        Check.False(q2.Running, "Stop always works");
    }

    // ── Amount and Every (2026-11-27; spotted by SilentKelpie, Forgejo rynth PR #12) ──

    private static void GiveAmountSplits()
    {
        var env = NewGive(out var qg);
        env.Items.Clear(); env.Items.AddRange(new[] { 1, 2 });
        env.Counts[1] = 3; env.Counts[2] = 50;
        qg.SetAmount(20);
        Check.True(qg.Start(out _), "starts");
        Check.True(env.Said[0].Contains("20 of 'Mana Mote'"), "the start line says the amount: " + env.Said[0]);
        env.Run(30_000, () => !qg.Running);
        Check.Eq(string.Join(",", env.Sent.Select(s => s.Item)), "1,2", "the small stack whole, then the big one");
        Check.Eq(string.Join(",", env.Amounts), "0,17", "the 3-stack goes whole (amount 0); 17 split off the 50");
        Check.Eq(qg.Units, 20, "20 units in all");
        Check.Eq(env.Counts[2], 33, "33 stay in the pack");
        Check.True(env.Said.Last().Contains("gave 20"), "the round ends at the amount: " + env.Said.Last());
        Check.False(qg.Running, "one round (Every 0): done");

        // Amount 0 is the old behaviour: every unit.
        var e2 = NewGive(out var q2);
        e2.Counts[2] = 5;
        q2.Start(out _);
        e2.Run(30_000, () => !q2.Running);
        Check.Eq(q2.Units, 7, "Amount 0: everything (1 + 5 + 1)");
        Check.True(e2.Amounts.All(a => a == 0), "whole objects only");

        Check.Eq(new QuickGive(new GiveEnv()).Amount, 0, "Amount starts at 0 (all)");
        q2.SetAmount(-5); Check.Eq(q2.Amount, 0, "clamped at 0");
        q2.SetAmount(int.MaxValue); Check.Eq(q2.Amount, QuickGive.MaxAmount, "clamped at the most");
    }

    private static void GiveAmountOnePerGive()
    {
        var env = NewGive(out var qg);
        env.Items.Clear(); env.Items.Add(1);
        env.Counts[1] = 10;
        env.TakesOneAtATime = true;
        qg.SetAmount(3);
        qg.Start(out _);
        env.Run(60_000, () => !qg.Running);
        Check.Eq(qg.Units, 3, "three units, one a give");
        Check.Eq(env.Counts[1], 7, "seven left in the pack");
        Check.Eq(env.Sent.Count, 3, "three gives");
    }

    private static void GiveEveryRounds()
    {
        var env = NewGive(out var qg);
        env.Items.Clear(); env.Items.Add(1);
        env.Counts[1] = 10;
        qg.SetAmount(2);
        qg.SetEvery(30);
        qg.Start(out _);
        Check.True(env.Said[0].Contains("every 30 s until you stop it"), "the start line says it repeats: " + env.Said[0]);
        env.Run(5_000);
        Check.Eq(qg.Units, 2, "round 1: 2 units");
        Check.Eq(qg.State, QuickGive.Phase.Waiting, "then waits");
        Check.True(qg.Status.Contains("next round in"), "the status counts down: " + qg.Status);
        Check.True(qg.NextRoundInMs > 20_000, "about 30 s to go");
        env.Run(30_000);
        Check.Eq(qg.Units, 4, "round 2 after the interval");
        Check.Eq(qg.Rounds, 2, "two rounds");

        // Between rounds: out of range holds the next one, it goes when the target is back.
        env.Meters = 12;
        env.Run(40_000);
        Check.Eq(qg.Units, 4, "target 12 m away: no round");
        Check.True(qg.Running, "still running");
        Check.True(qg.Status.Contains("then waits"), "the status says why: " + qg.Status);
        env.Meters = 2;
        env.Run(3_000);
        Check.Eq(qg.Units, 6, "back in range: the round goes");

        // A fight holds it too.
        env.Combat = true;
        env.Run(40_000);
        Check.Eq(qg.Units, 6, "in a fight: no round");
        env.Combat = false;
        env.Run(3_000);
        Check.Eq(qg.Units, 8, "after the fight: the round goes");

        // None left: the run waits for more.
        env.Items.Clear();
        env.Run(40_000);
        Check.True(qg.Running, "none left: still running, waiting for more");
        Check.True(qg.Status.Contains("no 'Mana Mote' in your packs"), "says so: " + qg.Status);
        env.Items.Add(5); env.Counts[5] = 4;
        env.Run(3_000);
        Check.Eq(qg.Units, 10, "new ones go in the next round");

        qg.Stop("stopped by you");
        Check.False(qg.Running, "Stop ends it");
        Check.True(env.Said.Last().Contains("rounds"), "the result counts the rounds: " + env.Said.Last());

        // Every with nothing carried still starts (the first round waits).
        var e2 = NewGive(out var q2);
        e2.Items.Clear();
        q2.SetEvery(10);
        Check.True(q2.Start(out _), "Every set: starts with none carried");
        q2.SetEvery(0);
        var e3 = NewGive(out var q3);
        e3.Items.Clear();
        Check.False(q3.Start(out _), "Every 0: refused with none carried, as before");
    }

    private static void GiveEveryMidRound()
    {
        void Case(string name, Action<GiveEnv> change, bool runEnds)
        {
            var env = NewGive(out var qg);
            env.Items.Clear(); env.Items.AddRange(Enumerable.Range(1, 30));
            qg.SetEvery(20);
            qg.Start(out _);
            env.Run(600);
            change(env);
            env.Run(5000);
            Check.Eq(qg.Running, !runEnds, $"{name}: {(runEnds ? "the run ends" : "the run goes on")}");
            if (!runEnds) Check.Eq(qg.State, QuickGive.Phase.Waiting, $"{name}: the round ended, the next is due");
        }
        Case("fight", e => e.Combat = true, runEnds: false);
        Case("vanishes", e => e.Loaded = false, runEnds: false);
        Case("moves away", e => e.Meters = 30, runEnds: false);
        Case("renamed", e => e.TargetName = "Somebody Else", runEnds: true);
    }

    private static void GiveStartRefusals()
    {
        var env = NewGive(out var qg);
        env.Meters = 12;
        Check.False(qg.Start(out string why), "target 12 m away");
        Check.True(why.Contains("give range is 10 m"), why);
        env.Meters = 2; env.Loaded = false;
        Check.False(qg.Start(out why), "target not loaded");
        env.Loaded = true; env.TargetName = "Other";
        Check.False(qg.Start(out why), "target is someone else now");
        env.TargetName = "Town Crier"; env.Combat = true;
        Check.False(qg.Start(out why), "in a fight");
        env.Combat = false; env.Items.Clear();
        Check.False(qg.Start(out why), "nothing to give");
        Check.False(qg.Running, "never started");
        Check.Eq(env.Sent.Count, 0, "nothing sent");

        var e2 = new GiveEnv(); var q2 = new QuickGive(e2); e2.Gv = q2;
        Check.False(q2.Start(out why), "no item picked");
        q2.SetItem(1, new GiveItemKey(1, "X"));
        Check.False(q2.Start(out why), "no target picked");

        // The client is busy: the give waits, then goes.
        var e3 = NewGive(out var q3);
        e3.Hold = "the client is busy (1)";
        q3.Start(out _);
        e3.Run(2000);
        Check.Eq(e3.Sent.Count, 0, "nothing while the client is busy");
        e3.Hold = null;
        e3.Run(500, () => e3.Sent.Count > 0);
        Check.True(e3.Sent.Count > 0, "it goes when the client is free");
    }

    // ── Plugin glue ──────────────────────────────────────────────────────────

    private const uint Player = 0x50000E01;
    private const uint Chest = 0x7A9B4101;
    private const uint Key = 0x80290001, Key2 = 0x80290002;
    private const uint Gem = 0x80290101;
    private const uint Npc = 0x80290200, Bystander = 0x80290201, Monster = 0x80290202, Corpse = 0x80290203;
    private const uint Mote1 = 0x80290301, Mote2 = 0x80290302, Mote3 = 0x80290303, WornMote = 0x80290304, OtherMote = 0x80290305, ClonedMote = 0x80290306;

    private sealed class Bot
    {
        public readonly RynthAiPlugin P = new();
        public readonly LegacyUiSettings S = new()
        {
            IsMacroRunning = false,       // the Item Tool works with the macro off
            EnableLooting = false,
            EnableCombat = false,
            LootOwnership = 0,
            LootContentSettleMs = 0,
            LootEmptyCorpseMs = 0,
            StopLootingWhenPackFull = false,
            GiveQueueIntervalMs = 0,
        };
        public readonly WorldObjectCache Cache;

        public Bot(RynthCoreHost host, string profile, params uint[] objects)
        {
            typeof(RynthPluginBase).GetMethod("Attach", Any)!.Invoke(P, new object[] { FakeHost.LastApi });
            var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
            typeof(LegacyDashboardRenderer).GetField("_profileLoaded", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(dash, true);   // a stand-in with its profile in memory
            typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, S);
            Set("_dashboard", dash);
            Cache = new WorldObjectCache(host);
            Cache.SetPlayerId(Player);
            Set("_objectCache", Cache);
            Set("_playerId", Player);
            Set("_initialized", true);
            Set("_loginComplete", true);
            S.CurrentLootPath = profile;
            foreach (uint id in objects) Cache.OnCreateObject(id);
            Cache.Tick();
        }

        public void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(P, v);
        public T Get<T>(string f) => (T)typeof(RynthAiPlugin).GetField(f, Any)!.GetValue(P)!;
        public object? Call(string m, params object?[] a) => typeof(RynthAiPlugin).GetMethod(m, Any)!.Invoke(P, a);

        /// <summary>One plugin tick's worth: the Item Tool, then the loot tick (what OnTick runs).</summary>
        public void Tick()
        {
            Call("TickItemTool");
            Set("_activity", BotActivity.Looting);
            Call("TickCorpseOpening");
        }

        public void TickUntil(Func<bool> done, int max = 600)
        {
            for (int i = 0; i < max && !done(); i++) { Tick(); Thread.Sleep(10); }
        }

        public void ServerOpens(uint container)
        {
            FakeHost.GroundContainer = container;
            P.OnViewObjectContents(container);
            P.OnUpdateObjectInventory(container);
        }

        public void ServerCloses(uint container)
        {
            if (FakeHost.GroundContainer == container) FakeHost.GroundContainer = 0;
            P.OnStopViewingObjectContents(container);
        }

        /// <summary>The player types / presses: a trusted command.</summary>
        public void Cmd(string args, bool trusted = true) => P.QueueItemToolCommand(args, trusted);
    }

    private static string ProfilePath(string name)
    {
        string path = System.IO.Path.Combine(Program.TempRoot, name);
        var p = new LootProfile { Name = "itemtool" };
        var gems = new LootRule { Name = "Gems", Action = LootAction.Keep };
        gems.Conditions.Add(new ObjectClassCondition { ObjectClass = AcObjectClass.Gem });
        p.Rules.Add(gems);
        p.Save(path);
        return path;
    }

    private static void BaseWorld()
    {
        FakeHost.Reset();
        FakeHost.SalvageCalls = true;
        FakeHost.WeaponCalls = true;
        FakeHost.CloseContainerCalls = true;
        FakeHost.UseOnCalls = true;
        FakeHost.GiveCalls = true;
        FakeHost.ServerGates = true;
        FakeHost.LastUseDoneCalls = true;
        FakeHost.WeenieErrorCalls = true;
        var pose = (0x1048002Au, 100f, 100f, 0f);
        FakeHost.Names[Player] = "Dargoth Hera";
        FakeHost.Positions[Player] = pose;
        FakeHost.PlayerPose = pose;

        FakeHost.Names[Chest] = "Mana Forge Chest";
        FakeHost.ItemTypes[Chest] = 0x200;
        FakeHost.Positions[Chest] = (pose.Item1, 102f, 100f, 0f);
        FakeHost.NotAttackable.Add(Chest);
        FakeHost.Containers[Chest] = 0;
        FakeHost.Names[Key] = "Aged Key"; FakeHost.ItemTypes[Key] = 0x1000; FakeHost.Containers[Key] = Player;
        FakeHost.Names[Key2] = "Aged Key"; FakeHost.ItemTypes[Key2] = 0x1000; FakeHost.Containers[Key2] = Player;
        FakeHost.Names[Gem] = "Black Opal"; FakeHost.ItemTypes[Gem] = 0x800; FakeHost.Containers[Gem] = Chest; FakeHost.Appraised.Add(Gem);

        FakeHost.Names[Npc] = "Town Crier"; FakeHost.ItemTypes[Npc] = 0x10; FakeHost.NotAttackable.Add(Npc);
        FakeHost.Positions[Npc] = (pose.Item1, 101f, 100f, 0f);
        FakeHost.Names[Bystander] = "Some Player"; FakeHost.ItemTypes[Bystander] = 0x10; FakeHost.Bitfields[Bystander] = 0x8;   // BF_PLAYER
        FakeHost.Positions[Bystander] = (pose.Item1, 101f, 101f, 0f);
        FakeHost.Names[Monster] = "Drudge Lurker"; FakeHost.ItemTypes[Monster] = 0x10;
        FakeHost.Positions[Monster] = (pose.Item1, 103f, 100f, 0f);
        FakeHost.Bitfields[Monster] = 0x10;   // BF_ATTACKABLE: a monster, not an NPC
        foreach (var (id, name) in new[] { (Mote1, "Mana Mote"), (Mote2, "Mana Mote"), (Mote3, "Mana Mote"), (WornMote, "Mana Mote"), (OtherMote, "Lesser Mana Mote"), (ClonedMote, "Mana Mote") })
        {
            FakeHost.Names[id] = name; FakeHost.Containers[id] = Player; FakeHost.ItemTypes[id] = 0x80;
            FakeHost.Wcids[id] = 0x1111;
        }
        FakeHost.Wcids[ClonedMote] = 0x2222;   // same name, a different weenie: not the picked item
        FakeHost.Wielded[WornMote] = 0x8000;
    }

    private static Bot MakeBot(string profile = "itemtool-chest.json")
    {
        var host = FakeHost.Create(Player);
        return new Bot(host, ProfilePath(profile), Chest, Key, Key2, Gem, Npc, Bystander, Monster, Mote1, Mote2, Mote3, WornMote, OtherMote, ClonedMote);
    }

    private static string Chat() => string.Join(" | ", FakeHost.Chat);

    private const uint SidePack = 0x80290200, JunkBase = 0x80291000, SideJunkBase = 0x80292000;

    /// <summary>The chest looter's room check with the main pack full and <paramref name="sideUsed"/> of a 24-slot side pack's slots used.</summary>
    private static string? NoRoomWithFullMain(int sideUsed, bool mainFull = true, bool rawMove = true)
    {
        BaseWorld();
        FakeHost.PutCalls = rawMove;          // the raw 0x19 packet the looter puts side-pack loot through (v80)
        FakeHost.Names[SidePack] = "Backpack";
        FakeHost.ItemTypes[SidePack] = 0x200;
        FakeHost.Ints[(SidePack, 6u)] = 24;   // ItemsCapacity
        FakeHost.Containers[SidePack] = Player;
        var ids = new List<uint> { Chest, Key, Key2, Gem, SidePack };
        for (uint i = 0; i < (mainFull ? 102u : 50u); i++)
        {
            uint j = JunkBase + i;
            FakeHost.Names[j] = $"Junk {i}"; FakeHost.ItemTypes[j] = 0x80; FakeHost.Containers[j] = Player;
            ids.Add(j);
        }
        for (uint i = 0; i < sideUsed; i++)
        {
            uint j = SideJunkBase + i;
            FakeHost.Names[j] = $"Side junk {i}"; FakeHost.ItemTypes[j] = 0x80; FakeHost.Containers[j] = SidePack;
            ids.Add(j);
        }
        var bot = new Bot(FakeHost.Create(Player), ProfilePath("itemtool-chest.json"), ids.ToArray());
        bot.Cache.GetDirectInventory(forceRefresh: true);
        bot.Call("EnsureItemTool");
        var env = (IChestKeyEnv)typeof(ChestKeyLooter).GetField("_env", Any)!.GetValue(bot.Get<ChestKeyLooter>("_chestKey"))!;
        return env.NoRoomReason();
    }

    // 2026-11-28: looting stopped with a full main pack although the side packs had room; it should
    // fill the side packs (since 2026-11-30 the looter puts the loot straight into a side pack by the raw packet).
    private static void PluginNoRoomOnlyWhenAllFull()
    {
        Check.Eq(NoRoomWithFullMain(0, mainFull: false), null, "room in the main pack: keys go");
        Check.Eq(NoRoomWithFullMain(0), null, "main pack full, an empty side pack: keys go (the loot goes straight into the side pack)");
        string? old = NoRoomWithFullMain(0, rawMove: false);
        Check.True(old != null && old.Contains("the main pack is full"), "main pack full on an engine with no raw move: held, nothing could take the loot: " + old);
        Check.Eq(NoRoomWithFullMain(22), null, "2 side slots left: still goes");
        string? one = NoRoomWithFullMain(23);
        Check.True(one != null && one.Contains("1 free slot(s) left in all your packs"), "1 slot left in all: held (looting keeps 2 for weapon swaps): " + one);
        string? none = NoRoomWithFullMain(24);
        Check.True(none != null && none.Contains("0 free slot(s)"), "every pack full: held: " + none);
    }

    private static void PluginChestRun()
    {
        BaseWorld();
        var bot = MakeBot();
        FakeHost.SelectedItem = Chest;
        bot.Cmd("chest set");
        bot.Tick();
        FakeHost.SelectedItem = Key;
        bot.Cmd("chest key");
        bot.Tick();
        Check.True(Chat().Contains("chest = Mana Forge Chest") && Chat().Contains("key = Aged Key"), "picks are confirmed in chat: " + Chat());
        Check.False(bot.S.IsMacroRunning, "the macro is off");

        // The server: the key unlocks (chat + UseDone), the chest opens (ViewContents + contents + UseDone).
        FakeHost.OnUseObjectOn = (src, tgt) =>
        {
            Check.Eq(src, Key, "the key is the source");
            Check.Eq(tgt, Chest, "the chest is the target");
            bot.Call("ItemToolChat", "The Mana Forge Chest has been unlocked.");
            bot.Call("ItemToolChat", "Your key is used up.");
            FakeHost.Containers.Remove(Key);   // the key is consumed
            FakeHost.UseDone(0);
        };
        FakeHost.OnUseObject = id =>
        {
            if (id != Chest) return;
            FakeHost.UseDone(0);
            bot.ServerOpens(Chest);
        };
        bot.Cmd("chest start");
        // Key2 has the same name: it goes on after the first, so the run continues until it is spent too.
        bot.TickUntil(() => FakeHost.Uses.Contains(Chest));
        Check.Eq(FakeHost.UsesOn.Count, 1, "one key use");
        Check.True(FakeHost.Uses.Contains(Chest), "then the chest is used (opened)");
        bot.TickUntil(() => FakeHost.ExternalMoves.Any(m => m.Id == Gem), 800);
        Check.True(FakeHost.ExternalMoves.Contains((Gem, Player, 0)), "the loot profile's gem is taken (macro off, Looting off)");
        FakeHost.Containers[Gem] = Player;
        int closes = FakeHost.Closes.Count;
        bot.TickUntil(() => FakeHost.Closes.Count > closes);
        Check.True(FakeHost.Closes.Contains(Chest), "the chest is closed when done");
        bot.ServerCloses(Chest);
        bot.TickUntil(() => Chat().Contains("looted Mana Forge Chest"), 200);
        Check.True(Chat().Contains("looted Mana Forge Chest (1 so far)"), "says it looted: " + Chat());
        Check.True(Chat().Contains("Chest looter stopped") || Chat().Contains("Waiting") || bot.Get<ChestKeyLooter>("_chestKey").Running, "the second key keeps it going");

        // Take the second key away: the next check ends the run, out of keys.
        FakeHost.Containers.Remove(Key2);
        bot.TickUntil(() => !bot.Get<ChestKeyLooter>("_chestKey").Running, 400);
        Check.False(bot.Get<ChestKeyLooter>("_chestKey").Running, "stopped");
        Check.True(Chat().Contains("out of keys"), "says it is out of keys: " + Chat());
        Check.Eq(bot.Get<int>("_forcedLootContainerId"), 0, "the forced-loot flag is cleared");
    }

    private static void PluginChestPicks()
    {
        BaseWorld();
        var bot = MakeBot("itemtool-picks.json");
        FakeHost.SelectedItem = 0;
        bot.Cmd("chest set"); bot.Tick();
        Check.True(Chat().Contains("select the chest in the world"), "nothing selected: " + Chat());
        FakeHost.Chat.Clear();
        FakeHost.SelectedItem = Key;
        bot.Cmd("chest set"); bot.Tick();
        Check.True(Chat().Contains("in your pack"), "a pack item is not a chest: " + Chat());
        FakeHost.Chat.Clear();
        FakeHost.SelectedItem = Chest;
        bot.Cmd("chest key"); bot.Tick();
        Check.True(Chat().Contains("must be in your pack"), "a world object is not a key: " + Chat());
        FakeHost.Chat.Clear();
        FakeHost.SelectedItem = WornMote;
        bot.Cmd("chest key"); bot.Tick();
        Check.True(Chat().Contains("worn or wielded"), "worn gear is not a key: " + Chat());

        // House storage is never a chest.
        FakeHost.Chat.Clear();
        FakeHost.Names[Corpse] = "Storage";
        FakeHost.Positions[Corpse] = (0x1048002Au, 101f, 99f, 0f);
        FakeHost.Containers[Corpse] = 0;
        bot.Cache.OnCreateObject(Corpse); bot.Cache.Tick();
        FakeHost.SelectedItem = Corpse;
        bot.Cmd("chest set"); bot.Tick();
        Check.True(Chat().Contains("house storage"), "storage is refused: " + Chat());

        // Start with nothing picked says what is missing and sends nothing.
        FakeHost.Chat.Clear();
        bot.Cmd("chest start"); bot.Tick();
        Check.True(Chat().Contains("pick a chest first"), "start without a chest: " + Chat());
        Check.Eq(FakeHost.UsesOn.Count + FakeHost.Uses.Count, 0, "nothing sent to the server");
        FakeHost.Chat.Clear();
        bot.Cmd("chest stop"); bot.Tick();
        Check.True(Chat().Contains("not running"), "stop when idle: " + Chat());
    }

    private static void PluginQuickGive()
    {
        BaseWorld();
        var bot = MakeBot("itemtool-give.json");
        FakeHost.SelectedItem = Mote1;
        bot.Cmd("giveitem");
        bot.Tick();
        FakeHost.SelectedItem = Npc;
        bot.Cmd("givetarget");
        bot.Tick();
        Check.True(Chat().Contains("item = Mana Mote") && Chat().Contains("target = Town Crier"), "picks are confirmed: " + Chat());
        bot.Cmd("give");
        bot.Tick();
        Check.True(Chat().Contains("giving every 'Mana Mote'") && Chat().Contains("to Town Crier"), "the start line names item and target: " + Chat());
        bot.TickUntil(() => !bot.Get<QuickGive>("_quickGive").Running, 1500);
        Check.False(bot.Get<QuickGive>("_quickGive").Running, "done");
        var given = FakeHost.Gives.Select(g => g.Item).ToArray();
        Check.Eq(string.Join(",", given.OrderBy(x => x).Select(x => x.ToString("X8"))), string.Join(",", new[] { Mote1, Mote2, Mote3 }.Select(x => x.ToString("X8"))), "exactly the three plain Mana Motes: not the worn one, 'Lesser Mana Mote' or the other weenie");
        Check.True(FakeHost.Gives.All(g => g.Target == Npc && g.Amount == 0), "all to the NPC, whole objects, with AC's give action");
        Check.Eq(FakeHost.ExternalMoves.Count, 0, "no MoveItemExternal");
        Check.True(Chat().Contains("Quick give stopped: done"), "ends with a result line: " + Chat());
    }

    private static void PluginGiveTrust()
    {
        BaseWorld();
        var bot = MakeBot("itemtool-trust.json");
        FakeHost.SelectedItem = Mote1; bot.Cmd("giveitem"); bot.Tick();
        FakeHost.SelectedItem = Npc; bot.Cmd("givetarget"); bot.Tick();
        FakeHost.Chat.Clear();

        // A meta's /ra line.
        bot.Call("HandleRaCommand", "/ra itemtool give");
        bot.Tick();
        Check.Eq(FakeHost.Gives.Count, 0, "a meta line gives nothing");
        Check.True(Chat().Contains("only from the Item Tool panel or a command you type yourself"), "and says why: " + Chat());
        Check.False(bot.Get<QuickGive>("_quickGive").Running, "not running");

        // A script's SubmitCommand.
        FakeHost.Chat.Clear();
        bot.P.ScriptSubmitCommand("/ra itemtool give");
        bot.Tick();
        Check.Eq(FakeHost.Gives.Count, 0, "a script line gives nothing");
        Check.False(bot.Get<QuickGive>("_quickGive").Running, "not running");

        // A typed line (the chat bar): runs.
        int eat = 0;
        bot.P.OnChatBarEnter("/ra itemtool give", ref eat);
        bot.Tick();
        Check.Eq(eat, 1, "the line is eaten");
        Check.True(bot.Get<QuickGive>("_quickGive").Running, "a typed line starts it");

        // Stop from a meta works.
        bot.Call("HandleRaCommand", "/ra itemtool givestop");
        bot.Tick();
        Check.False(bot.Get<QuickGive>("_quickGive").Running, "a meta can stop it");
        // The panel's button.
        FakeHost.Gives.Clear();
        bot.Cmd("give");
        bot.TickUntil(() => FakeHost.Gives.Count > 0, 100);
        Check.True(FakeHost.Gives.Count > 0, "the panel's button starts it");
        bot.Cmd("stop"); bot.Tick();
        Check.False(bot.Get<QuickGive>("_quickGive").Running, "/ra itemtool stop ends it");
    }

    private static void PluginGiveTargets()
    {
        BaseWorld();
        var bot = MakeBot("itemtool-targets.json");
        FakeHost.SelectedItem = Monster; bot.Cmd("givetarget"); bot.Tick();
        Check.True(Chat().Contains("player or an NPC"), "a monster is refused: " + Chat());
        FakeHost.Chat.Clear();
        FakeHost.SelectedItem = Mote2; bot.Cmd("givetarget"); bot.Tick();
        Check.True(Chat().Contains("in your pack"), "a pack item is refused: " + Chat());
        FakeHost.Chat.Clear();
        FakeHost.SelectedItem = Player; bot.Cmd("givetarget"); bot.Tick();
        Check.True(Chat().Contains("that is you"), "you are refused: " + Chat());
        FakeHost.Chat.Clear();
        FakeHost.SelectedItem = Bystander; bot.Cmd("givetarget"); bot.Tick();
        Check.True(Chat().Contains("target = PLAYER Some Player"), "a player is allowed and shown as one: " + Chat());
        FakeHost.SelectedItem = Mote1; bot.Cmd("giveitem"); bot.Tick();
        FakeHost.Chat.Clear();
        bot.Cmd("give"); bot.Tick();
        Check.True(Chat().Contains("giving every 'Mana Mote'") && Chat().Contains("to Some Player"), "the start line names the player: " + Chat());
        bot.Cmd("stop"); bot.Tick();
    }

    // ── Chest re-lock wait (the setting) ─────────────────────────────────────

    private static void PluginGiveAmountEvery()
    {
        BaseWorld();
        var bot = MakeBot("itemtool-giveamount.json");
        string Run(string words, bool trusted = true)
        {
            FakeHost.Chat.Clear();
            bot.Cmd(words, trusted);
            bot.Tick();
            return Chat();
        }
        string said = Run("giveamount 20");
        var qg = bot.Get<QuickGive>("_quickGive");
        Check.Eq(qg.Amount, 20, "giveamount 20");
        Check.True(said.Contains("gives 20 a round"), "answers: " + said);
        said = Run("giveevery 45");
        Check.Eq(qg.EverySec, 45, "giveevery 45");
        Check.True(said.Contains("a round every 45 s"), "answers: " + said);
        said = Run("giveamount");
        Check.True(said.Contains("Amount") && said.Contains("is 20"), "no number: says the value: " + said);
        said = Run("giveevery soon");
        Check.Eq(qg.EverySec, 45, "not a number: unchanged");
        Check.True(said.Contains("'soon' isn't a number"), "says why: " + said);
        said = Run("giveevery 999999");
        Check.Eq(qg.EverySec, QuickGive.MaxEverySec, "clamped to the most");
        Check.True(said.Contains("past the most"), "says it was clamped: " + said);
        said = Run("giveamount 0", trusted: false);
        Check.Eq(qg.Amount, 0, "a meta may set them (they only shape a give)");
        Check.True(said.Contains("every matching item"), "answers: " + said);
        Run("giveevery 0");

        string json = bot.P.BuildItemToolJson();
        Check.True(json.Contains("\"amount\":0") && json.Contains("\"everySec\":0") && json.Contains("\"amountMax\":" + QuickGive.MaxAmount)
            && json.Contains("\"everyMax\":" + QuickGive.MaxEverySec) && json.Contains("\"rounds\":0") && json.Contains("\"nextInSec\":0"),
            "the Item Tool panel's data carries Amount and Every: " + json);
    }

    private static void PluginRelockCommand()
    {
        BaseWorld();
        var bot = MakeBot("itemtool-relock.json");
        Check.Eq(bot.S.ChestRelockWaitSec, ChestKeyLooter.DefaultRelockWaitSec, "a new profile: 125 s");

        string Run(string words)
        {
            FakeHost.Chat.Clear();
            bot.Cmd(words);
            bot.Tick();
            return Chat();
        }

        string said = Run("relock 30");
        Check.Eq(bot.S.ChestRelockWaitSec, 30, "relock 30 sets 30 s");
        Check.True(said.Contains("re-lock wait = 30 s"), "answers with the value now: " + said);
        Check.Eq(bot.Get<ChestKeyLooter>("_chestKey").RelockWaitSec, 30, "the looter has it");

        said = Run("relock 0");
        Check.Eq(bot.S.ChestRelockWaitSec, ChestKeyLooter.MinRelockWaitSec, "0 s is raised to 1 s");
        Check.True(said.Contains("re-lock wait = 1 s") && said.Contains("the least is 1 s"), "says it was clamped: " + said);
        said = Run("relock 2");
        Check.Eq(bot.S.ChestRelockWaitSec, 2, "2 s is kept (the least was 5 s until 2026-11-28)");

        said = Run("chest relock 9999");
        Check.Eq(bot.S.ChestRelockWaitSec, ChestKeyLooter.MaxRelockWaitSec, "'chest relock' works too; 9999 is cut to 600");
        Check.True(said.Contains("re-lock wait = 600 s") && said.Contains("the most is 600 s"), "says it was clamped: " + said);

        said = Run("relock 45s");
        Check.Eq(bot.S.ChestRelockWaitSec, 45, "'45s' is read as 45");

        said = Run("relock soon");
        Check.Eq(bot.S.ChestRelockWaitSec, 45, "not a number: unchanged");
        Check.True(said.Contains("'soon' isn't a number") && said.Contains("still 45 s") && said.Contains("/ra itemtool relock <seconds>"), "says why, the value and the usage: " + said);

        said = Run("relock");
        Check.True(said.Contains("re-lock wait = 45 s") && said.Contains("1-600 s, default 125"), "no number: says the value and the range: " + said);
        Check.Eq(bot.S.ChestRelockWaitSec, 45, "and changes nothing");

        // The panel reads it (the engine's slider takes its least from relockMin, never under 1).
        string json = bot.P.BuildItemToolJson();
        Check.True(json.Contains("\"relockSec\":45") && json.Contains("\"relockMin\":1") && json.Contains("\"relockMax\":600") && json.Contains("\"relockReady\":true"),
            "the Item Tool panel's data carries the setting: " + json);
        Check.True(json.Contains("\"relockSeen\":false"), "no run has seen a re-lock");

        // A running looter that saw the chest re-lock as it closes: the panel's wait control goes
        // (relockSec 0 hides it), the setting itself is kept.
        var ck = bot.Get<ChestKeyLooter>("_chestKey");
        typeof(ChestKeyLooter).GetField("<State>k__BackingField", Any)!.SetValue(ck, ChestKeyLooter.Phase.Waiting);
        typeof(ChestKeyLooter).GetField("<RelockSeen>k__BackingField", Any)!.SetValue(ck, true);
        json = bot.P.BuildItemToolJson();
        Check.True(json.Contains("\"relockSec\":0,") && json.Contains("\"relockSeen\":true"), "re-lock seen while running: the control is hidden: " + json);
        Check.Eq(bot.S.ChestRelockWaitSec, 45, "the setting is unchanged");
        typeof(ChestKeyLooter).GetField("<State>k__BackingField", Any)!.SetValue(ck, ChestKeyLooter.Phase.Idle);
        Check.True(bot.P.BuildItemToolJson().Contains("\"relockSec\":45"), "stopped: the control is back");

        // The wait the running looter uses is the setting's (the tick hands it over).
        bot.S.ChestRelockWaitSec = 77;
        bot.Tick();
        Check.Eq(bot.Get<ChestKeyLooter>("_chestKey").RelockWaitSec, 77, "a change made elsewhere (meta, engine) reaches the looter on the next tick");

        // Before the character's profile loads nothing lands on the defaults.
        var dash = bot.Get<LegacyDashboardRenderer>("_dashboard");
        typeof(LegacyDashboardRenderer).GetField("_profileLoaded", Any)!.SetValue(dash, false);
        said = Run("relock 40");
        Check.Eq(bot.S.ChestRelockWaitSec, 77, "refused before the profile loads");
        Check.True(said.Contains("isn't loaded yet") && said.Contains("unchanged"), "and says so: " + said);
        Check.True(bot.P.BuildItemToolJson().Contains("\"relockReady\":false"), "the panel greys the control meanwhile");
        typeof(LegacyDashboardRenderer).GetField("_profileLoaded", Any)!.SetValue(dash, true);
    }

    private static void RelockSavedAndLoaded()
    {
        // The profile file (LegacyUiSettings as JSON): saved and read back; an older profile reads 125.
        var saved = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(new LegacyUiSettings { ChestRelockWaitSec = 40 }, RynthAiJsonContext.Default.LegacyUiSettings),
            RynthAiJsonContext.Default.LegacyUiSettings);
        Check.Eq(saved?.ChestRelockWaitSec, 40, "40 s is saved and loaded");
        var old = JsonSerializer.Deserialize("{\"EnableBuffing\":true}", RynthAiJsonContext.Default.LegacyUiSettings);
        Check.Eq(old?.ChestRelockWaitSec, ChestKeyLooter.DefaultRelockWaitSec, "a profile saved before the setting: 125 s");

        // A profile load or switch (CopySettings, the hand-written field list) copies it, clamped.
        var copy = typeof(LegacyDashboardRenderer).GetMethod("CopySettings", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dst = new LegacyUiSettings();
        copy.Invoke(null, new object[] { saved!, dst });
        Check.Eq(dst.ChestRelockWaitSec, 40, "a profile with 40 s loads 40 s");
        copy.Invoke(null, new object[] { old!, dst });
        Check.Eq(dst.ChestRelockWaitSec, 125, "an old profile loads 125 s");
        var edited = JsonSerializer.Deserialize("{\"ChestRelockWaitSec\":0}", RynthAiJsonContext.Default.LegacyUiSettings)!;
        copy.Invoke(null, new object[] { edited, dst });
        Check.Eq(dst.ChestRelockWaitSec, ChestKeyLooter.MinRelockWaitSec, "a hand-edited 0 loads as 1 s");

        // The engine's settings payload: carries it; an engine that has no row for it leaves it alone.
        var payload = JsonSerializer.Deserialize("{\"PatrolOnLogin\":false}", RynthAiJsonContext.Default.SettingsBridgePayload);
        Check.True(payload != null && payload.ChestRelockWaitSec == null, "an engine's payload without it has no value");
        var s = new LegacyUiSettings { ChestRelockWaitSec = 33 };
        var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
        typeof(LegacyDashboardRenderer).GetField("_profileLoaded", Any)!.SetValue(dash, true);   // a stand-in with its profile in memory
        typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, s);
        typeof(LegacyDashboardRenderer).GetField("_advancedSettingsUi", Any)!.SetValue(dash, new LegacyAdvancedSettingsUi(s));   // BuildSettingsJson reads its crafting state
        var sent = JsonSerializer.Deserialize(dash.BuildSettingsJson(), RynthAiJsonContext.Default.SettingsBridgePayload);
        Check.Eq(sent?.ChestRelockWaitSec, 33, "sent to the engine");
        dash.ApplySettingsJson("{\"PatrolOnLogin\":false}");
        Check.Eq(s.ChestRelockWaitSec, 33, "a save without the field leaves it");
        dash.ApplySettingsJson("{\"ChestRelockWaitSec\":9999}");
        Check.Eq(s.ChestRelockWaitSec, ChestKeyLooter.MaxRelockWaitSec, "a save with it is clamped (600 s)");
        dash.ApplySettingsJson("{\"ChestRelockWaitSec\":20}");
        Check.Eq(s.ChestRelockWaitSec, 20, "and applied");
    }
}
