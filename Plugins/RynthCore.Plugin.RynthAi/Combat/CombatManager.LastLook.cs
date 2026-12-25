using System;
using System.Text.RegularExpressions;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.Plugin.RynthAi;

// The last look before an attack (2026-12-24: "make sure it never attacks something behind a wall").
// The scan picks targets in sight, up to 50 ms before the attack and for the attack it expects. What got past it:
//   * the server repeats a bow's shot by itself with no sight check (ACE Player_Missile.LaunchMissile): cancelled
//     only after 0.4 s behind a wall, and not at all once the target changed or healing or buffing had the tick;
//   * a debuff at a monster the scan had let through for melee (Melee through walls);
//   * an arc judged up to 300 ms earlier, and a script's arc, judged as a straight line;
//   * "couldn't tell" counted as clear: the walls still being read after login, or unreadable.
// So every attack RynthAi picks is looked at once more as it goes out, along the path it flies.
public partial class CombatManager
{
    private bool _heldAtWall;          // AttackTarget / AttackWithMagic sent nothing this tick: a wall
    private DateTime _shotWatchAt = DateTime.MinValue;

    // The same target stopped again and again though the scan lets it through: left out for a while, or
    // combat would stand in front of it for good.
    private int _wallHoldId;
    private DateTime _wallHoldSince, _wallHoldLast, _wallHoldUntil;
    internal const double WallHoldMaxMs = 2000, WallHoldGapMs = 1000, WallHoldSkipMs = 5000;
    private DateTime _wallHoldLogAt = DateTime.MinValue;

    /// <summary>The game's walls are still being read after login (set by the plugin).</summary>
    internal Func<bool>? WallsLoading { get; set; }

    private bool HeldAtWall(int id) => id == _wallHoldId && RynthClock.Now < _wallHoldUntil;

    /// <summary>
    /// Now, not from the last scan: a wall, hill or closed door between the character and
    /// <paramref name="targetId"/> for this kind of attack, or no way to tell. Enable Raycasting off: doors only.
    /// </summary>
    private bool WallBetween(int targetId, TargetingFSM.AttackType type, out string why)
    {
        why = "";
        if (type == TargetingFSM.AttackType.Melee && MeleeReachesThrough(targetId)) return false;

        TargetingFSM.LosDetail d = default;
        bool blocked = false;
        if (LosBlockedOverride != null)
            blocked = type == TargetingFSM.AttackType.MagicArc && ArcBlockedOverride?.Invoke(targetId) == true || LosBlockedOverride(targetId);
        else if (_settings.EnableRaycasting)
        {
            if (RaycastInitialized && _raycastSystem?.TargetingFSM is { } fsm)
                blocked = type == TargetingFSM.AttackType.MagicArc
                    ? fsm.IsMagicArcBlocked(_host, (uint)targetId, out d)
                    : fsm.IsTargetBlocked(_host, (uint)targetId, type, out d);
            else if (WallsLoading?.Invoke() == true)
            {
                why = "the walls are still being read";
                return true;
            }
        }
        if (blocked) { why = $"out of sight: {DescribeArcBlock(in d)}"; return true; }
        if (d.Unknown) { why = "the walls or a position couldn't be read"; return true; }
        if (ClosedDoorInTheWay((uint)targetId, out uint door)) { why = $"closed door 0x{door:X8} between"; return true; }
        return false;
    }

    /// <summary>Melee through walls, as the scan allows it: this close, and not across a building's wall.</summary>
    private bool MeleeReachesThrough(int targetId)
        => _settings.MeleeThroughWalls && _worldFilter.Distance((int)_playerId, targetId) <= MeleeIgnoresLosWithin
           && !(_host.TryGetObjectPosition(_playerId, out uint me, out _, out _, out _) && AcrossBuildingWall(me, (uint)targetId));

    /// <summary>Right before an attack at <paramref name="targetId"/> goes out: true = a wall, don't send it.</summary>
    private bool WallStopsAttack(int targetId, TargetingFSM.AttackType type)
    {
        if (!WallBetween(targetId, type, out string why)) return false;

        DateTime now = RynthClock.Now;
        _heldAtWall = true;
        LastCombatSkipReason = "wall-between"; // D4 record-only
        ForgetScanned(targetId);               // out until the next scan sees it
        if (targetId == activeTargetId) _engagedLosBlockedAt = now;
        if (targetId != _wallHoldId || (now - _wallHoldLast).TotalMilliseconds > WallHoldGapMs) _wallHoldSince = now;
        _wallHoldId = targetId;
        _wallHoldLast = now;
        // Not while the walls load: that ends by itself.
        if ((now - _wallHoldSince).TotalMilliseconds > WallHoldMaxMs && WallsLoading?.Invoke() != true)
            _wallHoldUntil = now.AddMilliseconds(WallHoldSkipMs);
        if ((now - _wallHoldLogAt).TotalMilliseconds >= 2000)
        {
            _wallHoldLogAt = now;
            _host.Log($"[CombatTarget] attack held at 0x{(uint)targetId:X8} '{_worldFilter[targetId]?.Name}' ({type}): {why} [{DescribeTargetPos(targetId)}]");
        }
        return true;
    }

    /// <summary>
    /// The server goes on shooting a bow at its target by itself: looked at as often as the scan, whatever
    /// RynthAi is doing meanwhile, and cancelled at the first look that finds a wall. A shot already being
    /// aimed still leaves.
    /// </summary>
    internal void StopShotsIntoWalls()
    {
        int id = _serverAttackTargetId;
        if (id == 0 || CurrentCombatMode != CombatMode.Missile) return;
        DateTime now = RynthClock.Now;
        if ((now - _shotWatchAt).TotalMilliseconds < SCAN_INTERVAL_MS) return;
        _shotWatchAt = now;
        if (IsKnownDead(id) || !_host.TryGetObjectPosition((uint)id, out _, out _, out _, out _)) return;
        if (WallBetween(id, DetermineAttackTypeForLOS(), out string why))
            ReleaseServerAttack(why, log: true);
    }

    /// <summary>"Flame Arc VI", "Incantation of Nether Arc": flown as an arc.</summary>
    internal static bool IsArcSpell(int spellId)
        => SpellTableStub.GetById(spellId)?.Name is { } name && Regex.IsMatch(name, @"\bArc\b", RegexOptions.IgnoreCase);
}
