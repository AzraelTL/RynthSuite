using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// Heal Others (BuffManager.HealOthers.cs, 2026-12-14): Heal Other / Revitalize Other / Infuse Mana Other
// at fellowship members under the Recharge Helper lines, within Heal Others Range, with the switch on.
internal static class HealOthersTests
{
    private const uint Player = 0x50000B01;
    private const uint Bob = 0x50000C01;
    private const uint Ann = 0x50000C02;
    private const uint STypeLife = 33;
    private static readonly (uint Cell, float X, float Y, float Z) Me0 = (0xA9B40019u, 100f, 100f, 0f);

    public static void Register(Runner r)
    {
        r.Add("heal others: off by default; on, Heal Other goes at the member under Heal Others At", OffByDefaultThenHeals);
        r.Add("heal others: a member cast at waits for the server's next update before another cast", HeldUntilUpdate);
        r.Add("heal others: out of range or out of sight, dead, or ourselves: left alone", RangeSightDeadSelf);
        r.Add("heal others: health first, the lowest first; then stamina; infuse only while our mana can spare it", Order);
        r.Add("heal others: nothing castable backs off instead of holding the tick", NothingCastableBacksOff);
        r.Add("heal others: the switch, range and mana floor load from a profile; old profiles stay off", SettingsLoad);
        r.Add("heal others: the fellowship book follows full updates, member updates and departures", Book);
        r.Add("heal others: the buff heartbeat reaches it, after our own heal", Heartbeat);
        r.Add("heal others top off: off (0, or not above the line) decides exactly as before", TopOffOffUnchanged);
        r.Add("heal others top off: a member who dipped keeps being helped past the line until it reaches To", TopOffRuns);
        r.Add("heal others top off: only after a dip, dips first, and the run ends on no gain, a lapse, or a departure", TopOffEnds);
        r.Add("heal others top off: stamina and mana have their own To; settings load, default off", TopOffOtherVitalsAndSettings);
        r.Add("heal others, my other clients: off by default; on, a character in another client is healed with no fellowship", LocalClientHealed);
        r.Add("heal others, my other clients: fellowship members first; a client already in the fellowship is not listed twice", LocalAfterFellows);
        r.Add("heal others, my other clients: held after a cast until its numbers move, or 4 seconds; a client gone is dropped", LocalHeldAndGone);
        r.Add("heal others, my other clients: the shared store gives the other clients' fresh entries only", LocalStore);
    }

    private static (BuffManager B, LegacyUiSettings S, PlayerVitalsCache V) Rig(Action<LegacyUiSettings>? set = null)
    {
        FakeHost.Reset();
        FakeHost.WeaponCalls = true;
        FakeHost.CombatModeValue = CombatMode.Magic;
        foreach (var row in SpellTable.Rows) FakeHost.Spellbook.Add((uint)row.Id);
        FakeHost.Skills[(Player, STypeLife)] = (400, 2);
        FakeHost.Positions[Player] = Me0;
        var host = FakeHost.Create(Player);
        var s = new LegacyUiSettings { IsMacroRunning = true, HealAt = 0, TopOffHP = 0, EmergencyHealAt = 0, StaminaToHealthAt = 0,
                                       GetManaAt = 0, TopOffMana = 0, RestamAt = 0, TopOffStam = 0, UsePotions = false,
                                       HealOthersAt = 50, RestamOthersAt = 40, InfuseOthersAt = 30 };
        set?.Invoke(s);
        var skills = new CharacterSkills(host);
        skills.SetPlayerId(Player);
        var sm = new SpellManager(host, s);
        sm.InitializeNatively();
        sm.SetCharacterSkills(skills);
        var v = new PlayerVitalsCache { MaxHealth = 500, CurrentHealth = 500, MaxStamina = 500, CurrentStamina = 500, MaxMana = 500, CurrentMana = 500 };
        var b = new BuffManager(host, s, sm, v) { InCombatOverride = () => false };
        b.SetCharacterSkills(skills);
        b.SetWorldObjectCache(FakeHost.MakeCache(host, Player, Array.Empty<uint>()));
        return (b, s, v);
    }

    private static void Member(BuffManager b, uint id, string name, int hpPct, int stPct = 100, int mnPct = 100, float dx = 5f, bool visible = true)
    {
        if (visible) FakeHost.Positions[id] = (Me0.Cell, Me0.X + dx, Me0.Y, Me0.Z);
        b.Fellows.Update(id, name, 400, 400, 400, (uint)(hpPct * 4), (uint)(stPct * 4), (uint)(mnPct * 4), RynthClock.Now);
    }

    // The spell's name: the test spell table's families are not the game's numbers.
    private static string NameOf(int spellId) => SpellTableStub.GetById(spellId)?.Name ?? $"id {spellId}";
    private static bool Is(int spellId, string baseName, string lore) =>
        NameOf(spellId) is string n && (n.StartsWith(baseName + " ", StringComparison.Ordinal) || n == "Incantation of " + baseName || n == lore);

    private static LocalVital Client(uint id, string name, int hpPct, int stPct = 100, int mnPct = 100, float dx = 5f, bool visible = true)
    {
        if (visible) FakeHost.Positions[id] = (Me0.Cell, Me0.X + dx, Me0.Y, Me0.Z);
        return new LocalVital(id, name, 400, (uint)(hpPct * 4), 400, (uint)(stPct * 4), 400, (uint)(mnPct * 4));
    }

    private static DateTime _sim;
    private static void Clock(Action body)
    {
        _sim = DateTime.Now;
        RynthClock.TestNow = () => _sim;
        try { body(); } finally { RynthClock.TestNow = null; }
    }
    private static void Pass(double ms) => _sim = _sim.AddMilliseconds(ms);

    private static void LocalClientHealed() => Clock(() =>
    {
        Check.False(new LegacyUiSettings().HealLocalClients, "Also heal my other clients is off in a new profile");
        var r = Rig(s => s.HealOthersOn = true);
        r.B.SetLocalClients(new[] { Client(Bob, "Bob", 30) }, RynthClock.Now);
        Check.Eq(r.B.Locals.Count, 1, "the other client is known");
        Check.False(r.B.CheckOthersVitals(), "setting off: a client at 30% is left alone");
        Check.Eq(FakeHost.Casts.Count, 0, "setting off: no cast");
        r.S.HealLocalClients = true;
        Pass(1000);
        Check.True(r.B.WantsVitalRecharge, "setting on: the client at 30% takes the tick, with no fellowship at all");
        Check.True(r.B.CheckOthersVitals(), "and is cast at");
        Check.Eq(FakeHost.Casts.Count, 1, "one cast");
        Check.Eq(FakeHost.Casts[0].Target, Bob, "at the other client's character");
        Check.True(Is(FakeHost.Casts[0].SpellId, "Heal Other", "Adja's Gift"), "a Heal Other: " + NameOf(FakeHost.Casts[0].SpellId));

        var off = Rig(s => { s.HealOthersOn = false; s.HealLocalClients = true; });
        off.B.SetLocalClients(new[] { Client(Bob, "Bob", 30) }, RynthClock.Now);
        Check.False(off.B.CheckOthersVitals(), "Heal Others itself off: nothing, whatever the new setting says");

        var far = Rig(s => { s.HealOthersOn = true; s.HealLocalClients = true; });
        far.B.SetLocalClients(new[] { Client(Bob, "Bob", 30, dx: 200f), Client(Ann, "Ann", 30, visible: false) }, RynthClock.Now);
        Check.False(far.B.CheckOthersVitals(), "out of range, or not in sight: left alone, as a fellowship member is");
        far.B.SetLocalClients(new[] { Client(Player, "Me", 10) }, RynthClock.Now);
        Check.Eq(far.B.Locals.Count, 0, "our own entry is never a target");
    });

    private static void LocalAfterFellows() => Clock(() =>
    {
        var r = Rig(s => { s.HealOthersOn = true; s.HealLocalClients = true; });
        Member(r.B, Bob, "Bob", 45);                                   // fellowship member, under the line
        r.B.SetLocalClients(new[] { Client(Ann, "Ann", 20), Client(Bob, "Bob", 45) }, RynthClock.Now);
        Check.Eq(r.B.Locals.Count, 1, "Bob is in the fellowship: only Ann is a local-only client");
        Check.True(r.B.CheckOthersVitals(), "a cast");
        Check.Eq(FakeHost.Casts[0].Target, Bob, "the fellowship member goes first");
        Pass(3000);
        Check.True(r.B.CheckOthersVitals(), "then the other client (Bob is held after his cast)");
        Check.Eq(FakeHost.Casts.Count, 2, "two casts");
        Check.Eq(FakeHost.Casts[1].Target, Ann, "Ann, from the other client");
    });

    private static void LocalHeldAndGone() => Clock(() =>
    {
        var r = Rig(s => { s.HealOthersOn = true; s.HealLocalClients = true; });
        r.B.SetLocalClients(new[] { Client(Bob, "Bob", 30) }, RynthClock.Now);
        Check.True(r.B.CheckOthersVitals(), "first cast");
        for (int i = 0; i < 6; i++)                                     // 3 seconds of unchanged numbers
        {
            Pass(500);
            r.B.SetLocalClients(new[] { Client(Bob, "Bob", 30) }, RynthClock.Now);
            r.B.CheckOthersVitals();
        }
        Check.Eq(FakeHost.Casts.Count, 1, "same numbers for 3 s after the cast: held, no second cast on top of the first");
        Pass(500);
        r.B.SetLocalClients(new[] { Client(Bob, "Bob", 80) }, RynthClock.Now);
        Check.False(r.B.CheckOthersVitals(), "the heal landed (80%): nothing to do");
        Pass(4000);
        r.B.SetLocalClients(new[] { Client(Bob, "Bob", 25) }, RynthClock.Now);
        Check.True(r.B.CheckOthersVitals(), "the numbers moved and he is low again: cast");
        Check.Eq(FakeHost.Casts.Count, 2, "two casts");

        // A fizzle: the numbers never move. He is held, then looked at again 4 seconds after the cast.
        Pass(2000);
        r.B.SetLocalClients(new[] { Client(Bob, "Bob", 25) }, RynthClock.Now);
        r.B.CheckOthersVitals();
        Check.Eq(FakeHost.Casts.Count, 2, "2 s after a cast with no change: still held");
        Pass(2500);
        r.B.SetLocalClients(new[] { Client(Bob, "Bob", 25) }, RynthClock.Now);
        Check.True(r.B.CheckOthersVitals(), "4.5 s after a cast with no change: not stranded, cast again");
        Check.Eq(FakeHost.Casts.Count, 3, "three casts");

        r.B.SetLocalClients(Array.Empty<LocalVital>(), RynthClock.Now);
        Check.Eq(r.B.Locals.Count, 0, "the client closed or logged off: dropped");
    });

    private static void LocalStore()
    {
        var store = new MemoryVitalsStore();
        store.Publish(100, new LocalVital(Player, "Me", 500, 500, 500, 500, 500, 500), 10_000);
        store.Publish(200, new LocalVital(Bob, "Bob", 400, 120, 400, 400, 400, 400), 10_000);
        store.Publish(300, new LocalVital(Ann, "Ann", 400, 400, 400, 400, 400, 400), 5_000);
        var seen = store.ReadOthers(100, 10_500, LocalClientVitals.MaxAgeMs);
        Check.Eq(seen.Count, 1, "my own entry and the stale one (5.5 s old) are left out");
        Check.Eq(seen[0].Id, Bob, "the fresh other client");
        Check.Eq(seen[0].Health, 120u, "with its numbers");
        store.Withdraw(200);
        Check.Eq(store.ReadOthers(100, 10_500, LocalClientVitals.MaxAgeMs).Count, 0, "withdrawn at logout");
    }

    private static void OffByDefaultThenHeals()
    {
        Check.False(new LegacyUiSettings().HealOthersOn, "Heal Others is off in a new profile");
        var r = Rig();
        Member(r.B, Bob, "Bob", 30);
        Check.False(r.B.WantsVitalRecharge, "off: a member at 30% doesn't take the tick");
        Check.False(r.B.CheckOthersVitals(), "off: no step");
        Check.Eq(FakeHost.Casts.Count, 0, "off: nothing cast");

        r.S.HealOthersOn = true;
        Check.True(r.B.WantsVitalRecharge, "on: a member under Heal Others At takes the tick");
        Check.True(r.B.CheckOthersVitals(), "on: the step acts");
        Check.Eq(FakeHost.Casts.Count, 1, "one cast");
        Check.Eq(FakeHost.Casts[0].Target, Bob, "at Bob, not ourselves");
        Check.True(Is(FakeHost.Casts[0].SpellId, "Heal Other", "Adja's Gift"), "a Heal Other: " + NameOf(FakeHost.Casts[0].SpellId));
        Check.Eq(r.B.HealOthersCasts, 1, "counted");
        Check.Eq(r.B.BuffingLabel, BuffManager.LabelHealOthers, "the dashboard says Healing others while it is in flight");
    }

    private static void HeldUntilUpdate()
    {
        var r = Rig(s => s.HealOthersOn = true);
        Member(r.B, Bob, "Bob", 30);
        Check.True(r.B.CheckOthersVitals(), "first cast");
        Check.False(r.B.WantsHealOthersNow(), "held: Bob's 30% is from before the cast");
        Check.False(r.B.CheckOthersVitals(), "held: no second cast at the old number");
        Check.Eq(FakeHost.Casts.Count, 1, "still one cast");

        // The server sends Bob again (still low, e.g. the heal was resisted or he took more damage).
        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 35);
        Check.True(r.B.CheckOthersVitals(), "a fresh update under the line: cast again");
        Check.Eq(FakeHost.Casts.Count, 2, "two casts");

        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 90);
        Check.False(r.B.CheckOthersVitals(), "healed over the line: nothing");
    }

    private static void RangeSightDeadSelf()
    {
        var r = Rig(s => { s.HealOthersOn = true; s.HealOthersRange = 30; });
        Member(r.B, Bob, "Bob", 30, dx: 45f);
        Check.False(r.B.CheckOthersVitals(), "45 m with a 30 m range: left alone");
        r.S.HealOthersRange = 60;
        Check.True(r.B.CheckOthersVitals(), "range 60: healed");

        var r2 = Rig(s => s.HealOthersOn = true);
        Member(r2.B, Bob, "Bob", 30, visible: false);
        Check.False(r2.B.CheckOthersVitals(), "no position (out of sight): left alone");

        var r3 = Rig(s => s.HealOthersOn = true);
        Member(r3.B, Bob, "Bob", 0);
        Check.False(r3.B.CheckOthersVitals(), "dead (health 0): left alone");

        var r4 = Rig(s => s.HealOthersOn = true);
        Member(r4.B, Player, "Me", 10, dx: 0f);
        Check.False(r4.B.CheckOthersVitals(), "ourselves in the book: our own vitals step's job");
        Check.Eq(FakeHost.Casts.Count, 0, "nothing cast");
    }

    private static void Order()
    {
        var r = Rig(s => s.HealOthersOn = true);
        Member(r.B, Bob, "Bob", 45, stPct: 10);
        Member(r.B, Ann, "Ann", 20);
        Check.True(r.B.CheckOthersVitals(), "first step");
        Check.Eq(FakeHost.Casts[0].Target, Ann, "Ann at 20% health before Bob at 45%");
        Check.True(r.B.CheckOthersVitals(), "second step");
        Check.Eq(FakeHost.Casts[1].Target, Bob, "then Bob's health (45% under 50%)");
        Check.True(Is(FakeHost.Casts[1].SpellId, "Heal Other", "Adja's Gift"), "health before his 10% stamina: " + NameOf(FakeHost.Casts[1].SpellId));

        var st = Rig(s => s.HealOthersOn = true);
        Member(st.B, Bob, "Bob", 90, stPct: 10);
        Check.True(st.B.CheckOthersVitals(), "stamina step");
        Check.True(Is(FakeHost.Casts[0].SpellId, "Revitalize Other", "Replenish"), "Revitalize Other: " + NameOf(FakeHost.Casts[0].SpellId));

        var mn = Rig(s => { s.HealOthersOn = true; s.InfuseOthersMinOwnMana = 50; });
        Member(mn.B, Bob, "Bob", 90, mnPct: 10);
        mn.V.CurrentMana = 200;   // 40%: not over 50
        Check.False(mn.B.CheckOthersVitals(), "our mana 40% is under the floor: no infuse");
        mn.V.CurrentMana = 400;   // 80%
        Check.True(mn.B.CheckOthersVitals(), "our mana 80%: infuse");
        Check.True(Is(FakeHost.Casts[0].SpellId, "Infuse Mana Other", "Gift of Essence"), "Infuse Mana Other: " + NameOf(FakeHost.Casts[0].SpellId));

        var off = Rig(s => { s.HealOthersOn = true; s.RestamOthersAt = 0; });
        Member(off.B, Bob, "Bob", 90, stPct: 5);
        Check.False(off.B.CheckOthersVitals(), "Re-stam Others At 0: stamina never helped");
    }

    private static void NothingCastableBacksOff()
    {
        var r = Rig(s => s.HealOthersOn = true);
        BuffManager.ManaCostOverride = id => 10;   // every level costs 10 (FakeHost.Reset sets it back)
        r.V.CurrentMana = 5;                       // so no level is payable
        Member(r.B, Bob, "Bob", 30);
        bool acted = r.B.CheckOthersVitals();
        Check.False(acted, "nothing castable: not handled");
        Check.Eq(FakeHost.Casts.Count, 0, "nothing cast");
        Check.False(r.B.WantsHealOthersNow(), "backed off: the tick is not held");
        Check.True(r.B.HealOthersStatus().Contains("Bob"), "status names the member");
    }

    private static void SettingsLoad()
    {
        var old = JsonSerializer.Deserialize("{\"HealOthersAt\":45}", RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.True(!old.HealOthersOn && old.HealOthersAt == 45 && old.HealOthersRange == 30 && old.InfuseOthersMinOwnMana == 50,
            "an old profile: off, its line kept, range 30, mana floor 50");
        var on = JsonSerializer.Deserialize("{\"HealOthersOn\":true,\"HealOthersRange\":40,\"InfuseOthersMinOwnMana\":70}", RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.True(on.HealOthersOn && on.HealOthersRange == 40 && on.InfuseOthersMinOwnMana == 70, "saved values load");
        var bridge = new SettingsBridgePayload();
        Check.True(bridge.HealOthersOn == null && bridge.HealOthersRange == null && bridge.InfuseOthersMinOwnMana == null,
            "settings bridge: absent (unchanged) by default, for an engine without the controls");
    }

    private static void Book()
    {
        var book = new FellowVitalsBook();
        var now = DateTime.UtcNow;
        book.SetAll(new[] { (Bob, "Bob", 400u, 400u, 400u, 100u, 400u, 400u), (Ann, "Ann", 400u, 400u, 400u, 400u, 400u, 400u) }, now);
        Check.Eq(book.Count, 2, "full update: two members");
        Check.True(book.TryGet(Bob, out var bob) && bob.Pct(FellowVital.Health) == 25, "Bob at 25%");
        book.SetAll(new[] { (Ann, "Ann", 400u, 400u, 400u, 400u, 400u, 400u) }, now);
        Check.Eq(book.Count, 1, "a full update without Bob drops him");
        book.Update(Bob, "", 400, 400, 400, 200, 400, 400, now);
        Check.True(book.TryGet(Bob, out bob) && bob.Pct(FellowVital.Health) == 50 && bob.Name == "", "a member update adds him back");
        book.Remove(Bob);
        Check.Eq(book.Count, 1, "quit: gone");
        book.Clear();
        Check.Eq(book.Count, 0, "disband: empty");
    }

    private static void Heartbeat()
    {
        var r = Rig(s => { s.HealOthersOn = true; s.HealAt = 60; s.TopOffHP = 60; s.EnableBuffing = false; });   // out of a fight the Top Off HP line counts
        Member(r.B, Bob, "Bob", 30);
        FakeHost.ServerGates = true; FakeHost.LastUseDoneCalls = true;
        r.V.CurrentHealth = 200;   // ours at 40%, under Heal At 60
        r.B.MarkLiveBuffsReadyForTests();
        r.B.OnHeartbeat();
        Check.True(FakeHost.Casts.Count >= 1, "a cast went out: " + r.B.LastBuffSkipReason + " | " + string.Join(" | ", FakeHost.Logs.TakeLast(6)));
        if (FakeHost.Casts.Count == 0) return;
        Check.Eq(FakeHost.Casts[0].Target, Player, "our own heal first");

        var r2 = Rig(s => { s.HealOthersOn = true; s.EnableBuffing = false; });
        FakeHost.ServerGates = true; FakeHost.LastUseDoneCalls = true;
        Member(r2.B, Bob, "Bob", 30);
        r2.B.MarkLiveBuffsReadyForTests();
        r2.B.OnHeartbeat();
        Check.Eq(FakeHost.Casts.Count, 1, "our vitals fine: one cast");
        Check.Eq(FakeHost.Casts.Count > 0 ? FakeHost.Casts[0].Target : 0u, Bob, "at Bob");
    }

    // ── Top off others (2026-12-18) ──────────────────────────────────────

    /// <summary>The book's Pick as it was before top off existed (the reference the off case must equal).</summary>
    private static FellowVitalsBook.Member? PickBeforeTopOff(FellowVitalsBook book, uint selfId, int healLine, int stamLine, int manaLine,
        Func<FellowVitalsBook.Member, bool> usable, out FellowVital vital)
    {
        foreach (var (v, line) in new[] { (FellowVital.Health, healLine), (FellowVital.Stamina, stamLine), (FellowVital.Mana, manaLine) })
        {
            if (line <= 0) continue;
            FellowVitalsBook.Member? best = null;
            int bestPct = int.MaxValue;
            foreach (FellowVitalsBook.Member m in book.Members)
            {
                if (m.Id == selfId || m.MaxHealth == 0 || m.Health == 0 || m.AwaitingUpdate) continue;
                if (v == FellowVital.Stamina && m.MaxStamina == 0) continue;
                if (v == FellowVital.Mana && m.MaxMana == 0) continue;
                int pct = m.Pct(v);
                if (pct >= line || pct >= bestPct) continue;
                if (!usable(m)) continue;
                best = m;
                bestPct = pct;
            }
            if (best != null) { vital = v; return best; }
        }
        vital = FellowVital.Health;
        return null;
    }

    private static void TopOffOffUnchanged()
    {
        Check.True(new LegacyUiSettings().HealOthersTo == 0 && new LegacyUiSettings().RestamOthersTo == 0 && new LegacyUiSettings().InfuseOthersTo == 0,
            "top off is off in a new profile");

        // The book: every combination of vitals, with casts noted (a run begun), "to" off or not above its line: same pick as before.
        var rng = new Random(1218);
        int compared = 0;
        for (int round = 0; round < 400; round++)
        {
            var book = new FellowVitalsBook();
            var now = DateTime.UtcNow;
            for (uint id = 1; id <= 4; id++)
            {
                uint h = (uint)rng.Next(0, 101) * 4, st = (uint)rng.Next(0, 101) * 4, mn = (uint)rng.Next(0, 101) * 4;
                book.Update(0x50000D00 + id, "M" + id, 400, rng.Next(0, 5) == 0 ? 0u : 400u, rng.Next(0, 5) == 0 ? 0u : 400u, h, st, mn, now);
                if (rng.Next(0, 2) == 0) book.NoteCast(0x50000D00 + id, (FellowVital)rng.Next(0, 3), rng.Next(0, 101), now.AddMilliseconds(rng.Next(-5, 5)));
            }
            int hl = rng.Next(0, 101), sl = rng.Next(0, 101), ml = rng.Next(0, 101);
            Func<FellowVitalsBook.Member, bool> usable = m => (m.Id & 1) == 0 || round % 3 == 0;
            var want = PickBeforeTopOff(book, 0x50000D01, hl, sl, ml, usable, out FellowVital wv);
            // "to" 0, "to" equal to the line, and "to" under the line are all off.
            foreach (var (ht, stt, mt) in new[] { (0, 0, 0), (hl, sl, ml), (Math.Max(0, hl - 1), Math.Max(0, sl - 5), Math.Max(0, ml - 20)) })
            {
                var got = book.Pick(0x50000D01, hl, sl, ml, ht, stt, mt, now.AddSeconds(1), usable, out FellowVital gv);
                Check.True(ReferenceEquals(want, got) && (want == null || wv == gv), $"round {round}: same pick with the To lines off");
                compared++;
            }
            var legacy = book.Pick(0x50000D01, hl, sl, ml, usable, out FellowVital lv);
            Check.True(ReferenceEquals(want, legacy) && (want == null || wv == lv), $"round {round}: the old signature is the same");
        }
        Check.Eq(compared, 1200, "every round compared");

        // The whole step: a dip, updates up past the line, with To left at its default 0 and with To not above the line:
        // the same casts, in the same order, as a profile that has never heard of top off.
        List<string> Run(Action<LegacyUiSettings> set)
        {
            var r = Rig(s => { s.HealOthersOn = true; set(s); });
            var seen = new List<string>();
            foreach (int hp in new[] { 30, 45, 55, 70, 90, 20, 49, 50, 80 })
            {
                System.Threading.Thread.Sleep(5);
                Member(r.B, Bob, "Bob", hp);
                bool acted = r.B.CheckOthersVitals();
                seen.Add($"{hp}:{acted}:{r.B.WantsHealOthersNow()}:{FakeHost.Casts.Count}");
            }
            seen.Add(r.B.HealOthersStatus());
            return seen;
        }
        List<string> plain = Run(_ => { });
        Check.Eq(string.Join("|", Run(s => { s.HealOthersTo = 0; s.RestamOthersTo = 0; s.InfuseOthersTo = 0; })), string.Join("|", plain), "To = 0: the same decisions and status");
        Check.Eq(string.Join("|", Run(s => { s.HealOthersTo = 50; s.RestamOthersTo = 40; s.InfuseOthersTo = 10; })), string.Join("|", plain), "To = the line: the same");
        Check.Eq(string.Join("|", Run(s => { s.HealOthersTo = 30; s.RestamOthersTo = 5; s.InfuseOthersTo = 1; })), string.Join("|", plain), "To under the line: the same");
        Check.True(plain.Take(9).Where(x => x.Split(':')[0] is "55" or "70" or "90" or "80").All(x => x.Split(':')[1] == "False"),
            "(sanity) as before: nothing cast over the line");
    }

    private static void TopOffRuns()
    {
        var r = Rig(s => { s.HealOthersOn = true; s.HealOthersAt = 50; s.HealOthersTo = 90; });
        Member(r.B, Bob, "Bob", 30);
        Check.True(r.B.CheckOthersVitals(), "30% is under the line: healed");
        Check.Eq(FakeHost.Casts.Count, 1, "one cast");
        Check.False(r.B.WantsHealOthersNow(), "held until the server sends Bob again");

        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 70);   // over the line (50), under To (90)
        System.Threading.Thread.Sleep(300);   // the want-answer is cached a quarter second
        Check.True(r.B.WantsHealOthersNow(), "over the line but under To: still wanted");
        Check.True(r.B.WantsVitalRecharge, "and it holds the vitals tick");
        Check.True(r.B.CheckOthersVitals(), "topped off");
        Check.Eq(FakeHost.Casts.Count, 2, "second cast");
        Check.Eq(FakeHost.Casts[1].Target, Bob, "at Bob");
        Check.True(Is(FakeHost.Casts[1].SpellId, "Heal Other", "Adja's Gift"), "a Heal Other");
        Check.True(r.B.HealOthersStatus().Contains("Top off to: health 90%"), "status says it: " + r.B.HealOthersStatus());

        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 85);
        Check.True(r.B.CheckOthersVitals(), "85% is under 90: again");
        Check.Eq(FakeHost.Casts.Count, 3, "third cast");

        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 92);
        System.Threading.Thread.Sleep(300);
        Check.False(r.B.WantsHealOthersNow(), "reached To: no longer wanted");
        Check.False(r.B.CheckOthersVitals(), "reached To: no cast");
        Check.Eq(FakeHost.Casts.Count, 3, "still three");

        // The run is over: a dip to 80 (over the line) is not a reason to start another.
        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 80);
        Check.False(r.B.CheckOthersVitals(), "80% after a finished run: left alone (the line is 50)");
        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 40);
        Check.True(r.B.CheckOthersVitals(), "under the line again: a new run");
    }

    private static void TopOffEnds()
    {
        // A member who never dipped is not topped off.
        var a = Rig(s => { s.HealOthersOn = true; s.HealOthersTo = 90; });
        Member(a.B, Bob, "Bob", 70);
        Check.False(a.B.CheckOthersVitals(), "70% and never helped: left alone");
        Check.Eq(FakeHost.Casts.Count, 0, "nothing cast");

        // Dips first: Ann under the line is helped before Bob's top off.
        var b = Rig(s => { s.HealOthersOn = true; s.HealOthersTo = 90; });
        Member(b.B, Bob, "Bob", 30);
        Check.True(b.B.CheckOthersVitals(), "Bob dips: helped");
        System.Threading.Thread.Sleep(5);
        Member(b.B, Bob, "Bob", 60);
        Member(b.B, Ann, "Ann", 45);
        Check.True(b.B.CheckOthersVitals(), "step");
        Check.Eq(FakeHost.Casts[1].Target, Ann, "Ann under the line goes before Bob's top off");
        System.Threading.Thread.Sleep(5);
        Member(b.B, Ann, "Ann", 95);
        Check.True(b.B.CheckOthersVitals(), "then Bob's top off");
        Check.Eq(FakeHost.Casts[2].Target, Bob, "Bob");

        // No gain (a resisted or fizzled heal, or he took it back): the run ends.
        var c = Rig(s => { s.HealOthersOn = true; s.HealOthersTo = 90; });
        Member(c.B, Bob, "Bob", 40);
        Check.True(c.B.CheckOthersVitals(), "dip");
        System.Threading.Thread.Sleep(5);
        Member(c.B, Bob, "Bob", 60);
        Check.True(c.B.CheckOthersVitals(), "gain to 60: top off");
        System.Threading.Thread.Sleep(5);
        Member(c.B, Bob, "Bob", 60);   // the update shows nothing gained
        Check.False(c.B.CheckOthersVitals(), "no gain after the top-off cast: the run ends");
        Check.Eq(FakeHost.Casts.Count, 2, "no third cast");
        System.Threading.Thread.Sleep(5);
        Member(c.B, Bob, "Bob", 70);
        Check.False(c.B.CheckOthersVitals(), "and stays ended");

        // Out of range: skipped, and the run lapses after the hold.
        var book = new FellowVitalsBook();
        var t0 = DateTime.UtcNow;
        book.Update(Bob, "Bob", 400, 400, 400, 120, 400, 400, t0);
        book.NoteCast(Bob, FellowVital.Health, 30, t0);
        book.Update(Bob, "Bob", 400, 400, 400, 280, 400, 400, t0.AddSeconds(2));   // 70%
        Check.True(book.Pick(Player, 50, 0, 0, 90, 0, 0, t0.AddSeconds(3), _ => true, out _) != null, "inside the hold: picked");
        Check.True(book.Pick(Player, 50, 0, 0, 90, 0, 0, t0.AddSeconds(3), _ => false, out _) == null, "out of range: not picked");
        Check.True(book.Pick(Player, 50, 0, 0, 90, 0, 0, t0.AddSeconds(3), _ => true, out _) != null, "back in range inside the hold: picked again");
        Check.True(book.Pick(Player, 50, 0, 0, 90, 0, 0, t0.AddSeconds(31), _ => true, out _) == null, "past the hold: the run lapsed");
        Check.True(book.Pick(Player, 50, 0, 0, 90, 0, 0, t0.AddSeconds(3), _ => true, out _) == null, "and stays lapsed");

        // Leaves or dies: gone.
        var book2 = new FellowVitalsBook();
        book2.Update(Bob, "Bob", 400, 400, 400, 120, 400, 400, t0);
        book2.NoteCast(Bob, FellowVital.Health, 30, t0);
        book2.Update(Bob, "Bob", 400, 400, 400, 280, 400, 400, t0.AddSeconds(2));
        book2.Remove(Bob);
        Check.True(book2.Pick(Player, 50, 0, 0, 90, 0, 0, t0.AddSeconds(3), _ => true, out _) == null, "quit: nothing");
        book2.Update(Bob, "Bob", 400, 400, 400, 280, 400, 400, t0.AddSeconds(4));
        Check.True(book2.Pick(Player, 50, 0, 0, 90, 0, 0, t0.AddSeconds(5), _ => true, out _) == null, "back in with no run: not topped off");
        book2.Update(Bob, "Bob", 400, 400, 400, 0, 400, 400, t0.AddSeconds(6));
        Check.True(book2.Pick(Player, 50, 0, 0, 90, 0, 0, t0.AddSeconds(7), _ => true, out _) == null, "dead: nothing");
    }

    private static void TopOffOtherVitalsAndSettings()
    {
        // Stamina: its own To.
        var r = Rig(s => { s.HealOthersOn = true; s.RestamOthersAt = 40; s.RestamOthersTo = 80; });
        Member(r.B, Bob, "Bob", 100, stPct: 20);
        Check.True(r.B.CheckOthersVitals(), "stamina dip");
        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 100, stPct: 60);
        Check.True(r.B.CheckOthersVitals(), "stamina 60% over the line, under To 80: topped off");
        Check.True(Is(FakeHost.Casts[1].SpellId, "Revitalize Other", "Replenish"), "Revitalize Other");
        System.Threading.Thread.Sleep(5);
        Member(r.B, Bob, "Bob", 100, stPct: 85);
        Check.False(r.B.CheckOthersVitals(), "85% over To: done");

        // Mana: only while our own mana can spare it, as the line itself.
        var m = Rig(s => { s.HealOthersOn = true; s.InfuseOthersAt = 30; s.InfuseOthersTo = 70; s.InfuseOthersMinOwnMana = 50; });
        Member(m.B, Bob, "Bob", 100, mnPct: 10);
        Check.True(m.B.CheckOthersVitals(), "mana dip, our mana full: infuse");
        System.Threading.Thread.Sleep(5);
        Member(m.B, Bob, "Bob", 100, mnPct: 50);
        m.V.CurrentMana = 150;   // 30%: under the floor
        Check.False(m.B.CheckOthersVitals(), "our mana is under the floor: no top-off infuse");
        Check.Eq(FakeHost.Casts.Count, 1, "only the dip's infuse went out");

        // Settings load; an old profile has it off; the bridge says "unchanged" by default.
        var old = JsonSerializer.Deserialize("{\"HealOthersAt\":45}", RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.True(old.HealOthersTo == 0 && old.RestamOthersTo == 0 && old.InfuseOthersTo == 0, "an old profile: top off off");
        var on = JsonSerializer.Deserialize("{\"HealOthersTo\":90,\"RestamOthersTo\":80,\"InfuseOthersTo\":70}", RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.True(on.HealOthersTo == 90 && on.RestamOthersTo == 80 && on.InfuseOthersTo == 70, "saved values load");
        string round = JsonSerializer.Serialize(on, RynthAiJsonContext.Default.LegacyUiSettings);
        var again = JsonSerializer.Deserialize(round, RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.True(again.HealOthersTo == 90 && again.RestamOthersTo == 80 && again.InfuseOthersTo == 70, "saved and loaded back");
        var bridge = new SettingsBridgePayload();
        Check.True(bridge.HealOthersTo == null && bridge.RestamOthersTo == null && bridge.InfuseOthersTo == null, "settings bridge: absent by default");
    }
}
