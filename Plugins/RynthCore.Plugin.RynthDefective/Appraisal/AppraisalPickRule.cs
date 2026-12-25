// ============================================================================
//  RynthDefective - Appraisal/AppraisalPickRule.cs
//  Which of the player's picks the Appraisal window takes (pure; the tests run
//  it without a client).
//
//  The engine reports every pick (plugin API v100 GetPlayerPick): a selection
//  of the player's own, a middle-click, or the player's Appraise hotkey
//  (Settings > Hotkeys, "Appraise the selected / hovered object"). This plugin
//  decides what each does. The middle-click is the trigger by default; a player
//  who maps the middle button to something else in AC (autorun: a 2026-12-11
//  Discord request) sets the trigger to None and appraises with a key instead.
// ============================================================================

using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthDefective.Appraisal;

/// <summary>What opens the Appraisal window on the object under the mouse (kept per character, "appraisalTrigger").</summary>
public enum AppraisalTrigger
{
    /// <summary>A middle-click on something (the default, and what a file from before reads as).</summary>
    MiddleClick = 0,
    /// <summary>No mouse trigger: a middle-click is left alone; the Appraise hotkey still works.</summary>
    None = 1,
}

internal static class AppraisalPickRule
{
    /// <summary>What the window does with a pick: take it (show that object), and open the window if it is shut.</summary>
    internal readonly record struct Decision(bool Take, bool Open);

    private static readonly Decision Ignore = new(false, false);

    /// <summary>
    /// Selected: taken unless pinned, never opens the window. MiddleClick: taken and opens it, only with
    /// the Middle click trigger. Hotkey: always taken and opens it (the player asked by key; a pin
    /// doesn't stop it). Anything else (a kind from a newer engine): ignored.
    /// </summary>
    public static Decision Decide(RynthPickKind kind, bool pinned, AppraisalTrigger trigger) => kind switch
    {
        RynthPickKind.Selected => pinned ? Ignore : new Decision(true, false),
        RynthPickKind.MiddleClick => trigger == AppraisalTrigger.MiddleClick ? new Decision(true, true) : Ignore,
        RynthPickKind.Hotkey => new Decision(true, true),
        _ => Ignore,
    };

    /// <summary>The settings list, in <see cref="AppraisalTrigger"/> order.</summary>
    public static readonly string[] Names = { "Middle click", "None (a key only)" };

    /// <summary>What changes a pinned window: "a middle-click or your Appraise key" / "your Appraise key".</summary>
    public static string PinnedBy(AppraisalTrigger trigger) =>
        trigger == AppraisalTrigger.MiddleClick ? "a middle-click or your Appraise key" : "your Appraise key";

    /// <summary>"/rdef appraisal trigger middle | none": the trigger typed, or false.</summary>
    public static bool TryParse(string? text, out AppraisalTrigger trigger)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "middle": case "middleclick": case "middle-click": case "mouse": case "on":
                trigger = AppraisalTrigger.MiddleClick; return true;
            case "none": case "key": case "off": case "hotkey":
                trigger = AppraisalTrigger.None; return true;
            default:
                trigger = AppraisalTrigger.MiddleClick; return false;
        }
    }

    /// <summary>Where to bind the key (the engine's hotkeys).</summary>
    public const string HotkeyHint =
        "To appraise with a key: RynthCore Settings > Hotkeys, action \"Appraise the selected / hovered object\" " +
        "(the object under the mouse, else your selection).";
}
