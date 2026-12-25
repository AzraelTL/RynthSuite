using System;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

// RynthNav walking you to a place (/rnav go, a coordinate clicked in chat, the Atlas) and RynthAi's own walking
// (a nav route, a follow, the Outdoor Hunt's walks) both steered the character, and fought. RynthNav's walk wins:
// while it walks, RynthAi's nav waits, as it does for the walk back to your corpse. Fights, buffs and looting go
// on. When the walk ends (arrived, stopped, paused) the route carries on from its nearest waypoint - unless it is
// now farther off than Off Route Distance, when nav is switched off rather than run straight across the country
// to it. RynthNav says whether it walks through its RynthPluginGetWalkJson export; an older RynthNav without it
// never holds anything. RynthAi never waits forever: a reading not refreshed holds nothing, and a walk that
// hasn't moved you for RynthNavWalkStillMs is not believed until RynthNav stops saying it.
public sealed partial class RynthAiPlugin
{
    private const long RynthNavWalkReadMs = 500;
    private const long RynthNavWalkFreshMs = 5_000;
    internal const long RynthNavWalkStillMs = 60_000;
    private const double RynthNavWalkMovedMeters = 5.0;

    private long _rynthNavWalkReadAt = long.MinValue / 2;
    private bool _rynthNavWalking;       // RynthNav says it walks
    private bool _rynthNavWalkStuck;     // ...but hasn't moved you in RynthNavWalkStillMs
    private bool _rynthNavWalkOurs;      // RynthAi's own walk (back to your corpse): that ends its own way
    private long _rynthNavStillSince;
    private OutdoorHunt.Vec _rynthNavStillAt;

    /// <summary>Tests: whether RynthNav walks, instead of asking it.</summary>
    internal Func<bool>? RynthNavWalkingOverride;

    /// <summary>Tests: the clock the reading is timed by.</summary>
    internal Func<long> RynthNavWalkClock = () => Environment.TickCount64;

    /// <summary>RynthAi's own walking waits (read by <see cref="TickRynthNavWalk"/>).</summary>
    private bool RynthNavWalkHoldsNav
        => _rynthNavWalking && !_rynthNavWalkStuck && RynthNavWalkClock() - _rynthNavWalkReadAt < RynthNavWalkFreshMs;

    /// <summary>Each tick, ahead of the hunt and the arbiter: asks RynthNav (at most twice a second).</summary>
    private void TickRynthNavWalk(LegacyUiSettings settings)
    {
        long now = RynthNavWalkClock();
        if (now - _rynthNavWalkReadAt < RynthNavWalkReadMs) return;
        _rynthNavWalkReadAt = now;
        // In portal space the position says nothing: as it was until out of it.
        if (Host.HasIsPortaling && Host.IsPortaling()) { _rynthNavStillSince = now; return; }

        if (!ReadRynthNavWalking())
        {
            bool ended = _rynthNavWalking && !_rynthNavWalkStuck && !_rynthNavWalkOurs;
            _rynthNavWalking = _rynthNavWalkStuck = _rynthNavWalkOurs = false;
            if (ended) OnRynthNavWalkEnded(settings);
            return;
        }

        bool hasPosition = TryHuntPosition(out _, out OutdoorHunt.Vec me);
        if (OwnCorpseTravelHoldsNav) _rynthNavWalkOurs = true;
        if (!_rynthNavWalking)
        {
            _rynthNavWalking = true;
            _rynthNavStillSince = now;
            _rynthNavStillAt = me;
            if (!_rynthNavWalkOurs && settings.IsMacroRunning && settings.EnableNavigation
                && settings.CurrentRoute != null && settings.CurrentRoute.Points.Count > 0)
                ChatLine("[RynthAi] RynthNav is walking you to a place: RynthAi's nav route and hunt walks wait until it ends.");
            return;
        }
        if (_rynthNavWalkStuck) return;

        // Standing still for a fight, a corpse or a buff is no sign the walk is dead.
        bool busy = _activity is BotActivity.Combat or BotActivity.Looting or BotActivity.Buffing or BotActivity.Salvaging;
        if (busy || (hasPosition && me.FlatDistanceTo(_rynthNavStillAt) > RynthNavWalkMovedMeters))
        {
            _rynthNavStillAt = me;
            _rynthNavStillSince = now;
        }
        else if (now - _rynthNavStillSince >= RynthNavWalkStillMs)
        {
            _rynthNavWalkStuck = true;
            string line = $"[RynthAi] RynthNav says it is walking, but you haven't moved in {RynthNavWalkStillMs / 1000} s: RynthAi's nav carries on (/rnav stop ends RynthNav's walk).";
            Host.Log(line);
            if (settings.IsMacroRunning) ChatLine(line);
        }
    }

    private bool ReadRynthNavWalking()
    {
        if (RynthNavWalkingOverride != null) return RynthNavWalkingOverride();
        try
        {
            if (!Host.HasGetPluginExportJson) return false;
            string? json = Host.GetPluginExportJson(RynthNavPlugin, "RynthPluginGetWalkJson");
            return json != null && json.Contains("\"walking\":true", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private void OnRynthNavWalkEnded(LegacyUiSettings settings)
    {
        var navigation = _navigationEngine;
        // Macro or nav off: nothing is walked; the macro's start picks its own waypoint.
        if (navigation == null || !settings.IsMacroRunning || !settings.EnableNavigation) return;
        navigation.ResumeFromNearestWaypoint(always: true);
        // The hunt's walks are planned afresh by the hunt (TickOutdoorHunt), round obstacles.
        if (_hunt.Active) return;
        if (!navigation.RouteBeyondOffTrack(out double yd)) return;
        string line = $"[RynthAi] Your nav route is {yd:F0} yd from where RynthNav left you: nav switched off, so you aren't run straight at it. Turn Nav on to go anyway.";
        settings.EnableNavigation = false;
        settings.NavStatusLine = "Nav: off - the route is far from here";
        Host.Log(line);
        ChatLine(line);
    }
}
