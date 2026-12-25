using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// Pet essence refill loop (2026-10-05; spotted by Silentkelpie, rynth PR #1). PetManager decides
// "empty, refill it" from the essence's Structure read alone. When that read is stale (0 while the
// server holds a full essence), the server answers "This essence is already full." and PetManager
// went idle, read 0 again a second later and refilled again: a refill every couple of seconds,
// each one forcing peace mode and a clap (ACE PetDevice refill), for as long as the read stayed
// stale. A confirmed refill ("You add the spirit to the essence.") with a read that stays 0 burned
// a spirit every time. Now the server's reply wins over the read until a summon says the essence
// really is empty, the essence is re-identified after a refill, and an essence refilled twice in
// 2 minutes that still reads empty is parked for 5 minutes.
internal static class PetRefillTests
{
    private const uint Player = 0x50000D01;
    private const uint Mob = 0x80300010;
    private const uint Essence = 0x80300001;
    private const uint Spirit = 0x80300002;
    private const uint Essence2 = 0x80300003;   // a second essence, only for the assume-window test
    private const uint StructureKey = 92;   // AcIntProperty.Structure
    private const uint Lb = 0xA9B40000;

    private const string AlreadyFull = "This essence is already full.";
    private const string Added = "You add the spirit to the essence.";
    private const string NoCharges = "Your summoning device does not have enough charges to function!";

    public static void Register(Runner r)
    {
        r.Add("pets: a charged essence summons; an empty one is refilled once, then summons", NormalPath);
        r.Add("pets: stale empty read + 'already full' -> summon, not another refill (the loop)", AlreadyFullLoop);
        r.Add("pets: confirmed refill with a read that stays empty does not burn more spirits", AddedButStale);
        r.Add("pets: 'not enough charges' after a confirmed refill ends the trust; refill again", TrustEndsOnEmptySummon);
        r.Add("pets: refilled twice in 2 min and still empty (no reply) -> parked 5 min", SilentRefillsParked);
        r.Add("pets: the server's 'full' trust expires after 30 min", TrustExpires);
        r.Add("pets: a landed summon whose pet is not in the cache yet holds a second essence back for the 10 s window, then the shared 45 s cooldown", LandedSummonHoldsWindow);
        r.Add("pets: failed summon (no charge drop) does not assume a pet; waits the 45 s essence cooldown", FailedSummonRespectsCooldown);
        r.Add("pets: Boost Nav Priority along a route (RynthAi only follows it): no summon with a monster near; route unloaded: it summons", BoostNavNoSummon);
        r.Add("pets: refill line decision (DecideTopUp): at or below the line, guards for unreadable / server-said-full / read in progress", TopUpDecision);
        r.Add("pets: refill-only gate (ManualGateOpen): busy, cast gesture and quiet time", ManualGateDecision);
        r.Add("pets: refill at or below N (bot on, no monster near): refills a 3-charge essence at line 5, not at line 0", ThresholdRefillsBeforeEmpty);
        r.Add("pets: refill line with a read that stays at or below it: the server's reply ends it; silent server is parked, no loop", ThresholdLoopGuard);
        r.Add("pets: refill while manual (bot off): refills, never summons, waits for quiet, off by default", ManualRefillOnly);
        r.Add("pets: refill while manual: a stance dropped to peace is put back; a kept stance is left alone", ManualRefillStance);
        r.Add("pets: a summon the engine didn't send starts no cooldown: it goes again at once", NotSentSummon);
        r.Add("pets: new settings default off and 0 (old files load as before)", NewSettingsDefaults);
        r.Add("pets: Boost Nav Priority with no route: it summons as with the flag off (R-20261103-000159-a65e)", BoostNavNoRouteSummons);
    }

    private static NavRouteParser Route()
    {
        var route = new NavRouteParser { RouteType = NavRouteType.Circular };
        route.Points.Add(new NavPoint { Type = NavPointType.Point, NS = 10.5, EW = -3.25 });
        route.Points.Add(new NavPoint { Type = NavPointType.Point, NS = 11.5, EW = -4.25 });
        return route;
    }

    // Owner's corrected rule (2026-11-02, R-20261103-000159-a65e): while a nav route runs with Boost Nav
    // Priority on there is no fight, so no pet is called for one.
    private static void BoostNavNoSummon()
    {
        using var rig = new Rig(charges: 50);
        rig.S.BoostNavPriority = true;
        rig.S.EnableNavigation = true;
        rig.S.CurrentRoute = Route();
        rig.Run(5000);
        Check.Eq(rig.AllSummons, 0, "a route runs: no summon in 5 s with the monster 3 m away");
        rig.S.CurrentRoute = new NavRouteParser();   // unloaded; the flag stays on
        rig.Run(1500);
        Check.Eq(rig.Summons, 1, "no route: it summons");
    }

    // An essence use the engine turned down parked that essence 45 s, though the server never saw it.
    private static void NotSentSummon()
    {
        using var rig = new Rig(charges: 50);
        FakeHost.UseObjectAccepts = false;
        rig.Run(1500);
        int tried = rig.AllSummons;
        Check.True(tried >= 1, "it tried");
        FakeHost.UseObjectAccepts = true;
        rig.Run(2000);
        Check.True(rig.AllSummons > tried, "sent again within 2 s, not after the 45 s cooldown");
    }

    // "When no nav route is loaded it should fight": the flag alone holds no pet back.
    private static void BoostNavNoRouteSummons()
    {
        using var rig = new Rig(charges: 50);
        rig.S.BoostNavPriority = true;
        rig.S.EnableNavigation = true;
        rig.Run(1500);
        Check.Eq(rig.Summons, 1, "flag on, no route: it summons");
    }

    // ── Refill line and refill-only play (2026-12-18 #rynthsuite Discord ask) ─────

    private static void TopUpDecision()
    {
        var d = PetManager.DecideTopUp;
        Check.Eq(d(0, 0, -1, false), PetManager.TopUpVerdict.Refill, "empty at line 0: refill");
        Check.Eq(d(1, 0, -1, false), PetManager.TopUpVerdict.Skip, "1 charge at line 0: no");
        Check.Eq(d(5, 5, -1, false), PetManager.TopUpVerdict.Refill, "at the line: refill");
        Check.Eq(d(3, 5, 9, false), PetManager.TopUpVerdict.Refill, "below the line: refill");
        Check.Eq(d(6, 5, -1, false), PetManager.TopUpVerdict.Skip, "above the line: no");
        Check.Eq(d(-1, 5, -1, false), PetManager.TopUpVerdict.Skip, "unreadable: no");
        Check.Eq(d(3, 5, -1, true), PetManager.TopUpVerdict.Skip, "the server called it full: the read is stale");
        Check.Eq(d(0, 5, 4, false), PetManager.TopUpVerdict.ReadInProgress, "0 right after 4: a read in progress");
        Check.Eq(d(0, 5, 1, false), PetManager.TopUpVerdict.Refill, "0 after 1: really spent");
    }

    private static void ManualGateDecision()
    {
        long q = PetManager.ManualQuietMs;
        Check.True(PetManager.ManualGateOpen(0, true, q), "idle long enough: open");
        Check.False(PetManager.ManualGateOpen(1, true, q), "something in flight: shut");
        Check.False(PetManager.ManualGateOpen(0, false, q), "cast gesture animating: shut");
        Check.False(PetManager.ManualGateOpen(0, true, q - 1), "not quiet long enough: shut");
        Check.False(PetManager.ManualGateOpen(0, true, 0), "quiet clock not started: shut");
    }

    private static void ThresholdRefillsBeforeEmpty()
    {
        using (var rig = new Rig(charges: 3))
        {
            rig.S.CustomPetRange = 1;          // the monster 3 m away is out of pet range: nothing to fight
            rig.S.PetRefillAtCharges = 5;
            rig.Run(2500);
            Check.Eq(rig.Refills, 1, "3 charges at line 5: refilled once");
            Check.Eq(rig.Summons, 0, "no summon with no monster in range");
            Rig.SetCharges(50);
            rig.Chat(Added);
            rig.Run(5000);
            Check.Eq(rig.Refills, 1, "refilled to 50: no further refill");
        }
        using (var rig = new Rig(charges: 3))
        {
            rig.S.CustomPetRange = 1;
            rig.Run(5000);                     // line 0: today's behaviour
            Check.Eq(rig.Refills, 0, "3 charges at line 0: no refill");
        }
        using (var rig = new Rig(charges: 3))
        {
            rig.S.PetRefillAtCharges = 5;      // a monster in range: the fight summons, the top-up waits
            rig.Run(1500);
            Check.Eq(rig.Refills, 0, "in a fight the top-up waits");
            Check.Eq(rig.Summons, 1, "in a fight it summons");
        }
    }

    private static void ThresholdLoopGuard()
    {
        using (var rig = new Rig(charges: 3))      // an essence that holds 3 at most, line 5: the read never rises
        {
            rig.S.CustomPetRange = 1;
            rig.S.PetRefillAtCharges = 5;
            rig.Run(2500);
            Check.Eq(rig.Refills, 1, "refilled once");
            rig.Chat(AlreadyFull);                 // the server: it is full
            rig.Run(20 * 60_000);
            Check.Eq(rig.Refills, 1, "the server said full: no refill loop at or below the line");
        }
        using (var rig = new Rig(charges: 3))      // no reply ever arrives
        {
            rig.S.CustomPetRange = 1;
            rig.S.PetRefillAtCharges = 5;
            rig.Run(10 * 60_000);
            Check.True(rig.Refills <= 4, $"at most 4 silent refills in 10 minutes (got {rig.Refills})");
            Check.True(rig.Refills >= 2, $"it still tries (got {rig.Refills})");
            Check.True(FakeHost.Logs.Any(l => l.Contains("parking", StringComparison.OrdinalIgnoreCase) && l.Contains("refill line")), "the park names the refill line");
        }
        using (var rig = new Rig(charges: 3))      // a confirmed refill whose read stays low
        {
            rig.S.CustomPetRange = 1;
            rig.S.PetRefillAtCharges = 5;
            rig.Run(2500);
            for (int i = 0; i < 5; i++) { rig.Chat(Added); rig.Run(3000); }
            Check.Eq(rig.Refills, 1, "one spirit, not one per tick");
        }
    }

    private static void ManualRefillOnly()
    {
        using (var rig = new Rig(charges: 0))      // the bot is off, the setting is off: nothing happens
        {
            rig.S.IsMacroRunning = false;
            rig.Run(10_000);
            Check.Eq(rig.Refills + rig.AllSummons, 0, "setting off: nothing");
        }
        using (var rig = new Rig(charges: 0))
        {
            rig.S.IsMacroRunning = false;
            rig.S.PetRefillWhileManual = true;
            rig.Run(1500);
            Check.Eq(rig.Refills, 0, "not quiet long enough yet");
            rig.Run(2000);
            Check.Eq(rig.Refills, 1, "idle: the empty essence is refilled");
            Check.Eq(rig.AllSummons, 0, "never a summon");
            Rig.SetCharges(50);
            rig.Chat(Added);
            rig.Run(20_000);
            Check.Eq(rig.Refills, 1, "refilled: done");
            Check.Eq(rig.AllSummons, 0, "a monster 3 m away, a full essence: still no summon");
        }
        using (var rig = new Rig(charges: 0, serverGates: true))      // mid-action: a cast gesture, then something in flight
        {
            rig.S.IsMacroRunning = false;
            rig.S.PetRefillWhileManual = true;
            FakeHost.CastBusy = 1;
            rig.Run(10_000);
            Check.Eq(rig.Refills, 0, "casting: no refill");
            FakeHost.CastBusy = 0;
            rig.Busy = 1;
            rig.Run(10_000);
            Check.Eq(rig.Refills, 0, "busy count above 0: no refill");
            rig.Busy = 0;
            rig.Run(1000);
            Check.Eq(rig.Refills, 0, "free again: waits to be quiet first");
            rig.Run(3000);
            Check.Eq(rig.Refills, 1, "quiet: refills");
        }
        using (var rig = new Rig(charges: 4))      // the line applies in refill-only play too
        {
            rig.S.IsMacroRunning = false;
            rig.S.PetRefillWhileManual = true;
            rig.S.PetRefillAtCharges = 5;
            rig.Run(4000);
            Check.Eq(rig.Refills, 1, "4 charges at line 5, bot off: refilled");
        }
        using (var rig = new Rig(charges: 0))      // needs the refill itself on
        {
            rig.S.IsMacroRunning = false;
            rig.S.PetRefillWhileManual = true;
            rig.S.PetAutoRefill = false;
            rig.Run(6000);
            Check.Eq(rig.Refills, 0, "Refill off: nothing");
        }
        using (var rig = new Rig(charges: 0))      // the bot on but Summon Pets off counts as hand play
        {
            rig.S.SummonPets = false;
            rig.S.PetRefillWhileManual = true;
            rig.Run(4000);
            Check.Eq(rig.Refills, 1, "Summon Pets off: the refill-only path");
            Check.Eq(rig.AllSummons, 0, "and no summon");
        }
    }

    private static void ManualRefillStance()
    {
        using (var rig = new Rig(charges: 0, combatModeCalls: true))
        {
            rig.S.IsMacroRunning = false;
            rig.S.PetRefillWhileManual = true;
            FakeHost.CombatModeValue = 2;          // melee
            rig.Run(4000);
            Check.Eq(rig.Refills, 1, "refilled in melee stance");
            FakeHost.CombatModeValue = 1;          // the server dropped the character to peace
            Rig.SetCharges(50);
            rig.Chat(Added);
            rig.Run(6000);
            Check.True(FakeHost.CombatModeRequests.Contains(2), "melee stance asked for again");
            Check.Eq(FakeHost.CombatModeRequests.Count, 1, "once");
        }
        using (var rig = new Rig(charges: 0, combatModeCalls: true))
        {
            rig.S.IsMacroRunning = false;
            rig.S.PetRefillWhileManual = true;
            FakeHost.CombatModeValue = 2;
            rig.Run(4000);
            Rig.SetCharges(50);
            rig.Chat(Added);                        // the stance stays melee
            rig.Run(8000);
            Check.Eq(FakeHost.CombatModeRequests.Count, 0, "stance kept: nothing asked");
        }
        using (var rig = new Rig(charges: 0, combatModeCalls: true))
        {
            rig.S.IsMacroRunning = false;
            rig.S.PetRefillWhileManual = true;
            FakeHost.CombatModeValue = 1;           // peace to begin with
            rig.Run(4000);
            FakeHost.CombatModeValue = 1;
            Rig.SetCharges(50);
            rig.Chat(Added);
            rig.Run(8000);
            Check.Eq(FakeHost.CombatModeRequests.Count, 0, "started in peace: stays in peace");
        }
    }

    private static void NewSettingsDefaults()
    {
        var s = new LegacyUiSettings();
        Check.Eq(s.PetRefillAtCharges, 0, "refill line defaults to empty only");
        Check.False(s.PetRefillWhileManual, "refill while manual defaults off");
        var old = System.Text.Json.JsonSerializer.Deserialize<LegacyUiSettings>("{\"PetAutoRefill\":true,\"SummonPets\":true}", new System.Text.Json.JsonSerializerOptions { IncludeFields = true })!;
        Check.Eq(old.PetRefillAtCharges, 0, "an old file: line 0");
        Check.False(old.PetRefillWhileManual, "an old file: off");
    }

    // ── Rig ───────────────────────────────────────────────────────────────

    private sealed class Rig : IDisposable
    {
        public long Now = 1_000_000;
        public readonly LegacyUiSettings S = new() { SummonPets = true, MonsterRange = 20, CustomPetRange = 5, PetAutoRefill = true };
        public readonly PetManager Pets;

        public int Busy;

        public Rig(int charges, bool secondEssence = false, bool combatModeCalls = false, bool serverGates = false)
        {
            FakeHost.Reset();
            FakeHost.CombatModeCalls = combatModeCalls;
            FakeHost.ServerGates = serverGates;
            FakeHost.WeaponCalls = true;   // UseObject (summon), RequestId (re-identify)
            FakeHost.UseOnCalls = true;    // UseObjectOn (spirit on essence)
            Place(Player, "Pet Tester", 96, 96, creature: false);
            FakeHost.PlayerPose = (Lb | 0x1C, 96f, 96f, 0f);
            Place(Mob, "Drudge Skulker", 96, 99, creature: true);   // 3 m north
            FakeHost.Names[Essence] = "Fire Moar Essence (50)";
            FakeHost.Containers[Essence] = Player;
            FakeHost.Names[Spirit] = "Encapsulated Spirit";
            FakeHost.Containers[Spirit] = Player;
            SetCharges(charges);
            if (secondEssence)
            {
                FakeHost.Names[Essence2] = "Frost Moar Essence (50)";
                FakeHost.Containers[Essence2] = Player;
                FakeHost.Ints[(Essence2, StructureKey)] = 50;
            }

            var host = FakeHost.Create(Player);
            var cache = FakeHost.MakeCache(host, Player, secondEssence ? new[] { Mob, Essence, Spirit, Essence2 } : new[] { Mob, Essence, Spirit });
            S.IsMacroRunning = true;
            S.ConsumableRules.Add(new ConsumableRule { Id = unchecked((int)Essence), Name = "Fire Moar Essence (50)", Type = "Pet" });
            if (secondEssence)
                S.ConsumableRules.Add(new ConsumableRule { Id = unchecked((int)Essence2), Name = "Frost Moar Essence (50)", Type = "Pet" });
            var combat = new CombatManager(host, S, cache);
            combat.SetPlayerId(Player);
            combat.ScanNearbyTargets();
            Check.True(combat.ScannedTargets.Count == 1, "rig: the monster is scanned");
            PetManager.Clock = () => Now;
            Pets = new PetManager(host, S, cache, combat, null);
        }

        private static void Place(uint id, string name, float x, float y, bool creature)
        {
            FakeHost.Names[id] = name;
            FakeHost.Positions[id] = (Lb | 0x1C, x, y, 0f);
            if (creature) FakeHost.ItemTypes[id] = 0x10;
        }

        public static void SetCharges(int charges)
        {
            if (charges < 0) FakeHost.Ints.Remove((Essence, StructureKey));
            else FakeHost.Ints[(Essence, StructureKey)] = charges;
        }

        /// <summary>Runs the heartbeat for <paramref name="ms"/> of fake time in 100 ms steps.</summary>
        public void Run(long ms)
        {
            for (long t = 0; t < ms; t += 100)
            {
                Now += 100;
                Pets.OnHeartbeat(Busy);
            }
        }

        public void Chat(string line) => Pets.OnChatWindowText(line);

        public int Refills => FakeHost.UsesOn.Count(u => u.Source == Spirit && u.Target == Essence);
        public int Summons => FakeHost.Uses.Count(u => u == Essence);
        public int AllSummons => FakeHost.Uses.Count(u => u == Essence || u == Essence2);

        public void Dispose() => PetManager.Clock = static () => Environment.TickCount64;
    }

    // ── Tests ─────────────────────────────────────────────────────────────

    private static void NormalPath()
    {
        using (var rig = new Rig(charges: 50))
        {
            rig.Run(1500);
            Check.Eq(rig.Summons, 1, "a charged essence: one summon");
            Check.Eq(rig.Refills, 0, "a charged essence: no refill");
        }

        using (var rig = new Rig(charges: 0))
        {
            rig.Run(1500);
            Check.Eq(rig.Refills, 1, "an empty essence: one refill");
            Check.Eq(rig.Summons, 0, "an empty essence: no summon yet");
            Rig.SetCharges(50);           // the server's Structure update lands
            rig.Chat(Added);
            rig.Run(1500);
            Check.Eq(rig.Refills, 1, "after the refill: still one refill");
            Check.Eq(rig.Summons, 1, "after the refill: it summons");
            Check.True(FakeHost.IdRequests.Contains(Essence), "the essence is re-identified after a refill");
        }
    }

    private static void AlreadyFullLoop()
    {
        using var rig = new Rig(charges: 0);   // the read says empty and never changes
        rig.Run(1500);
        Check.Eq(rig.Refills, 1, "the empty read starts one refill");
        for (int i = 0; i < 10; i++)
        {
            rig.Chat(AlreadyFull);              // the server: it was full all along
            rig.Run(2000);
        }
        Check.Eq(rig.Refills, 1, "the server said full: no further refills over 20 s");
        Check.True(rig.Summons >= 1, "it summons from the essence the server called full");
        Check.True(FakeHost.IdRequests.Contains(Essence), "the stale essence is re-identified");
        Check.True(FakeHost.Logs.Any(l => l.Contains("already full", StringComparison.OrdinalIgnoreCase)), "the stale read is logged");
    }

    private static void AddedButStale()
    {
        using var rig = new Rig(charges: 0);
        rig.Run(1500);
        for (int i = 0; i < 5; i++)
        {
            rig.Chat(Added);                    // each reply would be a spirit spent
            rig.Run(2000);
        }
        Check.Eq(rig.Refills, 1, "one spirit spent, not one per think tick");
        Check.True(rig.Summons >= 1, "it summons after the confirmed refill");
    }

    private static void TrustEndsOnEmptySummon()
    {
        using var rig = new Rig(charges: 0);
        rig.Run(1500);
        rig.Chat(AlreadyFull);
        rig.Run(1500);
        Check.Eq(rig.Summons, 1, "trusting the server, it summons");
        rig.Chat(NoCharges);                    // the summon says it really is empty
        rig.Run(1500);
        Check.Eq(rig.Refills, 2, "really empty: refilled again");
    }

    private static void SilentRefillsParked()
    {
        using var rig = new Rig(charges: 0);   // no reply ever arrives, the read stays 0
        rig.Run(10 * 60_000);
        // Before: a refill every ~38 s (8 s timeout + 30 s park) = about 16 in 10 minutes.
        // Now: two refills, a 5 minute park, two refills, a park.
        Check.True(rig.Refills <= 4, $"at most 4 refills in 10 minutes (got {rig.Refills})");
        Check.True(rig.Refills >= 2, $"it still tries to refill (got {rig.Refills})");
        Check.True(FakeHost.Logs.Any(l => l.Contains("parking", StringComparison.OrdinalIgnoreCase)), "the park is logged");
    }

    private static void TrustExpires()
    {
        using var rig = new Rig(charges: 0);
        rig.Run(1500);
        rig.Chat(AlreadyFull);
        rig.Run(1500);
        int refills = rig.Refills;
        Check.Eq(refills, 1, "trusted: no second refill");
        // No summon lands (no pet appears, the read never moves): each summon times out and
        // parks the essence for the 45 s PetDevice cooldown. After 30 minutes the trust is gone.
        rig.Run(31 * 60_000);
        Check.True(rig.Refills > refills, "after 30 minutes the empty read is believed again");
    }

    /// <summary>
    /// Kelpie 2026-10-16: Use refused (cooldown / environment) leaves Structure unchanged.
    /// Must not assume a pet is out, and must wait the full ~45 s essence cooldown before retry.
    /// </summary>
    private static void FailedSummonRespectsCooldown()
    {
        using var rig = new Rig(charges: 50);
        rig.Run(1500);
        Check.Eq(rig.Summons, 1, "first Use fired");
        // Structure never drops and no pet appears → timeout treats it as a failed Use.
        Rig.SetCharges(50);
        rig.Run(9_000);
        Check.Eq(rig.Summons, 1, "still one Use during the 45 s cooldown (no false re-issue)");
        Check.True(FakeHost.Logs.Any(l => l.Contains("failed Use", StringComparison.OrdinalIgnoreCase)
                                          || l.Contains("no charge drop", StringComparison.OrdinalIgnoreCase)),
            "failed Use is logged");
        // Park is from IssueSummon (~t=100 ms), not from the 8 s timeout. At ~44 s from start
        // still cooling; a few seconds more clears the 45 s essence cooldown.
        rig.Run(34_000);
        Check.Eq(rig.Summons, 1, "still cooling at ~44 s from first Use");
        rig.Run(4_000);
        Check.Eq(rig.Summons, 2, "second Use after the 45 s essence cooldown");
    }

    /// <summary>
    /// The charge dropped (the Use landed) but the pet is not in the landscape cache yet: the assume
    /// window must keep a second essence from being summoned beside it, and lapse after 10 s.
    /// </summary>
    private static void LandedSummonHoldsWindow()
    {
        using var rig = new Rig(charges: 50, secondEssence: true);
        rig.Run(1500);
        Check.Eq(rig.AllSummons, 1, "first Use fired");
        Rig.SetCharges(49);
        FakeHost.Ints[(Essence2, StructureKey)] = 49;     // whichever essence it was, its charge dropped
        rig.Run(8_000);
        Check.Eq(rig.AllSummons, 1, "inside the 10 s window the other essence is not used");
        // Window over and still no pet: the other essence used to be summoned now. Every ACE combat
        // essence shares one 45 s cooldown (SharedCooldown 213), so the server refused it; the next
        // summon waits for that cooldown (2026-11-13, R-20261113-130755-35ae).
        rig.Run(5_000);
        Check.Eq(rig.AllSummons, 1, "window over and still no pet: the shared 45 s cooldown still runs, no other essence");
        rig.Run(32_000);
        Check.Eq(rig.AllSummons, 2, "the cooldown over: the next summon goes");
    }
}
