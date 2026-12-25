using System;

namespace RynthCore.Plugin.RynthAi;

// The chat commands of two settings (2026-11-29), both off by default, both also ticks in
// Settings (Combat > Debuffs With a Weapon, Buffing):
//
//   /ra debuffwand [on|off]          Swap to a wand for debuffs (no argument: toggle)
//   /ra debuffwand hit [on|off]      ... not while a monster is hitting you (no argument: toggle)
//   /ra debuffwand status            the settings, the wand it would take and the detour's state
//   /ra buffwanddefense [on|off]     Buff with the best melee-defense wand (no argument: toggle)
//   /ra buffwanddefense status       the setting and the wand buffing would take out now
//
// Every form answers in chat (CommandReply: quiet when a meta sent it and it worked). The verbs are in
// TryHandleVTankHotkeyCommand's switch (RynthAiPlugin.VTankHotkeys.cs), beside /ra debuffall.
public sealed partial class RynthAiPlugin
{
    /// <summary>"on", "off", a toggle (empty or "toggle"), or null for anything else.</summary>
    private static bool? OnOffArg(string arg, bool now) => arg switch
    {
        "" or "toggle" => !now,
        "on" or "1" or "true" => true,
        "off" or "0" or "false" => false,
        _ => null,
    };

    private string WandLine(int id)
    {
        if (id == 0) return "none (no listed caster is carried and wieldable)";
        string name = WeaponNames.For(Host, null, id, "?");
        double def = 1.0;
        try { if (Host.HasGetObjectDoubleProperty && Host.TryGetObjectDoubleProperty(unchecked((uint)id), 29, out double v)) def = v; }
        catch { def = 1.0; }
        double bonus = WandRanking.DefenseBonus(def);
        return $"0x{(uint)id:X8} '{name}' (melee defense {(bonus > 0 ? $"+{bonus * 100:0.#}%" : "none known")})";
    }

    private void HandleDebuffWandCommand(string[] parts)
    {
        var dash = _dashboard;
        var s = dash?.Settings;
        if (s == null) { ReplyFail("[RynthAi] Settings not ready."); return; }
        string arg = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";

        if (arg == "status")
        {
            int wand = _combatManager?.FindDebuffWand() ?? 0;
            ReplyOk($"[RynthAi] Swap to a wand for debuffs: {(s.DebuffWithWandInMelee ? "on" : "off")}; not while a monster is hitting you: " +
                    $"{(s.DebuffWandSkipWhenHit ? "on" : "off")}; wand: {WandLine(wand)}; detour: {_combatManager?.DebuffDetourStatus() ?? "combat not ready"}.");
            return;
        }

        if (arg == "hit")
        {
            string hitArg = parts.Length >= 4 ? parts[3].ToLowerInvariant() : "";
            if (OnOffArg(hitArg, s.DebuffWandSkipWhenHit) is not bool hitOn)
            {
                ReplyFail($"[RynthAi] Not while a monster is hitting you: unknown '{hitArg}'. Usage: /ra debuffwand hit [on|off] (now {(s.DebuffWandSkipWhenHit ? "on" : "off")}).");
                return;
            }
            s.DebuffWandSkipWhenHit = hitOn;
            dash!.SaveSettings();
            ReplyOk(hitOn ? "[RynthAi] Swap to a wand for debuffs: not while a monster is hitting you (on): the detour waits until nothing is on you."
                          : "[RynthAi] Swap to a wand for debuffs: also while a monster is hitting you (off).");
            return;
        }

        if (OnOffArg(arg, s.DebuffWithWandInMelee) is not bool on)
        {
            ReplyFail($"[RynthAi] Swap to a wand for debuffs: unknown '{arg}'. Usage: /ra debuffwand [on|off|status|hit on|off] (now {(s.DebuffWithWandInMelee ? "on" : "off")}).");
            return;
        }
        s.DebuffWithWandInMelee = on;
        dash!.SaveSettings();
        ReplyOk(on ? "[RynthAi] Swap to a wand for debuffs: on (with a melee weapon or launcher in hand, a monster's due debuffs are cast with the wand, then the weapons go back; once per monster a fight)."
                   : "[RynthAi] Swap to a wand for debuffs: off (no debuffs with a weapon in hand).");
    }

    private void HandleBuffWandDefenseCommand(string[] parts)
    {
        var dash = _dashboard;
        var s = dash?.Settings;
        if (s == null) { ReplyFail("[RynthAi] Settings not ready."); return; }
        string arg = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";

        if (arg == "status")
        {
            int wand = _buffManager?.BuffWandChoice() ?? 0;
            ReplyOk($"[RynthAi] Buff with the best melee-defense wand: {(s.BuffWandPrefersDefense ? "on" : "off")}; buffing would take out {WandLine(wand)}.");
            return;
        }

        if (OnOffArg(arg, s.BuffWandPrefersDefense) is not bool on)
        {
            ReplyFail($"[RynthAi] Buff with the best melee-defense wand: unknown '{arg}'. Usage: /ra buffwanddefense [on|off|status] (now {(s.BuffWandPrefersDefense ? "on" : "off")}).");
            return;
        }
        s.BuffWandPrefersDefense = on;
        dash!.SaveSettings();
        ReplyOk(on ? "[RynthAi] Buff with the best melee-defense wand: on (buffing takes out the listed caster with the highest melee defense bonus)."
                   : "[RynthAi] Buff with the best melee-defense wand: off (the first listed caster).");
    }
}
