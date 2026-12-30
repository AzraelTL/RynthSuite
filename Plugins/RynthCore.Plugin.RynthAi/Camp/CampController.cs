// ============================================================================
//  RynthAi - Camp/CampController.cs
//  Camp (2026-11-01): the mode's states, as a pure state machine. The plugin
//  (RynthAiPlugin.Camp.cs) feeds it the character's position, the spots and the
//  other players every few hundred milliseconds and carries out its orders.
//
//    Waiting   no spot yet: chooses the nearest free one (CampPlanner.Choose).
//              None free, or none known: stands where it is (fighting what
//              comes), says why, and looks again every WaitRecheckMs.
//    Walking   on the way (a path through the dungeon, built once). Every
//              WalkRecheckMs it looks at the spot again: a player there now
//              and it goes for another. A path that ends short is built again,
//              MaxWalkTries times, then the spot counts as unreachable.
//    Holding   at the spot. It doesn't move; combat, looting and buffing have
//              the character when they need it, the hold route walks it back
//              after. Knocked far off (or out of sight of it): a new path back.
//              A player who comes later doesn't move it: it was there first.
// ============================================================================
using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi.Camp;

internal enum CampState { Off, Waiting, Walking, Holding }

/// <summary>What the plugin does for the controller this tick.</summary>
internal enum CampOrder
{
    None,
    /// <summary>Build a path to the target's stand point and walk it.</summary>
    WalkTo,
    /// <summary>Hold the target's stand point (the one-point hold route).</summary>
    Hold,
    /// <summary>No camp route: stand where it is.</summary>
    StandStill,
}

internal readonly struct CampInput
{
    public readonly long NowMs;
    public readonly CampPoint Me;
    public readonly IReadOnlyList<CampSpot> Spots;
    public readonly IReadOnlyList<CampPoint> Players;
    public readonly double EmptyRadius;
    /// <summary>Combat, looting or buffing has the character this tick.</summary>
    public readonly bool Busy;
    /// <summary>The target's stand point is in sight from where the character stands (true without a map).</summary>
    public readonly bool TargetInSight;
    /// <summary>The walk to the spot has stopped (the path ran out, or navigation went off) without arriving.</summary>
    public readonly bool WalkStopped;
    /// <summary>This close to the stand point it has arrived (at least ArriveYd; more when navigation stops farther off).</summary>
    public readonly double ArriveYd;

    public CampInput(long nowMs, CampPoint me, IReadOnlyList<CampSpot> spots, IReadOnlyList<CampPoint> players,
        double emptyRadius, bool busy = false, bool targetInSight = true, bool walkStopped = false, double arriveYd = CampController.ArriveYd)
    {
        NowMs = nowMs; Me = me; Spots = spots; Players = players; EmptyRadius = emptyRadius;
        Busy = busy; TargetInSight = targetInSight; WalkStopped = walkStopped;
        ArriveYd = Math.Max(CampController.ArriveYd, arriveYd);
    }
}

internal sealed class CampController
{
    /// <summary>This close to the stand point it has arrived.</summary>
    public const double ArriveYd = 2.5;
    /// <summary>Holding: within this of the stand point nothing is done.</summary>
    public const double HoldYd = 3.0;
    /// <summary>Holding: farther than this (or out of sight) a new path back is built.</summary>
    public const double RepathYd = 10.0;
    public const long WaitRecheckMs = 5000;
    public const long WalkRecheckMs = 2000;
    public const int MaxWalkTries = 3;

    private readonly HashSet<string> _unreachable = new(StringComparer.Ordinal);
    private long _nextCheckAt;
    private int _walkTries;
    private bool _returning;   // walking back to the spot it holds (a player there now doesn't matter)

    public CampState State { get; private set; } = CampState.Off;
    public CampSpot? Target { get; private set; }
    /// <summary>One line: what it is doing (the window's status, /ra camp status).</summary>
    public string Status { get; private set; } = "Off.";
    /// <summary>Why it is waiting, or who is near the spot it holds ("" when nothing to say).</summary>
    public string Detail { get; private set; } = "";
    public bool Active => State != CampState.Off;
    public bool Returning => _returning;
    public IReadOnlyCollection<string> Unreachable => _unreachable;

    public void Start()
    {
        _unreachable.Clear();
        Target = null;
        _returning = false;
        _walkTries = 0;
        _nextCheckAt = 0;
        State = CampState.Waiting;
        Status = "Starting: choosing a spot.";
        Detail = "";
    }

    public void Stop(string reason)
    {
        State = CampState.Off;
        Target = null;
        _returning = false;
        Status = reason.Length > 0 ? "Off: " + reason : "Off.";
        Detail = "";
    }

    /// <summary>No path to the target: it is left out for this session and another is chosen.</summary>
    public void MarkUnreachable(string why)
    {
        if (Target != null) _unreachable.Add(Target.Key);
        string label = Target?.Id ?? "the spot";
        Target = null;
        _returning = false;
        State = CampState.Waiting;
        _nextCheckAt = 0;
        Detail = $"{label}: {why}";
        Status = "Choosing another spot.";
    }

    /// <summary>The spot list was rebuilt (a mark, a forget, a new spawn): the target is found again by its key.</summary>
    private bool RefreshTarget(IReadOnlyList<CampSpot> spots)
    {
        if (Target == null) return false;
        foreach (var s in spots)
            if (s.Key == Target.Key) { Target = s; return true; }
        // Its key moved (a learned spot's stand point shifted with new sightings): the same id is the same spot.
        foreach (var s in spots)
            if (s.Id == Target.Id && s.Kind == Target.Kind && s.Stand.DistanceTo(Target.Stand) <= 3.0) { Target = s; return true; }
        return false;
    }

    public CampOrder Tick(in CampInput i)
    {
        switch (State)
        {
            case CampState.Off:
                return CampOrder.None;

            case CampState.Waiting:
            {
                if (i.NowMs < _nextCheckAt) return CampOrder.None;
                _nextCheckAt = i.NowMs + WaitRecheckMs;
                CampSpot? pick = CampPlanner.Choose(i.Spots, i.Me, i.Players, i.EmptyRadius, _unreachable, out int taken);
                if (pick == null)
                {
                    Target = null;
                    int unreachable = 0;
                    foreach (var s in i.Spots) if (_unreachable.Contains(s.Key)) unreachable++;
                    Status = "Waiting here.";
                    Detail = i.Spots.Count == 0
                        ? "No camp spots known in this dungeon yet: stand on one and press Mark this spot, or wait while it learns where monsters appear."
                        : taken > 0
                            ? $"Every spot is taken by another player ({taken} of {i.Spots.Count}{(unreachable > 0 ? $", {unreachable} it can't walk to" : "")}). Checking again every {WaitRecheckMs / 1000} s."
                            : $"No spot it can walk to ({unreachable} of {i.Spots.Count} unreachable). Checking again every {WaitRecheckMs / 1000} s.";
                    return CampOrder.StandStill;
                }
                Target = pick;
                _walkTries = 0;
                _returning = false;
                Detail = "";
                if (pick.Stand.DistanceTo(i.Me) <= i.ArriveYd)
                {
                    State = CampState.Holding;
                    Status = $"Holding {pick.Id}.";
                    return CampOrder.Hold;
                }
                State = CampState.Walking;
                _nextCheckAt = i.NowMs + WalkRecheckMs;
                Status = $"Walking to {pick.Id}, {pick.Stand.DistanceTo(i.Me):0} yd.";
                return CampOrder.WalkTo;
            }

            case CampState.Walking:
            {
                if (!RefreshTarget(i.Spots))
                {
                    State = CampState.Waiting;
                    _nextCheckAt = 0;
                    Detail = "The spot it was walking to is gone (forgotten).";
                    Target = null;
                    return CampOrder.None;
                }
                CampSpot t = Target!;
                double d = t.Stand.DistanceTo(i.Me);
                if (d <= i.ArriveYd)
                {
                    State = CampState.Holding;
                    _returning = false;
                    Status = $"Holding {t.Id}.";
                    Detail = "";
                    return CampOrder.Hold;
                }
                if (!_returning && i.NowMs >= _nextCheckAt)
                {
                    _nextCheckAt = i.NowMs + WalkRecheckMs;
                    double other = CampPlanner.NearestPlayer(t.Stand, i.Players, i.EmptyRadius);
                    if (other >= 0)
                    {
                        // Taken on the way: another spot (this one is skipped by Choose while the player is there).
                        State = CampState.Waiting;
                        _nextCheckAt = 0;
                        Detail = $"A player took {t.Id} on the way ({other:0} yd from it): choosing another.";
                        Target = null;
                        return CampOrder.None;
                    }
                }
                if (i.WalkStopped && !i.Busy)
                {
                    // The path ended near the spot with it in sight: the hold route walks the rest.
                    if (d <= RepathYd && i.TargetInSight)
                    {
                        State = CampState.Holding;
                        _returning = false;
                        Status = $"Holding {t.Id}.";
                        Detail = "";
                        return CampOrder.Hold;
                    }
                    if (++_walkTries > MaxWalkTries)
                    {
                        MarkUnreachable($"the path ran out {MaxWalkTries} times short of it");
                        return CampOrder.None;
                    }
                    Status = $"{(_returning ? "Back" : "Walking")} to {t.Id}, {d:0} yd (path again, try {_walkTries + 1}).";
                    return CampOrder.WalkTo;
                }
                Status = _returning ? $"Back to {t.Id}, {d:0} yd." : $"Walking to {t.Id}, {d:0} yd.";
                return CampOrder.None;
            }

            case CampState.Holding:
            {
                if (!RefreshTarget(i.Spots))
                {
                    State = CampState.Waiting;
                    _nextCheckAt = 0;
                    Detail = "The spot it held is gone (forgotten).";
                    Target = null;
                    return CampOrder.None;
                }
                CampSpot t = Target!;
                double d = t.Stand.DistanceTo(i.Me);
                double other = CampPlanner.NearestPlayer(t.Stand, i.Players, i.EmptyRadius);
                Detail = other >= 0 ? $"A player is {other:0} yd from the spot; it was here first, so it holds it." : "";
                switch (CampPlanner.Hold(d, i.TargetInSight, i.Busy, Math.Max(HoldYd, i.ArriveYd + 0.5), RepathYd))
                {
                    case CampHoldAction.Repath:
                        State = CampState.Walking;
                        _returning = true;
                        _walkTries = 0;
                        Status = $"Back to {t.Id}, {d:0} yd (knocked off it).";
                        return CampOrder.WalkTo;
                    case CampHoldAction.WalkBack:
                        Status = $"Holding {t.Id} (stepping back, {d:0.0} yd off).";
                        return CampOrder.None;
                    default:
                        Status = $"Holding {t.Id}.";
                        return CampOrder.None;
                }
            }
        }
        return CampOrder.None;
    }
}
