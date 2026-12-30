using System;
using System.Collections.Generic;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginSdk;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Combat-pet summoning state machine.
///
/// AC/ACE combat pets are summoned from "essence" items (PetDevices). Using an
/// essence with no target spawns a pet that fights alongside the player for a
/// short, data-driven lifespan, then despawns. Each successful use consumes one
/// charge (the item's <c>Structure</c> property); when a device runs dry it is
/// refilled by using an "Encapsulated Spirit" on it (which restores it to
/// MaxStructure and consumes one spirit). Only ONE pet may be active at a time —
/// the server names the summoned creature "<c>&lt;PlayerName&gt;'s &lt;PetName&gt;</c>",
/// which is how we detect whether a pet is already up.
///
/// Behaviour (per user spec):
///   * Summon only when mobs are near — at least <c>PetMinMonsters</c> scanned,
///     attackable monsters within <c>CustomPetRange</c> — and no pet is currently
///     active. Re-summon when the pet despawns mid-fight (lifespan / death), after
///     the essence's retail ~45 s use cooldown (Summoning wiki / ACE PetDevice).
///   * Auto-refill an empty essence from an Encapsulated Spirit in inventory
///     (gated on <c>PetAutoRefill</c>); <c>PetRefillAtCharges</c> moves the line from "empty" to
///     "this many charges or fewer", and <c>PetRefillWhileManual</c> keeps the refill (only the
///     refill) working while the bot is off (2026-12-18 #rynthsuite Discord ask).
///
/// Mirrors <see cref="ManaStoneManager"/>: busy-gated, chat-driven, timeout-
/// guarded, one in-flight action at a time. Entirely plugin-side; the only AC
/// actions issued are <c>Host.UseObject</c> (summon) and <c>Host.UseObjectOn</c>
/// (refill), both selection-free.
///
/// Stuck/fail (Kelpie 2026-10-16): a Use that the server refused (cooldown, incline,
/// busy) never drops Structure and never spawns a pet. The old path still assumed a
/// pet for 10 s and parked the essence only 30 s — short of the 45 s item cooldown —
/// so the next try timed out again. Failed summons no longer assume a pet; every
/// Use parks the essence for <see cref="DeviceUseCooldownMs"/>.
///
/// Summons stopped for the rest of the session (2026-11-06 report: "keeps fighting and looting,
/// but just doesn't summon anymore" until the game is restarted), two ways:
/// <list type="bullet">
/// <item>The client's cast-gesture gate (<c>CanCastNow</c>) can stay closed for good (a refused
///   action leaves a motion node that never pops; see <see cref="CastGateWatchdog"/>). Buffs and
///   combat go on through the watchdog's override, but the summon and the refill read the raw gate
///   and waited on it forever, with no log line. Past <see cref="GestureStuckMs"/> closed the gate is
///   taken as stuck here too.</item>
/// <item>A pet the client still shows but the server no longer has (a ghost, the same way as
///   <see cref="GhostCheck"/>'s monsters) or one whose delete the cache missed read as "a pet is
///   out" forever. A pet counts as out only while the client has it and the server has talked
///   about it in the last <see cref="PetGhostSilentMs"/>.</item>
/// <item>A death or a portal left the pet behind (<see cref="OnPlayerDeath"/>, <see cref="OnPortal"/>):
///   it stops counting at once, and the summon state in flight is dropped.</item>
/// <item>An inventory rescan: a read of 0 right after one of 2+ is not believed once, an empty read
///   the server never confirmed is tried before it is parked, and an essence the client can no longer
///   name is not used.</item>
/// </list>
///
/// A pet that is none of the player's combat pets held the slot for good (2026-11-08,
/// R-20261108-194528-ab84: "combat pets are not autosummoning anymore", with a drudge the player
/// says they never chose standing beside them). Any "&lt;me&gt;'s ..." creature counted as the pet out, so a
/// passive (cosmetic) pet, which never despawns, stopped every summon with no log line. Now a pet
/// holds the slot only when it came from RynthAi's own summon, is named for an essence in the
/// Items list, or the server said it is active; any other pet is logged once and the chosen
/// essence is summoned anyway (ACE puts a passive pet away for a combat pet, and answers "is
/// already active" for a combat pet, which then holds the slot).
/// </summary>
internal sealed partial class PetManager
{
    private readonly RynthCoreHost    _host;
    private readonly LegacyUiSettings _settings;
    private readonly WorldObjectCache _objectCache;
    private readonly CombatManager?   _combat;
    private readonly CharacterSkills? _skills;

    private enum PetState { Idle, Summoning, Refilling }

    private PetState _state = PetState.Idle;
    private int  _activeDeviceId;
    private string _summonElement = "";   // element of the essence last summoned from
    private long   _petOutCheckedAt;      // CurrentSummon's landscape scan, at most once a second
    private bool   _petOutCached;
    private int  _activeSpiritId;
    private int  _preActionCharges = -1;  // device charges read just before issuing a summon (-1 = unreadable)
    private long _actionIssuedAt;
    private long _lastThinkAt;

    // After issuing a summon (or learning a pet is already up via chat) assume a
    // pet is active for at least this long, so we don't re-issue before the new
    // pet's CreateObject lands in the cache. Name-detection takes over once it does.
    private long _assumePetActiveUntil;
    private bool _petSeenSinceSummon;   // the pet has shown up in the cache during this assume window

    // Devices that just failed (skill too low, timed out, empty with no spirit)
    // get parked so we advance to the next configured essence instead of looping.
    private readonly Dictionary<int, long> _deviceCooldownUntil = new();

    // The summon cooldown every essence shares (2026-11-13, R-20261113-130755-35ae: "proper pet is
    // not spawned ... goes back to random pet spawns"). Nearly every ACE combat essence carries
    // SharedCooldown 213 / 45 s (231 of the 310 "... Essence" weenies in the world data; 6 carry
    // another group, the rest none), so a summon that lands puts EVERY essence on cooldown, not
    // only its own; the report's log shows it: "You have used this item too recently" for an
    // essence last used 48 s before, 37 s after another essence's summon. Only its own was parked, so when the pet died
    // before 45 s the loop skipped the chosen essence and used the next listed one, another element:
    // refused "You have used this item too recently" (an 8 s timeout each) for most of the window,
    // and summoned for real when it was tried at the window's edge, a few hundred ms before the
    // chosen essence's own park ran out. Until this time no essence is used; then the chosen one is.
    private long _summonCooldownUntil;
    private long _summonCooldownLogged;   // the _summonCooldownUntil whose wait was logged
    /// <summary>A summon refused "used this item too recently": the chosen essence is tried again after this.</summary>
    private const long TooRecentlyRetryMs = 5_000;

    // The server's word over a stale Structure read (2026-10-05). A read
    // can say 0 while the server holds a full essence; the server then answers a refill with
    // "already full" (or refills it and the read still lags), and deciding from the read alone
    // re-issued the refill every think tick: peace mode and a clap each time, a spirit each time
    // the refill was real. Essence -> until when its read of 0 is not believed; cleared when a
    // summon reports "not enough charges".
    private readonly Dictionary<int, long> _serverSaidFullUntil = new();
    // Refills issued per essence: how many since the window opened, and when it opened.
    private readonly Dictionary<int, (int Count, long Since)> _refills = new();

    // Encapsulated Spirit — the fixed retail recharge item (WCID 49485). Detected
    // by name; it is never itself a summon device.
    private const string EncapsulatedSpiritName = "Encapsulated Spirit";

    private const long ThinkIntervalMs           = 1000;
    /// <summary>
    /// The longest a summon or refill waits on the character's animation, all told (the heal's rule,
    /// BuffManager.HealAnimationCap.cs). Back-to-back attacks keep the character animating, so the pacer
    /// read busy on every tick and no pet came out in a whole fight until a heal broke the chain
    /// (2026-12-18, a bomb thrower on rynth-host). Past this the essence is used between attacks: the server
    /// takes a pack item's use mid-attack, and combat is never held for it.
    /// </summary>
    internal const long SummonAnimationCapMs     = 0;   // no wait at all: a summoning device can be used while armed
    private long _animHeldSince;   // first tick the animation alone held the pet step; 0 = none
    private const long ActionTimeoutMs           = 8000;
    /// <summary>Hold after a confirmed summon until the pet lands in the landscape cache (kept at the base's 10 s).</summary>
    private const long AssumeActiveAfterSummonMs = 10_000;
    /// <summary>
    /// Retail / ACE PetDevice use cooldown (~45 s). Applies after every Use we fire — success
    /// or fail — so we do not re-Use while the server still refuses the essence.
    /// </summary>
    private const long DeviceUseCooldownMs        = 45_000;
    private const long DeviceFailCooldownMs      = 30_000;   // a refill that timed out (a summon is parked from IssueSummon)
    private const long DeviceNoSpiritCooldownMs  = 15_000;
    private const long ServerSaidFullTrustMs     = 30 * 60_000;
    private const long RefillWindowMs            = 120_000;  // two refills inside this and the
    private const int  RefillsPerWindow          = 2;        // essence still reads empty (or at or below the refill line):
    private const long RefillLoopParkMs          = 300_000;  // park it this long
    /// <summary>The gesture gate closed this long is stuck, not a gesture (CastGateWatchdog's 4 s).</summary>
    internal const long GestureStuckMs           = 4_000;
    /// <summary>
    /// A pet the server said nothing about for this long is a ghost. A live combat pet near monsters
    /// gets motion updates every few seconds; an idle one that is silent costs one Use answered
    /// "is already active", which turns this check off for <see cref="GhostCheckOffMs"/>.
    /// </summary>
    internal const long PetGhostSilentMs         = 60_000;
    private const long GhostCheckOffMs           = 300_000;

    // The gesture gate as read every heartbeat: closed since when (0 = open), and whether it was
    // taken as stuck (logged once until it reads open again).
    private long _gateClosedSince;
    private bool _gateStuck;

    // Refill-only play (bot off, PetRefillWhileManual): the character must have been quiet (busy count 0,
    // no cast gesture) this long before a refill goes out, so it never lands in the middle of a swing or a cast.
    internal const long ManualQuietMs = 2_000;
    private long _quietSince;            // since when the character reads quiet (0 = not quiet)
    private long _topUpNextAt;           // no spirit in the pack: not looked for again before this
    private bool _noSpiritSaid;          // said once until a spirit turns up
    // A refill can drop the character out of its combat stance (the server's use of an item on an item has
    // been seen to force peace mode). In refill-only play the stance it was in is asked for again once the
    // refill is over, only if it was really dropped to peace and the player has not changed it since.
    private int  _stanceToRestore;       // 0 = nothing to restore
    private long _restoreAfter;
    private long _restoreUntil;
    private bool _refillIsManual;        // the refill in flight was a refill-only one
    /// <summary>The stance is put back no sooner than this after the refill ends (the server may restore it itself).</summary>
    private const long StanceRestoreDelayMs = 1_500;
    private const long StanceRestoreWindowMs = 8_000;
    private const long NoSpiritRecheckMs = 15_000;

    // Pets not counted as out (ghost / gone from the client), each logged once.
    private readonly HashSet<int> _ignoredPetsLogged = new();
    private long _ghostCheckOffUntil;   // the server said a pet is already active: trust the client's pets until then

    // Pets that were out when the character died or went through a portal. A pet never follows
    // through either, and the server drops it without telling a player who is no longer near it,
    // so the client kept showing it ("it thinks it's already summoned if you die"). Cleared when
    // the server says a pet is already active.
    private readonly HashSet<int> _petsLeftBehind = new();
    // Pets the engine has no server record for (-1), since when: no record for PetGhostSilentMs of
    // watching is silence too (an engine reload loses every record; a live pet gets one at once).
    private readonly Dictionary<int, long> _noServerRecordSince = new();

    // Essences: the last charge count read above 0. A summon spends one charge, so a read of 0 right
    // after one of 2 or more is a read in progress (a rescan, properties not back yet), not empty.
    private readonly Dictionary<int, int> _lastCharges = new();
    // Essences the server itself called empty ("not enough charges"). An empty read the server has
    // not confirmed is tried with a summon before it is parked: an empty Use is refused harmlessly.
    private readonly HashSet<int> _serverSaidEmpty = new();

    // Which pet out holds the summon slot (2026-11-08, R-20261108-194528-ab84). Pets that came from
    // our own summon or that the server called active; pets out when our last summon went (they are
    // not its pet); until when a new pet counts as that summon's; pets out that hold nothing, each
    // logged once.
    private readonly HashSet<int> _slotPets = new();
    private readonly HashSet<int> _petsOutAtSummon = new();
    private long _claimNewPetsUntil;
    private readonly HashSet<int> _otherPetsLogged = new();
    private bool _noPetListedSaid;   // "nothing typed Pet" said once (R-20261214-015452-8a02)

    // No combat pet device (R-20261108-215240-651b, PetDeviceKind): listed essences skipped, each
    // logged once; essences not appraised yet, when we asked for their appraisal; the essence a
    // summon just landed from, judged again until then; pets out of such an essence (they hold
    // nothing).
    private readonly HashSet<int> _notCombatLogged = new();
    private readonly Dictionary<int, long> _appraisalAskedAt = new();
    private int  _landedDeviceId;
    private long _landedCheckUntil;
    private readonly HashSet<int> _passivePets = new();
    // Holders (PetElements) skipped because they don't hold all their summons yet, each logged once.
    private readonly HashSet<int> _holderNotReadyLogged = new();
    /// <summary>A listed essence not appraised yet waits this long for its appraisal, once.</summary>
    private const long AppraisalWaitMs = 3_000;
    // Listed "essences" that are no pet essence at all (R-20261204-141918-4808: an "Essence of ..."
    // item typed Pet in the Items list by its name, never appraised, was used about every minute; the
    // server answered "The Essence of ... cannot be used"). Skipped for the session by name once the
    // server says it cannot be used, or once EmptySummonsMax summons from it brought nothing and it
    // shows no charges (every combat pet device has a charge count). Each said once in chat.
    private readonly HashSet<string> _unusableNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _emptySummons = new(StringComparer.OrdinalIgnoreCase);
    internal const int EmptySummonsMax = 2;
    /// <summary>After a summon lands, its essence is judged again this long (its appraisal may still come).</summary>
    private const long LandedCheckMs = 15_000;

    private string _playerName = string.Empty;
    private long   _playerNameAt;

    /// <summary>Clock (ms); tests replace it.</summary>
    internal static Func<long> Clock { get; set; } = static () => Environment.TickCount64;
    private static long NowMs => Clock();

    /// <summary>
    /// Optional Mini Remote Pets-tab hook: when it returns true an EMPTY essence is used anyway, because
    /// the server's Summon Essence Refill Charm (ACECustom) refills it from banked pyreals on use.
    /// Null (default) keeps the retail behaviour (spirit refill or park).
    /// </summary>
    public Func<bool>? AllowSummonOnEmpty { get; set; }

    /// <summary>
    /// Optional Pets-tab hook: while it returns true no combat summon is started (e.g. the
    /// healing-pet helper has its heal pet out). Null (default) never holds.
    /// </summary>
    public Func<bool>? HoldSummons { get; set; }

    /// <summary>
    /// Optional Pets-tab hook, called when a pet already holds the slot and monsters are near.
    /// Returns true after dismissing a non-combat (cosmetic) pet so a combat pet can follow.
    /// Null (default) leaves whatever pet is out alone.
    /// </summary>
    public Func<bool>? YieldPetForCombat { get; set; }

    public PetManager(RynthCoreHost host, LegacyUiSettings settings,
                      WorldObjectCache objectCache, CombatManager? combat,
                      CharacterSkills? skills)
    {
        _host        = host;
        _settings    = settings;
        _objectCache = objectCache;
        _combat      = combat;
        _skills      = skills;
        PetDeviceKind.ResetSession();
    }

    // ── Public API ─────────────────────────────────────────────────────────────

    /// <param name="busyCount">The paced busy count (RynthAiPlugin.PacedBusy).</param>
    /// <param name="animationOnly">The count is over 0 only because the character is animating (no action of
    /// ours unanswered, AC's busy count 0): past <see cref="SummonAnimationCapMs"/> the step goes on.</param>
    public void OnHeartbeat(int busyCount, bool animationOnly = false)
    {
        // The bot summons (and refills at 0 / the refill line) only with Summon Pets on and the bot running.
        // Otherwise the refill alone runs when PetRefillWhileManual asks for it: no summon, nothing else.
        bool bot        = _settings.SummonPets && _settings.IsMacroRunning;
        bool refillOnly = !bot && ManualRefillOn(_settings);
        if (!bot && !refillOnly)
        {
            Reset();
            _quietSince = 0; _stanceToRestore = 0; _refillIsManual = false;
            return;
        }

        long now = NowMs;
        ObserveGestureGate(now);
        // Quiet = nothing in flight on the client and no cast gesture; the clock restarts at every busy read.
        if (busyCount > 0 || !_host.CanCastNow) _quietSince = 0;
        else if (_quietSince == 0) _quietSince = now;

        // Positive completion checks for the in-flight action (don't wait for chat).
        if (_state == PetState.Summoning)
        {
            // Success once the server decremented the device's charge (Structure)
            // or the summoned creature is now visible in the cache.
            if (SummonLanded() || IsPetActive())
            {
                // "Fire", or "Fire+Cold" for a holder of two summons (PetElements).
                _summonElement = PetElements.Describe(_host, unchecked((uint)_activeDeviceId),
                    _objectCache[_activeDeviceId]?.Name ?? "").ElementText;
                _summonCooldownUntil = _actionIssuedAt + DeviceUseCooldownMs;   // every essence's, not only this one's
                AssumePetFor(now, AssumeActiveAfterSummonMs);
                // Judge the essence again now its pet is out: one used before its appraisal landed
                // (it waits only AppraisalWaitMs) may turn out no combat pet device.
                _landedDeviceId = _activeDeviceId;
                _landedCheckUntil = now + LandedCheckMs;
                string? landedName = _objectCache[_activeDeviceId]?.Name;
                if (!string.IsNullOrEmpty(landedName)) _emptySummons.Remove(landedName);
                if (PetDeviceKind.Judge(_host, unchecked((uint)_activeDeviceId)) == PetDeviceKind.Verdict.Unknown && _host.HasRequestId)
                    _host.RequestId(unchecked((uint)_activeDeviceId));
                GoIdle();
            }
        }
        else if (_state == PetState.Refilling)
        {
            bool spiritGone = _activeSpiritId != 0 && _objectCache[_activeSpiritId] == null;
            // Done once the read rose above what it was when the refill went out (0 for an empty one; a
            // refill from 3 charges is not done at "has charges", which it already had).
            if (spiritGone || ReadCharges(_activeDeviceId) > Math.Max(_preActionCharges, 0))
            {
                RynthLog.Write(LogCat.Pets, $"[RynthAi] Pet: refill complete (essence 0x{(uint)_activeDeviceId:X8}).");
                EndRefill(now);
                GoIdle();
            }
        }
        CheckLandedDevice(now);

        // Timeout BEFORE the busy gate — busyCount can stick > 0 (a server-side
        // decrement that never lands), and waiting on it would wedge the subsystem.
        if (_state != PetState.Idle && now - _actionIssuedAt > ActionTimeoutMs)
        {
            bool summonConfirmed = _state == PetState.Summoning
                && (SummonLanded() || IsPetActive());
            // Host.Log so FakeHost / in-game logs see it; RynthLog for the Pets category file.
            string timeoutMsg =
                $"[RynthAi] Pet: action timeout in {_state} after {now - _actionIssuedAt}ms (essence 0x{(uint)_activeDeviceId:X8})"
                + (summonConfirmed
                    ? "; summon confirmed late."
                    : "; no charge drop / no pet — treating as failed Use.");
            _host.Log(timeoutMsg);
            RynthLog.Write(LogCat.Pets, timeoutMsg);
            // Do NOT restart DeviceUseCooldownMs here — IssueSummon already parked the essence
            // from the Use instant. Re-arming from timeout would wait ~53 s and leave gaps
            // after a refused Use (Kelpie stuck/fail).
            // Only assume a pet when the Use clearly landed; a failed Use must not block
            // resummon after the cooldown (false assume + short park left gaps).
            if (_state != PetState.Summoning && _activeDeviceId != 0)
                _deviceCooldownUntil[_activeDeviceId] = now + DeviceFailCooldownMs;   // refill timeout: park as before
            if (_state == PetState.Refilling) EndRefill(now);
            if (summonConfirmed)
            {
                _summonCooldownUntil = _actionIssuedAt + DeviceUseCooldownMs;
                AssumePetFor(now, AssumeActiveAfterSummonMs);
            }
            else if (_state == PetState.Summoning)
            {
                _assumePetActiveUntil = 0;
                NoteEmptySummon(_activeDeviceId, _preActionCharges);
            }
            Reset();
            return;
        }

        bool pastAnimation = false;
        if (busyCount > 0)
        {
            // An action of ours unanswered, AC's busy count: always wait. The animation alone: wait
            // SummonAnimationCapMs all told, counted across the clear moments between attacks.
            if (!animationOnly || refillOnly || _state != PetState.Idle) return;
            if (_animHeldSince == 0) _animHeldSince = now;
            if (now - _animHeldSince < SummonAnimationCapMs) return;
            pastAnimation = true;
        }
        if (now - _lastThinkAt < ThinkIntervalMs) return;
        _lastThinkAt = now;
        long heldMs = _animHeldSince == 0 ? 0 : now - _animHeldSince;
        _animHeldSince = 0;   // the step was reached: the count starts again at the next hold

        if (_state != PetState.Idle) return;
        if (refillOnly)
        {
            if (RestoreStance(now)) return;
            if (ManualGateOpen(busyCount, _host.CanCastNow, _quietSince == 0 ? 0 : now - _quietSince))
                TryTopUp(now, manual: true);
            return;
        }
        if (!TryTopUp(now, manual: false))
            TryBeginAction(now, pastAnimation ? Math.Max(1, heldMs) : 0);   // > 0 = past the animation (0 ms with no wait)
    }

    /// <summary>The refill that works with the bot off: asked for, and the refill itself is on.</summary>
    internal static bool ManualRefillOn(LegacyUiSettings s) => s.PetRefillWhileManual && s.PetAutoRefill;

    /// <summary>
    /// The refill-only gate: nothing in flight (busy count 0), no cast gesture, and quiet for
    /// <see cref="ManualQuietMs"/>. AC says nothing about the chat box to a plugin, so typing is not part of it
    /// (a refill is a pack action; it takes no keystroke from the chat entry).
    /// </summary>
    internal static bool ManualGateOpen(int busyCount, bool castGestureClear, long quietMs)
        => busyCount <= 0 && castGestureClear && quietMs >= ManualQuietMs;

    internal enum TopUpVerdict { Skip, Refill, ReadInProgress }

    /// <summary>
    /// Should an essence reading <paramref name="charges"/> (-1 = unreadable) be refilled now, with the line at
    /// <paramref name="threshold"/>? The guards are the empty path's: an unreadable read, a read the server has
    /// contradicted (it called the essence full after the read last changed), and a 0 right after a read of 2 or
    /// more (a rescan in progress) are not refilled from.
    /// </summary>
    internal static TopUpVerdict DecideTopUp(int charges, int threshold, int lastCharges, bool serverSaidFull)
    {
        if (charges < 0 || threshold < 0) return TopUpVerdict.Skip;
        if (charges > threshold) return TopUpVerdict.Skip;
        if (serverSaidFull) return TopUpVerdict.Skip;
        if (charges == 0 && lastCharges > 1) return TopUpVerdict.ReadInProgress;
        return TopUpVerdict.Refill;
    }

    /// <summary>
    /// Refills a listed essence that reads at or below the refill line, outside a fight. With the bot on, the
    /// line is <c>PetRefillAtCharges</c> (0 = off here: the empty path of <see cref="TryBeginAction"/> keeps its
    /// job) and it waits for no monster within the pet range; refill-only play uses the line too (0 = empty).
    /// Returns true when a refill went out.
    /// </summary>
    private bool TryTopUp(long now, bool manual)
    {
        if (!_settings.PetAutoRefill) return false;
        int threshold = Math.Clamp(_settings.PetRefillAtCharges, 0, 999);
        if (!manual && threshold <= 0) return false;
        if (now < _topUpNextAt || !_host.HasUseObjectOn) return false;
        if (!manual)
        {
            if (BoostNavRule.Active(_settings) || MonstersNearby()) return false;   // in a fight the empty path (and the summon) decide
            if (!IsSummoningTrained()) return false;
        }
        foreach (int deviceId in CombatDevices(EnumeratePetDevices(), now))
        {
            if (_deviceCooldownUntil.TryGetValue(deviceId, out long until) && now < until) continue;
            int charges = ReadCharges(deviceId);
            if (charges > 0)
            {
                _lastCharges[deviceId] = charges;
                _serverSaidEmpty.Remove(deviceId);
            }
            int last = _lastCharges.TryGetValue(deviceId, out int l) ? l : -1;
            var verdict = DecideTopUp(charges, threshold, last, ServerSaidFull(deviceId, now));
            if (verdict == TopUpVerdict.ReadInProgress)
            {
                _lastCharges.Remove(deviceId);   // once: the next 0 is believed
                _host.Log($"[RynthAi] Pet: essence 0x{(uint)deviceId:X8} reads 0 charges right after {last}; taken as a read in progress, not refilling yet.");
                continue;
            }
            if (verdict != TopUpVerdict.Refill) continue;

            int spiritId = FindEncapsulatedSpirit();
            if (spiritId == 0)
            {
                _topUpNextAt = now + NoSpiritRecheckMs;
                if (!_noSpiritSaid)
                {
                    _noSpiritSaid = true;
                    _host.Log($"[RynthAi] Pet: essence 0x{(uint)deviceId:X8} reads {charges} charge(s) (refill line {threshold}), but there is no Encapsulated Spirit in the pack.");
                }
                return false;
            }
            _noSpiritSaid = false;
            if (RefillLooping(deviceId, now, charges)) continue;
            _refillIsManual = manual;
            IssueRefill(deviceId, spiritId, charges, strictGate: manual);
            return _state == PetState.Refilling;
        }
        return false;
    }

    /// <summary>A refill ended (confirmed, or timed out): in refill-only play the stance it started from is put back after a moment.</summary>
    private void EndRefill(long now)
    {
        if (_stanceToRestore != 0)
        {
            _restoreAfter = now + StanceRestoreDelayMs;
            _restoreUntil = now + StanceRestoreWindowMs;
        }
    }

    /// <summary>
    /// Puts the player back in the stance a refill-only refill found them in, if the refill dropped them to peace.
    /// A stance that is still the old one (the server kept or restored it), or any other (the player changed it),
    /// is left alone. Returns true when the request went out.
    /// </summary>
    private bool RestoreStance(long now)
    {
        if (_stanceToRestore == 0 || _state != PetState.Idle) return false;
        if (now > _restoreUntil) { _stanceToRestore = 0; return false; }
        if (now < _restoreAfter) return false;
        int want = _stanceToRestore;
        int cur = _host.HasGetCurrentCombatMode ? _host.GetCurrentCombatMode() : -1;
        if (cur != CombatMode.NonCombat) { _stanceToRestore = 0; return false; }   // kept, restored by the server, or changed by the player
        if (_quietSince == 0 || now - _quietSince < 500) return false;
        if (!_host.ChangeCombatModeFor(want, "Pet", "back to the stance before the refill")) return false;
        _host.Log($"[RynthAi] Pet: the refill dropped the character to peace mode; asked for stance {want} again.");
        _stanceToRestore = 0;
        return true;
    }

    public void OnChatWindowText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (_state == PetState.Summoning)
        {
            // "<pet> is already active" — a pet is up but our detection lagged. Back off.
            if (text.Contains("is already active", StringComparison.OrdinalIgnoreCase))
            {
                // The server has a pet: a silent one the ghost check passed over is real after all.
                _ghostCheckOffUntil = NowMs + GhostCheckOffMs;
                _petsLeftBehind.Clear();
                // ACE says it only for a combat pet: whatever pet is out holds the slot, named for
                // a listed essence or not (one summoned by hand from an unlisted essence).
                foreach (var wo in OwnPetsInView()) _slotPets.Add(wo.Id);
                _host.Log($"[RynthAi] Pet: the server says a pet is already active (essence 0x{(uint)_activeDeviceId:X8}); " +
                          $"pets the server has gone quiet about count as out for the next {GhostCheckOffMs / 60_000} min.");
                AssumePetFor(NowMs, AssumeActiveAfterSummonMs);
                GoIdle();
                return;
            }
            // "You have used this item too recently" (2026-11-13, R-20261113-130755-35ae): the cooldown
            // every essence shares is still running (a summon by hand, or the server's clock a little
            // behind ours at the window's edge). The refusal started nothing, so this essence is not
            // parked for 45 s, which sent the next try to another element's essence; every essence
            // waits a moment and the chosen one is tried again. No 8 s timeout either.
            if (text.Contains("used this item too recently", StringComparison.OrdinalIgnoreCase))
            {
                long now = NowMs;
                if (_activeDeviceId != 0) _deviceCooldownUntil.Remove(_activeDeviceId);
                _summonCooldownUntil = Math.Max(_summonCooldownUntil, now + TooRecentlyRetryMs);
                _summonCooldownLogged = _summonCooldownUntil;   // this line is the wait's log
                _host.Log($"[RynthAi] Pet: the server refused essence 0x{(uint)_activeDeviceId:X8}: used too recently (the summon cooldown " +
                          $"every essence shares); trying the chosen essence again in {TooRecentlyRetryMs / 1000}s, not another one.");
                GoIdle();
                return;
            }
            // "... does not have enough charges to function!" — essence is empty.
            // Drop to Idle; the next think tick reads Structure==0 and refills it.
            if (text.Contains("enough charges", StringComparison.OrdinalIgnoreCase))
            {
                _host.Log($"[RynthAi] Pet: essence 0x{(uint)_activeDeviceId:X8} reports empty; will refill.");
                _serverSaidFullUntil.Remove(_activeDeviceId);   // really empty: the read is right again
                _lastCharges.Remove(_activeDeviceId);
                if (_activeDeviceId != 0) _serverSaidEmpty.Add(_activeDeviceId);
                // Empty Use does not burn the retail 45 s spawn cooldown the way a real summon
                // does; drop the Use park so the next think can refill (or re-try pyreal path).
                if (_activeDeviceId != 0)
                {
                    if (AllowSummonOnEmpty?.Invoke() == true)
                        _deviceCooldownUntil[_activeDeviceId] = NowMs + DeviceNoSpiritCooldownMs;
                    else
                        _deviceCooldownUntil.Remove(_activeDeviceId);
                }
                GoIdle();
                return;
            }
            if (OnSummoningTooLow(text)) return;
            // "The <item> cannot be used": not a pet essence (or not one this character may use).
            // Nothing started, so no essence waits on it; the rest of the list is tried now.
            if (text.Contains("cannot be used", StringComparison.OrdinalIgnoreCase))
            {
                string name = _objectCache[_activeDeviceId]?.Name ?? "";
                if (name.Length > 0 && text.Contains(name, StringComparison.OrdinalIgnoreCase))
                {
                    // The refusal is the server's answer to the use (no UseDone comes): combat and
                    // buffs stop waiting on it now (R-20261204-162443-5c2b: a 3.5 s pause each time).
                    if (_activeDeviceId != 0) ActionPacer.NoteRefused(unchecked((uint)_activeDeviceId));
                    if (_activeDeviceId != 0) _deviceCooldownUntil.Remove(_activeDeviceId);
                    MarkUnusable(name, "the server says it cannot be used");
                    GoIdle();
                }
                return;
            }
            return;
        }

        if (_state == PetState.Refilling)
        {
            // "You add the spirit to the essence." (success) / "This essence is
            // already full." (our Structure read was stale — also done). Either way the
            // essence is full now, whatever its read says until the next update.
            bool added = text.Contains("add the spirit to the essence", StringComparison.OrdinalIgnoreCase);
            bool full  = !added && text.Contains("essence is already full", StringComparison.OrdinalIgnoreCase);
            if (added || full)
            {
                OnServerSaidFull(_activeDeviceId, added);
                EndRefill(NowMs);
                GoIdle();
            }
        }
    }

    /// <summary>The character died (RynthAiPlugin.HoldForDeath's edge): pets out now are left behind.</summary>
    public void OnPlayerDeath() => ForgetPetsOut("died");

    /// <summary>Portal space started (a portal, a recall, the death portal): pets out now are left behind.</summary>
    public void OnPortal() => ForgetPetsOut("portal space");

    /// <summary>
    /// A pet never follows through a death or a portal: every pet out now stops counting as out, and
    /// the summon or refill in flight, the "pet assumed out" window and the server's "already active"
    /// trust are dropped, so the first fight after it gets a pet at once. The essences' cooldowns and
    /// charge knowledge are the server's and stay; parks that ran out are pruned.
    /// </summary>
    private void ForgetPetsOut(string why)
    {
        long now = NowMs;
        int left = 0;
        string me = PlayerName();
        if (me.Length > 0)
        {
            string prefix = me + "'s ";
            foreach (var wo in _objectCache.GetLandscape())
                if (wo != null && wo.ObjectClass != AcObjectClass.Corpse && !string.IsNullOrEmpty(wo.Name)
                    && wo.Name.StartsWith(prefix, StringComparison.Ordinal) && _petsLeftBehind.Add(wo.Id))
                    left++;
        }
        if (_petsLeftBehind.Count > 64) _petsLeftBehind.Clear();
        bool inFlight = _state != PetState.Idle || now < _assumePetActiveUntil || now < _ghostCheckOffUntil;
        Reset();
        _assumePetActiveUntil = 0;
        _petSeenSinceSummon = false;
        _ghostCheckOffUntil = 0;
        _claimNewPetsUntil = 0;
        _landedDeviceId = 0;
        _lastThinkAt = 0;
        var expired = new List<int>();
        foreach (var kv in _deviceCooldownUntil)
            if (kv.Value <= now) expired.Add(kv.Key);
        foreach (int id in expired) _deviceCooldownUntil.Remove(id);
        if (left > 0 || inFlight)
            _host.Log($"[RynthAi] Pet: {why}: {left} pet(s) out are left behind and no longer count as out" +
                      (inFlight ? ", the summon state was cleared" : "") + "; the next fight gets a new pet.");
    }

    // ── Decision ───────────────────────────────────────────────────────────────

    /// <summary>Treat a pet as out until <paramref name="now"/> + <paramref name="ms"/> (it may not be in the cache yet).</summary>
    private void AssumePetFor(long now, long ms)
    {
        _assumePetActiveUntil = now + ms;
        _petSeenSinceSummon = false;
    }

    /// <param name="animationHeldMs">Over 0: the character's animation has held the step this long, so the
    /// summon or refill goes on without the animation gates (the gesture gate included).</param>
    private void TryBeginAction(long now, long animationHeldMs = 0)
    {
        // A pet is already up (just summoned, or detected in the world) — done.
        // If the assume window is still open but the pet is gone (despawn / death), clear it
        // so we can wait on the essence cooldown and resummon.
        bool petOut = IsPetActive();
        if (now < _assumePetActiveUntil)
        {
            if (petOut) { _petSeenSinceSummon = true; return; }
            // The pet came and went (died / lifespan ended): don't wait out the window. A pet that has not
            // landed in the cache yet keeps the window, or a second essence would be summoned beside it.
            if (!_petSeenSinceSummon) return;
            _assumePetActiveUntil = 0;
        }
        // Boost Nav Priority (owner's corrected rule, 2026-11-02, R-20261103-000159-a65e): while a nav
        // route runs RynthAi only follows it, so there is no fight to summon for (a summoned pet
        // attacks the monsters it was called for), and a cosmetic pet stays out. With no route it
        // hunts, and pets are summoned as with the flag off.
        if (BoostNavRule.Active(_settings)) return;
        if (petOut)
        {
            // A cosmetic pet in the slot steps aside for the fight; wait for the dismiss to land.
            if (YieldPetForCombat != null && MonstersNearby() && YieldPetForCombat())
                AssumePetFor(now, 3000);
            return;
        }
        if (HoldSummons?.Invoke() == true) return;
        // Debuff every monster in range before attacking: the pet comes out once the pass is done, so
        // its first hits land on debuffed monsters (bounded by the pass's time cap; logged there).
        if (_combat?.DebuffPassHoldsPets == true) return;

        // Only summon when mobs are near (the user's trigger).
        if (!MonstersNearby()) return;

        // Nothing in the Items list typed Pet (R-20261214-015452-8a02: an essence typed General was never
        // summoned, and nothing said why): said once, in chat and the log.
        if (!_noPetListedSaid && !_settings.ConsumableRules.Exists(r => r.Type.Equals("Pet", StringComparison.OrdinalIgnoreCase)))
        {
            _noPetListedSaid = true;
            _host.Log("[RynthAi] Pet: Summon Pets is on and monsters are near, but nothing in the Items list has Type Pet - nothing to summon.");
            _host.WriteToChat("[RynthAi] Summon Pets is on, but no summoning essence is listed as a Pet. Add it in the Items panel and set its Type to Pet.", 1);
        }

        // A pet out that is none of the player's combat pets (R-20261108-194528-ab84: a drudge the
        // player says they never chose) holds nothing: the chosen essence is summoned anyway. The ticked
        // cosmetic pet is still dismissed first, which costs no essence cooldown.
        if (OtherPetOut() is { } other)
        {
            if (YieldPetForCombat != null && YieldPetForCombat())
            {
                AssumePetFor(now, 3000);
                return;
            }
            if (_otherPetsLogged.Count > 64) _otherPetsLogged.Clear();
            if (_otherPetsLogged.Add(other.Id))
                _host.Log($"[RynthAi] Pet: '{other.Name}' (0x{(uint)other.Id:X8}) is out, but it is none of your combat pets " +
                          "(not from RynthAi's summon, not named for a Pet essence in the Items list); summoning yours anyway " +
                          "(the server puts a passive pet away for it, or says a combat pet is already active).");
        }

        // Skill gate: must have Summoning trained to use any essence.
        if (!IsSummoningTrained()) return;

        if (!_host.HasUseObject) return;

        // The summon cooldown every essence shares is running (the last pet died or went before it
        // ended): wait for it rather than try the next listed essence, another element the server
        // refuses or, at the window's edge, summons (R-20261113-130755-35ae).
        if (now < _summonCooldownUntil)
        {
            if (_summonCooldownLogged != _summonCooldownUntil)
            {
                _summonCooldownLogged = _summonCooldownUntil;
                long since = now - (_summonCooldownUntil - DeviceUseCooldownMs);
                _host.Log($"[RynthAi] Pet: no pet out {since / 1000}s after the last summon (it died or went); every essence " +
                          $"shares the {DeviceUseCooldownMs / 1000}s summon cooldown, so the next summon waits " +
                          $"{(_summonCooldownUntil - now + 999) / 1000}s for the chosen essence instead of using another.");
            }
            return;
        }

        // Best essence for the monster being fought first (Damage panel pet choice:
        // a specific essence, an element, or Auto = lowest learned resist), then the
        // rest in Items-panel order as fallbacks.
        foreach (int deviceId in UsableFirst(OrderDevicesForTarget(CombatDevices(EnumeratePetDevices(), now))))
        {
            if (RefusedForSkill(deviceId, now)) continue;   // PetManager.SkillGate.cs
            if (_deviceCooldownUntil.TryGetValue(deviceId, out long until) && now < until)
                continue;

            int charges = ReadCharges(deviceId); // -1 = unreadable

            // The server called this essence full after the read last changed: the 0 is stale.
            // Summon as for an unreadable one (an empty essence is refused harmlessly, and that
            // "not enough charges" ends the trust).
            if (charges == 0 && ServerSaidFull(deviceId, now))
                charges = -1;

            // 0 right after a read of 2 or more: a summon spends one charge, so this is a read in
            // progress (an inventory rescan, a reload with properties not back yet). Summon as for
            // an unreadable one instead of refilling or parking it.
            if (charges > 0)
            {
                _lastCharges[deviceId] = charges;
                _serverSaidEmpty.Remove(deviceId);
            }
            else if (charges == 0 && _lastCharges.TryGetValue(deviceId, out int last) && last > 1)
            {
                _lastCharges.Remove(deviceId);   // once: the next 0 is believed
                _host.Log($"[RynthAi] Pet: essence 0x{(uint)deviceId:X8} reads 0 charges right after {last}; taken as a read in progress, summoning from it.");
                charges = -1;
            }

            if (charges != 0)
            {
                // Has charges (or unreadable → attempt; an empty one is rejected
                // harmlessly with no charge cost and we'll refill on the chat).
                IssueSummon(deviceId, charges, animationHeldMs);
                return;
            }

            // charges == 0 → empty. ILT shards with an active pyreal-refill charm refill
            // the essence server-side on use, so summon straight away.
            if (AllowSummonOnEmpty?.Invoke() == true)
            {
                IssueSummon(deviceId, charges, animationHeldMs);
                return;
            }

            // Otherwise auto-refill from an Encapsulated Spirit.
            if (_settings.PetAutoRefill)
            {
                int spiritId = FindEncapsulatedSpirit();
                if (spiritId != 0 && !RefillLooping(deviceId, now))
                {
                    IssueRefill(deviceId, spiritId, animationHeldMs: animationHeldMs);
                    return;
                }
                if (spiritId != 0)
                    continue;   // parked by RefillLooping; try the next essence
            }

            // Reads empty, no spirit (or refill off), and the server never said so: try it. An
            // empty essence is refused harmlessly ("not enough charges", which then parks it);
            // parking on the read alone left a stale 0 parked for as long as it stayed stale.
            if (!_serverSaidEmpty.Contains(deviceId))
            {
                _host.Log($"[RynthAi] Pet: essence 0x{(uint)deviceId:X8} reads empty and nothing refills it; the server hasn't called it empty, so trying it.");
                IssueSummon(deviceId, -1, animationHeldMs);
                return;
            }

            // Out of charges and no spirit (or refill off): park this essence
            // briefly and move on to the next configured one.
            _deviceCooldownUntil[deviceId] = now + DeviceNoSpiritCooldownMs;
        }
    }

    private void IssueSummon(int deviceId, int charges, long animationHeldMs = 0)
    {
        // Don't fire the essence-use while a cast gesture is animating — AC
        // refuses item use mid-gesture, which would burn the 8s timeout and the
        // 45 s essence cooldown for nothing. No state change; caller retries next tick.
        // A gate closed past GestureStuckMs is stuck, not a gesture: the Use goes anyway. So does one
        // the character's animation has held SummonAnimationCapMs (between attacks, see there).
        if (animationHeldMs == 0 && !GestureGateOpen()) return;
        long now = NowMs;
        if (animationHeldMs > 0)
            _host.Log("[RynthAi] Pet: summoning with the character still animating (between attacks); an essence is used while armed.");
        _state            = PetState.Summoning;
        _activeDeviceId   = deviceId;
        _activeSpiritId   = 0;
        _preActionCharges = charges;
        _actionIssuedAt   = now;
        // Server starts the PetDevice cooldown on Use, whether the pet spawns or not.
        bool hadCooldown = _deviceCooldownUntil.TryGetValue(deviceId, out long oldCooldown);
        _deviceCooldownUntil[deviceId] = now + DeviceUseCooldownMs;
        // A pet that shows up from now until the summon's answer and the assume window are over is
        // this summon's, whatever it is named (a "Duo Summon Gem" pet is not named after its gem);
        // the pets out now are not.
        _petsOutAtSummon.Clear();
        foreach (var wo in OwnPetsInView()) _petsOutAtSummon.Add(wo.Id);
        _claimNewPetsUntil = now + ActionTimeoutMs + AssumeActiveAfterSummonMs;
        RynthLog.Write(LogCat.Pets, $"[RynthAi] Pet: summoning from essence 0x{(uint)deviceId:X8} (charges={charges}); essence cooldown {DeviceUseCooldownMs / 1000}s.");
        if (!_host.UseFor(unchecked((uint)deviceId), "Pet", "summon a pet from the essence"))
        {
            // Not sent: the server started no cooldown, so neither does this; the next tick tries again.
            RynthLog.Write(LogCat.Pets, $"[RynthAi] Pet: the use of essence 0x{(uint)deviceId:X8} wasn't sent; trying again.");
            if (hadCooldown) _deviceCooldownUntil[deviceId] = oldCooldown; else _deviceCooldownUntil.Remove(deviceId);
            _state = PetState.Idle;
            _activeDeviceId = 0;
            _claimNewPetsUntil = 0;
            _petsOutAtSummon.Clear();
        }
    }

    private void IssueRefill(int deviceId, int spiritId, int charges = 0, bool strictGate = false, long animationHeldMs = 0)
    {
        if (!_host.HasUseObjectOn) return;
        // Same gesture gate as IssueSummon (past the animation: none); refill-only play never goes on past a stuck gate
        // (the player may be casting).
        if (strictGate ? !_host.CanCastNow : animationHeldMs == 0 && !GestureGateOpen()) return;
        _state          = PetState.Refilling;
        _activeDeviceId = deviceId;
        _activeSpiritId = spiritId;
        _preActionCharges = Math.Max(charges, 0);
        _actionIssuedAt = NowMs;
        // Refill-only play: remember a combat stance to put back (null host support = nothing to remember).
        _stanceToRestore = 0;
        if (strictGate && _host.HasGetCurrentCombatMode)
        {
            int mode = _host.GetCurrentCombatMode();
            if (mode > CombatMode.NonCombat) _stanceToRestore = mode;
        }
        CountRefill(deviceId, _actionIssuedAt);
        _host.Log($"[RynthAi] Pet: refilling essence 0x{(uint)deviceId:X8} with spirit 0x{(uint)spiritId:X8}.");
        if (!_host.UseOnFor(unchecked((uint)spiritId), unchecked((uint)deviceId), "Pet", "refill the essence with a spirit"))
        {
            // Not sent: no refill to wait for; the next tick tries again.
            _host.Log($"[RynthAi] Pet: the refill of essence 0x{(uint)deviceId:X8} wasn't sent; trying again.");
            _state = PetState.Idle;
            _activeDeviceId = 0;
            _activeSpiritId = 0;
        }
    }

    /// <summary>
    /// The server said the essence is full ("You add the spirit..." / "...already full"): its
    /// read of 0 is not believed for a while, and it is re-identified so the read catches up.
    /// </summary>
    private void OnServerSaidFull(int deviceId, bool refilled)
    {
        if (deviceId == 0) return;
        _serverSaidFullUntil[deviceId] = NowMs + ServerSaidFullTrustMs;
        _serverSaidEmpty.Remove(deviceId);
        if (_host.HasRequestId) _host.RequestId(unchecked((uint)deviceId));
        _host.Log(refilled
            ? $"[RynthAi] Pet: refill complete (essence 0x{(uint)deviceId:X8}, server confirmed)."
            : $"[RynthAi] Pet: essence 0x{(uint)deviceId:X8} is already full (its charge read was stale); summoning from it.");
    }

    /// <summary>
    /// Reads the client's gesture gate (every heartbeat, so a gate that opens between two think
    /// ticks restarts the count). Closed past <see cref="GestureStuckMs"/>: stuck, logged once.
    /// </summary>
    private void ObserveGestureGate(long now)
    {
        if (_host.CanCastNow)
        {
            if (_gateStuck)
                _host.Log("[RynthAi] Pet: the gesture gate reads clear again.");
            _gateClosedSince = 0;
            _gateStuck = false;
            return;
        }
        if (_gateClosedSince == 0) { _gateClosedSince = now; return; }
        if (_gateStuck || now - _gateClosedSince <= GestureStuckMs) return;
        _gateStuck = true;
        _host.Log($"[RynthAi] Pet: the gesture gate has read busy for {(now - _gateClosedSince) / 1000}s - taken as stuck; summons and refills go on without it.");
    }

    /// <summary>Clear for a summon or refill: no gesture animating, or the gate is stuck.</summary>
    private bool GestureGateOpen() => _gateStuck || _host.CanCastNow;

    private bool ServerSaidFull(int deviceId, long now)
    {
        if (!_serverSaidFullUntil.TryGetValue(deviceId, out long until)) return false;
        if (now < until) return true;
        _serverSaidFullUntil.Remove(deviceId);
        return false;
    }

    private void CountRefill(int deviceId, long now)
    {
        if (_refills.TryGetValue(deviceId, out var r) && now - r.Since < RefillWindowMs)
            _refills[deviceId] = (r.Count + 1, r.Since);
        else
            _refills[deviceId] = (1, now);
    }

    /// <summary>
    /// True, and the essence parked, when it was refilled <see cref="RefillsPerWindow"/> times
    /// inside <see cref="RefillWindowMs"/> and still reads empty: another refill would only cost
    /// a spirit and force peace mode again. An essence holds dozens of summons, so two real
    /// refills that close together don't happen.
    /// </summary>
    private bool RefillLooping(int deviceId, long now, int charges = 0)
    {
        if (!_refills.TryGetValue(deviceId, out var r) || now - r.Since >= RefillWindowMs || r.Count < RefillsPerWindow)
            return false;
        _refills.Remove(deviceId);
        _deviceCooldownUntil[deviceId] = now + RefillLoopParkMs;
        _host.Log($"[RynthAi] Pet: essence 0x{(uint)deviceId:X8} was refilled {r.Count}x in {(now - r.Since) / 1000}s and still reads {(charges > 0 ? charges + " charge(s), at or below the refill line" : "empty")}; parking it for {RefillLoopParkMs / 60_000} min.");
        return true;
    }

    /// <summary>
    /// A summon timed out with no pet and no charge drop. From an item with no charge count at all
    /// (not summoned with a read of charges, and nothing about it says combat pet device: a 0 the server
    /// called full is summoned as -1 too) it counts; <see cref="EmptySummonsMax"/> of them in a row and
    /// that name is skipped for the session (<see cref="MarkUnusable"/>).
    /// </summary>
    private void NoteEmptySummon(int deviceId, int charges)
    {
        if (deviceId == 0 || charges >= 0) return;
        if (ReadCharges(deviceId) >= 0) return;
        if (PetDeviceKind.Judge(_host, unchecked((uint)deviceId)) == PetDeviceKind.Verdict.Combat) return;
        string name = _objectCache[deviceId]?.Name ?? "";
        if (name.Length == 0) return;
        int n = _emptySummons.TryGetValue(name, out int c) ? c + 1 : 1;
        _emptySummons[name] = n;
        if (n >= EmptySummonsMax)
            MarkUnusable(name, $"{n} summons from it brought no pet and it shows no charges");
    }

    /// <summary>Skips every listed essence named <paramref name="name"/> for the session; says so once in chat.</summary>
    private void MarkUnusable(string name, string why)
    {
        _emptySummons.Remove(name);
        if (!_unusableNames.Add(name)) return;
        string line = $"[RynthAi] Pet: '{name}' is listed as a Pet in the Items list, but {why}; the summoner skips it. " +
                      "If it isn't a pet essence, remove it from the Items list.";
        _host.Log(line);
        RynthLog.Write(LogCat.Pets, line);
        try { _host.WriteToChat(line, 2); } catch { }
    }

    /// <summary>Host tests: names the summoner skips for the session.</summary>
    internal IReadOnlyCollection<string> UnusableNames => _unusableNames;

    private void GoIdle()
    {
        _state            = PetState.Idle;
        _actionIssuedAt   = 0;
        _preActionCharges = -1;
    }

    private void Reset()
    {
        _state            = PetState.Idle;
        _activeDeviceId   = 0;
        _activeSpiritId   = 0;
        _preActionCharges = -1;
        _actionIssuedAt   = 0;
        _animHeldSince    = 0;
    }

    // ── Signals ──────────────────────────────────────────────────────────────────

    /// <summary>True once a successful summon has decremented the device's charges.</summary>
    private bool SummonLanded()
    {
        if (_activeDeviceId == 0 || _preActionCharges < 0) return false;
        int cur = ReadCharges(_activeDeviceId);
        return cur >= 0 && cur < _preActionCharges;
    }

    private bool DeviceHasCharges(int deviceId) => ReadCharges(deviceId) > 0;

    /// <summary>Device remaining charges (Structure). -1 if unreadable.</summary>
    private int ReadCharges(int deviceId)
    {
        if (!_host.HasGetObjectIntProperty) return -1;
        return _host.TryGetObjectIntProperty(unchecked((uint)deviceId),
                   (uint)AcIntProperty.Structure, out int s) ? s : -1;
    }

    /// <summary>At least PetMinMonsters attackable monsters within CustomPetRange.</summary>
    private bool MonstersNearby()
    {
        if (_combat == null) return false;
        // An old scan (Combat or the bot was off, or a portal since) says nothing about here and now.
        if (!_combat.ScanIsFresh) return false;
        int    need  = Math.Max(1, _settings.PetMinMonsters);
        double range = Math.Max(1, _settings.CustomPetRange);
        // Counted by the scan out to Pet Range, past Monster Range too (CombatManager.MonstersInPetRange).
        if (_combat.PetRangeCounted == range && _combat.MonstersInPetRange >= need) return true;
        int count = 0;
        var scanned = _combat.ScannedTargets;
        for (int i = 0; i < scanned.Count; i++)
        {
            if (scanned[i].Distance <= range && ++count >= need)
                return true;
        }
        return false;
    }

    private bool IsSummoningTrained()
    {
        if (_skills == null) return true; // can't read skills → don't block
        // Training: 0=UNDEF, 1=UNTRAINED, 2=TRAINED, 3=SPECIALIZED.
        return _skills[AcSkillType.Summoning].Training >= 2;
    }

    /// <summary>
    /// A combat pet is up if a live creature named "&lt;PlayerName&gt;'s …" exists in
    /// the cache — the server names summoned pets exactly that (Pet.Init).
    /// </summary>
    /// <summary>
    /// The summon out now, for the Damage tab's summon stats: null = none, else the element of
    /// the essence it came from ("" when that isn't known, e.g. summoned by hand).
    /// </summary>
    internal string? CurrentSummon()
    {
        long now = NowMs;
        if (now - _petOutCheckedAt > 1000)
        {
            _petOutCheckedAt = now;
            _petOutCached = IsPetActive();
        }
        return _petOutCached ? _summonElement : null;
    }

    /// <summary>A live pet out that holds the summon slot (<see cref="HoldsSlot"/>).</summary>
    private bool IsPetActive()
    {
        foreach (var wo in OwnPetsInView())
            if (PetIsLive(wo) && HoldsSlot(wo)) return true;
        return false;
    }

    /// <summary>A live pet out that holds nothing (none of the player's combat pets), or null.</summary>
    private WorldObject? OtherPetOut()
    {
        foreach (var wo in OwnPetsInView())
            if (PetIsLive(wo) && !HoldsSlot(wo)) return wo;
        return null;
    }

    /// <summary>Every "&lt;me&gt;'s ..." creature in the landscape cache (corpses left out), live or not.</summary>
    private IEnumerable<WorldObject> OwnPetsInView()
    {
        string me = PlayerName();
        if (me.Length == 0) yield break;
        string prefix = me + "'s ";
        foreach (var wo in _objectCache.GetLandscape())
        {
            if (wo == null) continue;
            // Corpses keep the pet's name briefly; don't treat them as a live summon.
            if (wo.ObjectClass == AcObjectClass.Corpse) continue;
            string n = wo.Name;
            if (string.IsNullOrEmpty(n) || !n.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (n.Contains("Corpse", StringComparison.OrdinalIgnoreCase)) continue;
            yield return wo;
        }
    }

    /// <summary>
    /// The pet holds the summon slot: it came from our own summon (it showed up after the Use and
    /// was not out before it), the server answered "is already active" while it was out, or it is
    /// named for a Pet essence in the Items list. Anything else (a passive pet, one from an essence
    /// the player never listed) holds nothing (2026-11-08, R-20261108-194528-ab84).
    /// </summary>
    private bool HoldsSlot(WorldObject pet)
    {
        if (_passivePets.Contains(pet.Id)) return false;   // out of an essence that is no combat pet device
        if (_slotPets.Contains(pet.Id)) return true;
        if (NowMs < _claimNewPetsUntil && !_petsOutAtSummon.Contains(pet.Id))
        {
            if (_slotPets.Count > 64) _slotPets.Clear();
            _slotPets.Add(pet.Id);
            return true;
        }
        return NamedForListedEssence(pet.Name);
    }

    /// <summary>"&lt;me&gt;'s Fire Moar" for a listed "Fire Moar Essence (50)": the part before " Essence".</summary>
    private bool NamedForListedEssence(string petName)
    {
        foreach (var rule in _settings.ConsumableRules)
        {
            if (!rule.Type.Equals("Pet", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(rule.Name)) continue;
            if (PetDeviceKind.IsNotCombat(_host, unchecked((uint)rule.Id))) continue;   // a passive pet's essence names no combat pet
            if (NamedFor(petName, rule.Name)) return true;
            // A server's holder ("Duo Summon Gem") is no pet's name: its pets are named for the
            // summoning items it holds (PetElements), so a pet out after a reload still counts.
            if (PetElements.IsHolder(_host, unchecked((uint)rule.Id), rule.Name))
                foreach (string held in PetElements.Describe(_host, unchecked((uint)rule.Id), rule.Name).Held)
                    if (NamedFor(petName, held)) return true;
        }
        // Any combat essence the player carries, listed or not: a pet summoned by hand from one is the player's.
        int playerId = unchecked((int)_host.GetPlayerId());
        foreach (var wo in _objectCache.AllKnownObjects())
        {
            if (wo == null || string.IsNullOrEmpty(wo.Name) || wo.Name.IndexOf(" Essence", StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (!IsOwnedByPlayer(wo, playerId) || PetDeviceKind.IsNotCombat(_host, unchecked((uint)wo.Id))) continue;
            if (NamedFor(petName, wo.Name)) return true;
        }
        return false;
    }

    /// <summary>The pet is named for the essence: "&lt;me&gt;'s Fire Moar" for "Fire Moar Essence (50)".</summary>
    private static bool NamedFor(string petName, string essenceName)
    {
        string b = PetEssenceName.BaseName(essenceName);
        if (b.Length >= 3 && petName.Contains(b, StringComparison.OrdinalIgnoreCase)) return true;
        // The server may name the pet with part of the essence's name only: "Sandstone Golem Essence" summons
        // "<me>'s Golem" (2026-12-18). Whole words, the pet's own name.
        int k = petName.IndexOf("'s ", StringComparison.Ordinal);
        string own = (k >= 0 ? petName[(k + 3)..] : petName).Trim();
        return own.Length >= 3 && (" " + b + " ").Contains(" " + own + " ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// False for a pet the client no longer has (the cache missed its delete) or one the server
    /// has said nothing about for <see cref="PetGhostSilentMs"/> (a ghost: the client still shows
    /// it, the server has no such pet). Each such pet is logged once.
    /// </summary>
    private bool PetIsLive(WorldObject wo)
    {
        uint uid = unchecked((uint)wo.Id);
        string? why = null;
        long now = NowMs;
        if (_petsLeftBehind.Contains(wo.Id))
            why = "it was out before the last death or portal (a pet never follows; left behind)";
        else if (!_host.TryGetObjectName(uid, out _) && !_host.TryGetObjectPosition(uid, out _, out _, out _, out _))
            why = "the client no longer has it (its delete was missed)";
        else if (now >= _ghostCheckOffUntil && _host.HasGetObjectServerAge)
        {
            int age = _host.GetObjectServerAge(uid);
            if (age >= 0)
            {
                _noServerRecordSince.Remove(wo.Id);
                if (age >= PetGhostSilentMs)
                    why = $"the server has said nothing about it for {age / 1000}s (a ghost the client still shows)";
            }
            else
            {
                // No record: fine for a moment (a fresh pet, a full table just cleared), silence
                // once it lasts as long as the rule's wait.
                if (_noServerRecordSince.Count > 64) _noServerRecordSince.Clear();
                if (!_noServerRecordSince.TryGetValue(wo.Id, out long since))
                    _noServerRecordSince[wo.Id] = since = now;
                if (now - since >= PetGhostSilentMs)
                    why = $"the server has sent nothing about it in {(now - since) / 1000}s of watching (a ghost the client still shows)";
            }
        }
        if (why == null) return true;
        if (_ignoredPetsLogged.Count > 64) _ignoredPetsLogged.Clear();
        if (_ignoredPetsLogged.Add(wo.Id))
            _host.Log($"[RynthAi] Pet: '{wo.Name}' (0x{uid:X8}) does not count as out: {why}; a new pet can be summoned.");
        return false;
    }

    private string PlayerName()
    {
        long now = NowMs;
        if (_playerName.Length > 0 && now - _playerNameAt < 30_000) return _playerName;
        uint pid = _host.GetPlayerId();
        if (pid != 0 && _host.TryGetObjectName(pid, out string n) && !string.IsNullOrEmpty(n))
        {
            _playerName   = n;
            _playerNameAt = now;
        }
        return _playerName;
    }

    // ── Inventory lookups ─────────────────────────────────────────────────────────

    /// <summary>
    /// Resolve each configured Type=="Pet" rule to a concrete in-inventory device
    /// id: prefer the exact instance the user added, else any same-named essence
    /// (handles a re-looted/replaced essence after the original was consumed).
    /// </summary>
    private IEnumerable<int> EnumeratePetDevices()
    {
        int playerId = unchecked((int)_host.GetPlayerId());
        var seen = new HashSet<int>();
        foreach (var rule in _settings.ConsumableRules)
        {
            if (!rule.Type.Equals("Pet", StringComparison.OrdinalIgnoreCase)) continue;

            // An essence the client can no longer name is gone (dropped on a death corpse that
            // went away, given, destroyed): its cache entry reads as "in the pack" (container 0),
            // so it was used and parked forever. The same-named search below finds its successor.
            var byId = _objectCache[rule.Id];
            if (byId != null && IsOwnedByPlayer(byId, playerId) && ClientHas(rule.Id) && seen.Add(rule.Id)) yield return rule.Id;

            // Every other copy of the listed essence in the pack too (2026-12-18): one runs dry, parks or cools
            // down and the next one summons (before: a dry listed essence waited for a spirit with five more in the pack).
            if (string.IsNullOrWhiteSpace(rule.Name)) continue;
            foreach (var wo in _objectCache.AllKnownObjects())
            {
                if (wo == null) continue;
                if (wo.Name.Equals(rule.Name, StringComparison.OrdinalIgnoreCase)
                    && IsOwnedByPlayer(wo, playerId) && ClientHas(wo.Id) && seen.Add(wo.Id))
                    yield return wo.Id;
            }
        }
    }

    /// <summary>
    /// The listed essences that summon combat pets (2026-11-08, R-20261108-215240-651b: a listed
    /// "Common Golem Essence" brought out a passive pet that held the slot ahead of the two combat
    /// pets ticked). One that is no combat pet device (PetDeviceKind) is skipped, logged once. One
    /// whose appraisal hasn't landed is asked for it and waits up to <see cref="AppraisalWaitMs"/>
    /// once, then is used (a summon from it is judged again when it lands).
    /// </summary>
    private IEnumerable<int> CombatDevices(IEnumerable<int> ids, long now)
    {
        foreach (int id in ids)
        {
            uint uid = unchecked((uint)id);
            // The server said it cannot be used, or it never brought a pet (MarkUnusable).
            if (_unusableNames.Count > 0 && _objectCache[id]?.Name is string listedName && _unusableNames.Contains(listedName))
                continue;
            // A server's holder that doesn't hold all its summons yet summons nothing (the server
            // refuses it, and the 45 s park would follow): skipped, logged once until it is full.
            if (PetElements.IsHolder(_host, uid, _objectCache[id]?.Name))
            {
                var info = PetElements.Describe(_host, uid, _objectCache[id]?.Name);
                if (!info.Ready)
                {
                    if (_holderNotReadyLogged.Count > 64) _holderNotReadyLogged.Clear();
                    if (_holderNotReadyLogged.Add(id))
                        _host.Log($"[RynthAi] Pet: '{_objectCache[id]?.Name ?? "?"}' (0x{uid:X8}) holds {info.Held.Count} of the {info.Slots} summons " +
                                  "it needs before it can summon; the combat summoner skips it until it holds them all.");
                    continue;
                }
                _holderNotReadyLogged.Remove(id);
            }
            var v = PetDeviceKind.IsLearned(id) ? PetDeviceKind.Verdict.NotCombat : PetDeviceKind.Judge(_host, uid);
            if (v == PetDeviceKind.Verdict.NotCombat)
            {
                if (_notCombatLogged.Count > 64) _notCombatLogged.Clear();
                if (_notCombatLogged.Add(id))
                    _host.Log($"[RynthAi] Pet: essence 0x{uid:X8} '{_objectCache[id]?.Name ?? "?"}' is no combat pet device " +
                              "(no charges, no Summoning requirement, no summoning-gem icon); the combat summoner skips it. " +
                              "A passive pet's essence shows under Cosmetic in the Mini Remote Pets tab.");
                continue;
            }
            if (v == PetDeviceKind.Verdict.Unknown && _host.HasRequestId)
            {
                if (!_appraisalAskedAt.TryGetValue(id, out long asked))
                {
                    if (_appraisalAskedAt.Count > 64) _appraisalAskedAt.Clear();
                    _appraisalAskedAt[id] = now;
                    _host.RequestId(uid);
                    continue;
                }
                if (now - asked < AppraisalWaitMs) continue;
            }
            yield return id;
        }
    }

    /// <summary>
    /// The essence a summon just landed from turns out no combat pet device (its appraisal came
    /// after the Use): learned for the session, logged, and the pets it brought hold nothing, so
    /// the player's combat pet is summoned now instead of after the passive pet (which never goes).
    /// </summary>
    private void CheckLandedDevice(long now)
    {
        if (_landedDeviceId == 0) return;
        if (now >= _landedCheckUntil) { _landedDeviceId = 0; return; }
        var v = PetDeviceKind.Judge(_host, unchecked((uint)_landedDeviceId));
        if (v == PetDeviceKind.Verdict.Unknown) return;
        int dev = _landedDeviceId;
        _landedDeviceId = 0;
        if (v == PetDeviceKind.Verdict.Combat) return;

        PetDeviceKind.Learn(dev);
        _notCombatLogged.Add(dev);
        int pets = 0;
        foreach (var wo in OwnPetsInView())
        {
            if (_petsOutAtSummon.Contains(wo.Id)) continue;   // out before that summon: not its pet
            _slotPets.Remove(wo.Id);
            if (_passivePets.Count > 64) _passivePets.Clear();
            if (_passivePets.Add(wo.Id)) pets++;
        }
        _claimNewPetsUntil = 0;
        _assumePetActiveUntil = 0;
        _summonCooldownUntil = 0;   // a passive pet's essence carries no shared cooldown (ACE world data)
        _host.Log($"[RynthAi] Pet: essence 0x{(uint)dev:X8} '{_objectCache[dev]?.Name ?? "?"}' brought out {pets} pet(s) but is no combat pet device " +
                  "(no charges, no Summoning requirement, no summoning-gem icon); not used for combat again this session, and its pet holds nothing.");
    }

    private int _lastChoiceTarget;
    private string _lastChoiceReason = "";

    private List<int> OrderDevicesForTarget(IEnumerable<int> ids)
    {
        var raw = new List<(int Id, string Name)>();
        var seen = new HashSet<int>();
        foreach (int id in ids)
            if (seen.Add(id)) raw.Add((id, _objectCache[id]?.Name ?? ""));
        if (raw.Count <= 1 || _combat == null) return raw.ConvertAll(r => r.Id);

        int target = _combat.activeTargetId;
        if (target == 0)
        {
            double best = double.MaxValue;
            foreach (var t in _combat.ScannedTargets)
                if (t.Distance < best) { best = t.Distance; target = t.Id; }
        }
        if (target == 0) return raw.ConvertAll(r => r.Id);

        uint wcid = 0;
        if (_host.HasGetObjectWcid) _host.TryGetObjectWcid(unchecked((uint)target), out wcid);
        string tname = _objectCache[target]?.Name ?? "";
        string choice = wcid != 0 ? _combat.DamageStore?.GetManualPet(wcid) ?? "" : "";
        // A Damage-panel pick ("I:<id>") is the Items entry's id. When that essence is gone and its
        // same-named successor stands in (EnumeratePetDevices), the pick follows it by the entry's
        // name; it read "picked essence not in pack, using Auto" and Auto could summon an essence the
        // player had not picked for this monster (2026-11-08, R-20261108-194528-ab84 follow-up).
        if (choice.StartsWith("I:", StringComparison.Ordinal) && int.TryParse(choice.AsSpan(2), out int pickId)
            && !raw.Exists(r => r.Id == pickId))
        {
            var picked = _settings.ConsumableRules.Find(r => r.Id == pickId && r.Type.Equals("Pet", StringComparison.OrdinalIgnoreCase));
            int same = picked == null || string.IsNullOrWhiteSpace(picked.Name) ? -1
                : raw.FindIndex(r => r.Name.Equals(picked.Name, StringComparison.OrdinalIgnoreCase));
            if (same >= 0) choice = "I:" + raw[same].Id;
        }

        // Monsters-tab rule for this monster: its pet damage (PetDamage) wins over its
        // weapon damage type. Same name match combat uses (the most specific name wins, MonsterRuleMatch).
        // A rule by expression alone (species==Drudge) counts too, after every name rule.
        var rule = MonsterRuleMatch.Find(_settings.MonsterRules, tname, r => r.Name) ?? _combat.ExpressionRuleFor(target);
        string ruleElem = rule == null ? "" :
            (PetChoice.NormalizeElement(rule.PetDamage).Length > 0 ? rule.PetDamage : rule.DamageType);
        // No rule of its own, or one left on Auto: the Summons settings' Pet element, then the Default
        // row's pet damage, when it names one (PetChoice.Order).
        string defaultElem = "";
        if (PetChoice.NormalizeElement(ruleElem).Length == 0)
        {
            ruleElem = "";
            var defaultRow = _settings.MonsterRules.Find(r => r.Name.Equals("Default", StringComparison.OrdinalIgnoreCase));
            if (defaultRow != null) defaultElem = defaultRow.PetDamage;
        }
        var weak = _combat.WeaknessFor(wcid, tname, target);
        var ordered = PetChoice.Order(_host, raw, choice, weak, out string why, ruleElem, _settings.PetElement, defaultElem);
        if (target != _lastChoiceTarget || why != _lastChoiceReason)
        {
            _lastChoiceTarget = target;
            _lastChoiceReason = why;
            _host.Log($"[RynthAi] Pet: for {tname}: {why} -> {(ordered.Count > 0 ? ordered[0].Name : "none")}");
        }
        return ordered.ConvertAll(d => d.Id);
    }

    private int FindEncapsulatedSpirit()
    {
        int playerId = unchecked((int)_host.GetPlayerId());
        foreach (var wo in _objectCache.AllKnownObjects())
        {
            if (wo == null) continue;
            if (!IsOwnedByPlayer(wo, playerId)) continue;
            if (!string.IsNullOrEmpty(wo.Name)
                && wo.Name.Contains(EncapsulatedSpiritName, StringComparison.OrdinalIgnoreCase))
                return wo.Id;
        }
        return 0;
    }

    /// <summary>The client still has the object (it can name it).</summary>
    private bool ClientHas(int id) => _host.TryGetObjectName(unchecked((uint)id), out string n) && !string.IsNullOrEmpty(n);

    /// <summary>True if the item's container chain roots at the player's pack (not a corpse).</summary>
    private bool IsOwnedByPlayer(WorldObject item, int playerId)
    {
        if (item.ObjectClass == AcObjectClass.Corpse) return false;
        if (item.Wielder != 0 && playerId != 0 && item.Wielder != playerId) return false;
        if (item.Container != 0 && playerId != 0 && item.Container != playerId)
        {
            var owner = _objectCache[item.Container];
            if (owner == null || owner.ObjectClass == AcObjectClass.Corpse) return false;
            if (owner.Wielder != playerId && owner.Container != playerId) return false;
        }
        return true;
    }
}
