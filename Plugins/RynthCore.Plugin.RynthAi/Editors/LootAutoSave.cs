// ============================================================================
//  RynthAi - Editors/LootAutoSave.cs (from RynthCore's Engine/UI/LootAutoSave.cs, 2026-12-10)
//
//  When the in-game Loot Editor saves on its own (2026-12-01, no Apply
//  button any more; #rynth-issues 11-30 "changing loot rule
//  does not require pressing apply"): a rule's edits go into the profile once
//  they have stood still AutoApplyMs, and a profile with changes not on disk
//  is written AutoSaveMs after it changed. Pure, so tools\LootPatternTextTests
//  compiles it; ImGui/Panels/LootEditorFace keeps the clocks.
// ============================================================================

namespace RynthCore.Plugin.RynthAi.Editors;

internal static class LootAutoSave
{
    /// <summary>A rule edit goes into the profile this long after its last change.</summary>
    public const long AutoApplyMs = 700;

    /// <summary>A profile with changes not on disk is written this long after it changed.</summary>
    public const long AutoSaveMs = 1500;

    /// <summary>
    /// Send the rule edit now: it differs from the profile's copy, has stood still <see cref="AutoApplyMs"/>,
    /// nothing is on its way, the profile can be written, and the plugin didn't refuse this very edit.
    /// </summary>
    public static bool ApplyNow(bool editDirty, long quietMs, bool awaiting, bool readOnly, bool sameAsRefused) =>
        editDirty && quietMs >= AutoApplyMs && !awaiting && !readOnly && !sameAsRefused;

    /// <summary>
    /// Write the profile now: it has changes not on disk for <see cref="AutoSaveMs"/>, it can be written, the
    /// file didn't change under it, nothing is on its way and no rule edit is still to go in first.
    /// </summary>
    public static bool SaveNow(bool profileDirty, long dirtyMs, bool readOnly, bool hasPath, bool changedOnDisk,
                               bool awaiting, bool ruleEditPending) =>
        profileDirty && dirtyMs >= AutoSaveMs && !readOnly && hasPath && !changedOnDisk && !awaiting && !ruleEditPending;
}
