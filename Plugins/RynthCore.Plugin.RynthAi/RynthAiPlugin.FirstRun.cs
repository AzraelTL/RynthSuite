// ============================================================================
//  RynthAi - RynthAiPlugin.FirstRun.cs
//  The first-run setup window (LegacyUi/FirstRunSetup.cs, 2026-12-15). The tick opens it once,
//  a few seconds after login, once the pack has loaded, on a profile without FirstRunSetupDone
//  when the character has no profile of its own name yet; /ra setup opens it any time. The
//  render thread draws it; Done and Skip are applied on the tick. Nothing starts.
// ============================================================================
using System;
using System.Linq;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private readonly FirstRunSetupWindow _firstRunWindow = new();
    private volatile FirstRunAnswers? _firstRunAnswers;   // non-null = the window is open
    private volatile string[] _firstRunLoot = Array.Empty<string>();
    private bool _firstRunOffered;                        // tick: offered this login already

    /// <summary>Plugin tick: open the window once per login on a character that hasn't had it.</summary>
    private void TickFirstRun()
    {
        var dash = _dashboard;
        if (_firstRunOffered || dash == null || string.IsNullOrEmpty(dash.CharFolder)) return;
        double since = (RynthClock.Now - _loginCompletedAt).TotalSeconds;
        // The pack is read for the weapons and kits: wait for the new-profile pack check (up to a minute).
        if (since < 5 || (!dash.Settings.ProfileItemsChecked && since < 60)) return;
        _firstRunOffered = true;
        if (!dash.Settings.FirstRunSetupDone && !dash.HasFirstRunProfile) OpenFirstRunSetup();
    }

    /// <summary>Plugin tick (also /ra setup): the window, with answers guessed from the character.</summary>
    private void OpenFirstRunSetup()
    {
        var dash = _dashboard;
        if (dash == null) return;
        var skills = _charSkills;
        int me = unchecked((int)_playerId);
        var pack = _objectCache?.GetDirectInventory(forceRefresh: true).Select(w => (w, me != 0 && w.Wielder == me)).ToList()
                   ?? new();
        _firstRunLoot = dash.LootProfileNames();
        var a = FirstRunSetup.Guess(sk =>
        {
            if (skills == null) return (0, 0);
            var info = skills[sk];
            return (info.Training, info.Buffed);
        }, dash.Settings, pack);
        a.ProfileName = dash.FirstRunProfileName;
        _firstRunAnswers = a;
    }

    /// <summary>Render thread, inside OnRender / OnRenderOverlay.</summary>
    private void RenderFirstRunSetup()
    {
        if (_firstRunAnswers is not { } a) return;
        if (!_firstRunWindow.Render(a, _firstRunLoot, out bool done)) return;
        _firstRunAnswers = null;
        QueueDashAction(() => FinishFirstRunSetup(a, done));
    }

    /// <summary>Plugin tick: Done saves the answers as the character's own profile; Skip only sets the flag.</summary>
    private void FinishFirstRunSetup(FirstRunAnswers a, bool done)
    {
        var dash = _dashboard;
        if (dash == null) return;
        if (!done)
        {
            dash.Settings.FirstRunSetupDone = true;
            dash.SaveSettings();
            ChatLine("[RynthAi] Setup skipped. /ra setup opens it again.");
            return;
        }
        var r = dash.SaveFirstRunProfile(() =>
        {
            if (a.LootIdx != dash.Settings.LootProfileIdx) dash.SelectProfileAtIndex(1, a.LootIdx);
            FirstRunSetup.Apply(dash.Settings, a, (id, name) =>
            {
                var info = WeaponElementTracker.ReadFrom(Host, id, name);
                return (info.Element, info.Source);
            });
        });
        ChatLine(r.Ok ? $"[RynthAi] Setup saved as profile '{a.ProfileName}'. Press Run when ready." : r.Text);
    }
}
