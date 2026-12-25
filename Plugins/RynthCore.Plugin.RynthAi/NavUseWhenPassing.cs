// ============================================================================
//  NavUseWhenPassing.cs - Use When Passing (2026-12-09).
//
//  While a nav route runs, a listed object the route passes is used once: the Crystalline
//  dungeons' "Crystal" objects on the floor (used, they spawn monsters), levers, switches.
//  Settings > Navigation > Use When Passing: a comma-separated list of object names (the whole
//  name, any case; empty = off, the default) and a reach in yards (NavUseNames,
//  NavUseReachYards).
//
//  The rules:
//    * Only while nav owns the tick on a route (not a follow): combat, looting, buffing, doors
//      and the rest pause it as they pause nav (ActivityArbiter), so nothing is used mid-fight.
//    * The listed object nearest the character (flat distance) within the reach and about the
//      same height (MaxHeightDiff, so not one on the floor above or below) is picked.
//    * Nav stops, the use goes out when nothing else waits for the server (ActionPacer, at most
//      SendWaitMaxMs), and the route then waits until the server answers the use (ACE walks
//      the character to the object first), the object leaves, or WaitMs passes. Then it goes on.
//    * The same object is not used again for CooldownMs (whether or not the use went out), so
//      a crystal that stays put is not used on every pass and nav never loops on one.
//
//  A pure state machine on a passed-in clock: RynthAiPlugin.UseWhenPassing.cs feeds it the
//  game. Pure (System only): linked into Tools/RynthCore.RynthAiTests.
// ============================================================================
using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi;

/// <summary>An object in the landscape as Use When Passing sees it: global position in world units (metres).</summary>
internal readonly record struct PassingObject(int Id, string Name, double X, double Y, double Z);

/// <summary>What the caller does this tick (<see cref="NavUseWhenPassing.Step"/>).</summary>
internal enum PassingUseStep
{
    /// <summary>Nothing under way: nav goes on (and may scan for an object).</summary>
    None,
    /// <summary>An object is picked and nav is stopped: send the use now if the server is free.</summary>
    Send,
    /// <summary>The use went out: nav waits.</summary>
    Wait,
    /// <summary>The use is over (<see cref="NavUseWhenPassing.DoneWhy"/>): nav goes on.</summary>
    Done,
}

internal sealed class NavUseWhenPassing
{
    /// <summary>The same object is not used again for this long.</summary>
    public const long CooldownMs = 60_000;
    /// <summary>After the use goes out, the route waits at most this long (the client walks up and uses it).</summary>
    public const long WaitMs = 4_000;
    /// <summary>A picked object whose use can't go out this long (the server busy with something else) is let go.</summary>
    public const long SendWaitMaxMs = 2_000;
    /// <summary>How often the landscape is looked through.</summary>
    public const long ScanEveryMs = 500;
    /// <summary>Most height difference (world units, metres) to an object that counts as passed.</summary>
    public const double MaxHeightDiff = 3.0;

    public const float ReachYardsDefault = 5f, ReachYardsMin = 1f, ReachYardsMax = 20f;
    private const double YardsToMeters = 0.9144;
    /// <summary><see cref="DoneWhy"/> when the use never went out.</summary>
    public const string NotSentWhy = "the use couldn't go out";

    public static float ClampReach(float yards) =>
        float.IsNaN(yards) ? ReachYardsDefault : Math.Clamp(yards, ReachYardsMin, ReachYardsMax);

    /// <summary>The names in the setting, trimmed, empty ones dropped.</summary>
    public static List<string> ParseNames(string? text)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return names;
        foreach (string part in text.Split(','))
        {
            string n = part.Trim();
            if (n.Length > 0) names.Add(n);
        }
        return names;
    }

    /// <summary>The object's whole name is one of <paramref name="names"/>, any case.</summary>
    public static bool IsListed(string? name, IReadOnlyList<string> names)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (string n in names)
            if (string.Equals(name.Trim(), n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private readonly Dictionary<int, long> _usedAt = new();
    private PassingUseStep _state = PassingUseStep.None;
    private long _since;

    /// <summary>The object being used (0 = none).</summary>
    public int UsingId { get; private set; }
    public string UsingName { get; private set; } = string.Empty;
    /// <summary>Why the last use ended (<see cref="PassingUseStep.Done"/>).</summary>
    public string DoneWhy { get; private set; } = string.Empty;

    /// <summary>Used within the last <see cref="CooldownMs"/>.</summary>
    public bool UsedRecently(int id, long nowMs) =>
        _usedAt.TryGetValue(id, out long at) && nowMs - at < CooldownMs;

    /// <summary>
    /// The listed object to use from (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>):
    /// the nearest by flat distance within <paramref name="reachYards"/> and <see cref="MaxHeightDiff"/>,
    /// not used in the last minute. Null when none, or the list is empty (off).
    /// </summary>
    public PassingObject? Pick(IEnumerable<PassingObject> objects, string? names, float reachYards,
        double x, double y, double z, long nowMs, out double distance)
    {
        distance = 0;
        var list = ParseNames(names);
        if (list.Count == 0) return null;
        double best = ClampReach(reachYards) * YardsToMeters;
        PassingObject? pick = null;
        foreach (var o in objects)
        {
            if (!IsListed(o.Name, list) || UsedRecently(o.Id, nowMs)) continue;
            if (!double.IsFinite(o.X) || !double.IsFinite(o.Y) || !double.IsFinite(o.Z)) continue;
            if (Math.Abs(o.Z - z) >= MaxHeightDiff) continue;
            double d = Math.Sqrt((o.X - x) * (o.X - x) + (o.Y - y) * (o.Y - y));
            if (d <= best) { best = d; pick = o; }
        }
        if (pick != null) distance = best;
        return pick;
    }

    /// <summary>The picked object: nav stops for it. It counts as used from now (the cooldown starts).</summary>
    public void Begin(PassingObject o, long nowMs)
    {
        PruneUsed(nowMs);
        _usedAt[o.Id] = nowMs;
        UsingId = o.Id;
        UsingName = o.Name;
        DoneWhy = string.Empty;
        _state = PassingUseStep.Send;
        _since = nowMs;
    }

    /// <summary>The use went out.</summary>
    public void Sent(long nowMs)
    {
        if (_state != PassingUseStep.Send) return;
        _state = PassingUseStep.Wait;
        _since = nowMs;
    }

    /// <summary>
    /// This tick's step. <paramref name="gone"/>: the object left the world; <paramref name="answered"/>:
    /// the server answered the use. Done is returned once, then None.
    /// </summary>
    public PassingUseStep Step(long nowMs, bool gone, bool answered)
    {
        switch (_state)
        {
            case PassingUseStep.Send:
                if (gone) return Finish("it's gone");
                if (nowMs - _since >= SendWaitMaxMs) return Finish(NotSentWhy);
                return PassingUseStep.Send;
            case PassingUseStep.Wait:
                if (gone) return Finish("it's gone");
                if (answered) return Finish("used");
                if (nowMs - _since >= WaitMs) return Finish("waited " + (WaitMs / 1000) + " s");
                return PassingUseStep.Wait;
            default:
                return PassingUseStep.None;
        }
    }

    private PassingUseStep Finish(string why)
    {
        DoneWhy = why;
        _state = PassingUseStep.None;
        UsingId = 0;
        return PassingUseStep.Done;
    }

    private void PruneUsed(long nowMs)
    {
        if (_usedAt.Count < 32) return;
        var old = new List<int>();
        foreach (var kv in _usedAt)
            if (nowMs - kv.Value >= CooldownMs) old.Add(kv.Key);
        foreach (int id in old) _usedAt.Remove(id);
    }
}
