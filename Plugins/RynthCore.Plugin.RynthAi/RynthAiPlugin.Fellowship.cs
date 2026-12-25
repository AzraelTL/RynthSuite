using System;
using RynthCore.PluginSdk.Net;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// The fellowship from the server's game events (subscribed in Initialize, delivered through PluginExports.OnServerMessage
/// on the pump thread): who leads it, for Follow; the members' vitals go to Heal Others (RynthAiPlugin.HealOthers.cs).
/// </summary>
public sealed partial class RynthAiPlugin
{
    /// <summary>The fellowship events RynthAi reads (added to the server-message interest).</summary>
    internal static readonly uint[] FellowshipEvents =
    {
        GameEventType.FellowshipFullUpdate, GameEventType.FellowshipUpdateFellow,
        GameEventType.FellowshipQuit, GameEventType.FellowshipDismiss, GameEventType.FellowshipDisband,
    };

    internal static bool IsFellowshipEvent(uint eventType) => Array.IndexOf(FellowshipEvents, eventType) >= 0;

    /// <summary>The fellowship's leader from the server's fellowship events (0: none), and whether one has come this login.</summary>
    private uint _fellowLeaderMsg;
    private bool _fellowMsgKnown;

    /// <summary>
    /// The fellowship leader's id, 0 when not in one. The same rule on every client: the server's fellowship events, which
    /// every client gets. Until the first one has come this login (RynthAi loaded with the character already in a
    /// fellowship), the retail client's memory where there is one (FellowshipTracker). rynth-host has no retail client
    /// memory, so there RynthAi always said "not in a fellowship" and follow-the-leader never started (12-17).
    /// </summary>
    internal uint FellowshipLeaderId()
    {
        if (_fellowMsgKnown) return _fellowLeaderMsg;
        int fromMemory = _fellowshipTracker?.IsInFellowship == true ? _fellowshipTracker.LeaderId : 0;
        return unchecked((uint)fromMemory);
    }

    /// <summary>A new login: the server sends the fellowship again if there is one.</summary>
    private void ForgetFellowshipEvents() { _fellowMsgKnown = false; _fellowLeaderMsg = 0; }

    /// <summary>One fellowship game event (PluginExports.OnServerMessage). Pump thread.</summary>
    internal void NoteFellowshipEvent(uint eventType, ReadOnlySpan<byte> body)
    {
        NoteFellowVitals(eventType, body);
        if (eventType == GameEventType.FellowshipFullUpdate && FellowshipFullUpdate.TryParse(body, out var whole))
            (_fellowLeaderMsg, _fellowMsgKnown) = (whole.Fellows.Count > 0 ? whole.LeaderId : 0, true);
        else if (eventType == GameEventType.FellowshipDisband) (_fellowLeaderMsg, _fellowMsgKnown) = (0, true);
        else if ((eventType == GameEventType.FellowshipQuit || eventType == GameEventType.FellowshipDismiss)
                 && FellowshipMemberLeft.TryParse(body, eventType == GameEventType.FellowshipDismiss, out var gone)
                 && gone.FellowId == Host.GetPlayerId())
            (_fellowLeaderMsg, _fellowMsgKnown) = (0, true);
    }
}
