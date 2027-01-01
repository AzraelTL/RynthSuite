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
        if (arg is "local" or "clients")
        {
            string how = parts.Length > 3 ? parts[3].Trim().ToLowerInvariant() : "";
            bool? loc = how switch { "" or "toggle" => !s.HealLocalClients, "on" or "1" or "true" => true, "off" or "0" or "false" => false, _ => null };
            if (loc is not bool lv) { ReplyFail($"[RynthAi] Heal Others: unknown '{how}'. Usage: /ra healothers local [on|off] (now {(s.HealLocalClients ? "on" : "off")})."); return; }
            s.HealLocalClients = lv;
            _dashboard?.SaveSettings();
            ReplyOk(lv ? $"[RynthAi] Also heal my other clients: on. Characters in other game clients on this computer are helped like fellowship members{(s.HealOthersOn ? "" : " (Heal Others itself is OFF: /ra healothers on)")}."
                       : "[RynthAi] Also heal my other clients: off. Only fellowship members are helped.");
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

    // ── Also heal my other clients (Combat/LocalClientVitals.cs) ─────────────────────────────

    private long _localVitalsAt;
    private bool _localVitalsOut;
    private static readonly int LocalVitalsPid = Environment.ProcessId;

    /// <summary>
    /// Twice a second: this character's vitals out to the other clients on this computer (always, so a
    /// healer in another client can see it), and, with Heal Others and "Also heal my other clients" on,
    /// theirs in to Heal Others. Logged out: this client's entry is withdrawn.
    /// </summary>
    private void TickLocalVitals()
    {
        long tick = Environment.TickCount64;
        if (tick < _localVitalsAt) return;
        _localVitalsAt = tick + LocalClientVitals.PublishEveryMs;
        var store = LocalClientVitals.Store;
        if (!_loginComplete || _playerId == 0)
        {
            if (_localVitalsOut) { _localVitalsOut = false; store.Withdraw(LocalVitalsPid); }
            return;
        }
        long wall = LocalClientVitals.WallMs();
        var v = _vitals;
        if (v.MaxHealth > 0)
        {
            store.Publish(LocalVitalsPid, new LocalVital(_playerId, CurrentCharacterName(), v.MaxHealth, v.CurrentHealth,
                v.MaxStamina, v.CurrentStamina, v.MaxMana, v.CurrentMana), wall);
            _localVitalsOut = true;
        }
        var bm = _buffManager;
        var s = _dashboard?.Settings;
        if (bm == null || s == null) return;
        if (s.HealLocalClients && s.HealOthersOn && s.IsMacroRunning)
            bm.SetLocalClients(store.ReadOthers(LocalVitalsPid, wall, LocalClientVitals.MaxAgeMs), RynthClock.Now);
        else if (bm.Locals.Count > 0)
            bm.Locals.Clear();
    }
}
