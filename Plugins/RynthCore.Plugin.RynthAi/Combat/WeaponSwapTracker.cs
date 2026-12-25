using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Combat's weapon swaps, one at a time, confirmed, bounded, and never back and forth. Pure:
/// the caller reads what's in hand and the server's replies and passes them in with the time.
///
///   * One swap in flight: after <see cref="Sent"/> nothing else is sent until the weapon is
///     seen in hand (confirmed), the server refuses (UseDone with an error, or a WeenieError:
///     <see cref="Refused"/>), or <see cref="ResolveMs"/> passes.
///   * Retry cap: a weapon that doesn't reach the hand after <see cref="MaxTries"/> sends is
///     rested for <see cref="GiveUpMs"/>; combat carries on with what's in hand (logged once).
///   * No flip-flop: having swapped A → B, swapping back to A within <see cref="MinDwellMs"/>
///     for the same fight (the same <c>forKey</c>, the target) is held, and so is any swap once
///     <see cref="MaxSwapsPerWindow"/> landed inside <see cref="SwapWindowMs"/>. Combat keeps
///     fighting with B. A NEW target that wants A back gets it at once (2026-10-12, Drakkon:
///     Lightning Quadrelle for a Giant Maggot, then the next target, a Grub weak to Bludgeon,
///     was fought with the Quadrelle for 5-10 s until the 20 s dwell from the last swap ran out
///     - "he attacks for about 5 seconds with the wrong element weapon"). The window cap still
///     bounds a fight that alternates between two kinds of monster, except for a weapon the
///     player set for the new target (<c>forThisMonster</c>: its Damage tab pick, its Monsters
///     rule's weapon or damage type), which goes in at once (2026-11-08, R-20261107-141028-b33e,
///     Conquest: four swaps among wasps and other kinds, then the Fire Staff meant for an Oaken
///     Guardian the player had selected was kept out with "4 swaps in 60s" and the Guardian was
///     fought with the Frost Sceptre until it died, about 18 s later). Its swap still counts toward the cap for others.
///   * A swap counts as landed when its weapon reaches the hand, even if the choice moved on
///     while it was in flight.
///   * A 'too busy' answer (<see cref="Busy"/>) is not a try: the server never looked at the
///     weapon. The wield goes again after <see cref="BusyRetryMs"/>, at most
///     <see cref="MaxBusyRefunds"/> times per weapon before they count. A portal or recall
///     (<see cref="NewPlace"/>) ends every rest (2026-10-15, Silentkelpie: a house recall and a
///     portal each spent all 3 tries on 'too busy' and benched the better weapon for 2 min).
///   * Exempt swaps (2026-11-29, "Swap to a wand for debuffs"): the two legs of a debuff wand detour
///     (weapon -> wand, wand -> weapon) are asked about and sent with <c>exempt</c>. The dwell and the
///     window cap don't hold them, and their landing is not recorded (not a swap to flip back from, not
///     counted toward the cap). DebuffWandDetour bounds them instead. One in flight, tries, rests and
///     'too busy' work as for any swap.
///   * A weapon the player picked (2026-12-22, R-20261222-235438-f4ab: "Why can i not force a specific
///     weapon for specific monsters"), asked about with <c>playerPick</c>: the window cap never holds it, the
///     dwell only for <see cref="PickDwellMs"/> (a rule by range could flip every tick), and after failed
///     tries it is tried again after <see cref="PickRestMs"/>. The 20 s dwell refused a weapon the player
///     had just picked for the monster being fought.
/// </summary>
internal sealed class WeaponSwapTracker
{
    public enum Step
    {
        /// <summary>The chosen weapon is in hand (or none is wanted): fight.</summary>
        InHand,
        /// <summary>A swap is in flight: hold the attack.</summary>
        Wait,
        /// <summary>Send the wield now (then call <see cref="Sent"/>).</summary>
        Swap,
        /// <summary>Don't swap: fight with what's in hand.</summary>
        Hold,
    }

    public int MaxTries { get; set; } = 3;
    // The base wait for a wield's answer. On a slow server it stretches with the landing time
    // the server has lately shown, up to MaxResolveMs (see EffectiveResolveMs).
    public double ResolveMs { get; set; } = 2500;
    public double GiveUpMs { get; set; } = 120_000;
    public double MinDwellMs { get; set; } = 20_000;
    /// <summary>The dwell for a weapon the player picked (never longer than <see cref="MinDwellMs"/>).</summary>
    public double PickDwellMs { get; set; } = 3000;
    /// <summary>The longest rest after failed tries for a weapon the player picked.</summary>
    public double PickRestMs { get; set; } = 15_000;
    public int MaxSwapsPerWindow { get; set; } = 4;
    public double SwapWindowMs { get; set; } = 60_000;
    public double BusyRetryMs { get; set; } = 1500;
    public int MaxBusyRefunds { get; set; } = 6;

    private int _pendingId, _pendingFrom;
    private DateTime _pendingAt;
    private DateTime _busyUntil = DateTime.MinValue;
    private readonly Dictionary<int, int> _tries = new();
    private readonly Dictionary<int, int> _busyRefunds = new();
    private readonly Dictionary<int, DateTime> _restUntil = new();
    private readonly Dictionary<int, DateTime> _restFrom = new();
    private readonly List<DateTime> _landed = new();
    private int _lastFrom, _lastTo;
    private DateTime _lastLandedAt = DateTime.MinValue;
    private int _askKey, _pendingKey, _lastKey;   // the fight (target id) each swap was for; 0 = unknown
    private bool _pendingExempt;                   // the swap in flight is a debuff wand detour's leg (Sent exempt)
    // Weapons seen in a wielded slot (the engine's equipment list) during their current run of
    // wields. A new run (the first send after the count was cleared) forgets the sighting, so a
    // weapon that later stops reaching the hand is given up on again.
    private readonly HashSet<int> _seenWielded = new();
    private DateTime _lastSentAt = DateTime.MinValue;
    // Weapons read in hand at any time since the last Reset (a portal or recall keeps it): a
    // weapon that has worked this session and then doesn't land is far more likely a laggy or
    // busy server than a wield the client refuses.
    private readonly HashSet<int> _everInHand = new();
    // Give-ups per weapon in a row (cleared when it reaches the hand): each rest is longer.
    private readonly Dictionary<int, int> _giveUps = new();
    // How long the server has been taking to land a wield (ms, smoothed; 0 = none seen yet).
    private double _landLatencyMs;

    /// <summary>The first rest after a give-up; it doubles on each give-up in a row, up to <see cref="GiveUpMs"/>.</summary>
    public double FirstRestMs { get; set; } = 45_000;
    /// <summary>The longest wait for a wield's answer, however slow the server has been. Kept low:
    /// a weapon that never lands costs MaxTries of these standing still in a fight.</summary>
    public double MaxResolveMs { get; set; } = 6000;

    /// <summary>
    /// How long a sent wield waits for the weapon in hand before it counts as a failed try:
    /// <see cref="ResolveMs"/>, stretched to 1.5x the time the server has lately taken to land a
    /// wield (up to <see cref="MaxResolveMs"/>). Seen on a laggy server: wields landed 3.3-3.9 s
    /// after the send while each try was given 2.5 s, so the next try went out before the last
    /// one landed and all three tries were spent in 10 s of lag.
    /// </summary>
    public double EffectiveResolveMs =>
        ResolveMs <= 0 ? ResolveMs : Math.Min(Math.Max(ResolveMs, _landLatencyMs * 1.5), Math.Max(ResolveMs, MaxResolveMs));

    /// <summary>The server's smoothed time to land a wield (ms; 0 = none seen yet).</summary>
    public double LandLatencyMs => _landLatencyMs;

    /// <summary><paramref name="id"/> has been read in hand since the last <see cref="Reset"/>.</summary>
    public bool EverInHand(int id) => id != 0 && _everInHand.Contains(id);

    /// <summary>How long after the last send counted tries keep the equipment list sampled.</summary>
    public double AttemptWatchMs { get; set; } = 120_000;

    /// <summary>The weapon a swap is in flight for (0 = none).</summary>
    public int PendingId => _pendingId;

    /// <summary>
    /// True while a wield is in flight, or tries are counted and the last send was under
    /// <see cref="AttemptWatchMs"/> before <paramref name="now"/>: the equipment list is worth
    /// sampling. A stale count left behind does not keep the sampler reading every tick.
    /// </summary>
    public bool HasAttemptsAt(DateTime now) =>
        _pendingId != 0 || (_tries.Count > 0 && (now - _lastSentAt).TotalMilliseconds < AttemptWatchMs);

    /// <summary>True when <paramref name="id"/> was seen wielded while its wields were under way (see <see cref="SeenWielded"/>).</summary>
    public bool WasSeenWielded(int id) => _seenWielded.Contains(id);

    /// <summary>
    /// <paramref name="id"/> is in a main-hand slot per the engine's equipment list, sampled every
    /// tick while a wield is under way. When it has a wield in flight or tries counted, the wield
    /// worked: its try count starts over and it is remembered as seen, so it is never taken for a
    /// weapon that "never reached your hand". The swap in flight is left alone (combat lands it
    /// when it sees the weapon in hand itself), so a stale hand read can never send a second
    /// UseObject that would take the weapon off again. A weapon that reached the hand and was
    /// swapped out for the buff wand before combat looked again had each of those wields counted
    /// as a failed try, until it was left out of the weapon choice for 30 min.
    /// </summary>
    public void SeenWielded(int id)
    {
        if (id == 0 || (_pendingId != id && !_tries.ContainsKey(id))) return;
        _seenWielded.Add(id);
        _everInHand.Add(id);
        _giveUps.Remove(id);
        _tries.Remove(id);
        _busyRefunds.Remove(id);
    }
    /// <summary>A wield was sent less than <see cref="ResolveMs"/> ago and hasn't been answered.</summary>
    public bool InFlight(DateTime now) => _pendingId != 0 && (now - _pendingAt).TotalMilliseconds < EffectiveResolveMs;
    /// <summary><paramref name="id"/> is resting after its failed tries.</summary>
    public bool Resting(int id, DateTime now) => _restUntil.TryGetValue(id, out DateTime rest) && now < rest;
    /// <summary>Wields sent for <paramref name="id"/> since it was last in hand.</summary>
    public int TriesFor(int id) => _tries.TryGetValue(id, out int t) ? t : 0;
    /// <summary>Why the last Hold happened, for the log ("" = none).</summary>
    public string HoldReason { get; private set; } = "";
    /// <summary>A line to log once (a give-up), then cleared by the caller reading it.</summary>
    public string? Notice { get; set; }
    /// <summary>The weapon given up on in the last <see cref="Next"/> (its tries used up), else null; the caller clears it.</summary>
    public int? GaveUpId { get; set; }

    /// <summary>
    /// What to do about <paramref name="chosenId"/> with <paramref name="inHandId"/> in hand
    /// (0 = nothing readable in hand). <paramref name="forKey"/> is the fight the weapon is
    /// chosen for (the target id; 0 = unknown, treated as the same fight as the last swap).
    /// <paramref name="forThisMonster"/>: the player set <paramref name="chosenId"/> for that
    /// target (WeaponPlan.ForThisMonster); for a new target the window cap doesn't hold it.
    /// <paramref name="playerPick"/>: the player picked this very weapon (WeaponPlan.PlayerPick).
    /// </summary>
    public Step Next(int chosenId, int inHandId, DateTime now, Func<int, string>? nameOf = null, int forKey = 0,
        bool forThisMonster = false, bool exempt = false, bool playerPick = false)
    {
        HoldReason = "";
        _askKey = forKey;
        if (inHandId != 0) _everInHand.Add(inHandId);
        // The weapon in flight reached the hand although the choice has moved on (a new target
        // wants another one). It still landed: without this the swap timed out as "not seen in
        // hand", the A -> B landing was never recorded, and the swap straight back to A wasn't
        // held (Fire -> Piercing -> Fire crossbow 2.5 s apart, 2026-10-14 11:41:06-08).
        if (_pendingId != 0 && inHandId == _pendingId && inHandId != chosenId)
        {
            _tries.Remove(_pendingId);
            Land(now);
        }
        if (chosenId == 0) return Step.InHand;

        if (inHandId == chosenId)
        {
            if (_pendingId == chosenId) Land(now);
            _tries.Remove(chosenId);
            _busyRefunds.Remove(chosenId);
            _giveUps.Remove(chosenId);
            return Step.InHand;
        }

        if (_pendingId != 0)
        {
            if ((now - _pendingAt).TotalMilliseconds < EffectiveResolveMs) return Step.Wait;
            Fail(now, "not seen in hand", nameOf);
        }

        if (now < _busyUntil) return Step.Wait;

        if (_restUntil.TryGetValue(chosenId, out DateTime rest) && now < rest
            && !(playerPick && _restFrom.TryGetValue(chosenId, out DateTime from) && (now - from).TotalMilliseconds >= PickRestMs))
        {
            HoldReason = "resting after failed tries";
            return Step.Hold;
        }

        // A debuff wand detour (exempt, "Swap to a wand for debuffs"): its two legs are bounded by the
        // detour itself (DebuffWandDetour: one per monster, a gap, a window cap, a timeout), so neither
        // the dwell nor the window cap holds them. One in flight, the rests and 'too busy' still apply.
        if (inHandId != 0 && !exempt)
        {
            bool sameFight = forKey == 0 || _lastKey == 0 || forKey == _lastKey;
            double dwellMs = playerPick ? Math.Min(PickDwellMs, MinDwellMs) : MinDwellMs;
            if (sameFight && chosenId == _lastFrom && inHandId == _lastTo && (now - _lastLandedAt).TotalMilliseconds < dwellMs)
            {
                HoldReason = "just swapped away from it";
                return Step.Hold;
            }
            _landed.RemoveAll(t => (now - t).TotalMilliseconds > SwapWindowMs);
            // The player's own weapon for a new target isn't a choice going back and forth: the
            // cap counted the swaps for the other kinds and kept it out (R-20261107-141028-b33e).
            // The same target (or no key) is still capped.
            bool newTargetsOwnPick = forThisMonster && forKey != 0 && forKey != _lastKey;
            if (_landed.Count >= MaxSwapsPerWindow && !newTargetsOwnPick && !playerPick)
            {
                HoldReason = $"{_landed.Count} swaps in {SwapWindowMs / 1000:0}s";
                return Step.Hold;
            }
        }
        return Step.Swap;
    }

    /// <summary>A wield of <paramref name="id"/> was sent with <paramref name="fromId"/> in hand.</summary>
    public void Sent(int id, int fromId, DateTime now, bool exempt = false)
    {
        _pendingKey = _askKey;   // the fight the last Next was asked about
        _pendingExempt = exempt;
        _pendingId = id;
        _pendingFrom = fromId;
        _pendingAt = now;
        _lastSentAt = now;
        // A fresh run of wields: an earlier sighting says nothing about this one.
        if (!_tries.ContainsKey(id)) _seenWielded.Remove(id);
        _tries[id] = (_tries.TryGetValue(id, out int t) ? t : 0) + 1;
    }

    /// <summary>The server refused the action in flight (UseDone error / WeenieError).</summary>
    public void Refused(DateTime now, Func<int, string>? nameOf = null)
    {
        if (_pendingId != 0) Fail(now, "refused by the server", nameOf);
    }

    /// <summary>
    /// The server answered the wield in flight 'too busy' (a recall, a portal, an animation):
    /// it never looked at the weapon, so the try is given back and the wield goes again after
    /// <see cref="BusyRetryMs"/>. Past <see cref="MaxBusyRefunds"/> for one weapon it counts as
    /// a refusal, so a weapon the server always answers that way still gets rested.
    /// True when the try was given back.
    /// </summary>
    public bool Busy(DateTime now, Func<int, string>? nameOf = null)
    {
        int id = _pendingId;
        if (id == 0) return false;
        int refunds = _busyRefunds.TryGetValue(id, out int r) ? r : 0;
        if (refunds >= MaxBusyRefunds) { Fail(now, "server too busy", nameOf); return false; }
        _busyRefunds[id] = refunds + 1;
        if (_tries.TryGetValue(id, out int t) && t > 0) _tries[id] = t - 1;
        _pendingId = _pendingFrom = 0;
        _busyUntil = now.AddMilliseconds(BusyRetryMs);
        return true;
    }

    /// <summary>
    /// The character went through a portal or recalled: tries and rests from the last place no
    /// longer say anything about the weapon (they were spent while the server was busy moving us).
    /// </summary>
    public void NewPlace()
    {
        _pendingId = _pendingFrom = 0;
        _tries.Clear();
        _busyRefunds.Clear();
        _restUntil.Clear();
        _seenWielded.Clear();
        _giveUps.Clear();
        _busyUntil = DateTime.MinValue;
    }

    /// <summary>The chosen weapon was seen in hand some other way (the wield-location read).</summary>
    public void Confirmed(int id, DateTime now)
    {
        if (_pendingId == id) Land(now);
        _tries.Remove(id);
        _giveUps.Remove(id);
        if (id != 0) _everInHand.Add(id);
    }

    public void Reset()
    {
        _pendingId = _pendingFrom = 0;
        _tries.Clear();
        _busyRefunds.Clear();
        _busyUntil = DateTime.MinValue;
        _restUntil.Clear();
        _seenWielded.Clear();
        _everInHand.Clear();
        _giveUps.Clear();
        _landLatencyMs = 0;
        _landed.Clear();
        _lastFrom = _lastTo = 0;
        _lastLandedAt = DateTime.MinValue;
        _lastSentAt = DateTime.MinValue;
        _askKey = _pendingKey = _lastKey = 0;
        _pendingExempt = false;
        HoldReason = "";
        Notice = null;
    }

    private void Land(DateTime now)
    {
        if (_pendingId != 0)
        {
            _everInHand.Add(_pendingId);
            double ms = (now - _pendingAt).TotalMilliseconds;
            if (ms >= 0 && ms < 30_000)
                _landLatencyMs = _landLatencyMs <= 0 ? ms : _landLatencyMs * 0.7 + ms * 0.3;
        }
        // An exempt swap (a debuff wand detour's leg) isn't one of the fight's weapon choices: it is
        // neither "the weapon just swapped away from" nor counted toward the window cap.
        if (_pendingExempt) { _pendingExempt = false; _pendingId = _pendingFrom = 0; return; }
        if (_pendingFrom != 0 && _pendingFrom != _pendingId)
        {
            _lastFrom = _pendingFrom;
            _lastTo = _pendingId;
            _lastKey = _pendingKey;
            _lastLandedAt = now;
            _landed.Add(now);
        }
        _pendingId = _pendingFrom = 0;
    }

    /// <summary>
    /// The rest after the <paramref name="giveUps"/>-th give-up in a row: <see cref="FirstRestMs"/>,
    /// doubling each time, never past <see cref="GiveUpMs"/>. A flat 2 min after one laggy burst
    /// kept the weapon a damage probe wanted out of the fight it was wanted for.
    /// </summary>
    public double RestMsFor(int giveUps)
    {
        double first = Math.Min(FirstRestMs, GiveUpMs);
        double ms = first * Math.Pow(2, Math.Max(0, giveUps - 1));
        return Math.Min(ms, GiveUpMs);
    }

    private void Fail(DateTime now, string why, Func<int, string>? nameOf)
    {
        int id = _pendingId;
        _pendingId = _pendingFrom = 0;
        if (!_tries.TryGetValue(id, out int tries) || tries < MaxTries) return;
        _tries.Remove(id);
        int giveUps = (_giveUps.TryGetValue(id, out int g) ? g : 0) + 1;
        _giveUps[id] = giveUps;
        double restMs = RestMsFor(giveUps);
        _restUntil[id] = now.AddMilliseconds(restMs);
        _restFrom[id] = now;
        GaveUpId = id;
        string name = nameOf?.Invoke(id) ?? "";
        string rest = restMs >= 60_000 ? $"{restMs / 60000:0.#} min" : $"{restMs / 1000:0} s";
        Notice = $"0x{(uint)id:X8} '{name}' didn't wield after {MaxTries} tries ({why}) — fighting with what's in hand for {rest}";
    }
}
