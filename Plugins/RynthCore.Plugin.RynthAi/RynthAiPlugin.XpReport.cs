using System;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

// /ra xp [level]  (also /ub xp): the session's experience in chat, like Virindi's report:
//
//   You've made 5,166,609,103 XP in 00:06:21 for 48,772,677,387 XP/hour (5min 53,367,141,336 XP/hour).
//   1,234,567 XP to reach level 275, ETA 00:01:30.
//
// The numbers are the Mini Remote's session (SessionStats, the one the Tracker panel shows too), so
// Reset on either starts it over. A line only you see; it is not said to anyone. The XP to the next
// level (or to [level]) uses the retail chart and, past 275, DreamWeave's curve (XpReport.cs).
public sealed partial class RynthAiPlugin
{
    private const uint XpReportIntLevel = 25;          // PropertyInt Level
    private const uint XpReportInt64TotalXp = 1;       // PropertyInt64 TotalExperience

    private void HandleXpReportCommand(string[] parts, int argIndex)
    {
        int target = 0;
        if (parts.Length > argIndex)
        {
            string arg = parts[argIndex].Trim();
            if (arg.Length > 0 && (!int.TryParse(arg, out target) || target < 2 || target > LevelXp.MaxLevel))
            {
                ReplyFail($"[RynthAi] XP report: '{arg}' is not a level. Usage: /ra xp [level] (2 to {LevelXp.MaxLevel}).");
                return;
            }
        }

        var tracker = _sessionStats;
        if (tracker == null || !tracker.Active)
        {
            ReplyFail("[RynthAi] XP report: no session is running yet (log in first).");
            return;
        }

        uint pid = Host.GetPlayerId();
        int level = 0;
        long totalXp = 0;
        if (pid != 0 && Host.TryGetObjectIntProperty(pid, XpReportIntLevel, out int lv) && lv > 0) level = lv;
        if (pid != 0 && Host.HasGetObjectQuadProperty && Host.TryGetObjectQuadProperty(pid, XpReportInt64TotalXp, out long xp) && xp > 0)
            totalXp = xp;
        if (totalXp <= 0) level = 0;   // no experience reading: leave the level half out rather than guess

        ChatLine("[RynthAi] " + XpReport.Format(tracker.View, level, totalXp, target));
    }
}
