// ─────────────────────────────────────────────────────────────────────────────
//  No kit while Healing isn't trained (report R-20261208-195041-e555).
//
//  ACE refuses every kit (health, stamina and mana) when the user's Healing skill is under Trained
//  (Healer.cs, WeenieError.YouArentTrainedInHealing, UseDone 0x4FC). The heal chain still picked the
//  kit: Kit Min Success % skipped it (2% at skill 28), then the last resort used it anyway when no
//  spell or potion could heal, and the server refused it. Nothing healed.
//
//  So: with Healing known to be untrained (CharacterSkills: training under 2, UNTRAINED = 1) no kit
//  is picked, counted as a heal (the vital wand gate, the HP failsafe, Stamina to Mana's floor) or
//  used as the last resort; the why is "Healing isn't trained" and the chain goes on to the spell and
//  the potion. An unknown skill (no skill data yet: CharacterSkills answers its capable stub, trained)
//  keeps the old behaviour.
//
//  A kit refused with UseDone 0x4FC also stops kits until Healing's training reads something else
//  than it did at the refusal (or the session ends): a stale or unknown skill read can't loop a kit
//  the server has already said no to.
// ─────────────────────────────────────────────────────────────────────────────
using System;

namespace RynthCore.Plugin.RynthAi;

public partial class BuffManager
{
    /// <summary>ACE WeenieError.YouArentTrainedInHealing: the UseDone error for any kit with Healing untrained.</summary>
    internal const uint KitErrorHealingUntrained = 0x4FC;

    /// <summary>The why kits give while Healing is known to be untrained.</summary>
    internal const string KitWhyHealingUntrained = "Healing isn't trained";

    // Healing's training read when the server refused a kit with 0x4FC; null = no such refusal.
    private int? _kitHealingRefusedTraining;
    // The last block reason logged ("" = kits allowed), so each change is logged once, not every tick.
    private string _kitSkillBlockLogged = "";

    /// <summary>Healing's training (1 untrained, 2 trained, 3 specialized); -1 with no skill reader at all.</summary>
    private int HealingTraining() => _charSkills == null ? -1 : _charSkills[AcSkillType.Healing].Training;

    /// <summary>
    /// Why no kit may be used now, or null: Healing untrained, or a 0x4FC refusal with Healing's
    /// training unchanged since. Logs each change of the answer once.
    /// </summary>
    private string? KitSkillBlock()
    {
        int training = HealingTraining();
        string? why = null;
        if (_kitHealingRefusedTraining is int refusedAt)
        {
            if (training == refusedAt) why = $"{KitWhyHealingUntrained} (the server refused a kit, 0x{KitErrorHealingUntrained:X})";
            else _kitHealingRefusedTraining = null;   // the training changed: the refusal no longer says anything
        }
        if (why == null && training >= 0 && training < 2) why = KitWhyHealingUntrained;

        string now = why ?? "";
        if (now != _kitSkillBlockLogged)
        {
            _host.Log(why != null
                ? $"[RynthAi] Vitals: no healing, stamina or mana kit is used: {why}. Spells and potions heal instead."
                : $"[RynthAi] Vitals: Healing reads trained (training {training}): kits may be used again.");
            _kitSkillBlockLogged = now;
        }
        return why;
    }

    /// <summary>A kit was refused with <paramref name="err"/>: 0x4FC stops kits until Healing's training changes.</summary>
    private void NoteKitRefusedSkill(uint err)
    {
        if (err != KitErrorHealingUntrained) return;
        _kitHealingRefusedTraining = HealingTraining();
        KitSkillBlock();   // logs the block once
    }
}
