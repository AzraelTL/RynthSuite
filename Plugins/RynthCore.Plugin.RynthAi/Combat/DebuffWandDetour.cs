using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// "Swap to a wand for debuffs" (setting DebuffWithWandInMelee, on by default): the detour a melee or
/// missile fight makes to cast its monster's debuffs. Pure state, no host calls; CombatManager says what
/// it sees (the fight target, the hands, the stance, whether debuff casting is left) and does what the
/// stage says.
///
///   weapon in hand ── Start ──> ToWand ── wand in hand + Magic ──> Casting ── nothing left to cast ──>
///   ToWeapons ── a melee weapon or launcher in hand + its stance ──> Idle
///
///   * ToWand and Casting: the weapon choice returns the wand (<see cref="WantsWand"/>), never the fight's
///     weapon, until the casting is done. Each leg is the hands swap through peace (ACE: every stance
///     change goes through peace; WandSwapRules, HandSwapSequence).
///   * While the detour runs (<see cref="Active"/>) its two swaps are exempt from the swap tracker's dwell
///     and window cap (WeaponSwapTracker, <c>exempt</c>); flapping is bounded here instead:
///       - one detour per monster per fight (a fight ends after <see cref="FightOverSeconds"/> with no target);
///       - after a detour that cast nothing (a wasted swap), <see cref="MinGapSeconds"/> before the next,
///         and at most <see cref="MaxPerWindow"/> wasted ones in <see cref="WindowSeconds"/>. A detour that
///         cast its debuffs doesn't hold the next one back: every fight gets its debuffs before the swings
///         (R-20261219-193627-a70b, R-20261219-194056-5987; the owner 12-20: more swaps are fine as long
///         as they are intended);
///       - a detour that doesn't finish (the wand not out in <see cref="ToWandSeconds"/>, the whole thing
///         over <see cref="MaxSeconds"/>, the weapons not back in <see cref="ToWeaponsSeconds"/>) is a
///         give-up: no detour for <see cref="BackoffSeconds"/>.
///   * Casting ends when nothing is left to cast (the target's debuffs, and the pass's with "Debuff every
///     monster in range before attacking"), or after <see cref="CastSeconds"/> (not a give-up).
///   * The target changes in ToWand or Casting: a new target that needs debuffs and had no detour yet is
///     taken on (the wand stays out); otherwise the weapons go back. No target: the weapons go back with
///     the next target's equip; with none for <see cref="ToWeaponsSeconds"/> the detour simply ends.
///   * "Not while a monster is hitting you" (DebuffWandSkipWhenHit, on by default) is a start condition
///     (<see cref="WhyNot"/>): the detour is never begun with a monster on you.
/// </summary>
internal sealed class DebuffWandDetour
{
    public const double ToWandSeconds = 8;
    public const double CastSeconds = 15;
    public const double ToWeaponsSeconds = 10;
    public const double MaxSeconds = 25;
    public const double MinGapSeconds = 10;
    public const int MaxPerWindow = 3;
    public const double WindowSeconds = 60;
    public const double BackoffSeconds = 60;
    public const double FightOverSeconds = 5;
    private const int MaxMonsters = 256;

    public enum Stage { Idle, ToWand, Casting, ToWeapons }

    public Stage Phase { get; private set; } = Stage.Idle;
    /// <summary>The wand the detour wields (0 when idle).</summary>
    public int WandId { get; private set; }
    /// <summary>The fight target the detour is for now.</summary>
    public int TargetId { get; private set; }
    public DateTime StartedAt { get; private set; } = DateTime.MinValue;
    public DateTime StageAt { get; private set; } = DateTime.MinValue;
    /// <summary>Why the last detour ended ("" while none has).</summary>
    public string LastEndReason { get; private set; } = "";
    /// <summary>How long the last detour took, start to the weapons back (s).</summary>
    public double LastSeconds { get; private set; }
    /// <summary>Detours begun, and those given up, since the plugin loaded.</summary>
    public int Detours { get; private set; }
    public int GiveUps { get; private set; }

    /// <summary>One [DebuffWand] line (CombatManager: the RynthAi log).</summary>
    public Action<string>? Log { get; set; }

    private readonly HashSet<int> _done = new();
    private readonly List<DateTime> _wasted = new();   // when detours that cast nothing ended
    private bool _castThisDetour;
    private bool _lastWasted;
    private DateTime _lastEndAt = DateTime.MinValue;
    private DateTime _backoffUntil = DateTime.MinValue;
    private DateTime _noTargetSince = DateTime.MinValue;
    private bool _gaveUp;
    private string _toWeaponsWhy = "";

    /// <summary>A debuff went out while the detour ran: its swap was worth it.</summary>
    public void NoteCast() { if (Phase != Stage.Idle) _castThisDetour = true; }

    /// <summary>The weapon choice returns the wand.</summary>
    public bool WantsWand => Phase is Stage.ToWand or Stage.Casting;
    /// <summary>A detour is under way: its swaps are exempt, and no attack spell is cast.</summary>
    public bool Active => Phase != Stage.Idle;
    /// <summary>The detour already went for <paramref name="id"/> this fight.</summary>
    public bool HadDetour(int id) => _done.Contains(id);
    /// <summary>No detour starts before this (a give-up's back-off); MinValue = none.</summary>
    public DateTime BackoffUntil => _backoffUntil;

    /// <summary>
    /// Why no detour may start now for <paramref name="key"/> (the monster it is for), or null (start it).
    /// </summary>
    public string? WhyNot(int key, int wandId, bool monsterOnYou, bool skipWhenHit, DateTime now)
    {
        if (Phase != Stage.Idle) return "a detour is under way";
        if (key == 0) return "no monster";
        if (wandId == 0) return "no wand to swap to (no listed caster is carried and wieldable)";
        if (skipWhenHit && monsterOnYou) return "a monster is hitting you";
        if (_done.Contains(key)) return "this monster had its detour this fight";
        if (now < _backoffUntil) return $"a detour didn't finish: none for {(_backoffUntil - now).TotalSeconds:0} s more";
        if (_lastWasted && _lastEndAt != DateTime.MinValue && (now - _lastEndAt).TotalSeconds < MinGapSeconds)
            return $"the last detour cast nothing and ended {(now - _lastEndAt).TotalSeconds:0.0} s ago (at least {MinGapSeconds:0} s after one)";
        _wasted.RemoveAll(t => (now - t).TotalSeconds > WindowSeconds);
        if (_wasted.Count >= MaxPerWindow) return $"{_wasted.Count} detours cast nothing in {WindowSeconds:0} s";
        return null;
    }

    /// <summary>
    /// Begins the detour for <paramref name="key"/> (the monster that needs debuffs) while fighting
    /// <paramref name="fightTarget"/>; both count as having had their detour this fight.
    /// </summary>
    public void Start(int key, int fightTarget, int wandId, DateTime now)
    {
        if (_done.Count >= MaxMonsters) _done.Clear();
        _done.Add(key);
        if (fightTarget != 0) _done.Add(fightTarget);
        _castThisDetour = false;
        Phase = Stage.ToWand;
        WandId = wandId;
        TargetId = fightTarget != 0 ? fightTarget : key;
        StartedAt = StageAt = now;
        _gaveUp = false;
        _toWeaponsWhy = "";
        _noTargetSince = DateTime.MinValue;
        Detours++;
    }

    /// <summary>
    /// Every combat tick while a detour may run. <paramref name="fightTarget"/>: the target now (0 = none);
    /// <paramref name="wandReady"/>: a caster in hand and the client in Magic; <paramref name="weaponsReady"/>:
    /// a melee weapon or launcher in hand and its stance; <paramref name="debuffWork"/>: a debuff is due at the
    /// target or from the pass, or one is still on its way (its result not read yet).
    /// </summary>
    public void Observe(int fightTarget, bool wandReady, bool weaponsReady, bool debuffWork, DateTime now)
    {
        if (fightTarget == 0)
        {
            if (_noTargetSince == DateTime.MinValue) _noTargetSince = now;
        }
        else _noTargetSince = DateTime.MinValue;
        double noTargetFor = _noTargetSince == DateTime.MinValue ? 0 : (now - _noTargetSince).TotalSeconds;

        if (Phase == Stage.Idle)
        {
            // The fight is over: every monster may have its detour in the next one.
            if (noTargetFor >= FightOverSeconds && _done.Count > 0) _done.Clear();
            return;
        }

        if (WantsWand)
        {
            if (fightTarget == 0)
                ToWeapons(now, "no target");
            else if (fightTarget != TargetId)
            {
                if (debuffWork && !_done.Contains(fightTarget))
                {
                    Log?.Invoke($"[DebuffWand] the target changed to 0x{(uint)fightTarget:X8}, which needs debuffs too: the wand stays out");
                    _done.Add(fightTarget);
                    TargetId = fightTarget;
                }
                else ToWeapons(now, "the target changed");
            }
        }

        if (Phase == Stage.ToWand)
        {
            if (wandReady)
            {
                Log?.Invoke($"[DebuffWand] wand in hand and Magic {(now - StartedAt).TotalSeconds:0.0} s after the start: casting");
                Phase = Stage.Casting;
                StageAt = now;
            }
            else if ((now - StageAt).TotalSeconds > ToWandSeconds)
                GiveUp(now, $"the wand wasn't in hand in Magic after {ToWandSeconds:0} s");
        }

        if (Phase == Stage.Casting)
        {
            if (!debuffWork) ToWeapons(now, "debuffs cast");
            else if ((now - StageAt).TotalSeconds > CastSeconds) ToWeapons(now, $"casting for {CastSeconds:0} s");
        }

        if (WantsWand && (now - StartedAt).TotalSeconds > MaxSeconds)
            GiveUp(now, $"not done in {MaxSeconds:0} s");

        if (Phase == Stage.ToWeapons)
        {
            if (weaponsReady)
                End(now, $"{_toWeaponsWhy}; weapons back");
            else if (fightTarget == 0 && noTargetFor >= ToWeaponsSeconds)
                End(now, $"{_toWeaponsWhy}; no target for {ToWeaponsSeconds:0} s (the next fight's equip brings the weapons back)", quiet: true);
            else if (fightTarget != 0 && (now - StageAt).TotalSeconds > ToWeaponsSeconds)
            {
                _gaveUp = true;
                End(now, $"{_toWeaponsWhy}; the weapons weren't back after {ToWeaponsSeconds:0} s (combat's own equip goes on)");
            }
        }
    }

    /// <summary>The setting went off, the macro stopped, or a portal: the weapons go back (if a fight follows).</summary>
    public void Abort(DateTime now, string why)
    {
        if (WantsWand) ToWeapons(now, why);
    }

    /// <summary>Forget everything (tests, a new character).</summary>
    public void Reset()
    {
        Phase = Stage.Idle;
        WandId = TargetId = 0;
        StartedAt = StageAt = DateTime.MinValue;
        _done.Clear();
        _wasted.Clear();
        _castThisDetour = _lastWasted = false;
        _lastEndAt = _backoffUntil = _noTargetSince = DateTime.MinValue;
        _gaveUp = false;
        _toWeaponsWhy = "";
        LastEndReason = "";
    }

    /// <summary>One line for /ra debuffwand status.</summary>
    public string Describe(DateTime now)
    {
        string state = Phase switch
        {
            Stage.Idle => "idle",
            Stage.ToWand => $"swapping to the wand ({(now - StageAt).TotalSeconds:0.0} s)",
            Stage.Casting => $"casting debuffs ({(now - StageAt).TotalSeconds:0.0} s)",
            _ => $"putting the weapons back ({(now - StageAt).TotalSeconds:0.0} s)",
        };
        string last = LastEndReason.Length > 0 ? $"; last: {LastSeconds:0.0} s, {LastEndReason}" : "";
        string backoff = now < _backoffUntil ? $"; resting {(_backoffUntil - now).TotalSeconds:0} s after a give-up" : "";
        return $"{state}; {Detours} detour{(Detours == 1 ? "" : "s")}, {GiveUps} given up{last}{backoff}";
    }

    private void ToWeapons(DateTime now, string why)
    {
        Phase = Stage.ToWeapons;
        StageAt = now;
        _toWeaponsWhy = why;
        Log?.Invoke($"[DebuffWand] {why}: the weapons go back ({(now - StartedAt).TotalSeconds:0.0} s in)");
    }

    private void GiveUp(DateTime now, string why)
    {
        _gaveUp = true;
        ToWeapons(now, why);
    }

    private void End(DateTime now, string why, bool quiet = false)
    {
        LastSeconds = (now - StartedAt).TotalSeconds;
        LastEndReason = why;
        Phase = Stage.Idle;
        _lastEndAt = now;
        _lastWasted = !_castThisDetour || _gaveUp;
        if (_lastWasted) _wasted.Add(now);
        if (_gaveUp && !quiet)
        {
            GiveUps++;
            _backoffUntil = now.AddSeconds(BackoffSeconds);
        }
        Log?.Invoke($"[DebuffWand] detour over after {LastSeconds:0.0} s ({why})" +
                    (_gaveUp && !quiet ? $"; no detour for {BackoffSeconds:0} s" : ""));
        _gaveUp = false;
        WandId = 0;
    }
}
