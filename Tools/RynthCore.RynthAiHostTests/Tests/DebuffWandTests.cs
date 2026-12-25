using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Loot;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// 2026-11-29: "Swap to a wand for debuffs" (DebuffWithWandInMelee, on by default since 12-10) and "Buff with the best
// melee-defense wand" (BuffWandPrefersDefense, off by default). A melee or missile fight whose monster has
// debuffs due makes a detour: weapon -> peace -> the debuff wand -> Magic, the debuffs, then the weapons back.
// DebuffWandDetour decides the stages, caps and timeouts; WeaponSwapTracker exempts its two swaps; WandRanking
// orders the casters (melee defense first with the second setting). The detour's swaps against the simulated
// server are in HandSwapTests (DebuffWandRoundTrip).
internal static class DebuffWandTests
{
    public static void Register(Runner r)
    {
        r.Add("debuff wand detour: weapon -> wand -> casting -> weapons back -> idle, the wand wanted only until the casting is done", DetourStages);
        r.Add("debuff wand detour: once per monster a fight; after detours that cast nothing a gap and three a minute; not while being hit", DetourCaps);
        r.Add("debuff wand detour (R-20261219-193627-a70b): detours that cast their debuffs hold no gap or cap: every fight gets its swap", DetourCastNoGap);
        r.Add("debuff wand detour: the wand not out in 8 s, or the whole thing over 25 s, gives up and rests a minute", DetourGiveUps);
        r.Add("debuff wand detour: casting is capped at 15 s; the weapons not back in 10 s ends it", DetourCastAndBackCaps);
        r.Add("debuff wand detour: a new target that needs debuffs keeps the wand out; one that doesn't sends the weapons back", DetourRetarget);
        r.Add("debuff wand detour: no target: the weapons go back with the next one; a fight that ends starts over", DetourNoTarget);
        r.Add("swap tracker: a detour's swaps (exempt) aren't held by the dwell or the cap, and aren't recorded", TrackerExempt);
        r.Add("wand ranking: melee defense first with the setting, then the rank, then list order; off = the old order", Ranking);
        r.Add("wand ranking: FindWand keeps the caster in hand, skips what can't be wielded, ranks the pack fallback too", FindWandByDefense);
        r.Add("debuff wand (combat): no attack spell while the detour runs; the target's debuffs still go out", CombatHoldsAttack);
        r.Add("debuff wand (combat): the weapon choice returns the wand until the casting is done, then the fight's weapon", CombatChoosesWand);
        r.Add("debuff wand (combat): with the setting off nothing is started, chosen or held", CombatOffUnchanged);
        r.Add("debuff wand (combat): a monster melee reaches through the wall - no wand comes out; a wall mid-detour sends the weapons back, no debuff is cast", CombatBehindWall);
        r.Add("debuff wand: the swap and the hit check on, the defense wand off by default, saved, copied, sent and set like the others", Settings);
    }

    private static readonly DateTime T0 = new(2026, 11, 29, 20, 0, 0);
    private const int Mob = 0x7001, Mob2 = 0x7002, Mob3 = 0x7003, Wand = 0x5001;

    // ── DebuffWandDetour alone ────────────────────────────────────────────────

    private static void DetourStages()
    {
        var logs = new List<string>();
        var d = new DebuffWandDetour { Log = logs.Add };
        Check.False(d.Active || d.WantsWand, "idle at first: nothing wanted");
        Check.True(d.WhyNot(Mob, Wand, false, true, T0) == null, "a monster with debuffs due and a wand: it may start");
        d.Start(Mob, Mob, Wand, T0);
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWand, "started: to the wand");
        Check.True(d.WantsWand && d.Active, "the wand is wanted, the swaps are exempt");
        Check.Eq(d.WandId, Wand, "its wand");

        d.Observe(Mob, wandReady: false, weaponsReady: false, debuffWork: true, T0.AddSeconds(0.6));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWand, "still swapping (peace, the hands, the wand)");
        d.Observe(Mob, wandReady: true, weaponsReady: false, debuffWork: true, T0.AddSeconds(1.2));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.Casting, "wand in hand in Magic: casting");
        Check.True(d.WantsWand, "the wand stays wanted while casting (no flip back mid-way)");
        d.Observe(Mob, true, false, true, T0.AddSeconds(4));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.Casting, "a debuff still due (or its result not read): casting");
        d.Observe(Mob, true, false, false, T0.AddSeconds(5));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWeapons, "nothing left to cast: the weapons go back");
        Check.False(d.WantsWand, "the wand isn't wanted any more");
        Check.True(d.Active, "the swap back is still exempt");
        d.Observe(Mob, false, false, false, T0.AddSeconds(5.5));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWeapons, "weapons on their way");
        d.Observe(Mob, false, weaponsReady: true, debuffWork: false, T0.AddSeconds(6.3));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.Idle, "weapons in hand and their stance: over");
        Check.False(d.Active, "nothing exempt any more");
        Check.True(Math.Abs(d.LastSeconds - 6.3) < 0.01, "its length is kept");
        Check.True(d.LastEndReason.Contains("debuffs cast") && d.LastEndReason.Contains("weapons back"), "and why it ended: " + d.LastEndReason);
        Check.Eq(d.Detours, 1, "one detour");
        Check.Eq(d.GiveUps, 0, "none given up");
        Check.True(logs.Any(l => l.StartsWith("[DebuffWand] wand in hand and Magic 1.2 s after the start")), "the wand's arrival is logged");
        Check.True(logs.Any(l => l.StartsWith("[DebuffWand] detour over after 6.3 s")), "and the end: " + string.Join(" | ", logs));
    }

    private static void RunThrough(DebuffWandDetour d, int target, DateTime start)
    {
        d.Observe(target, true, false, true, start.AddSeconds(1));
        d.Observe(target, true, false, false, start.AddSeconds(3));
        d.Observe(target, false, true, false, start.AddSeconds(4));
    }

    private static void DetourCaps()
    {
        var d = new DebuffWandDetour();
        Check.Eq(d.WhyNot(Mob, 0, false, true, T0), "no wand to swap to (no listed caster is carried and wieldable)", "no wand: no detour");
        Check.Eq(d.WhyNot(Mob, Wand, monsterOnYou: true, skipWhenHit: true, T0), "a monster is hitting you", "a monster on you, the hit check on: no detour");
        Check.True(d.WhyNot(Mob, Wand, monsterOnYou: true, skipWhenHit: false, T0) == null, "the hit check off: it may start anyway");

        d.Start(Mob, Mob, Wand, T0);
        Check.Eq(d.WhyNot(Mob2, Wand, false, true, T0.AddSeconds(1)), "a detour is under way", "one at a time");
        RunThrough(d, Mob, T0);
        Check.Eq(d.Phase, DebuffWandDetour.Stage.Idle, "done");
        Check.Eq(d.WhyNot(Mob, Wand, false, true, T0.AddSeconds(30)), "this monster had its detour this fight", "the same monster: never twice a fight");
        string? gap = d.WhyNot(Mob2, Wand, false, true, T0.AddSeconds(8));
        Check.True(gap != null && gap.Contains("at least 10 s after one"), "a detour that cast nothing, another monster 4 s after the end: the gap holds it: " + gap);
        Check.True(d.WhyNot(Mob2, Wand, false, true, T0.AddSeconds(14.1)) == null, "10 s after the end: it may start");

        d.Start(Mob2, Mob2, Wand, T0.AddSeconds(15));
        RunThrough(d, Mob2, T0.AddSeconds(15));
        d.Start(Mob3, Mob3, Wand, T0.AddSeconds(30));
        RunThrough(d, Mob3, T0.AddSeconds(30));
        string? cap = d.WhyNot(0x7004, Wand, false, true, T0.AddSeconds(45));
        Check.Eq(cap, "3 detours cast nothing in 60 s", "three wasted detours in a minute: the fourth waits");
        Check.True(d.WhyNot(0x7004, Wand, false, true, T0.AddSeconds(64.5)) == null, "a minute after the first one ended: it may go");

        // The pass's monster: the detour counts for it and for the fight target.
        var p = new DebuffWandDetour();
        p.Start(Mob2, Mob, Wand, T0);
        Check.True(p.HadDetour(Mob) && p.HadDetour(Mob2), "a detour for the pass's monster counts for the fight target too");
    }

    private static void DetourCastNoGap()
    {
        var d = new DebuffWandDetour();
        for (int i = 0; i < 5; i++)
        {
            int mob = 0x7100 + i;
            var at = T0.AddSeconds(i * 5);
            Check.True(d.WhyNot(mob, Wand, false, true, at) == null, $"fight {i + 1}, {i * 5} s in: the detour may start ({d.WhyNot(mob, Wand, false, true, at)})");
            d.Start(mob, mob, Wand, at);
            d.Observe(mob, true, false, true, at.AddSeconds(1));
            d.NoteCast();   // its debuff went out
            d.Observe(mob, true, false, false, at.AddSeconds(3));
            d.Observe(mob, false, true, false, at.AddSeconds(4));
            Check.Eq(d.Phase, DebuffWandDetour.Stage.Idle, $"fight {i + 1}: done");
        }
        // One that cast nothing brings the gap back.
        d.Start(0x7200, 0x7200, Wand, T0.AddSeconds(30));
        RunThrough(d, 0x7200, T0.AddSeconds(30));
        string? gap = d.WhyNot(0x7201, Wand, false, true, T0.AddSeconds(36));
        Check.True(gap != null && gap.Contains("cast nothing"), "after a detour that cast nothing: the gap: " + gap);
    }

    private static void DetourGiveUps()
    {
        var logs = new List<string>();
        var d = new DebuffWandDetour { Log = logs.Add };
        d.Start(Mob, Mob, Wand, T0);
        d.Observe(Mob, false, false, true, T0.AddSeconds(7.9));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWand, "7.9 s: still waiting for the wand");
        d.Observe(Mob, false, false, true, T0.AddSeconds(8.1));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWeapons, "8 s without the wand in Magic: the weapons go back");
        Check.True(logs.Any(l => l.Contains("the wand wasn't in hand in Magic after 8 s")), "logged");
        d.Observe(Mob, false, true, true, T0.AddSeconds(9));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.Idle, "weapons back");
        Check.Eq(d.GiveUps, 1, "counted as given up");
        Check.True(d.BackoffUntil == T0.AddSeconds(69), "no detour for a minute after it");
        string? why = d.WhyNot(Mob2, Wand, false, true, T0.AddSeconds(30));
        Check.True(why != null && why.StartsWith("a detour didn't finish"), "another monster 21 s later: still resting: " + why);
        Check.True(d.WhyNot(Mob2, Wand, false, true, T0.AddSeconds(70)) == null, "after the minute: it may go");

        // A wand seen ready at the first look past 8 s is taken (combat didn't tick in between).
        var m = new DebuffWandDetour();
        m.Start(Mob, Mob, Wand, T0);
        m.Observe(Mob, true, false, true, T0.AddSeconds(9));
        Check.Eq(m.Phase, DebuffWandDetour.Stage.Casting, "the wand ready at the first look after 8 s: casting");

        // Casting under its own cap, but the whole detour past 25 s.
        var c = new DebuffWandDetour();
        c.Start(Mob, Mob, Wand, T0);
        c.Observe(Mob, false, false, true, T0.AddSeconds(7.9));
        c.Observe(Mob, true, false, true, T0.AddSeconds(11));   // casting from 11 s
        c.Observe(Mob, true, false, true, T0.AddSeconds(24));   // 13 s of casting, 24 s in all
        Check.Eq(c.Phase, DebuffWandDetour.Stage.Casting, "13 s of casting, 24 s in all: going on");
        c.Observe(Mob, true, false, true, T0.AddSeconds(25.5));
        Check.Eq(c.Phase, DebuffWandDetour.Stage.ToWeapons, "over 25 s in all (casting 14.5 s): the weapons go back");
        c.Observe(Mob, false, true, false, T0.AddSeconds(27));
        Check.Eq(c.GiveUps, 1, "and it counts as given up (the total cap)");
    }

    private static void DetourCastAndBackCaps()
    {
        var d = new DebuffWandDetour();
        d.Start(Mob, Mob, Wand, T0);
        d.Observe(Mob, true, false, true, T0.AddSeconds(1));
        d.Observe(Mob, true, false, true, T0.AddSeconds(16.5));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWeapons, "15 s of casting: the weapons go back though a debuff is still due");
        d.Observe(Mob, false, true, false, T0.AddSeconds(18));
        Check.Eq(d.GiveUps, 0, "the cast cap isn't a give-up");
        Check.True(d.BackoffUntil < T0.AddSeconds(18), "no rest after it");

        var b = new DebuffWandDetour();
        b.Start(Mob, Mob, Wand, T0);
        b.Observe(Mob, true, false, false, T0.AddSeconds(1));   // casting, nothing due: straight back
        Check.Eq(b.Phase, DebuffWandDetour.Stage.ToWeapons, "nothing to cast: back at once");
        b.Observe(Mob, false, false, false, T0.AddSeconds(10.9));
        Check.Eq(b.Phase, DebuffWandDetour.Stage.ToWeapons, "9.9 s waiting for the weapons");
        b.Observe(Mob, false, false, false, T0.AddSeconds(11.5));
        Check.Eq(b.Phase, DebuffWandDetour.Stage.Idle, "10 s without the weapons back: the detour ends (combat's own equip goes on)");
        Check.Eq(b.GiveUps, 1, "a give-up");
        Check.False(b.Active, "its swaps aren't exempt any more");
    }

    private static void DetourRetarget()
    {
        var d = new DebuffWandDetour();
        d.Start(Mob, Mob, Wand, T0);
        d.Observe(Mob, true, false, true, T0.AddSeconds(1));
        d.Observe(Mob2, true, false, debuffWork: true, T0.AddSeconds(2));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.Casting, "the target changed to one that needs debuffs: the wand stays out");
        Check.Eq(d.TargetId, Mob2, "for the new one");
        Check.True(d.HadDetour(Mob2), "which counts as its detour");
        d.Observe(Mob3, true, false, debuffWork: false, T0.AddSeconds(3));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWeapons, "a target with nothing due: the weapons go back");

        var e = new DebuffWandDetour();
        e.Start(Mob, Mob, Wand, T0);
        e.Observe(Mob, false, false, true, T0.AddSeconds(0.5));
        RunThrough(e, Mob, T0.AddSeconds(1));
        e.Start(Mob2, Mob2, Wand, T0.AddSeconds(20));
        e.Observe(Mob, false, false, true, T0.AddSeconds(20.5));   // back to the first monster, which had its detour
        Check.Eq(e.Phase, DebuffWandDetour.Stage.ToWeapons, "a target that had its detour already: the weapons go back");
    }

    private static void DetourNoTarget()
    {
        var d = new DebuffWandDetour();
        d.Start(Mob, Mob, Wand, T0);
        d.Observe(Mob, true, false, true, T0.AddSeconds(1));
        d.Observe(0, true, false, false, T0.AddSeconds(2));   // the monster died
        Check.Eq(d.Phase, DebuffWandDetour.Stage.ToWeapons, "no target: the weapons go back (with the next target's equip)");
        Check.True(d.Active, "still exempt, so the next target's swap back isn't held");
        d.Observe(Mob2, false, true, false, T0.AddSeconds(4));
        Check.Eq(d.Phase, DebuffWandDetour.Stage.Idle, "the next target came and the weapons went back: over");
        Check.Eq(d.GiveUps, 0, "not a give-up");

        var q = new DebuffWandDetour();
        q.Start(Mob, Mob, Wand, T0);
        q.Observe(0, false, false, false, T0.AddSeconds(1));
        q.Observe(0, false, false, false, T0.AddSeconds(10.5));
        Check.Eq(q.Phase, DebuffWandDetour.Stage.ToWeapons, "9.5 s with no target: still waiting");
        q.Observe(0, false, false, false, T0.AddSeconds(11.2));
        Check.Eq(q.Phase, DebuffWandDetour.Stage.Idle, "10 s with no target: over, quietly");
        Check.Eq(q.GiveUps, 0, "not a give-up (nothing went wrong)");

        // The fight ends: everyone may have a detour again.
        var f = new DebuffWandDetour();
        f.Start(Mob, Mob, Wand, T0);
        RunThrough(f, Mob, T0);                                // over at 4 s, the target still there
        Check.True(f.HadDetour(Mob), "the monster had its detour");
        f.Observe(0, false, false, false, T0.AddSeconds(5));   // it died
        f.Observe(0, false, false, false, T0.AddSeconds(9));
        Check.True(f.HadDetour(Mob), "4 s with no target: the same fight");
        f.Observe(0, false, false, false, T0.AddSeconds(10.5));
        Check.False(f.HadDetour(Mob), "5 s with no target: the fight is over, the list starts over");

        var a = new DebuffWandDetour();
        a.Start(Mob, Mob, Wand, T0);
        a.Abort(T0.AddSeconds(1), "the setting went off");
        Check.Eq(a.Phase, DebuffWandDetour.Stage.ToWeapons, "turned off mid-way: the weapons go back (still exempt)");
        a.Reset();
        Check.False(a.Active || a.HadDetour(Mob), "reset: nothing left");
    }

    // ── The swap tracker's exemption ──────────────────────────────────────────

    private static void TrackerExempt()
    {
        const int Sword = 1, WandId = 9, Other = 2;
        var tr = new WeaponSwapTracker();
        DateTime t = T0;
        // Not exempt (as before): sword -> wand landed, straight back is held for 20 s.
        tr.Next(WandId, Sword, t); tr.Sent(WandId, Sword, t);
        tr.Next(WandId, WandId, t.AddSeconds(1));
        Check.Eq(tr.Next(Sword, WandId, t.AddSeconds(3)), WeaponSwapTracker.Step.Hold, "not exempt: straight back held, as before");
        Check.Eq(tr.Next(Sword, WandId, t.AddSeconds(3), exempt: true), WeaponSwapTracker.Step.Swap, "exempt: the detour's way back goes");

        // Exempt both ways: nothing recorded, so a later normal swap isn't held by them either.
        var ex = new WeaponSwapTracker();
        ex.Next(WandId, Sword, t, exempt: true); ex.Sent(WandId, Sword, t, exempt: true);
        Check.Eq(ex.Next(WandId, Sword, t.AddMilliseconds(500), exempt: true), WeaponSwapTracker.Step.Wait, "exempt: still one swap in flight at a time");
        ex.Next(WandId, WandId, t.AddSeconds(1), exempt: true);   // landed
        Check.Eq(ex.Next(Sword, WandId, t.AddSeconds(2), exempt: true), WeaponSwapTracker.Step.Swap, "back to the sword at once");
        ex.Sent(Sword, WandId, t.AddSeconds(2), exempt: true);
        ex.Next(Sword, Sword, t.AddSeconds(3));                      // landed
        Check.Eq(ex.Next(WandId, Sword, t.AddSeconds(4)), WeaponSwapTracker.Step.Swap, "not recorded: no 'just swapped away from it' afterwards");

        // The window cap: four normal swaps hold the fifth; an exempt one still goes and isn't counted.
        var cap = new WeaponSwapTracker();
        int hand = Sword;
        DateTime c0 = T0.AddMinutes(10);
        for (int i = 0; i < 4; i++)
        {
            int to = hand == Sword ? Other : Sword;
            DateTime at = c0.AddSeconds(5 * i);   // a new target each time: the dwell doesn't apply
            cap.Next(to, hand, at, forKey: 100 + i); cap.Sent(to, hand, at);
            cap.Next(to, to, at.AddSeconds(1), forKey: 100 + i);
            hand = to;
        }
        Check.Eq(cap.Next(WandId, hand, c0.AddSeconds(30), forKey: 200), WeaponSwapTracker.Step.Hold, "four swaps in a minute: the cap holds a normal swap");
        Check.Eq(cap.Next(WandId, hand, c0.AddSeconds(30), forKey: 200, exempt: true), WeaponSwapTracker.Step.Swap, "the detour's swap is not held by the cap");

        // Resting and 'too busy' still apply to an exempt swap.
        var rest = new WeaponSwapTracker();
        DateTime r = T0;
        for (int i = 0; i < 3; i++) { rest.Next(WandId, Sword, r, exempt: true); rest.Sent(WandId, Sword, r, exempt: true); r = r.AddMilliseconds(2600); }
        Check.Eq(rest.Next(WandId, Sword, r, exempt: true), WeaponSwapTracker.Step.Hold, "a wand that never reached the hand rests, exempt or not");
    }

    // ── WandRanking / FindWand ────────────────────────────────────────────────

    private static void Ranking()
    {
        Check.True(WandRanking.DefenseBonus(1.15) == 0.15, "1.15 is +15%");
        Check.Eq(WandRanking.DefenseBonus(1.0), 0.0, "1.0 is none");
        Check.Eq(WandRanking.DefenseBonus(0.9), 0.0, "under 1 (or unknown) counts as none");
        Check.Eq(WandRanking.DefenseBonus(double.NaN), 0.0, "NaN counts as none");

        var c = new List<WandRanking.Candidate>
        {
            WandRanking.Make(1, 0, rank: 1, weaponDefense: 1.10, rolePreference: 0),
            WandRanking.Make(2, 1, rank: 0, weaponDefense: 1.05, rolePreference: 0),
            WandRanking.Make(3, 2, rank: 0, weaponDefense: 1.18, rolePreference: 0),
            WandRanking.Make(4, 3, rank: 0, weaponDefense: 1.18, rolePreference: 0),
        };
        Check.Eq(WandRanking.Best(c, preferDefense: true), 3, "best defense first; a tie goes to the earlier one");
        Check.Eq(WandRanking.Best(c, preferDefense: false), 2, "off: the old order (lowest rank, then list order)");
        c[3] = WandRanking.Make(4, 3, rank: 0, weaponDefense: 1.18, rolePreference: -1);
        Check.Eq(WandRanking.Best(c, true), 4, "a role preference (the coming Use for picker) ranks ahead of defense");
        c[3] = WandRanking.Make(4, 3, rank: 1, weaponDefense: 1.18, rolePreference: 0);
        c[2] = WandRanking.Make(3, 2, rank: 1, weaponDefense: 1.18, rolePreference: 0);
        c.Add(WandRanking.Make(5, 4, rank: 0, weaponDefense: 1.1801, rolePreference: 0));
        Check.Eq(WandRanking.Best(c, true), 5, "1.1801 rounds to the same +18%: equal defense, then the rank (no requirement first)");
        Check.Eq(WandRanking.Best(new List<WandRanking.Candidate>(), true), 0, "no candidates: 0");
        Check.Eq(WandRanking.RolePreference(new ItemRule { Id = 1 }, WandRanking.Use.Buff), 0, "every item is 0 until the Items rows get a Use for picker");
    }

    private static WorldObject Caster(int id, string name) => new(id, name, AcObjectClass.WandStaffOrb);

    /// <summary>The old FindWand order (before WandRanking), for the "nothing changes" check.</summary>
    private static int OldFindWand(List<ItemRule> rules, Func<int, WorldObject?> lookup, Func<WorldObject, bool> isWielded,
        List<WorldObject> pack, bool allowUnlisted, Func<WorldObject, bool>? skip, Func<WorldObject, int>? rank)
    {
        var carried = new HashSet<int>(pack.Select(p => p.Id));
        foreach (var wo in pack) if (WeaponList.IsWand(wo) && isWielded(wo)) return wo.Id;
        bool any = false; int best = 0, bestRank = int.MaxValue;
        foreach (var r in rules)
        {
            var wo = lookup(r.Id);
            if (wo == null || !WeaponList.IsWand(wo)) continue;
            if (isWielded(wo)) return r.Id;
            if (!carried.Contains(wo.Id)) continue;
            any = true;
            if (skip != null && skip(wo)) continue;
            int k = rank?.Invoke(wo) ?? 0;
            if (k < bestRank) { best = r.Id; bestRank = k; }
        }
        if (best != 0 || any || !allowUnlisted) return best;
        foreach (var wo in pack)
        {
            if (wo.ObjectClass != AcObjectClass.WandStaffOrb || (skip != null && skip(wo))) continue;
            int k = rank?.Invoke(wo) ?? 0;
            if (k < bestRank) { best = wo.Id; bestRank = k; }
        }
        return best;
    }

    private static void FindWandByDefense()
    {
        var war = Caster(0x6001, "Fire Wand");        // +5%
        var voidC = Caster(0x6002, "Nether Staff");   // +18%
        var plain = Caster(0x6003, "Wand");            // none known
        var req = Caster(0x6004, "Ruby Sceptre");      // +18%, a wield requirement (rank 1)
        var sword = new WorldObject(0x6010, "Sword", AcObjectClass.MeleeWeapon);
        var all = new List<WorldObject> { war, voidC, plain, req, sword };
        var def = new Dictionary<int, double> { [war.Id] = 1.05, [voidC.Id] = 1.18, [plain.Id] = 1.0, [req.Id] = 1.18 };
        WorldObject? Look(int id) => all.FirstOrDefault(o => o.Id == id);
        double Def(WorldObject wo) => def.TryGetValue(wo.Id, out double v) ? v : 1.0;
        int Rank(WorldObject wo) => wo.Id == req.Id ? 1 : 0;
        var rules = new List<ItemRule>
        {
            new() { Id = sword.Id, Name = "Sword" }, new() { Id = war.Id, Name = "Fire Wand" }, new() { Id = req.Id, Name = "Ruby Sceptre" },
            new() { Id = plain.Id, Name = "Wand" }, new() { Id = voidC.Id, Name = "Nether Staff" },
        };

        int got = WeaponList.FindWand(rules, Look, _ => false, all, false, out _, rank: Rank, meleeDefense: Def);
        Check.Eq(got, voidC.Id, "the setting on: +18% without a requirement beats +18% with one and the +5% listed first");
        got = WeaponList.FindWand(rules, Look, _ => false, all, false, out _, rank: Rank);
        Check.Eq(got, war.Id, "off: the first listed caster without a requirement, as before");
        got = WeaponList.FindWand(rules, Look, wo => wo.Id == plain.Id, all, false, out _, rank: Rank, meleeDefense: Def);
        Check.Eq(got, plain.Id, "a caster in hand is used as it is (no wand-for-wand swap), the setting on or off");
        got = WeaponList.FindWand(rules, Look, _ => false, all, false, out _, skip: wo => wo.Id == voidC.Id, rank: Rank, meleeDefense: Def);
        Check.Eq(got, req.Id, "the best can't be wielded: the next best defense");
        got = WeaponList.FindWand(rules, Look, _ => false, new List<WorldObject> { war, plain, sword }, false, out _, rank: Rank, meleeDefense: Def);
        Check.Eq(got, war.Id, "only carried casters count: +5% over none");

        // Nothing listed is carried, the unlisted fallback on: the pack's casters by defense too.
        var noCasters = new List<ItemRule> { new() { Id = sword.Id, Name = "Sword" } };
        got = WeaponList.FindWand(noCasters, Look, _ => false, all, true, out bool unlisted, rank: Rank, meleeDefense: Def);
        Check.True(got == voidC.Id && unlisted, "from the pack: the best defense");
        got = WeaponList.FindWand(noCasters, Look, _ => false, all, true, out unlisted, rank: Rank);
        Check.True(got == war.Id && unlisted, "off: the first in the pack, as before");

        // Off: the same answers as the old code on a spread of lists, hands and skips.
        var rng = new Random(1129);
        int same = 0, cases = 0;
        for (int i = 0; i < 300; i++)
        {
            var pack = all.Where(_ => rng.Next(4) != 0).ToList();
            var list = rules.OrderBy(_ => rng.Next()).Where(_ => rng.Next(5) != 0).ToList();
            int handId = rng.Next(3) == 0 ? all[rng.Next(all.Count)].Id : 0;
            int skipId = rng.Next(3) == 0 ? all[rng.Next(all.Count)].Id : 0;
            bool unl = rng.Next(2) == 0;
            Func<WorldObject, bool>? skip = skipId == 0 ? null : wo => wo.Id == skipId;
            Func<WorldObject, int>? rank = rng.Next(2) == 0 ? Rank : null;
            int now = WeaponList.FindWand(list, Look, wo => wo.Id == handId, pack, unl, out _, skip, rank);
            int old = OldFindWand(list, Look, wo => wo.Id == handId, pack, unl, skip, rank);
            cases++;
            if (now == old) same++;
        }
        Check.Eq(same, cases, $"setting off: {same}/{cases} random cases answer as the old FindWand did");
    }

    // ── In combat ─────────────────────────────────────────────────────────────

    private const uint Player = 0x50000E41;
    private const uint Lb = 0xA9B40000;
    private const uint A = 0x80000511, B = 0x80000512, WandObj = 0x80000519, Blade = 0x8000051A;

    private sealed class Rig
    {
        public readonly LegacyUiSettings S;
        public readonly CombatManager Cm;
        public readonly WorldObject Target;
        private readonly MethodInfo _attack = typeof(CombatManager).GetMethod("AttackWithMagic", BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly FieldInfo LastScan = typeof(CombatManager).GetField("_lastScanTime", BindingFlags.NonPublic | BindingFlags.Instance)!;

        public Rig(bool on)
        {
            FakeHost.Reset();
            foreach (string n in new[] { "Imperil Other VI", "Fire Vulnerability Other VI", "Flame Bolt VI" })
                foreach (var row in SpellTable.Named(n)) FakeHost.Spellbook.Add((uint)row.Id);
            S = new LegacyUiSettings { IsMacroRunning = true, EnableCombat = true, RingRange = 0, MonsterRange = 20, TargetSelection = 1, DebuffWithWandInMelee = on };
            S.MinSkillLevelTier1 = 0; S.MinSkillLevelTier2 = 0; S.MinSkillLevelTier3 = 0; S.MinSkillLevelTier4 = 0;
            S.MinSkillLevelTier5 = 0; S.MinSkillLevelTier6 = 0; S.MinSkillLevelTier7 = 10000; S.MinSkillLevelTier8 = 10000;
            S.MonsterRules.Add(new MonsterRule { Name = "Drudge", DamageType = "Fire", Imperil = true, Vuln = true, UseBolt = true });
            FakeHost.Names[Player] = "Me";
            FakeHost.PlayerPose = (Lb | 0x1C, 96f, 96f, 0f);
            FakeHost.Positions[Player] = FakeHost.PlayerPose;
            foreach (var (id, name, north) in new[] { (A, "Drudge Slinker", 5.0), (B, "Drudge Prowler", 10.0) })
            {
                FakeHost.Names[id] = name;
                FakeHost.Positions[id] = (Lb | 0x1C, 96f, (float)(96 + north), 0f);
                FakeHost.ItemTypes[id] = 0x10;
            }
            FakeHost.Names[WandObj] = "Ivory Wand"; FakeHost.ItemTypes[WandObj] = 0x8000;
            FakeHost.CombatModeValue = CombatMode.Magic;
            FakeHost.WeaponCalls = true;
            var host = FakeHost.Create(Player);
            var cache = FakeHost.MakeCache(host, Player, new[] { A, B, WandObj, Blade });
            Cm = new CombatManager(host, S, cache);
            Cm.SetPlayerId(Player);
            Cm.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
            Cm.LosBlockedOverride = _ => false;
            var sm = new SpellManager(host, S);
            sm.InitializeNatively();
            sm.RefreshKnownSpells();
            Cm.SetSpellManager(sm);
            LastScan.SetValue(Cm, DateTime.MinValue);
            Cm.ScanNearbyTargets();
            Cm.activeTargetId = unchecked((int)A);
            Target = new WorldObject(unchecked((int)A), "Drudge Slinker");
        }

        public (uint Target, string Spell) Step()
        {
            int before = FakeHost.Casts.Count;
            _attack.Invoke(Cm, new object[] { Target });
            if (FakeHost.Casts.Count == before) return (0, "");
            var cast = FakeHost.Casts[^1];
            return (cast.Target, SpellTableStub.GetById(cast.SpellId)?.Name ?? "");
        }

        public void Chat(string line) => Cm.HandleChatForDebuffs(line);

        public List<string> Run(int max = 6)
        {
            var seen = new List<string>();
            for (int i = 0; i < max; i++)
            {
                var c = Step();
                if (c.Target == 0) break;
                seen.Add(c.Spell);
                if (c.Spell.StartsWith("Flame Bolt", StringComparison.Ordinal)) break;
                Chat($"You cast {c.Spell} on {FakeHost.Names[c.Target]}");
            }
            return seen;
        }

        public object? DetourField => typeof(CombatManager).GetField("_detourState", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Cm);
    }

    private static void CombatHoldsAttack()
    {
        var r = new Rig(on: true);
        r.Cm.DebuffDetour.Start(unchecked((int)A), unchecked((int)A), unchecked((int)WandObj), RynthClock.Now);
        Check.Eq(string.Join(", ", r.Run()), "Imperil Other VI, Fire Vulnerability Other VI",
            "during the detour: the target's debuffs, then nothing (no bolt with the debuff wand)");
        Check.Eq(r.Cm.LastCombatSkipReason, "debuff-wand-detour", "the held attack is recorded");

        var idle = new Rig(on: true);
        Check.Eq(string.Join(", ", idle.Run()), "Imperil Other VI, Fire Vulnerability Other VI, Flame Bolt VI",
            "no detour (the setting on, but in Magic with a wand): debuffs, then the bolt, as before");
    }

    private static void CombatChoosesWand()
    {
        var r = new Rig(on: true);
        string desired = "Auto";
        int normal = r.Cm.ChooseWeapon(r.Target, null, ref desired, out string normalSource);
        var d = r.Cm.DebuffDetour;
        d.Start(unchecked((int)A), unchecked((int)A), unchecked((int)WandObj), RynthClock.Now);
        desired = "Auto";
        int pick = r.Cm.ChooseWeapon(r.Target, null, ref desired, out string source);
        Check.Eq(pick, unchecked((int)WandObj), "to the wand: the weapon choice is the wand");
        Check.True(source.Contains("debuff wand"), "its source says so: " + source);
        d.Observe(unchecked((int)A), wandReady: true, weaponsReady: false, debuffWork: true, RynthClock.Now);
        pick = r.Cm.ChooseWeapon(r.Target, null, ref desired, out _);
        Check.Eq(pick, unchecked((int)WandObj), "casting: still the wand (no flip back mid-way)");
        d.Observe(unchecked((int)A), wandReady: true, weaponsReady: false, debuffWork: false, RynthClock.Now);
        desired = "Auto";
        pick = r.Cm.ChooseWeapon(r.Target, null, ref desired, out string back);
        Check.Eq(pick, normal, "casting done: the fight's own choice again");
        Check.Eq(back, normalSource, "with its own source");
    }

    private static void CombatBehindWall()
    {
        var start = typeof(CombatManager).GetMethod("TryStartDebuffDetour", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Rig Melee(bool wall)
        {
            var r = new Rig(on: true);
            r.S.MeleeThroughWalls = true;
            r.S.WieldUnlistedWandWhenNoneListed = true;
            r.S.DebuffWandSkipWhenHit = false;
            FakeHost.Names[Blade] = "Iron Sword"; FakeHost.ItemTypes[Blade] = 0x1;
            FakeHost.Equipped[Blade] = 0x100000;
            FakeHost.CombatModeValue = CombatMode.Melee;
            EquippedState.Invalidate();
            r.Cm.InHandOverride = () => unchecked((int)Blade);
            r.Cm.LosBlockedOverride = _ => wall;
            return r;
        }
        bool Start(Rig r) => (bool)start.Invoke(r.Cm, new object[] { r.Target, r.S.MonsterRules[0], "Fire" })!;

        var behind = Melee(wall: true);
        Check.False(Start(behind), "behind the wall: no detour");
        Check.False(behind.Cm.DebuffDetour.Active, "none under way");
        Check.True(FakeHost.Logs.Any(l => l.Contains("no detour") && l.Contains("a wall stands between")), "the log says why: " + string.Join(" | ", FakeHost.Logs.Where(l => l.Contains("[DebuffWand]"))));

        var open = Melee(wall: false);
        Check.True(Start(open), "in the open: the detour starts: " + string.Join(" | ", FakeHost.Logs.Where(l => l.Contains("[DebuffWand]"))));
        FakeHost.CombatModeValue = CombatMode.Magic;
        open.Cm.LosBlockedOverride = _ => true;
        Check.Eq(open.Step().Spell, "", "a wall by the time the wand is out: no debuff is cast");
        Check.Eq(open.Cm.DebuffDetour.Phase, DebuffWandDetour.Stage.ToWeapons, "and the weapons go back: " + open.Cm.DebuffDetourStatus());
    }

    private static void CombatOffUnchanged()
    {
        var r = new Rig(on: false);
        var tick = typeof(CombatManager).GetMethod("TickDebuffDetour", BindingFlags.NonPublic | BindingFlags.Instance)!;
        tick.Invoke(r.Cm, new object?[] { r.Target });
        tick.Invoke(r.Cm, new object?[] { null });
        Check.True(r.DetourField == null, "setting off: the detour is never even made");
        Check.Eq(string.Join(", ", r.Run()), "Imperil Other VI, Fire Vulnerability Other VI, Flame Bolt VI", "the fight as before");
        string desired = "Auto";
        int pick = r.Cm.ChooseWeapon(r.Target, null, ref desired, out string source);
        Check.True(pick != unchecked((int)WandObj) || !source.Contains("debuff wand"), "the weapon choice as before");
        Check.True(r.DetourField == null, "and still nothing made");
        Check.False(FakeHost.Logs.Any(l => l.StartsWith("[DebuffWand]", StringComparison.Ordinal)), "nothing logged");
    }

    private static void Settings()
    {
        var fresh = new LegacyUiSettings();
        Check.True(fresh.DebuffWithWandInMelee, "Swap to a wand for debuffs: on by default");
        Check.True(fresh.DebuffWandSkipWhenHit, "Not while a monster is hitting you: on by default");
        Check.False(fresh.BuffWandPrefersDefense, "Buff with the best melee-defense wand: off by default");
        var old = System.Text.Json.JsonSerializer.Deserialize("{\"MonsterRange\":7}", RynthAiJsonContext.Default.LegacyUiSettings);
        Check.True(old != null && old.DebuffWithWandInMelee && old.DebuffWandSkipWhenHit && !old.BuffWandPrefersDefense,
            "a profile saved before them loads them as on, on, off");
        var saved = System.Text.Json.JsonSerializer.Serialize(new LegacyUiSettings { DebuffWithWandInMelee = true, DebuffWandSkipWhenHit = false, BuffWandPrefersDefense = true },
            RynthAiJsonContext.Default.LegacyUiSettings);
        var back = System.Text.Json.JsonSerializer.Deserialize(saved, RynthAiJsonContext.Default.LegacyUiSettings);
        Check.True(back != null && back.DebuffWithWandInMelee && !back.DebuffWandSkipWhenHit && back.BuffWandPrefersDefense, "saved and loaded with the profile");

        var copy = typeof(LegacyDashboardRenderer).GetMethod("CopySettings", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dst = new LegacyUiSettings();
        copy.Invoke(null, new object[] { new LegacyUiSettings { DebuffWithWandInMelee = true, DebuffWandSkipWhenHit = false, BuffWandPrefersDefense = true }, dst });
        Check.True(dst.DebuffWithWandInMelee && !dst.DebuffWandSkipWhenHit && dst.BuffWandPrefersDefense, "a profile's values are copied");

        var s = new LegacyUiSettings { DebuffWithWandInMelee = true, BuffWandPrefersDefense = true };
        var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
        typeof(LegacyDashboardRenderer).GetField("_profileLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dash, true);
        typeof(LegacyDashboardRenderer).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(dash, s);
        typeof(LegacyDashboardRenderer).GetField("_advancedSettingsUi", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(dash, new LegacyAdvancedSettingsUi(s));
        var sent = System.Text.Json.JsonSerializer.Deserialize(dash.BuildSettingsJson(), RynthAiJsonContext.Default.SettingsBridgePayload);
        Check.True(sent != null && sent.DebuffWithWandInMelee == true && sent.DebuffWandSkipWhenHit == true && sent.BuffWandPrefersDefense == true,
            "sent to the engine's Settings window");
        dash.ApplySettingsJson("{\"PatrolOnLogin\":false}");
        Check.True(s.DebuffWithWandInMelee && s.DebuffWandSkipWhenHit && s.BuffWandPrefersDefense, "an engine without the rows leaves them alone");
        dash.ApplySettingsJson("{\"DebuffWithWandInMelee\":false,\"DebuffWandSkipWhenHit\":false,\"BuffWandPrefersDefense\":false}");
        Check.False(s.DebuffWithWandInMelee || s.DebuffWandSkipWhenHit || s.BuffWandPrefersDefense, "the rows' ticks set them");
    }
}
