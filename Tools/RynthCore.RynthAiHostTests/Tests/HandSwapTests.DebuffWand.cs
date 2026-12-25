using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// "Swap to a wand for debuffs" (2026-11-29) against the simulated server above: both Hand Wraps in hand in
// Melee, the detour to the Sceptre and back. The detour's own rules are in DebuffWandTests.
internal static partial class HandSwapTests
{
    private const System.Reflection.BindingFlags DwNp = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

    /// <summary>A melee fight: Acid in the main hand, Frost in the off hand, Melee mode, the Sceptre in the pack.</summary>
    private static CombatRig DebuffWandRig(bool fastSwap, bool on)
    {
        var rig = FightRig();
        rig.C.SwapBurstEnabled = () => false;
        rig.S.FastWeaponSwap = fastSwap;
        rig.S.DebuffWithWandInMelee = on;
        FakeHost.Equipped.Clear();
        FakeHost.Equipped[Acid] = (uint)Melee;
        FakeHost.Equipped[Frost] = (uint)Off;
        FakeHost.CombatModeValue = CombatMode.Melee;
        EquippedState.Invalidate();
        return rig;
    }

    /// <summary>
    /// The heartbeat's hands-swap tick, the detour's tick, then combat's equip, every 25 ms (sim time) until
    /// <paramref name="until"/> holds; the sim time it did (-1 = not by <paramref name="toMs"/>).
    /// </summary>
    private static double DetourRun(CombatRig rig, double toMs, Func<bool> until)
    {
        var tick = typeof(CombatManager).GetMethod("TickRearmSwap", DwNp)!;
        var detour = typeof(CombatManager).GetMethod("TickDebuffDetour", DwNp)!;
        var equip = typeof(CombatManager).GetMethod("EquipWeaponAndSetStance", DwNp)!;
        for (; rig.SimMs <= toMs; rig.SimMs += 25)
        {
            rig.Sv.Answer(rig.SimMs);
            tick.Invoke(rig.C, null);
            detour.Invoke(rig.C, new object?[] { rig.Target });
            if (until()) return rig.SimMs;
            equip.Invoke(rig.C, new object[] { rig.Target, "Auto" });
            rig.Sv.Observe(rig.SimMs);
        }
        return -1;
    }

    private static string DetourTrail() => string.Join(" | ", FakeHost.Logs.Where(l => l.Contains("[EquipDiag]") || l.Contains("[DebuffWand]")).TakeLast(24));

    private static void DebuffWandRoundTrip()
    {
        try
        {
            var rig = DebuffWandRig(fastSwap: true, on: true);
            var d = rig.C.DebuffDetour;
            d.Start(rig.Target.Id, rig.Target.Id, I(Sceptre), RynthClock.Now);

            // Leg 1: the Hand Wraps out through peace, the Sceptre in, Magic.
            double wandAt = DetourRun(rig, 4000, () => d.Phase != DebuffWandDetour.Stage.ToWand);
            Check.True(wandAt > 0, "the wand in hand and Magic within 4 s: " + DetourTrail());
            Check.Eq(FakeHost.CombatModeRequests.FirstOrDefault(), CombatMode.NonCombat, "peace first: " + string.Join(",", FakeHost.CombatModeRequests));
            Check.True(FakeHost.Moves.Select(m => m.Id).OrderBy(i => i).SequenceEqual(new[] { Acid, Frost }), "both Hand Wraps into the pack: "
                + string.Join(",", FakeHost.Moves.Select(m => $"{m.Id:X8}")));
            Check.True(FakeHost.Wields.Count == 1 && FakeHost.Wields[0] == (Sceptre, (uint)Held), "the Sceptre into the Held slot");
            Check.Eq(rig.Sv.RefusedWields, 0, "no wield refused (the hands were empty)");
            Check.False(FakeHost.Uses.Any(), "no client use (it can't wield a caster over a weapon on ACE)");
            Check.True(FakeHost.CombatModeRequests.Contains(CombatMode.Magic), "then Magic");

            // No debuff work in this rig (no spells): casting ends at once and the weapons go back.
            double backAt = DetourRun(rig, 9000, () => d.Phase == DebuffWandDetour.Stage.Idle);
            Check.True(backAt > 0, "the weapons back and Melee: " + DetourTrail());
            Check.True(FakeHost.Equipped.TryGetValue(Acid, out uint am) && (am & (uint)Melee) != 0
                       && FakeHost.Equipped.TryGetValue(Frost, out uint fm) && (fm & (uint)Off) != 0,
                "both Hand Wraps in hand again: " + string.Join(",", FakeHost.Equipped.Select(kv => $"{kv.Key:X8}@{kv.Value:X}")));
            Check.False(FakeHost.Equipped.ContainsKey(Sceptre), "the Sceptre in the pack");
            Check.Eq(FakeHost.CombatModeValue, CombatMode.Melee, "in Melee mode");
            Check.Eq(string.Join(",", FakeHost.CombatModeRequests), "1,8,1,2", "peace, Magic, peace, Melee: one leg each, nothing queued behind another");
            Check.True(rig.Logged("[DebuffWand] detour over after"), "logged: " + DetourTrail());
            Check.Eq(rig.Gate.HeldBy, "", "the gate is free");
            Console.WriteLine($"          (simulated: the wand in hand and Magic {wandAt:0} ms in, the weapons back and Melee {backAt:0} ms in; no casting time counted)");

            // The detour's swaps weren't recorded: the next fight's swap back to the Sceptre isn't held for flip-flop.
            var step = rig.C.SwapTracker.Next(I(Sceptre), I(Acid), RynthClock.Now, forKey: rig.Target.Id);
            Check.Eq(step, WeaponSwapTracker.Step.Swap, "no 'just swapped away from it' left behind: " + rig.C.SwapTracker.HoldReason);
        }
        finally { ActionPacer.Enabled = false; EquippedState.Clock = null; EquippedState.Invalidate(); }
    }

    private static void DebuffWandLegsWithoutFastSwap()
    {
        try
        {
            var rig = DebuffWandRig(fastSwap: false, on: true);
            var d = rig.C.DebuffDetour;
            d.Start(rig.Target.Id, rig.Target.Id, I(Sceptre), RynthClock.Now);
            double wandAt = DetourRun(rig, 4000, () => d.Phase != DebuffWandDetour.Stage.ToWand);
            Check.True(wandAt > 0, "Fast Weapon Swap off: the wand still comes out: " + DetourTrail());
            Check.Eq(FakeHost.CombatModeRequests.FirstOrDefault(), CombatMode.NonCombat, "through peace");
            Check.False(FakeHost.Uses.Any(), "no client use");
            double backAt = DetourRun(rig, 9000, () => d.Phase == DebuffWandDetour.Stage.Idle);
            Check.True(backAt > 0 && FakeHost.CombatModeValue == CombatMode.Melee, "and the weapons go back the same way: " + DetourTrail());
        }
        finally { ActionPacer.Enabled = false; EquippedState.Clock = null; EquippedState.Invalidate(); }

        try
        {
            // The setting off: the equip keeps the Hand Wraps (nothing moves); there is no detour to tick.
            var off = DebuffWandRig(fastSwap: true, on: false);
            double ready = DetourRun(off, 500, () => false);
            Check.Eq(ready, -1.0, "(the loop ran its course)");
            Check.Eq(FakeHost.Moves.Count + FakeHost.Wields.Count + FakeHost.Uses.Count, 0, "setting off: no item moves, wields or uses");
            Check.False(FakeHost.CombatModeRequests.Any(), "and no stance request");
            Check.True(typeof(CombatManager).GetField("_detourState", DwNp)!.GetValue(off.C) == null, "no detour made");
        }
        finally { ActionPacer.Enabled = false; EquippedState.Clock = null; EquippedState.Invalidate(); }
    }
}
