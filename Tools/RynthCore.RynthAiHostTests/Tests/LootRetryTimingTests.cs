using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginCore;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261029-122319-321f (Conquest, RynthAi 2026.10.29.1): "If max loot attempts are reached it
// locks up on looting other items". A pack move was retried every ~0.5 s once the character stood
// still, and after 3 tries (~1.6 s) the pack counted as full for 5 min. That server answered a
// pickup 1.5-2.7 s after the send (one confirmation landed after attempt 3 had gone out), and a
// resend while a move is out is dropped by the client (one pending inventory request) or turned
// away by ACE as too busy. Side packs were marked full one after another until looting stopped.
// Also: a full main pack's refusals (InventoryServerSaveFailed, "error 0x0") were all taken for
// "too busy" and resent for free, 6 sends over 18 s.
// The server is simulated (SlowAce): a 1.7 s pickup motion, room per pack, refusals for room only
// after the motion, "too busy" on arrival, the queued move behind a Return, and the client's own
// one-request slot (a move sent while the last is unanswered never leaves the client).
// The loot clock (CorpseOpenController.CorpseClock) is moved by hand.
internal static class LootRetryTimingTests
{
    private const uint Player = 0x50000D31;
    private const uint Corpse = 0x80263100;
    private const uint SidePack = 0x80263001;
    private const uint ItemTypeContainer = 0x200, ItemTypeGem = 0x800;
    private const uint LongDescKey = 16, ItemsCapacityKey = 6;
    private const string Me = "Brannoc Vell";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const long TickMs = 25;
    private static (uint Cell, float X, float Y, float Z) Me0 => (0x1048002Au, 100f, 100f, 0f);

    public static void Register(Runner r)
    {
        r.Add("loot retry (R-20261029-122319-321f): with 1.7 s answers no move is resent while one is out, no pack is marked full, every item lands", SlowServerNoFalseFull);
        r.Add("loot retry (R-20261029-122319-321f): a full main pack's refusals after the pickup count as tries (no free resends); a second item refused there keeps it marked full; nothing goes to a side pack", FullMainPackRefusals);
        r.Add("loot retry (R-20261029-122319-321f): unanswered moves are retried only after the answer wait, three tries, then given up (no side-pack round); their pack marks end with the item, the next item starts fresh", UnansweredMovesDontPoison);
        r.Add("loot pickup, main pack full, an engine with no raw move (2026-11-12 'You must first pick up the Silver Pea'): the gem and a pea with a stack to join are left at once with one chat line, nothing is sent, the corpse completes", FullMainPackPeaJoinsGemLeft);
        r.Add("loot pickup, main pack full, a side pack with room (2026-11-30: loot into side packs): every gem goes straight into the side pack by the raw packet, no room moves, the client drops nothing, nothing is left", FullMainPackLootsIntoSidePack);
        r.Add("loot pickup, main pack full (2026-11-30 Heartstones): a stacking item with a carried stack to join goes to the side pack too, not to the full main pack; it lands", FullMainPackStackGoesToSidePack);
        r.Add("loot pickup, main pack full (2026-11-30 03:22): with no timed re-walk of the inventory, the gem after the one that took the last main-pack slot sees it full and goes to the side pack (a landed pickup marks the list stale)", FullMainPackQuickPickupsSeeTheLastLanding);
        r.Add("loot retry (R-20261029-122319-321f): an item that lands late, after its pack was given up on, un-marks that pack", LateLandingUnmarks);
        r.Add("loot retry (R-20261029-122319-321f): a refusal on arrival is 'too busy' (free resend), one after the pickup is the pack's answer", RefusalTiming);
        r.Add("loot retry (R-20261212-181747-29b0): the same quick no-code refusal twice (no 0x1D) is the server refusing the item: one free resend, then it is left, marked gone, not counted as wanted", GhostRefusedTwiceIsGone);
        r.Add("loot retry (R-20261212-181747-29b0): a real 'too busy' (0x1D beside the no-code refusal) keeps its free resends, however often", RealBusyKeepsFreeResends);
        r.Add("loot retry (R-20261029-122319-321f): the answer wait grows with the server's measured answers, within 4-8 s", AnswerWaitAdapts);
        r.Add("loot retry (R-20261029-122319-321f): PackRefusals keeps confirmed marks and drops the unconfirmed ones with the item", PackRefusalMarks);
        r.Add("loot pickup timer (#rynth-issues 'Stopped looting'): a treasure map the server refuses (quest timer, no object named) is left after one try; the next item is picked up and the corpse completes", QuestTimerMapFirst);
        r.Add("loot pickup timer (#rynth-issues 'Stopped looting'): with the map last, the items before it land, the map is left, the corpse completes", QuestTimerMapLast);
        r.Add("loot pickup timer (#rynth-issues 'Stopped looting'): maps on corpse after corpse, no side pack: each map one try, every other item lands, no pack marked", QuestTimerMapsCorpseAfterCorpse);
        r.Add("loot pickup timer (#rynth-issues 'Stopped looting'): a quest refusal naming the item is left at once too, no pack blamed", NeedsQuestNamedItem);
        r.Add("loot pickup timer (#rynth-issues 'Stopped looting'): an item refused 'for room' in every pack it tries takes its pack marks with it; the next item lands", RefusedInEveryPackWithdrawn);
        r.Add("loot pickup timer (#rynth-issues 'Stopped looting'): a refusal with an error code counts as a try but not against the pack", CodedRefusalNotThePack);
        r.Add("loot pickup timer (#rynth-issues 'Stopped looting'): PackRefusals withdraws an item's own marks, keeps the ones another item backs", PackRefusalWithdraw);
        r.Add("loot pickup in a fight (R-20261102-204309-206c): a move with no answer when a fight takes the tick is held, sent again after the fight and lands; the corpse completes, not abandoned", FightAfterLostMove);
        r.Add("loot pickup in a fight (R-20261102-204309-206c): a move that lands during the fight is confirmed then; the next item waits for the fight's end", FightWhileMoveLands);
        r.Add("loot pickup in a fight (R-20261102-204309-206c): an item the server never answers, a fight in between: one resend after the fight (no try counted), then given up with a log line", FightNeverAnswered);
    }

    // ── Clock and world ───────────────────────────────────────────────────────

    private static long _now;

    private static void Clocked(Action body)
    {
        var old = RynthAiPlugin.CorpseClock;
        _now = 70_000_000;
        RynthAiPlugin.CorpseClock = () => _now;
        try { body(); }
        finally { RynthAiPlugin.CorpseClock = old; }
    }

    private static void World(bool sidePack, params uint[] gems)
    {
        FakeHost.Reset();
        FakeHost.SalvageCalls = true;        // UseObject + MoveItemExternal
        FakeHost.WeaponCalls = true;         // RequestId, HasAppraisalData
        FakeHost.CloseContainerCalls = true; // CloseContainer + GetGroundContainerId
        FakeHost.ServerGates = true;         // GetCastBusyState (the pickup motions)
        FakeHost.WeenieErrorCalls = true;    // GetLastWeenieError (the refusals)
        FakeHost.Names[Player] = Me;
        FakeHost.Positions[Player] = Me0;
        FakeHost.PlayerPose = Me0;
        FakeHost.Names[Corpse] = "Corpse of Brier Wasp";
        FakeHost.ItemTypes[Corpse] = ItemTypeContainer;
        FakeHost.Strings[(Corpse, LongDescKey)] = $"Killed by {Me}.";
        FakeHost.NotAttackable.Add(Corpse);
        FakeHost.Positions[Corpse] = (Me0.Cell, Me0.X + 1.0f, Me0.Y, Me0.Z);
        if (sidePack)
        {
            FakeHost.Names[SidePack] = "Backpack";
            FakeHost.ItemTypes[SidePack] = ItemTypeContainer;
            FakeHost.Ints[(SidePack, ItemsCapacityKey)] = 24;
            FakeHost.Containers[SidePack] = Player;
        }
        foreach (uint g in gems)
        {
            FakeHost.Names[g] = $"Gem {g & 0xFF}";
            FakeHost.ItemTypes[g] = ItemTypeGem;
            FakeHost.Containers[g] = Corpse;
            FakeHost.Appraised.Add(g);
        }
    }

    private sealed class Bot
    {
        public readonly RynthAiPlugin P = new();
        public readonly LegacyUiSettings S = new()
        {
            IsMacroRunning = true, EnableLooting = true, EnableCombat = false, LootOwnership = 0,
            LootContentSettleMs = 0, LootEmptyCorpseMs = 0, StopLootingWhenPackFull = false,
        };
        public readonly WorldObjectCache Cache;
        public readonly RynthCoreHost Host;
        public SlowAce? Sim;
        public BotActivity Activity = BotActivity.Looting;   // what the arbiter gave the tick

        public Bot(RynthCoreHost host)
        {
            typeof(RynthPluginBase).GetMethod("Attach", Any)!.Invoke(P, new object[] { FakeHost.LastApi });
            var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
            typeof(LegacyDashboardRenderer).GetField("_profileLoaded", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(dash, true);   // a stand-in with its profile in memory
            typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, S);
            Set("_dashboard", dash);
            Host = host;
            Cache = new WorldObjectCache(host);
            Cache.SetPlayerId(Player);
            Set("_objectCache", Cache);
            Set("_playerId", Player);
            Set("_vitals", new PlayerVitalsCache { MaxHealth = 100, CurrentHealth = 100, MaxStamina = 100, CurrentStamina = 100, MaxMana = 100, CurrentMana = 100 });

            string profile = Path.Combine(Program.TempRoot, "loot-retry-timing.json");
            var p = new LootProfile { Name = "gems" };
            var rule = new LootRule { Name = "Gems", Action = LootAction.Keep };
            rule.Conditions.Add(new ObjectClassCondition { ObjectClass = AcObjectClass.Gem });
            p.Rules.Add(rule);
            p.Save(profile);
            S.CurrentLootPath = profile;
        }

        public void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(P, v);
        public T Get<T>(string f) => (T)typeof(RynthAiPlugin).GetField(f, Any)!.GetValue(P)!;
        public object? Call(string m, params object[] a) => typeof(RynthAiPlugin).GetMethod(m, Any)!.Invoke(P, a);

        /// <summary>One plugin tick: the clock moves on, the simulated server catches up, the looter runs.</summary>
        public void Tick()
        {
            _now += TickMs;
            Sim?.Step(_now);
            Set("_activity", Activity);
            Call("TickCorpseOpening");
        }

        public void TickUntil(Func<bool> done, long maxMs)
        {
            long end = _now + maxMs;
            while (_now < end && !done()) Tick();
        }

        public int MovesOf(uint id) => FakeHost.ExternalMoves.Count(m => m.Id == id);

        public RynthCore.Plugin.RynthAi.Loot.PackRefusals Refusals => Get<RynthCore.Plugin.RynthAi.Loot.PackRefusals>("_packRefusals");

        public bool Completed => Get<Dictionary<int, long>>("_completedCorpses").ContainsKey(unchecked((int)Corpse));
    }

    /// <summary>
    /// ACE's pickup (Player_Inventory.cs): the move arrives, the pickup motion plays (PickupMs), then
    /// the item goes into the pack or, with no room there, "Unable to put X into container" +
    /// InventoryServerSaveFailed(item, no error code); then the Return. A move arriving during the
    /// Return is queued (NextPickup), one during the motion is "You're too busy". The client keeps
    /// one pending inventory request: a move sent while one is unanswered never leaves the client.
    /// <see cref="Lag"/>: extra delay before the server takes up an item's first move (a lag spike);
    /// <see cref="NeverAnswer"/>: items whose moves the server never answers. The engine empties a
    /// pending request that has had no answer for 10 s (ClientActionGates.PendingTimeoutMs), and
    /// /rc unlockactions empties it at once.
    /// <see cref="QuestTimer"/>: items with a pickup timer (2026-11-01, #rynth-issues "Stopped looting":
    /// Conquest treasure maps). After the pickup motion ACE's VerifyQuest refuses them with
    /// "You have solved this quest too recently!" + InventoryServerSaveFailed(object 0,
    /// YouHaveSolvedThisQuestTooRecently) (QuestManager.HandleSolveError): naming no object, the
    /// answer leaves the client's pending request in place. <see cref="NeedsQuest"/>: the same
    /// refusal naming the item (ItemRequiresQuestToBePickedUp, HandleNoQuestError).
    /// <see cref="RefusedForItem"/>: refused after the motion like a full pack (no error code),
    /// whatever pack the move names: a pickup timer that says no more than a full pack does.
    /// </summary>
    private sealed class SlowAce
    {
        public long Rtt = 200, PickupMs = 1700, ReturnMs = 740;
        public readonly Dictionary<uint, int> Room = new();    // the server's free slots per pack (absent: plenty)
        public readonly Dictionary<uint, long> Lag = new();
        public readonly HashSet<uint> NeverAnswer = new();
        /// <summary>Items whose first move never leaves the client: no answer ever comes to it.</summary>
        public readonly HashSet<uint> LoseFirst = new();
        /// <summary>The client's attacking flag: a move sent now is dropped there ("You cannot move or use an item while attacking").</summary>
        public bool Attacking;
        public int AttackRefused, Lost;
        public readonly HashSet<uint> QuestTimer = new(), NeedsQuest = new(), RefusedForItem = new();
        public int QuestRefusals, Unlocks;
        public long ClientPendingTimeoutMs = 10_000;
        public int TooBusy, LocalRefused, Queued, RoomRefusals;
        /// <summary>
        /// The client's own checks on its own move (MoveItemExternal), which nothing passes on the wire:
        /// a corpse item aimed at a side pack ("You must first pick up the X", 2026-11-12;
        /// <see cref="SidePackDropped"/>), and a pickup aimed at the main pack while 102 loose items are
        /// in it, a stackable one with a carried stack to join included (2026-11-30, DreamWeave
        /// 'Obsidian Heartstone's; <see cref="MainPackDropped"/>). No answer comes to either. The raw
        /// 0x19 packet (PutItemInContainer, <see cref="FakeHost.Puts"/>) skips these checks and the
        /// client's one-request slot: it goes straight to the server.
        /// </summary>
        public bool ClientChecks;
        public int MainPackDropped, SidePackDropped;
        public readonly List<(uint Id, uint Pack, long At)> Landed = new();
        /// <summary>Pack-to-pack moves (MoveItemInternal) the server carried out: they take the client's one pending request too.</summary>
        public readonly List<(uint Id, uint Pack, long At)> PackMoves = new();
        private int _seenPackMoves;

        private enum St { Idle, Pickup, Return }
        private St _st;
        private (uint Id, uint Pack) _next;
        private int _seenMoves, _seenPuts;
        /// <summary>Raw PutItemInContainer packets that reached the server.</summary>
        public int RawPuts;
        private uint _clientPending;
        private long _clientPendingAt;
        private int _seenCommands;
        private readonly List<(long At, int Seq, Action Act)> _events = new();
        private int _seq;

        private void At(long at, Action act) => _events.Add((at, _seq++, act));

        public void Step(long now)
        {
            while (_seenCommands < FakeHost.ChatCommands.Count)
                if (FakeHost.ChatCommands[_seenCommands++] == "/rc unlockactions") { _clientPending = 0; Unlocks++; }
            while (_seenMoves < FakeHost.ExternalMoves.Count)
            {
                var m = FakeHost.ExternalMoves[_seenMoves++];
                if (Attacking) { AttackRefused++; continue; }        // "You cannot move or use an item while attacking"
                if (LoseFirst.Remove(m.Id)) { Lost++; continue; }   // never left the client
                if (ClientChecks && m.Target != Player) { SidePackDropped++; continue; }
                if (ClientChecks && m.Target == Player && ClientMainPackLoose() >= 102) { MainPackDropped++; continue; }
                if (_clientPending != 0 && now - _clientPendingAt >= ClientPendingTimeoutMs) _clientPending = 0;   // the engine lets it go
                if (_clientPending != 0) { LocalRefused++; continue; }   // "You can only move or use one item at a time"
                _clientPending = m.Id;
                _clientPendingAt = now;
                if (NeverAnswer.Contains(m.Id)) continue;
                long arrive = now - TickMs + Rtt / 2;
                if (Lag.Remove(m.Id, out long lag)) arrive += lag;
                At(arrive, () => Receive(m.Id, m.Target, arrive));
            }
            while (_seenPuts < FakeHost.Puts.Count)
            {
                // The raw packet: no client check, no pending slot; the server takes it as any pickup.
                var p = FakeHost.Puts[_seenPuts++];
                if (Attacking) { AttackRefused++; continue; }
                if (NeverAnswer.Contains(p.Id)) continue;
                long arrive = now - TickMs + Rtt / 2;
                if (Lag.Remove(p.Id, out long lag)) arrive += lag;
                RawPuts++;
                At(arrive, () => Receive(p.Id, p.Container, arrive));
            }
            while (_seenPackMoves < FakeHost.Moves.Count)
            {
                var m = FakeHost.Moves[_seenPackMoves++];
                if (_clientPending != 0 && now - _clientPendingAt >= ClientPendingTimeoutMs) _clientPending = 0;
                if (_clientPending != 0) { LocalRefused++; continue; }
                _clientPending = m.Id;
                _clientPendingAt = now;
                long done = now - TickMs + Rtt;
                At(done, () =>
                {
                    uint from = FakeHost.Containers.TryGetValue(m.Id, out uint c) ? c : 0;
                    FakeHost.Containers[m.Id] = m.Pack;
                    if (Room.TryGetValue(from, out int freeFrom)) Room[from] = freeFrom + 1;
                    if (Room.TryGetValue(m.Pack, out int freeTo)) Room[m.Pack] = freeTo - 1;
                    PackMoves.Add((m.Id, m.Pack, done));
                    Answered(m.Id);
                });
            }
            while (true)
            {
                var due = _events.Where(e => e.At <= now).OrderBy(e => e.At).ThenBy(e => e.Seq).ToList();
                if (due.Count == 0) break;
                var e = due[0];
                _events.Remove(e);
                e.Act();
            }
        }

        private void Answered(uint id) { if (_clientPending == id) _clientPending = 0; }

        private static int ClientMainPackLoose() =>
            FakeHost.Containers.Count(kv => kv.Value == Player
                && !(FakeHost.ItemTypes.TryGetValue(kv.Key, out uint t) && t == ItemTypeContainer));

        private void Receive(uint id, uint pack, long ts)
        {
            if (_st == St.Idle) { StartPickup(id, pack, ts); return; }
            if (_st == St.Return && _next.Id == 0) { _next = (id, pack); Queued++; return; }
            TooBusy++;
            At(ts + Rtt / 2, () =>
            {
                FakeHost.WeenieError(0x1D);               // YoureTooBusy
                FakeHost.WeenieError(0, 0x00A0, id);      // InventoryServerSaveFailed(item)
                Answered(id);
            });
        }

        private void StartPickup(uint id, uint pack, long ts)
        {
            _st = St.Pickup;
            At(ts + Rtt / 2, () => FakeHost.CastBusy = 1);
            At(ts + PickupMs, () => Finish(id, pack, ts + PickupMs));
        }

        private void Finish(uint id, uint pack, long ts)
        {
            _st = St.Return;
            if (QuestTimer.Contains(id) || NeedsQuest.Contains(id))
            {
                QuestRefusals++;
                bool named = NeedsQuest.Contains(id);
                At(ts + Rtt / 2, () =>
                {
                    if (named)
                    {
                        FakeHost.WeenieError(0x0445, 0x00A0, id);   // ItemRequiresQuestToBePickedUp
                        Answered(id);
                    }
                    else
                        FakeHost.WeenieError(0x043E, 0x00A0, 0);    // YouHaveSolvedThisQuestTooRecently, no object: the slot stays
                });
            }
            else if (RefusedForItem.Contains(id) || (Room.TryGetValue(pack, out int free) && free <= 0))
            {
                RoomRefusals++;
                At(ts + Rtt / 2, () =>
                {
                    FakeHost.WeenieError(0, 0x00A0, id);  // "Unable to put X into container" + save failed, no code
                    Answered(id);
                });
            }
            else
            {
                if (Room.TryGetValue(pack, out int left)) Room[pack] = left - 1;
                At(ts + Rtt / 2, () =>
                {
                    FakeHost.Containers[id] = pack;
                    Landed.Add((id, pack, ts + Rtt / 2));
                    Answered(id);
                });
            }
            At(ts + ReturnMs, () => ReturnDone(ts + ReturnMs));
        }

        private void ReturnDone(long ts)
        {
            if (_next.Id != 0)
            {
                var n = _next;
                _next = default;
                StartPickup(n.Id, n.Pack, ts);
                return;
            }
            _st = St.Idle;
            At(ts + Rtt / 2, () => FakeHost.CastBusy = 0);
        }
    }

    /// <summary>Claims and opens the corpse (the server's ViewContents), with the side pack known to the cache.</summary>
    private static Bot Open(SlowAce sim, bool sidePack, params uint[] gems)
    {
        var host = FakeHost.Create(Player);
        var bot = new Bot(host) { Sim = sim };
        var ids = new List<uint> { Corpse };
        if (sidePack) ids.Add(SidePack);
        ids.AddRange(gems);
        foreach (uint id in ids) bot.Cache.OnCreateObject(id);
        for (int i = 0; i < 50; i++) bot.Cache.Tick();
        if (sidePack)
            Check.True(bot.Cache.GetDirectInventory(forceRefresh: true).Any(o => o.Id == unchecked((int)SidePack) && o.ObjectClass == AcObjectClass.Container),
                "the side pack is in the inventory as a container");
        bot.Tick();
        Check.True(FakeHost.Uses.Contains(Corpse), "the corpse is opened");
        FakeHost.UseDone(0);
        FakeHost.GroundContainer = Corpse;
        bot.P.OnViewObjectContents(Corpse);
        return bot;
    }

    private static bool Logged(string part) => FakeHost.Logs.Any(l => l.Contains(part, StringComparison.Ordinal));

    /// <summary>Ticks until <paramref name="done"/>, noting the clock at each new move.</summary>
    private static List<(uint Id, long At)> Run(Bot bot, Func<bool> done, long maxMs)
    {
        var sends = new List<(uint, long)>();
        int seen = FakeHost.ExternalMoves.Count;
        long end = _now + maxMs;
        while (_now < end && !done())
        {
            bot.Tick();
            while (seen < FakeHost.ExternalMoves.Count) sends.Add((FakeHost.ExternalMoves[seen++].Id, _now));
        }
        return sends;
    }

    // ── 1. A slow server, room everywhere ─────────────────────────────────────

    private static void SlowServerNoFalseFull() => Clocked(() =>
    {
        const uint G1 = 0x80263101, G2 = 0x80263102, G3 = 0x80263103, G4 = 0x80263104;
        World(sidePack: true, G1, G2, G3, G4);
        var sim = new SlowAce();
        var bot = Open(sim, sidePack: true, G1, G2, G3, G4);

        Run(bot, () => bot.Completed, 60_000);

        foreach (uint g in new[] { G1, G2, G3, G4 })
        {
            Check.Eq(bot.MovesOf(g), 1, $"0x{g:X8} is sent once: its answer (~1.8 s, or behind the last Return) is waited for");
            Check.True(sim.Landed.Any(l => l.Id == g), $"0x{g:X8} lands");
        }
        Check.Eq(sim.LocalRefused, 0, "no move sent while another was unanswered (the client would drop it)");
        Check.Eq(sim.TooBusy, 0, "no 'too busy' from the server");
        Check.False(Logged("took none of"), "no pack judged full");
        Check.False(Logged("pickup failed"), "nothing given up on");
        Check.False(Logged("retrying use"), "no retries at all");
        Check.False(bot.Refusals.IsRefused(unchecked((int)Player), _now), "the main pack is not marked");
        Check.True(bot.Completed, "the corpse is finished");
    });

    // ── 2. The main pack is full (the client counts room) ─────────────────────

    private static void FullMainPackRefusals() => Clocked(() =>
    {
        const uint Map = 0x80263111, G2 = 0x80263112;
        World(sidePack: true, Map, G2);
        var sim = new SlowAce();
        sim.Room[Player] = 0;    // the server's main pack is full; the client's count says room
        var bot = Open(sim, sidePack: true, Map, G2);

        Run(bot, () => bot.Completed, 60_000);

        // The real client takes nothing from a corpse straight into a side pack ("You must first pick
        // up the X", nothing sent, 2026-11-12), so the main pack is the only place to try.
        var mapMoves = FakeHost.ExternalMoves.Where(m => m.Id == Map).ToList();
        Check.Eq(mapMoves.Count(m => m.Target == Player), 3, "three tries into the main pack (each refused after the pickup ran), no free resends");
        Check.False(Logged("as too busy"), "a refusal after the pickup is not taken for 'too busy'");
        Check.True(Logged("the main pack took none of 3 tries") && Logged("the server refused 3 after the pickup ran") && Logged("treating it as full"),
            "the main pack is judged full on the server's refusals");
        Check.True(Logged("pickup failed for 0x80263111"), "then the map is given up: there is nowhere else to put it");
        Check.True(Logged("the only place loot can go") && Logged("no longer treated as full (unless another item is refused there too)"),
            "one item's refusals alone could be the item's, not the pack's: its mark goes with it");
        Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == G2 && m.Target == Player), 3, "the next item tries the main pack too, and is refused three times");
        Check.True(bot.Refusals.IsConfirmed(unchecked((int)Player), _now), "a second item refused there: the main pack stays marked (it is the pack)");
        Check.True(FakeHost.ExternalMoves.All(m => m.Target != SidePack), "no move ever goes to the side pack");
        Check.False(sim.Landed.Any(), "nothing lands: the server's main pack is full");
        Check.Eq(sim.LocalRefused, 0, "no move sent while another was unanswered");
        Check.True(bot.Completed, "the corpse completes");
    });

    // ── 3. Moves the server never answers ─────────────────────────────────────

    private static void UnansweredMovesDontPoison() => Clocked(() =>
    {
        const uint Lost = 0x80263121, Next = 0x80263122;
        World(sidePack: true, Lost, Next);
        var sim = new SlowAce();
        sim.NeverAnswer.Add(Lost);   // the server never answers the lost item's moves
        var bot = Open(sim, sidePack: true, Lost, Next);
        var sends = Run(bot, () => bot.Completed, 90_000).Where(s => s.Id == Lost).ToList();

        var lostMoves = FakeHost.ExternalMoves.Where(m => m.Id == Lost).ToList();
        Check.Eq(lostMoves.Count, 3, "three tries into the main pack, and no round into the side pack (the client refuses that from a corpse)");
        Check.True(lostMoves.All(m => m.Target == Player), "all of them into the main pack");
        var gaps = sends.Zip(sends.Skip(1), (a, b) => b.At - a.At).ToList();
        Check.True(gaps.Count > 0 && gaps.All(g => g >= RynthAiPlugin.PickupAnswerWaitMinMs - TickMs),
            $"each retry only after the answer wait ({string.Join(", ", gaps)} ms)");
        Check.False(Logged("trying another pack"), "no other pack to try");
        Check.False(Logged("treating it as full"), "no pack is judged full on unanswered tries");
        Check.True(Logged("pickup failed for 0x80263121"), "the item is given up after its three tries");
        Check.False(bot.Refusals.IsRefused(unchecked((int)Player), _now), "the main pack's mark ended with the item");
        Check.False(bot.Refusals.IsRefused(unchecked((int)SidePack), _now), "so did the side pack's");
        Check.True(FakeHost.ExternalMoves.Where(m => m.Id == Next).All(m => m.Target == Player), "the next item goes into the main pack again");
        Check.True(sim.Landed.Any(l => l.Id == Next && l.Pack == Player), "and lands there");
        Check.False(Logged("pickup failed for 0x80263122"), "the next item is not given up on");
        Check.False(Logged("no pack has a free slot"), "looting does not stop for want of a pack");
    });

    // ── 3. A full main pack (2026-11-12, 2026-11-28, 2026-11-30) ──────────────
    // 2026-11-12 (R-20261112-110130-5d71, DreamWeave): with the main pack full the looter aimed each
    // pickup at a side pack through the client's own move; the client refused every one ("You must first
    // pick up the Silver Pea", nothing sent), and each item waited out 3 + 3 tries and was left. Then
    // loot went only to the main pack, so with it full everything was left (11-28: "it should continue
    // looting and fill the side packs"); a room move (one main-pack item to a side pack, then the pickup)
    // followed, and on 2026-11-30 it still lost every stacking 'Obsidian Heartstone' and, on quick
    // pickups, a second keep on a corpse. A room move was never the way: loot should go into the side
    // packs. Now a side pack gets the raw 0x19 packet, which skips the client's
    // check, and the server takes it as any pickup into that pack. No room moves.

    private static List<uint> FullMainPack(uint junkBase)
    {
        var ids = new List<uint>();
        for (uint i = 0; i < 102; i++)
        {
            uint j = junkBase + i;
            FakeHost.Names[j] = $"Junk {i}";
            FakeHost.ItemTypes[j] = 0x80;
            FakeHost.Containers[j] = Player;
            ids.Add(j);
        }
        return ids;
    }

    // 3a. An engine without the raw packet (plugin API before v80): with the main pack full nothing can
    // take the loot, so it is left at once (a pea with a stack to join too), one chat line says so.
    private static void FullMainPackPeaJoinsGemLeft() => Clocked(() =>
    {
        const uint Gem = 0x80263171, Pea = 0x80263172, PeaStack = 0x80263173, JunkBase = 0x80264000;
        World(sidePack: true, Gem, Pea);
        FakeHost.Names[Pea] = "Silver Pea";
        FakeHost.Ints[(Pea, 11)] = 100;          // MaxStackSize
        FakeHost.Ints[(Pea, 12)] = 1;            // StackCount
        FakeHost.Names[PeaStack] = "Silver Pea"; // the stack you carry, in the side pack
        FakeHost.ItemTypes[PeaStack] = ItemTypeGem;
        FakeHost.Ints[(PeaStack, 11)] = 100;
        FakeHost.Ints[(PeaStack, 12)] = 40;
        FakeHost.Containers[PeaStack] = SidePack;
        var ids = new List<uint> { Gem, Pea, PeaStack };
        ids.AddRange(FullMainPack(JunkBase));
        var sim = new SlowAce { ClientChecks = true };
        var bot = Open(sim, sidePack: true, ids.ToArray());

        long started = _now;
        Run(bot, () => bot.Completed, 60_000);

        Check.Eq(FakeHost.ExternalMoves.Count, 0, "nothing is sent: the client would drop it into the side pack or the full main pack");
        Check.True(Logged("leaving 'Gem 113' 0x80263171") && Logged("no raw move"), "the gem is left, and the log says why");
        Check.True(Logged("leaving 'Silver Pea' 0x80263172"), "the pea is left at once too");
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("Main pack full")), 1, "one chat line says the main pack is full and loot is left");
        Check.False(Logged("pickup failed"), "nothing is waited out and given up");
        Check.False(Logged("no pack has a free slot"), "and looting doesn't stop: the side pack has room");
        Check.True(bot.Completed, "the corpse completes");
        Check.True(_now - started < 10_000, $"quickly ({_now - started} ms), not after 3 + 3 tries per item");
    });

    // 3b. The raw packet: with the main pack full every gem goes straight into the side pack.
    private static void FullMainPackLootsIntoSidePack() => Clocked(() =>
    {
        const uint G1 = 0x80263181, G2 = 0x80263182, G3 = 0x80263183, JunkBase = 0x80264100;
        World(sidePack: true, G1, G2, G3);
        FakeHost.PutCalls = true;
        var ids = new List<uint> { G1, G2, G3 };
        ids.AddRange(FullMainPack(JunkBase));
        var sim = new SlowAce { ClientChecks = true };
        sim.Room[Player] = 0;                    // the server's main pack is full too
        var bot = Open(sim, sidePack: true, ids.ToArray());
        bot.Set("_inventoryManager", new RynthCore.Plugin.RynthAi.Loot.InventoryManager(bot.Host, bot.S, bot.Cache));

        long started = _now;
        Run(bot, () => bot.Completed, 60_000);

        foreach (uint g in new[] { G1, G2, G3 })
            Check.True(sim.Landed.Any(l => l.Id == g && l.Pack == SidePack), $"0x{g:X8} is looted into the side pack");
        Check.Eq(FakeHost.Puts.Count, 3, "one raw pickup per gem");
        Check.True(FakeHost.Puts.All(p => p.Container == SidePack), "each aimed at the side pack");
        Check.Eq(FakeHost.ExternalMoves.Count, 0, "nothing goes through the client's own move (it would drop them)");
        Check.Eq(FakeHost.Moves.Count, 0, "no room moves: nothing in the main pack is touched");
        Check.Eq(sim.SidePackDropped + sim.MainPackDropped, 0, "the client drops nothing");
        Check.Eq(sim.RoomRefusals, 0, "and the server refuses none for room");
        Check.False(Logged("leaving 'Gem"), "nothing is left on the corpse");
        Check.Eq(FakeHost.Chat.Count(c => c.Contains("Main pack full")), 0, "no main-pack-full chat line");
        Check.True(Logged("into pack 0x80263001"), "the log names the side pack");
        Check.False(Logged("pickup failed"), "nothing is waited out and given up");
        Check.True(bot.Completed, "the corpse completes");
        Check.True(_now - started < 20_000, $"in good time ({_now - started} ms)");
    });

    // 3c. DreamWeave, 2026-11-30 03:27 to 05:02: every 'Obsidian Heartstone' (a stacking custom weenie)
    // was left once the main pack was full: a Heartstone stack with room was carried, so the pickup went
    // to the full main pack ("a stack joins anywhere", 3d76e08d, never seen in a client) and the client
    // dropped each one, 3 unanswered tries of 4 s, then left. One corpse was opened 13 times in 90 s.
    private static void FullMainPackStackGoesToSidePack() => Clocked(() =>
    {
        const uint Stone = 0x80263191, StoneStack = 0x80263192, JunkBase = 0x80264200;
        World(sidePack: true, Stone);
        FakeHost.PutCalls = true;
        FakeHost.Names[Stone] = "Obsidian Heartstone";
        FakeHost.Ints[(Stone, 11)] = 100;          // MaxStackSize
        FakeHost.Ints[(Stone, 12)] = 1;            // StackCount
        FakeHost.Names[StoneStack] = "Obsidian Heartstone";   // the stack you carry, in the side pack
        FakeHost.ItemTypes[StoneStack] = ItemTypeGem;
        FakeHost.Ints[(StoneStack, 11)] = 100;
        FakeHost.Ints[(StoneStack, 12)] = 40;
        FakeHost.Containers[StoneStack] = SidePack;
        var ids = new List<uint> { Stone, StoneStack };
        ids.AddRange(FullMainPack(JunkBase));
        var sim = new SlowAce { ClientChecks = true };
        sim.Room[Player] = 0;
        var bot = Open(sim, sidePack: true, ids.ToArray());

        long started = _now;
        Run(bot, () => bot.Completed, 60_000);

        Check.Eq(FakeHost.ExternalMoves.Count, 0, "no pickup is aimed at the full main pack (the client would drop it)");
        Check.True(FakeHost.Puts.Any(p => p.Id == Stone && p.Container == SidePack), "the Heartstone goes to the side pack by the raw packet");
        Check.True(sim.Landed.Any(l => l.Id == Stone && l.Pack == SidePack), "and is looted");
        Check.Eq(sim.SidePackDropped + sim.MainPackDropped, 0, "the client drops nothing");
        Check.False(Logged("pickup failed"), "nothing is waited out and given up");
        Check.False(Logged("leaving 'Obsidian Heartstone'"), "nothing is left");
        Check.True(bot.Completed, "the corpse completes");
        Check.True(_now - started < 10_000, $"quickly ({_now - started} ms), not after 3 tries of 4 s");
    });

    // 3d. DreamWeave, 2026-11-30 03:22:01: right after a quick pickup (jump-loot, 203 ms, no bend-down)
    // the next item's check read an inventory list from before that pickup landed (reused for up to 1 s)
    // and saw a free main-pack slot that was gone. Here the main pack has one slot: the first gem takes
    // it, and with no timed re-walk of the inventory the next two must still see it full and go to the
    // side pack (a landed pickup marks the list stale, WorldObjectCache.ExpireDirectInventory).
    private static void FullMainPackQuickPickupsSeeTheLastLanding() => Clocked(() =>
    {
        const uint G1 = 0x802631A1, G2 = 0x802631A2, G3 = 0x802631A3, JunkBase = 0x80264300;
        World(sidePack: true, G1, G2, G3);
        FakeHost.PutCalls = true;
        FakeHost.ContentsCalls = true;           // the client's container walk, as live (the list is reused between walks)
        var ids = new List<uint> { G1, G2, G3 };
        ids.AddRange(FullMainPack(JunkBase));
        FakeHost.Containers.Remove(JunkBase + 101);   // one free main-pack slot
        ids.Remove(JunkBase + 101);
        var oldClock = RynthClock.TestNow;
        var t0 = new DateTime(2026, 11, 30, 3, 22, 0);
        RynthClock.TestNow = () => t0.AddMilliseconds(_now);
        try
        {
            var sim = new SlowAce { ClientChecks = true };
            var bot = Open(sim, sidePack: true, ids.ToArray());
            var frozen = t0.AddMilliseconds(_now);
            bot.Cache.WalkClock = () => frozen;

            Run(bot, () => bot.Completed, 60_000);

            Check.True(sim.Landed.Any(l => l.Id == G1 && l.Pack == Player), "the first gem takes the main pack's last slot");
            Check.True(sim.Landed.Any(l => l.Id == G2 && l.Pack == SidePack), "the second sees the main pack full and goes to the side pack");
            Check.True(sim.Landed.Any(l => l.Id == G3 && l.Pack == SidePack), "so does the third");
            Check.Eq(sim.MainPackDropped, 0, "no pickup is aimed at the full main pack");
            Check.False(Logged("leaving 'Gem"), "nothing is left on the corpse");
            Check.False(Logged("pickup failed"), "nothing is waited out and given up");
            Check.True(bot.Completed, "the corpse completes");
        }
        finally { RynthClock.TestNow = oldClock; }
    });

    // ── 4. A late landing ─────────────────────────────────────────────────────

    private static void LateLandingUnmarks() => Clocked(() =>
    {
        // One item: with no side-pack round (the client takes nothing from a corpse straight into one)
        // it is given up at its third unanswered try, before the late answer; a second item would be
        // the server's next pickup then and the late one would be refused as too busy.
        const uint Slow = 0x80263131;
        World(sidePack: true, Slow);
        var sim = new SlowAce();
        sim.Lag[Slow] = 12_500;   // a lag spike: the server takes up the first move 12.5 s late
        var bot = Open(sim, sidePack: true, Slow);

        Run(bot, () => bot.Completed && sim.Landed.Any(l => l.Id == Slow), 90_000);
        Run(bot, () => Logged("after it was given up"), 3_000);

        Check.True(sim.Landed.Any(l => l.Id == Slow && l.Pack == Player), "the first move lands in the main pack, late");
        Check.True(Logged("pickup failed for 0x80263131"), "after three unanswered tries the item was given up (no side-pack round)");
        Check.True(Logged("0x80263131 landed in the main pack") && Logged("after it was given up"), "the late landing is seen and logged");
        Check.False(bot.Refusals.IsRefused(unchecked((int)Player), _now), "the main pack is not marked");
        Check.False(Logged("no pack has a free slot"), "looting does not stop");
        Check.Eq((long)bot.Call("PickupAnswerWaitMs")!, RynthAiPlugin.PickupAnswerWaitMinMs,
            "the lag spike's late answer (to an earlier, timed-out send) does not stretch the answer wait");
    });

    // ── 5. Busy or room ───────────────────────────────────────────────────────

    private static void RefusalTiming() => Clocked(() =>
    {
        const uint G1 = 0x80263141;
        World(sidePack: false, G1);
        var bot = Open(new SlowAce(), sidePack: false, G1);
        bot.Sim = null;   // the answers are given by hand here
        bot.TickUntil(() => bot.MovesOf(G1) > 0, 2000);
        Check.Eq(bot.MovesOf(G1), 1, "the move is sent");

        // Refused on arrival (ACE: YoureTooBusy, then InventoryServerSaveFailed with no code; the
        // engine keeps the last one, error 0x0): a free resend once still.
        bot.Tick();
        FakeHost.WeenieError(0x1D);
        FakeHost.WeenieError(0, 0x00A0, G1);
        bot.TickUntil(() => bot.MovesOf(G1) > 1, 1000);
        Check.Eq(bot.MovesOf(G1), 2, "resent at once");
        Check.True(Logged("the server refused 0x80263141 as too busy"), "logged as too busy");
        Check.Eq(bot.Get<int>("_currentLootItemMoveAttempts"), 1, "not one of the 3 tries");

        // Refused after its pickup ran (no room; the same error 0x0): one of the tries.
        FakeHost.CastBusy = 1;
        bot.TickUntil(() => false, 1800);
        FakeHost.WeenieError(0, 0x00A0, G1);
        bot.Tick();
        FakeHost.CastBusy = 0;
        bot.TickUntil(() => bot.MovesOf(G1) > 2, 3000);
        Check.Eq(bot.MovesOf(G1), 3, "sent again after the retry window");
        Check.Eq(bot.Get<int>("_currentLootItemMoveAttempts"), 2, "counted as a try");
        Check.True(Logged("retrying use for 0x80263141 attempt 2 (last: refused"), "logged as refused after its pickup ran");
        Check.Eq(bot.Get<int>("_currentLootItemDestRefusals"), 1, "and it counts against the main pack (the busy one does not)");
    });

    // R-20261212-181747-29b0: a ghost item in a regenerated chest was answered "Source item not found!"
    // (a transient string) and an InventoryServerSaveFailed with no code, 50-160 ms after each send, and
    // was sent 6 times a cycle. ACE's real busy answer has a 0x1D beside it.
    private static void GhostRefusedTwiceIsGone() => Clocked(() =>
    {
        const uint G1 = 0x80263151;
        World(sidePack: false, G1);
        var bot = Open(new SlowAce(), sidePack: false, G1);
        bot.Sim = null;
        bot.TickUntil(() => bot.MovesOf(G1) > 0, 2000);
        Check.Eq(bot.MovesOf(G1), 1, "the move is sent");

        bot.Tick();
        FakeHost.WeenieError(0, 0x00A0, G1);   // save-failed, no code, no 0x1D
        bot.TickUntil(() => bot.MovesOf(G1) > 1, 1000);
        Check.Eq(bot.MovesOf(G1), 2, "the first one is still given one free resend");

        bot.Tick();
        FakeHost.WeenieError(0, 0x00A0, G1);   // the same again, at once
        bot.TickUntil(() => false, 4000);
        Check.Eq(bot.MovesOf(G1), 2, "no third send: the server refuses the item");
        Check.True(Logged("0x80263151") && Logged("times at once, with no error code"), "the give-up is logged with the reason");
        Check.True(bot.Get<HashSet<int>>("_corpseGoneIds").Contains(unchecked((int)G1)), "the item is marked gone, for the chest looter's tally");
        Check.True(bot.Completed, "the corpse goes on to finish without it");
        Check.Eq(bot.Get<int>("_currentLootItemDestRefusals"), 0, "no pack is blamed");
    });

    private static void RealBusyKeepsFreeResends() => Clocked(() =>
    {
        const uint G1 = 0x80263152;
        World(sidePack: false, G1);
        var bot = Open(new SlowAce(), sidePack: false, G1);
        bot.Sim = null;
        bot.TickUntil(() => bot.MovesOf(G1) > 0, 2000);
        for (int n = 2; n <= 3; n++)
        {
            bot.Tick();
            FakeHost.WeenieError(0x1D);
            FakeHost.WeenieError(0, 0x00A0, G1);
            bot.TickUntil(() => bot.MovesOf(G1) >= n, 1000);
            Check.Eq(bot.MovesOf(G1), n, $"busy refusal {n - 1}: resent free");
        }
        Check.False(Logged("times at once, with no error code"), "a busy refusal is never taken for a refused item");
        Check.Eq(bot.Get<int>("_currentLootItemMoveAttempts"), 1, "none of those resends cost one of the 3 tries");
    });

    // ── 6. The wait itself ────────────────────────────────────────────────────

    private static void AnswerWaitAdapts() => Clocked(() =>
    {
        World(sidePack: false);
        var bot = new Bot(FakeHost.Create(Player));
        long Wait() => (long)bot.Call("PickupAnswerWaitMs")!;
        Check.Eq(Wait(), RynthAiPlugin.PickupAnswerWaitMinMs, "4 s with nothing measured");
        foreach (long ms in new long[] { 1500, 1657, 2735 }) bot.Call("NotePickupAnswerLatency", ms);
        Check.Eq(Wait(), 2735 + RynthAiPlugin.PickupAnswerWaitMarginMs, "the slowest answer (2.7 s, Conquest's queued pickups) plus 1.5 s");
        bot.Call("NotePickupAnswerLatency", 20_000L);
        Check.Eq(Wait(), RynthAiPlugin.PickupAnswerWaitMaxMs, "at most 8 s");
        for (int i = 0; i < 8; i++) bot.Call("NotePickupAnswerLatency", 800L);
        Check.Eq(Wait(), RynthAiPlugin.PickupAnswerWaitMinMs, "the last 8 answers only, never under 4 s");
    });

    private static void PackRefusalMarks()
    {
        var r = new RynthCore.Plugin.RynthAi.Loot.PackRefusals();
        r.Refuse(1, 0, confirmed: true);
        r.Refuse(2, 0, confirmed: false);
        Check.True(r.IsRefused(1, 10) && r.IsConfirmed(1, 10), "a confirmed mark");
        Check.True(r.IsRefused(2, 10) && !r.IsConfirmed(2, 10), "an unconfirmed mark is left out too");
        r.Refuse(1, 5, confirmed: false);
        Check.True(r.IsConfirmed(1, 10), "a confirmed mark is not weakened by an unconfirmed one");
        r.ClearUnconfirmed();
        Check.True(r.IsRefused(1, 10), "the confirmed mark stays");
        Check.False(r.IsRefused(2, 10), "the unconfirmed one goes with its item");
        r.Accepted(1);
        Check.False(r.IsRefused(1, 10), "an item landing there ends a confirmed mark");
    }

    // ── 7. Items the server won't hand over yet (#rynth-issues "Stopped looting") ────────────
    // "I've experienced this when it's reached its loot attempt limit on some obscure item with
    // pickup timers. It looks like from then on out it just selects another item in the
    // container, but doesn't pick it up. Example: CQ Treasure Maps." ACE (Player.VerifyQuest,
    // QuestManager.HandleSolveError) refuses such an item after the pickup motion with
    // InventoryServerSaveFailed naming object 0: RynthAi saw no answer, and the client's one
    // pending request stayed full, so the retries and the next item's move never left the client.
    // An answer naming the item was taken for a full pack, and a pack after another was left out.

    private const uint QuestMap = 0x80263151;   // the lowest id on its corpse: tried first

    /// <summary>The map among normal gems (the profile keeps every gem; a treasure map is one).</summary>
    private static void NameMap(uint map) => FakeHost.Names[map] = "Treasure Map";

    private static void QuestTimerMapFirst() => Clocked(() =>
    {
        const uint G2 = 0x80263152;
        World(sidePack: true, QuestMap, G2);
        NameMap(QuestMap);
        var sim = new SlowAce();
        sim.QuestTimer.Add(QuestMap);
        var bot = Open(sim, sidePack: true, QuestMap, G2);

        Run(bot, () => bot.Completed, 60_000);

        Check.True(FakeHost.ExternalMoves.Count > 0 && FakeHost.ExternalMoves[0].Id == QuestMap, "the map is tried first");
        Check.Eq(bot.MovesOf(QuestMap), 1, "the map is sent once: a retry would be refused the same way for its timer");
        Check.Eq(sim.QuestRefusals, 1, "the server refused it once");
        Check.True(Logged("the server won't hand over 0x80263151") && Logged("pickup timer"), "logged as refused for the item (its pickup timer)");
        Check.True(FakeHost.Chat.Any(c => c.Contains("Can't loot Treasure Map")), "the player is told");
        Check.True(FakeHost.ChatCommands.Contains("/rc unlockactions"), "the client's pending request (the answer named no object) is emptied");
        Check.Eq(bot.MovesOf(G2), 1, "the next item is sent once");
        Check.True(sim.Landed.Any(l => l.Id == G2 && l.Pack == Player), "and lands in the main pack");
        Check.Eq(sim.LocalRefused, 0, "no move dropped by the client's one-request slot");
        Check.False(Logged("took none of"), "no pack judged full");
        Check.False(bot.Refusals.IsRefused(unchecked((int)Player), _now) || bot.Refusals.IsRefused(unchecked((int)SidePack), _now), "no pack marked");
        Check.False(Logged("no pack has a free slot"), "looting does not stop for want of a pack");
        Check.True(bot.Completed, "the corpse completes");
    });

    private static void QuestTimerMapLast() => Clocked(() =>
    {
        const uint G1 = 0x80263141, G2 = 0x80263142, Map = 0x80263159;
        World(sidePack: true, G1, G2, Map);
        NameMap(Map);
        var sim = new SlowAce();
        sim.QuestTimer.Add(Map);
        var bot = Open(sim, sidePack: true, G1, G2, Map);

        Run(bot, () => bot.Completed, 60_000);

        Check.True(FakeHost.ExternalMoves.Count > 0 && FakeHost.ExternalMoves[^1].Id == Map, "the map is tried last");
        Check.True(sim.Landed.Any(l => l.Id == G1) && sim.Landed.Any(l => l.Id == G2), "the items before it land");
        Check.Eq(bot.MovesOf(Map), 1, "the map is sent once");
        Check.True(Logged("the server won't hand over 0x80263159"), "and left for its pickup timer");
        Check.False(Logged("pickup failed"), "no item runs out of tries");
        Check.False(bot.Refusals.IsRefused(unchecked((int)Player), _now), "the main pack is not marked");
        Check.True(bot.Completed, "the corpse completes");
    });

    private static void QuestTimerMapsCorpseAfterCorpse() => Clocked(() =>
    {
        // One corpse after another, each with a map (first) and a gem; no side pack, so a wrong
        // mark on the main pack would stop all looting.
        World(sidePack: false);
        var sim = new SlowAce();
        static (uint Corpse, uint Map, uint Gem) Ids(int n) { uint c = 0x80263200u + (uint)n * 0x10; return (c, c + 1, c + 2); }
        for (int n = 0; n < 3; n++)
        {
            var (corpse, map, gem) = Ids(n);
            FakeHost.Names[corpse] = "Corpse of Brier Wasp";
            FakeHost.ItemTypes[corpse] = ItemTypeContainer;
            FakeHost.Strings[(corpse, LongDescKey)] = $"Killed by {Me}.";
            FakeHost.NotAttackable.Add(corpse);
            FakeHost.Positions[corpse] = (Me0.Cell, Me0.X + 1.0f, Me0.Y, Me0.Z);
            foreach (uint item in new[] { map, gem })
            {
                FakeHost.Names[item] = item == map ? "Treasure Map" : $"Gem {item & 0xFF}";
                FakeHost.ItemTypes[item] = ItemTypeGem;
                FakeHost.Containers[item] = corpse;
                FakeHost.Appraised.Add(item);
            }
            sim.QuestTimer.Add(map);
        }
        var bot = new Bot(FakeHost.Create(Player)) { Sim = sim };
        for (int n = 0; n < 3; n++)
        {
            var (corpse, map, gem) = Ids(n);
            foreach (uint id in new[] { corpse, map, gem }) bot.Cache.OnCreateObject(id);
            for (int i = 0; i < 50; i++) bot.Cache.Tick();
            bot.TickUntil(() => FakeHost.Uses.Contains(corpse), 10_000);
            Check.True(FakeHost.Uses.Contains(corpse), $"corpse {n + 1} is opened");
            FakeHost.UseDone(0);
            FakeHost.GroundContainer = corpse;
            bot.P.OnViewObjectContents(corpse);
            bool Done() => bot.Get<Dictionary<int, long>>("_completedCorpses").ContainsKey(unchecked((int)corpse));
            bot.TickUntil(Done, 60_000);

            Check.True(Done(), $"corpse {n + 1} completes");
            Check.Eq(bot.MovesOf(map), 1, $"corpse {n + 1}: the map is sent once");
            Check.True(sim.Landed.Any(l => l.Id == gem && l.Pack == Player), $"corpse {n + 1}: the gem lands in the main pack");
            Check.False(bot.Refusals.IsRefused(unchecked((int)Player), _now), $"corpse {n + 1}: the main pack is not marked");
            FakeHost.GroundContainer = 0;
            bot.P.OnStopViewingObjectContents(corpse);   // the server closes it
        }
        Check.Eq(sim.LocalRefused, 0, "no move dropped by the client's one-request slot");
        Check.False(Logged("no pack has a free slot"), "looting never stops for want of a pack");
        Check.False(Logged("took none of"), "no pack judged full");
    });

    private static void NeedsQuestNamedItem() => Clocked(() =>
    {
        const uint G2 = 0x80263152;
        World(sidePack: true, QuestMap, G2);
        NameMap(QuestMap);
        var sim = new SlowAce();
        sim.NeedsQuest.Add(QuestMap);
        var bot = Open(sim, sidePack: true, QuestMap, G2);

        Run(bot, () => bot.Completed, 60_000);

        Check.Eq(bot.MovesOf(QuestMap), 1, "sent once");
        Check.True(Logged("needs a quest flag"), "left: it needs a quest flag");
        Check.False(FakeHost.ChatCommands.Contains("/rc unlockactions"), "the answer named the item: the client empties its own request");
        Check.False(bot.Refusals.IsRefused(unchecked((int)Player), _now), "the main pack is not marked (it was taken for the pack's answer before)");
        Check.True(sim.Landed.Any(l => l.Id == G2 && l.Pack == Player), "the next item lands in the main pack");
        Check.True(bot.Completed, "the corpse completes");
    });

    private static void RefusedInEveryPackWithdrawn() => Clocked(() =>
    {
        const uint G2 = 0x80263152;
        World(sidePack: true, QuestMap, G2);
        NameMap(QuestMap);
        var sim = new SlowAce();
        sim.RefusedForItem.Add(QuestMap);   // refused like a full pack, whichever pack
        var bot = Open(sim, sidePack: true, QuestMap, G2);

        Run(bot, () => bot.Completed, 90_000);

        var mapMoves = FakeHost.ExternalMoves.Where(m => m.Id == QuestMap).ToList();
        Check.Eq(mapMoves.Count(m => m.Target == Player), 3, "three tries into the main pack");
        Check.Eq(mapMoves.Count(m => m.Target == SidePack), 0, "none into the side pack (the client refuses that from a corpse)");
        Check.True(Logged("pickup failed for 0x80263151"), "then the map is given up");
        Check.True(Logged("the only place loot can go") && Logged("the main pack is no longer treated as full"),
            "the main pack is the only place it could go, and its mark goes with the map");
        Check.False(bot.Refusals.IsRefused(unchecked((int)Player), _now) || bot.Refusals.IsRefused(unchecked((int)SidePack), _now), "no pack marked");
        Check.True(FakeHost.ExternalMoves.Any(m => m.Id == G2) && FakeHost.ExternalMoves.Where(m => m.Id == G2).All(m => m.Target == Player), "the next item goes into the main pack");
        Check.True(sim.Landed.Any(l => l.Id == G2 && l.Pack == Player), "and lands");
        Check.False(Logged("no pack has a free slot"), "looting does not stop for want of a pack");
        Check.True(bot.Completed, "the corpse completes");
    });

    private static void CodedRefusalNotThePack() => Clocked(() =>
    {
        const uint G1 = 0x80263161;
        World(sidePack: false, G1);
        var bot = Open(new SlowAce(), sidePack: false, G1);
        bot.Sim = null;   // the answers are given by hand here
        bot.TickUntil(() => bot.MovesOf(G1) > 0, 2000);
        Check.Eq(bot.MovesOf(G1), 1, "the move is sent");
        FakeHost.CastBusy = 1;
        bot.TickUntil(() => false, 1800);
        FakeHost.WeenieError(0x0036, 0x00A0, G1);   // refused after the pickup ran, with a code (ActionCancelled)
        bot.Tick();
        FakeHost.CastBusy = 0;
        bot.TickUntil(() => bot.MovesOf(G1) > 1, 3000);
        Check.Eq(bot.MovesOf(G1), 2, "sent again");
        Check.Eq(bot.Get<int>("_currentLootItemMoveAttempts"), 2, "counted as a try");
        Check.Eq(bot.Get<int>("_currentLootItemDestRefusals"), 0, "but not against the main pack");
        Check.True(Logged("for the item (error 0x36), not the pack"), "logged as the item's refusal");
    });

    private static void PackRefusalWithdraw()
    {
        var r = new RynthCore.Plugin.RynthAi.Loot.PackRefusals();
        r.Refuse(1, 0, confirmed: true, itemId: 100);
        r.Refuse(2, 0, confirmed: true, itemId: 100);
        r.Refuse(3, 0, confirmed: true, itemId: 200);
        r.Refuse(3, 0, confirmed: true, itemId: 100);   // pack 3: refused for two items
        var back = r.Withdraw(100, 10);
        Check.True(back.Contains(1) && back.Contains(2) && !back.Contains(3), $"item 100's own marks are withdrawn ({string.Join(",", back)})");
        Check.False(r.IsRefused(1, 10) || r.IsRefused(2, 10), "packs 1 and 2 are tried again");
        Check.True(r.IsConfirmed(3, 10), "pack 3, refused for another item as well, stays marked");
        r.Refuse(1, 20, confirmed: true, itemId: 300);   // another item refused in pack 1 after all: it is the pack
        Check.Eq(r.Withdraw(300, 30).Count, 0, "a pack two items were refused in is not withdrawn");
        Check.True(r.IsConfirmed(1, 30), "pack 1 stays marked");
        r.Refuse(4, 0);   // no item said: never withdrawn
        Check.Eq(r.Withdraw(0, 10).Count, 0, "nothing for item 0");
        Check.True(r.IsConfirmed(4, 10), "a mark with no item stays");
    }

    // ── 8. A fight comes in while a pickup is out (R-20261102-204309-206c) ─────────────────────
    // Conquest, RynthAi 2026.11.2.1, outdoors, Boost Loot Priority on: "sometimes it gets stuck on
    // picking up loot like it will open the corpse and highlight the item and then just sit
    // waiting". The corpse opened and the bow's move went out; it had no answer when monsters
    // came 4.4 s later and the arbiter gave Combat the tick. The open corpse's looter still ran
    // under Combat: the resend waited for 1 s of stillness the missile fight never gave, and once
    // the answer wait was over nothing stopped the corpse's clock. 19 s after the send the corpse
    // was abandoned mid-pickup (and marked completed: the bow was never picked up), with no line
    // about the item at all. A move sent during the fight is dropped by the client anyway (its
    // attacking flag).

    /// <summary>
    /// A fight of <paramref name="ms"/>: Combat has the tick. With <paramref name="shots"/> each
    /// shot animates 1.25 s (the cast gate and the client's attacking flag), then 150 ms of
    /// stillness; the client's busy count is up from each shot's start to its end. From 3.5 s to
    /// 6.5 s into the fight a lull (as at 15:39:25-28 in the report: no shot for 3 s, busy=1): the
    /// character stands still, the last shot's busy count still up. Returns the moves sent during it.
    /// </summary>
    private static List<(uint Id, long At)> Fight(Bot bot, SlowAce sim, long ms, bool shots = true)
    {
        bot.Activity = BotActivity.Combat;
        long start = _now, end = _now + ms;
        bool swinging = false, busy = false;
        var sends = new List<(uint, long)>();
        int seen = FakeHost.ExternalMoves.Count;
        while (_now < end)
        {
            long t = _now - start;
            bool lull = t >= 3500 && t < 6500;
            bool swing = shots && !lull && t % 1400 < 1250;
            bool wantBusy = swing || (shots && lull);
            if (swing != swinging)
            {
                swinging = swing;
                sim.Attacking = swing;
                FakeHost.CastBusy = swing ? 1 : 0;
            }
            if (wantBusy != busy)
            {
                busy = wantBusy;
                if (busy) bot.P.OnBusyCountIncremented(); else bot.P.OnBusyCountDecremented();
            }
            bot.Tick();
            while (seen < FakeHost.ExternalMoves.Count) sends.Add((FakeHost.ExternalMoves[seen++].Id, _now));
        }
        sim.Attacking = false;
        FakeHost.CastBusy = 0;
        if (busy) bot.P.OnBusyCountDecremented();
        bot.Activity = BotActivity.Looting;
        return sends;
    }

    private static bool Abandoned() => Logged("abandoning corpse");

    private static void FightAfterLostMove() => Clocked(() =>
    {
        const uint Bow = 0x80263171, G2 = 0x80263172;
        World(sidePack: false, Bow, G2);
        var sim = new SlowAce();
        sim.LoseFirst.Add(Bow);   // the first move gets no answer (it never reached the server)
        var bot = Open(sim, sidePack: false, Bow, G2);
        bot.Call("NotePickupAnswerLatency", 3360L);   // the report's answer wait: 4.86 s (its retries came 4860 ms apart)
        bot.Set("_corpseTargetSince", _now - 3300);   // the claim's age when the move went out (peace swap, walk, open)

        bot.TickUntil(() => bot.MovesOf(Bow) > 0, 2000);
        Check.Eq(bot.MovesOf(Bow), 1, "the move is sent");
        bot.TickUntil(() => false, 4400);   // standing at the corpse, no answer
        Check.Eq(bot.MovesOf(Bow), 1, "not resent within the answer wait");

        var during = Fight(bot, sim, 16_300);   // the report's fight: 15:39:21.583-37.928

        Check.Eq(during.Count, 0, "nothing is sent during the fight (the client would drop it)");
        Check.Eq(sim.AttackRefused, 0, "no move dropped for the attacking flag");
        Check.False(Abandoned(), "the corpse is not abandoned during the fight");
        Check.True(Logged("waits for the fight") && Logged("0x80263171 'Gem 113' sent"), "the held pickup is logged when the fight takes the tick");

        var after = Run(bot, () => bot.Completed, 30_000);

        Check.True(Logged("the fight is over"), "the end of the hold is logged");
        Check.True(after.Count > 0 && after[0].Id == Bow, "the bow is sent again first after the fight");
        Check.True(Logged("sending 0x80263171 again after the fight"), "the resend is logged as the fight's");
        Check.True(sim.Landed.Any(l => l.Id == Bow && l.Pack == Player), "the bow lands");
        Check.True(sim.Landed.Any(l => l.Id == G2 && l.Pack == Player), "the next item lands");
        Check.False(Abandoned(), "the corpse is never abandoned");
        Check.False(Logged("pickup failed"), "nothing given up");
        Check.False(Logged("took none of"), "no pack judged on the lost move");
        Check.True(bot.Completed, "the corpse completes");
    });

    private static void FightWhileMoveLands() => Clocked(() =>
    {
        const uint G1 = 0x80263181, G2 = 0x80263182;
        World(sidePack: false, G1, G2);
        var sim = new SlowAce();
        var bot = Open(sim, sidePack: false, G1, G2);

        bot.TickUntil(() => bot.MovesOf(G1) > 0, 2000);
        Check.Eq(bot.MovesOf(G1), 1, "the move is sent");
        bot.TickUntil(() => false, 300);   // a monster comes before the answer (the pickup takes ~1.8 s)

        var during = Fight(bot, sim, 14_000, shots: false);

        Check.True(sim.Landed.Any(l => l.Id == G1), "the item lands during the fight");
        Check.True(Logged("pickup confirmed for 0x80263181"), "and is confirmed then");
        Check.Eq(bot.MovesOf(G1), 1, "never resent");
        Check.Eq(during.Count, 0, "the next item is not sent while combat has the tick");
        Check.False(Abandoned(), "the corpse is not abandoned during the fight");

        Run(bot, () => bot.Completed, 30_000);

        Check.True(sim.Landed.Any(l => l.Id == G2), "the next item lands after the fight");
        Check.False(Abandoned(), "never abandoned");
        Check.True(bot.Completed, "the corpse completes");
    });

    private static void FightNeverAnswered() => Clocked(() =>
    {
        const uint Lost = 0x80263191, G2 = 0x80263192;
        World(sidePack: false, Lost, G2);
        var sim = new SlowAce();
        sim.NeverAnswer.Add(Lost);
        sim.ClientPendingTimeoutMs = 0;   // every move of it leaves the client (the engine's watchdog is not the subject here)
        var bot = Open(sim, sidePack: false, Lost, G2);

        bot.TickUntil(() => bot.MovesOf(Lost) > 0, 2000);
        bot.TickUntil(() => false, 2000);
        var during = Fight(bot, sim, 15_000);
        Check.Eq(during.Count, 0, "nothing sent during the fight");

        Run(bot, () => bot.Completed, 60_000);

        Check.Eq(bot.MovesOf(Lost), 4, "the first send, one resend for the fight, then the 2 tries left");
        Check.True(Logged("sending 0x80263191 again after the fight"), "the fight's resend is logged");
        Check.True(Logged("pickup failed for 0x80263191"), "then it is given up, with a line");
        Check.True(sim.Landed.Any(l => l.Id == G2), "the next item lands");
        Check.False(Abandoned(), "the corpse is not abandoned");
        Check.True(bot.Completed, "the corpse completes");
    });
}
