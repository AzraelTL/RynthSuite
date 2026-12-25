using System;
using RynthCore.PluginSdk.Net;

namespace RynthCore.Plugin.RynthAi;

// Heal Others (2026-12-14): the fellowship members' vitals come from the server's fellowship game
// events (subscribed in Initialize, delivered through PluginExports.OnServerMessage on the pump
// thread) into BuffManager.Fellows; BuffManager.HealOthers.cs casts. Command:
//
//   /ra healothers [on|off|status]    the switch (no argument: toggle); status lists the members
//
// The lines are the Recharge Helper settings (Heal / Re-stam / Infuse Others At), also /vt opt
// recharge-helper-hitp|stam|mana and the meta options HealOthersOn, HealOthersRange, InfuseOthersMinOwnMana.
public sealed partial class RynthAiPlugin
{
    /// <summary>The members and their vitals from one fellowship game event (NoteFellowshipEvent, RynthAiPlugin.Fellowship.cs).</summary>
    private void NoteFellowVitals(uint eventType, ReadOnlySpan<byte> body)
    {
        var book = _buffManager?.Fellows;
        if (book == null) return;
        DateTime now = RynthClock.Now;
        switch (eventType)
        {
            case GameEventType.FellowshipFullUpdate:
                if (FellowshipFullUpdate.TryParse(body, out var full))
                {
                    var list = new System.Collections.Generic.List<(uint, string, uint, uint, uint, uint, uint, uint)>(full.Fellows.Count);
                    foreach (Fellow f in full.Fellows)
                        list.Add((f.Id, f.Name, f.MaxHealth, f.MaxStamina, f.MaxMana, f.Health, f.Stamina, f.Mana));
                    book.SetAll(list, now);
                }
                break;
            case GameEventType.FellowshipUpdateFellow:
                if (FellowshipUpdateFellow.TryParse(body, out var one))
                {
                    Fellow f = one.Fellow;
                    book.Update(f.Id, f.Name, f.MaxHealth, f.MaxStamina, f.MaxMana, f.Health, f.Stamina, f.Mana, now);
                }
                break;
            case GameEventType.FellowshipQuit:
            case GameEventType.FellowshipDismiss:
                if (FellowshipMemberLeft.TryParse(body, eventType == GameEventType.FellowshipDismiss, out var left))
                {
                    // Our own quit or dismissal ends the fellowship for us.
                    if (left.FellowId == Host.GetPlayerId()) book.Clear();
                    else book.Remove(left.FellowId);
                }
                break;
            case GameEventType.FellowshipDisband:
                book.Clear();
                break;
        }
    }

    private void HandleHealOthersCommand(string[] parts)
    {
        var s = _dashboard?.Settings;
        if (s == null || _buffManager == null) { ReplyFail("[RynthAi] Heal Others: not logged in yet."); return; }
        string arg = parts.Length > 2 ? parts[2].Trim().ToLowerInvariant() : "";
        if (arg is "status" or "list" or "?")
        {
            ChatLine("[RynthAi] " + _buffManager.HealOthersStatus());
            return;
        }
        bool? on = arg switch { "" or "toggle" => !s.HealOthersOn, "on" or "1" or "true" => true, "off" or "0" or "false" => false, _ => null };
        if (on is not bool value)
        {
            ReplyFail($"[RynthAi] Heal Others: unknown '{arg}'. Usage: /ra healothers [on|off|status] (now {(s.HealOthersOn ? "on" : "off")}).");
            return;
        }
        s.HealOthersOn = value;
        _dashboard?.SaveSettings();
        ReplyOk($"[RynthAi] Heal Others {(value ? "on" : "off")}: fellowship members get Heal Other under {s.HealOthersAt}%, " +
                $"Revitalize Other under {s.RestamOthersAt}%, Infuse Mana Other under {s.InfuseOthersAt}% (0 = that one off), within {s.HealOthersRange} m.");
    }
}
