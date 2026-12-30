using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi.CreatureData;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Missile swaps between launchers that shoot different ammo (bow / crossbow / atlatl), rules in
/// <see cref="MissileAmmo"/>. Melee and magic weapons never come here.
///
///   1. The plan: a launcher with no fitting ammo in the pack is not a candidate (logged once),
///      unless it is the one in hand (running out is ammo crafting's job, as before) or no
///      launcher at all has ammo (then nothing changes). A launcher's element is the element it
///      does with the ammo it would shoot: the stack wielded when it fits, else the stack
///      <see cref="MissileAmmo.Choose"/> picks.
///   2. Before wielding a launcher, ammo of another type in the ammunition slot goes into the
///      pack (the server refuses the launcher otherwise). One move in flight, 3 tries, then a rest.
///      Before a thrown weapon, any ammo goes into the pack too (it is its own ammo).
///   3. Whenever a launcher of a known type is in hand in a fight and the ammo slot holds nothing it
///      can shoot, the chosen stack is wielded: one in flight, confirmed in the ammunition slot,
///      retry cap (<see cref="AmmoTracker"/>, the same tracker as weapons). Ammo of the wrong type
///      goes into the pack first. No fitting ammo at all: said in chat once, and no shot goes out.
///      Ammo crafting holds off while this runs (<see cref="AmmoSwapInProgress"/>).
///
/// Step 3 ran only after combat's own launcher swap, for 30 s, and only when a fitting stack was in
/// the pack when the swap began; any other empty quiver was left to ammo crafting, which knows ammo
/// and launchers by name only (2026-11-07, the owner: a bow to crossbow swap put the bow and its
/// infinite arrows away and wielded the crossbow, but not the infinite quarrels, so it dry fired).
/// </summary>
public partial class CombatManager
{
    /// <summary>Combat's ammo wields: one in flight, confirmed, capped.</summary>
    internal WeaponSwapTracker AmmoTracker { get; } = new();
    /// <summary>Tests: the pack an ammo stack is put into (default: an open pack with room).</summary>
    internal Func<int>? OpenPackOverride { get; set; }
    /// <summary>When something else (ammo crafting) last wielded ammo; set by the plugin. Combat's
    /// ammo step leaves the slot alone for <see cref="AmmoElsewhereGraceMs"/> after it.</summary>
    public Func<DateTime>? AmmoWieldedElsewhereAt { get; set; }
    private const double AmmoElsewhereGraceMs = 3000;

    // The launcher whose ammo combat wields once it lands, and until when that holds crafting off.
    private int _ammoFollowUpFor;
    private DateTime _ammoFollowUpUntil = DateTime.MinValue;
    private const double AmmoFollowUpMs = 30_000;

    // Putting ammo of the wrong type away before the launcher wield (or for the launcher in hand).
    private int _ammoDequipPendingId, _ammoDequipTries, _ammoDequipFor;
    private DateTime _ammoDequipAt = DateTime.MinValue, _ammoDequipRestUntil = DateTime.MinValue;
    private const double AmmoDequipResolveMs = 2500;
    private const int AmmoDequipMaxTries = 3;
    // When the old ammo first read out of the ammunition slot (MinValue = not seen yet).
    private DateTime _ammoOffSeenAt = DateTime.MinValue;
    // Ammo of no AmmoType taken off for a swap to _ammoTakenOffFor (it belongs to the old launcher).
    private int _ammoTakenOffId, _ammoTakenOffFor;

    /// <summary>
    /// How long the launcher waits once the old ammo reads off (2026-10-12). Before, the dequip
    /// held the launcher for the swap gate's full 3 s (a pack move) and then the equip pacing's
    /// 2 s, so a mixed-launcher swap took 5-6 s. Ammo has no unwield motion, and the server's own
    /// drop to peace mode is waited out by the combat tick's animation gate. Settable for tests.
    /// </summary>
    internal double AmmoOffSettleMs { get; set; } = 400;

    /// <summary>
    /// ACECustom's Universal Quiver charm (WCID 78780032, 2026-11-11): while it is active (the player's PropertyBool
    /// HasUniversalQuiverCharm) and the ammunition slot is EMPTY, the server fires the matching Infinite Deadly Prismatic
    /// projectile for any bow, crossbow or atlatl. Ammo that is equipped is used first. Other servers don't set the
    /// property, so nothing changes there.
    /// </summary>
    internal const uint BoolHasUniversalQuiverCharm = 50061;
    /// <summary>The Universal Quiver charm is on: an empty ammunition slot shoots (prismatic ammo).</summary>
    public bool UniversalQuiverActive =>
        _playerId != 0 && _host.HasGetObjectBoolProperty
        && _host.TryGetObjectBoolProperty(_playerId, BoolHasUniversalQuiverCharm, out bool on) && on;
    private bool _quiverSaid;

    /// <summary>
    /// The missile weapon in hand can fire: ammo it can shoot is on, or it is a launcher with an empty ammunition
    /// slot and the Universal Quiver charm is on. Every check before a shot asks this, not HasWieldedAmmo alone.
    /// </summary>
    private bool MissileCanFire()
    {
        if (HasWieldedAmmo()) return true;
        return UniversalQuiverActive
            && LauncherTypeOf(_worldFilter[InHandWeaponId()]) != 0
            && !PackAmmo().Any(a => a.Wielded);               // the wrong ammo on: the server would try that, not the quiver
    }

    private readonly HashSet<int> _noAmmoNoted = new();
    // Launchers whose "no ammo to shoot" was said in chat (until ammo is on it again).
    private readonly HashSet<int> _noAmmoSaid = new();

    /// <summary>
    /// A launcher swap's ammo step is under way (the old stack going into the pack, or the new
    /// one being wielded). Ammo crafting waits: it would otherwise equip ammo for the launcher
    /// being swapped away from, or start a craft in the middle of the swap.
    /// </summary>
    public bool AmmoSwapInProgress
    {
        get
        {
            DateTime now = RynthClock.Now;
            return (_ammoFollowUpFor != 0 && now < _ammoFollowUpUntil)
                || AmmoTracker.InFlight(now)                  // bounded: no target any more must not hold crafting off for good
                || (_ammoDequipPendingId != 0 && (now - _ammoDequipAt).TotalMilliseconds < AmmoDequipResolveMs + AmmoOffSettleMs);
        }
    }

    private void ResetAmmoState()
    {
        AmmoTracker.Reset();
        _ammoFollowUpFor = 0;
        _ammoFollowUpUntil = DateTime.MinValue;
        _ammoDequipPendingId = _ammoDequipTries = _ammoDequipFor = 0;
        _ammoDequipRestUntil = DateTime.MinValue;
        _ammoOffSeenAt = DateTime.MinValue;
        _ammoTakenOffId = _ammoTakenOffFor = 0;
        _noAmmoNoted.Clear();
        _noAmmoSaid.Clear();
        _quiverSaid = false;
        _ammoKind.Clear();
        EndAmmoOwed();
        EndPeaceSwap();
        _peaceSwapRestFor = 0;
        _peaceSwapRestUntil = DateTime.MinValue;
    }

    /// <summary>Arrows, quarrels, darts: ValidLocations has the ammunition slot; by name when that isn't known.</summary>
    internal static bool IsAmmoItem(WorldObject wo)
    {
        int valid = wo.Values(LongValueKey.Locations, 0);
        if (valid != 0) return (valid & MissileAmmo.AmmoSlot) != 0;
        return WorldObjectCache.IsAmmo(wo);
    }

    /// <summary>PropertyInt 46 (DefaultCombatStyle): what ACE's IsThrownWeapon and IsAmmoLauncher read.</summary>
    internal const int PropDefaultCombatStyle = 46;
    // ACE CombatStyle bits: Bow 0x10, Crossbow 0x20, ThrownWeapon 0x80, Atlatl 0x400.
    private const int StyleBow = 0x10, StyleCrossbow = 0x20, StyleThrown = 0x80, StyleAtlatl = 0x400;

    /// <summary>
    /// Thrown or launcher by DefaultCombatStyle, as ACE does: true = a thrown weapon, false = a bow,
    /// crossbow or atlatl, null = not known (0, or a style that says neither).
    /// </summary>
    internal static bool? ThrownByStyle(WorldObject wo)
    {
        int style = wo.Values(PropDefaultCombatStyle, 0);
        if (style == StyleThrown) return true;
        if (style == StyleBow || style == StyleCrossbow || style == StyleAtlatl) return false;
        return null;
    }

    /// <summary>A thrown weapon (a missile weapon that isn't ammo): its own ammo. By DefaultCombatStyle when it is
    /// known (a thrown weapon needn't stack, R-20261210-070737-27ff), else by stacking or taking no ammo (MissileAmmo.IsThrown).</summary>
    internal static bool IsThrownWeapon(WorldObject? wo)
    {
        if (wo == null || wo.ObjectClass != AcObjectClass.MissileWeapon || IsAmmoItem(wo)) return false;
        return ThrownByStyle(wo) ?? MissileAmmo.IsThrown(wo.Values(LongValueKey.MaxStackSize, 0) > 1,
                                                       MissileAmmo.LauncherAmmoType(wo.Values((int)MissileAmmo.PropAmmoType, 0), wo.Name, stackable: false), 0);
    }

    /// <summary>The ammo type a weapon needs; 0 for anything but a launcher whose type is known (thrown, melee, wand).</summary>
    internal static int LauncherTypeOf(WorldObject? wo)
    {
        if (wo == null || wo.ObjectClass != AcObjectClass.MissileWeapon || IsAmmoItem(wo)) return 0;
        bool stackable = IsThrownWeapon(wo);   // thrown: its own ammo
        return MissileAmmo.LauncherAmmoType(wo.Values((int)MissileAmmo.PropAmmoType, 0), wo.Name, stackable);
    }

    /// <summary>An ammo item's type: AmmoType, else its name; 0 = none (an ammunition-slot item with neither).</summary>
    internal static int AmmoTypeOfItem(WorldObject wo) => MissileAmmo.AmmoTypeOf(wo.Values((int)MissileAmmo.PropAmmoType, 0), wo.Name);

    /// <summary>Ammo that never runs out (<see cref="MissileAmmo.LooksInfinite"/>): UnlimitedUse, or a single unstackable item.</summary>
    internal static bool IsInfiniteAmmo(RynthCoreHost host, WorldObject wo)
    {
        bool unlimited = false;
        try { unlimited = host.HasGetObjectBoolProperty && host.TryGetObjectBoolProperty(unchecked((uint)wo.Id), MissileAmmo.PropUnlimitedUse, out bool u) && u; }
        catch { unlimited = false; }
        return MissileAmmo.LooksInfinite(unlimited, wo.Values(LongValueKey.StackCount, 0), wo.Values(LongValueKey.MaxStackSize, 0), wo.Name);
    }

    private readonly HashSet<int> _quiverItemsNoted = new();

    /// <summary>
    /// One log line per carried item named for a quiver, with what the ammo rules read from it: a server's
    /// "Universal Quiver Charm" was reported not to work and nothing in the log said what it is
    /// (R-20261224-121743-3f28).
    /// </summary>
    private void NoteQuiverItem(WorldObject wo)
    {
        if ((wo.Name ?? "").IndexOf("quiver", StringComparison.OrdinalIgnoreCase) < 0 || !_quiverItemsNoted.Add(wo.Id)) return;
        _host.Log($"[EquipDiag] quiver item 0x{(uint)wo.Id:X8} '{wo.Name}': class={wo.ObjectClass} slots=0x{wo.Values(LongValueKey.Locations, 0):X} " +
                  $"wornAt=0x{wo.Values(LongValueKey.CurrentWieldedLocation, 0):X} ammoType=0x{wo.Values((int)MissileAmmo.PropAmmoType, 0):X} " +
                  $"stack={wo.Values(LongValueKey.StackCount, 0)}/{wo.Values(LongValueKey.MaxStackSize, 0)} ammo={(IsAmmoItem(wo) ? "yes" : "no")}");
    }

    /// <summary>Every ammo stack the character carries (wielded one included), in pack order.</summary>
    internal List<AmmoCandidate> PackAmmo()
    {
        var list = new List<AmmoCandidate>();
        var rules = _settings.ItemRules;
        foreach (var wo in _worldFilter.GetDirectInventory(forceRefresh: true))
        {
            NoteQuiverItem(wo);
            if (!IsAmmoItem(wo)) continue;
            // Named ammo always has a type (its name); 0 is an ammunition-slot item with no AmmoType
            // and a name of its own (a server's infinite ammo): it is kept, as ammo of no type.
            int type = AmmoTypeOfItem(wo);
            uint uid = unchecked((uint)wo.Id);
            int? dt = _host.HasGetObjectIntProperty && _host.TryGetObjectIntProperty(uid, WeaponElements.PropDamageType, out int d) ? d : null;
            int? fx = _host.HasGetObjectIntProperty && _host.TryGetObjectIntProperty(uid, WeaponElements.PropUiEffects, out int f) ? f : null;
            bool prismatic = MissileAmmo.IsPrismatic(dt, wo.Name);
            string elem = prismatic ? "" : WeaponElements.Detect(dt, null, fx, wo.Name).Element;
            int listIdx = rules.FindIndex(r => r.Id == wo.Id);
            int quality = AmmoRecipes.OutputRank(wo.Name, MissileAmmo.CategoryOf(type));
            bool wielded = WorldObjectCache.IsWieldedByPlayer(_host, wo);
            list.Add(new AmmoCandidate(wo.Id, wo.Name, type, elem, prismatic, quality, listIdx, wielded, IsInfiniteAmmo(_host, wo)));
        }
        return list;
    }

    private static string RuleElementOf(MonsterRule? rule) =>
        rule != null && !string.IsNullOrEmpty(rule.DamageType) && !rule.DamageType.Equals("Auto", StringComparison.OrdinalIgnoreCase)
            ? WeaponElements.Normalize(rule.DamageType) : "";

    private static Func<string, int> AmmoRank(string ruleElement, CreatureWeakness.Ranking? weak, string launcherElement = "") =>
        MissileAmmo.RankBy(WeaponElements.Normalize(ruleElement), weak != null && weak.Order.Count > 0 ? WeaponPlanner.TieGroups(weak) : null, launcherElement);

    /// <summary>PropertyInt ElementalDamageBonus: what an elemental launcher adds with ammo of its element.</summary>
    private const uint PropElementalDamageBonus = 204;

    /// <summary>
    /// The element whose ammo an elemental launcher takes first, "" for a plain one. Pierce counts only with
    /// an elemental bonus read or picked in the Items list: a plain bow may read Pierce too, and its ammo
    /// goes by the target's weakness.
    /// </summary>
    private string AmmoElementOf(int launcherId, string element)
    {
        if (element.Length == 0 || element != "Pierce") return element;
        if (_settings.ItemRules.FirstOrDefault(x => x.Id == launcherId)?.ElementSource == WeaponList.SourceSet) return element;
        return _host.HasGetObjectIntProperty && _host.TryGetObjectIntProperty(unchecked((uint)launcherId), PropElementalDamageBonus, out int bonus) && bonus > 0
            ? element : "";
    }

    // ── The kind of ammo a launcher shoots, and what to do when it runs out (R-20261229-211734-7c76) ──
    // A stack that ran out was replaced by whatever else the pack had, and as crafting only starts with
    // nothing on, no more of the first kind was ever made. Now more of the same kind goes on first. With
    // none carried another kind goes on so the fight goes on, and the first is owed (AmmoOwed): between
    // fights RynthAiPlugin.Ammo.cs makes more of it when the pack has the bundles (Enable Missile
    // Crafting), and it goes back on at the next target.
    private readonly Dictionary<int, AmmoCandidate> _ammoKind = new();
    private int _ammoOwedFor;
    private string _ammoStandIn = "";

    /// <summary>The name of the ammo that ran out for the launcher in hand while other ammo stands in for it, "" = none.</summary>
    internal string AmmoOwed =>
        _ammoOwedFor != 0 && _ammoOwedFor == InHandWeaponId() && _ammoKind.TryGetValue(_ammoOwedFor, out var k) ? k.Name : "";

    /// <summary>The kind of ammo a launcher was last shooting, "" = not known (crafting asks, with the slot empty).</summary>
    internal string AmmoKindOf(int launcherId) => _ammoKind.TryGetValue(launcherId, out var k) ? k.Name : "";

    private void EndAmmoOwed() { _ammoOwedFor = 0; _ammoStandIn = ""; }

    /// <summary><paramref name="on"/> is on and fits: the launcher's kind from now on, unless it stands in for one that ran out.</summary>
    private void NoteAmmoOn(int launcherId, AmmoCandidate on, IReadOnlyList<AmmoCandidate> pack, DateTime now)
    {
        if (_ammoOwedFor != 0 && _ammoOwedFor != launcherId) EndAmmoOwed();
        if (_ammoOwedFor == launcherId && MissileAmmo.SameKind(on.Name, _ammoStandIn)) return;
        if (_ammoOwedFor == 0 && _ammoKind.TryGetValue(launcherId, out var kind) && !MissileAmmo.SameKind(on.Name, kind.Name)
            && AmmoWieldedElsewhereAt is { } elsewhere && (now - elsewhere()).TotalSeconds < 10
            && !pack.Any(a => MissileAmmo.SameKind(a.Name, kind.Name)))
        {
            OweAmmo(launcherId, kind, on);   // crafting put this on because the other ran out
            return;
        }
        _ammoKind[launcherId] = on;
        EndAmmoOwed();
    }

    private void OweAmmo(int launcherId, AmmoCandidate kind, AmmoCandidate standIn)
    {
        if (standIn.Infinite) { EndAmmoOwed(); return; }   // it never runs out: nothing to make
        bool news = _ammoOwedFor != launcherId || !MissileAmmo.SameKind(_ammoStandIn, standIn.Name);
        _ammoOwedFor = launcherId;
        _ammoStandIn = standIn.Name;
        if (news) _host.Log($"[EquipDiag] ammo: '{kind.Name}' ran out for 0x{(uint)launcherId:X8}; '{standIn.Name}' until there is more of it");
    }

    /// <summary>A launcher's own element: the Items list's, else what its properties say.</summary>
    private string LauncherElement(int id, WorldObject wo)
    {
        var r = _settings.ItemRules.FirstOrDefault(x => x.Id == id);
        string e = WeaponElements.Normalize(r?.Element);
        return e.Length > 0 ? e : ElementTracker.Read(id, wo.Name).Element;
    }

    /// <summary>
    /// The plan's view of the launchers (step 1 in the class note). Lists without a launcher come
    /// back as they are, so melee and magic plans don't change.
    /// </summary>
    internal List<WeaponCandidate> ApplyAmmo(List<WeaponCandidate> listed, string ruleElement, CreatureWeakness.Ranking? weak)
    {
        if (listed.Count == 0 || !listed.Any(c => c.Kind == CombatMode.Missile)) return listed;

        List<AmmoCandidate>? pack = null;
        var result = new List<WeaponCandidate>(listed.Count);
        var dropped = new List<(WeaponCandidate C, int Type)>();
        bool quiver = UniversalQuiverActive;
        foreach (var c in listed)
        {
            if (c.Kind != CombatMode.Missile) { result.Add(c); continue; }
            int lt = LauncherTypeOf(_worldFilter[c.Id]);
            if (lt == 0) { result.Add(c); continue; }        // thrown, or a type not known: as before

            pack ??= PackAmmo();
            string own = AmmoElementOf(c.Id, c.Element);
            var rank = AmmoRank(ruleElement, weak, own);
            var wielded = pack.FirstOrDefault(a => a.Wielded);
            var use = wielded != null && MissileAmmo.CanShoot(lt, wielded.AmmoType)
                ? wielded
                : quiver ? QuiverAmmo(lt)                    // nothing it can shoot is on: the quiver's, not the pack's
                : MissileAmmo.Choose(lt, c.Element, pack, rank);
            // An elemental launcher with its own ammo in the pack: that goes on once it is in hand
            // (BetterAmmoFor), so it counts as its own element, not as what the last bow left on.
            if (use == wielded && wielded != null && own.Length > 0 && !quiver
                && MissileAmmo.Choose(lt, c.Element, pack, rank) is { } matching
                && MissileAmmo.EffectiveElement(matching, c.Element) == own)
                use = matching;
            if (use == null)
            {
                if (c.InHand) { result.Add(c); continue; }   // ran out in hand: crafting's job, as before
                dropped.Add((c, lt));
                continue;
            }
            _noAmmoNoted.Remove(c.Id);
            // An element the user picked in the Items panel wins over the ammo's (owner's call,
            // 2026-10-01), although the server uses the ammo's element for the damage.
            if (_settings.ItemRules.FirstOrDefault(x => x.Id == c.Id)?.ElementSource == WeaponList.SourceSet)
            {
                result.Add(c);
                continue;
            }
            string e = MissileAmmo.EffectiveElement(use, c.Element);
            result.Add(e.Length > 0 && e != c.Element ? c with { Element = e } : c);
        }

        if (dropped.Count == 0) return result;
        // No launcher of the character's main kind is left: change nothing (the first launcher is
        // still wielded and ammo crafting makes ammo for it), rather than turning an archer into a
        // swordsman or a mage because the pack ran dry.
        if (listed[0].Kind == CombatMode.Missile && !result.Any(c => c.Kind == CombatMode.Missile))
            return listed;
        foreach (var (c, lt) in dropped)
            if (_noAmmoNoted.Add(c.Id))
                _host.Log($"[EquipDiag] 0x{(uint)c.Id:X8} '{c.Name}' has no {MissileAmmo.Label(lt)} in the pack — not swapping to it");
        return result;
    }

    /// <summary>What the Universal Quiver shoots, for the plan: infinite prismatic ammo of the launcher's type (no item).</summary>
    private static AmmoCandidate QuiverAmmo(int launcherType) =>
        new(0, "Universal Quiver", launcherType, "", true, int.MaxValue, -1, false, Infinite: true);

    private enum AmmoPrep { Ready, Busy, Blocked }

    /// <summary>
    /// Step 2: called right before a launcher (or thrown weapon) wield is sent. Ready: send it.
    /// Busy: ammo that must come off is on its way into the pack (wait). Blocked: it can't be put
    /// away now (no pack room, or resting after failed tries); don't send the wield, the server
    /// would refuse it. Also arms step 3's swap window when a stack it can shoot is in the pack.
    /// </summary>
    private AmmoPrep PrepareAmmoFor(int launcherId)
    {
        var lwo = _worldFilter[launcherId];
        int lt = LauncherTypeOf(lwo);
        bool thrown = lt == 0 && IsThrownWeapon(lwo);
        if (lt == 0 && !thrown) return AmmoPrep.Ready;      // a launcher of no known type: ammo left alone, as before

        DateTime now = RynthClock.Now;
        var pack = PackAmmo();
        var wielded = pack.FirstOrDefault(a => a.Wielded);
        if (!thrown && wielded != null && MissileAmmo.Fits(lt, wielded.AmmoType))
        {
            ClearAmmoDequip();
            return AmmoPrep.Ready;                            // same ammo type: it stays
        }
        if (!thrown && (UniversalQuiverActive || pack.Any(a => !a.Wielded && MissileAmmo.CanShoot(lt, a.AmmoType))))
            ArmAmmoFollowUp(launcherId, now);
        if (wielded == null) return AmmoOffSettled(now) ? AmmoPrep.Ready : AmmoPrep.Busy;

        // Ammo of another type (or of none) is wielded, or any ammo before a thrown weapon: into the pack first.
        // Ammo of no type taken off a launcher is that launcher's: the new one picks it last.
        if (!thrown && wielded.Untyped) { _ammoTakenOffId = wielded.Id; _ammoTakenOffFor = launcherId; }
        return PutAmmoAway(wielded, launcherId,
            thrown ? $"before wielding the thrown weapon 0x{(uint)launcherId:X8} '{WeaponName(launcherId)}'"
                   : $"before wielding 0x{(uint)launcherId:X8} '{WeaponName(launcherId)}'", now);
    }

    /// <summary>
    /// The ammunition slot reads empty. After our own dequip: a short settle, then the swap gate is
    /// told the move is done so the next wield goes on the server's answers rather than its full 3 s.
    /// True once settled (or nothing of ours was in flight).
    /// </summary>
    private bool AmmoOffSettled(DateTime now)
    {
        if (_ammoDequipPendingId != 0)
        {
            if (_ammoOffSeenAt == DateTime.MinValue) _ammoOffSeenAt = now;
            if ((now - _ammoOffSeenAt).TotalMilliseconds < AmmoOffSettleMs) return false;
            _weaponSwapGate?.MoveDone(_ammoDequipPendingId);
        }
        ClearAmmoDequip();
        return true;
    }

    private void ClearAmmoDequip()
    {
        _ammoDequipPendingId = 0; _ammoDequipTries = 0; _ammoDequipFor = 0; _ammoOffSeenAt = DateTime.MinValue;
    }

    /// <summary>
    /// Puts the wielded <paramref name="wielded"/> into a pack: one move in flight (Busy until it
    /// reads off or <see cref="AmmoDequipResolveMs"/> passes), <see cref="AmmoDequipMaxTries"/> tries,
    /// then Blocked for 2 min. Blocked too with no pack room.
    /// </summary>
    private AmmoPrep PutAmmoAway(AmmoCandidate wielded, int forId, string why, DateTime now)
    {
        if (_ammoDequipPendingId == wielded.Id && (now - _ammoDequipAt).TotalMilliseconds < AmmoDequipResolveMs)
            return AmmoPrep.Busy;
        if (now < _ammoDequipRestUntil) return AmmoPrep.Blocked;
        if (_ammoDequipTries >= AmmoDequipMaxTries)
        {
            _ammoDequipTries = 0;
            _ammoDequipPendingId = 0;
            _ammoDequipFor = 0;
            _ammoDequipRestUntil = now.AddMinutes(2);
            _host.Log($"[EquipDiag] {LabelOf(wielded)} 0x{(uint)wielded.Id:X8} '{wielded.Name}' didn't come off after {AmmoDequipMaxTries} tries — not swapping to 0x{(uint)forId:X8} '{WeaponName(forId)}' for 2 min");
            return AmmoPrep.Blocked;
        }
        int packId = OpenPackOverride?.Invoke() ?? WorldObjectCache.FindPackFor(_host, _worldFilter, includeMainPack: true, requireFree: 1);
        if (packId == 0 || !_host.HasMoveItemInternal)
        {
            if (packId == 0) WorldObjectCache.WarnPackFull(_host, $"can't put the {LabelOf(wielded)} away to switch launchers");
            return AmmoPrep.Blocked;
        }
        if (_weaponSwapGate != null && !_weaponSwapGate.TryBeginSwap("combat-ammo-dequip")) return AmmoPrep.Busy;

        var wo = _worldFilter[wielded.Id];
        int amount = Math.Max(1, wo?.Values(LongValueKey.StackCount, 1) ?? 1);   // the whole stack, not one arrow
        _host.MoveItemInternal(unchecked((uint)wielded.Id), unchecked((uint)packId), 0, amount);
        _weaponSwapGate?.NoteMove(wielded.Id, wieldedNow: true);
        _ammoDequipPendingId = wielded.Id;
        _ammoDequipFor = forId;
        _ammoDequipAt = now;
        _ammoDequipTries++;
        _ammoOffSeenAt = DateTime.MinValue;
        // No _lastEquipTime stamp: its 2 s equip pacing would hold the launcher after the ammo is
        // already off. Busy above (until it reads off and settles) does the waiting instead.
        _host.Log($"[EquipDiag] {LabelOf(wielded)} 0x{(uint)wielded.Id:X8} '{wielded.Name}' x{amount} -> pack 0x{(uint)packId:X8} {why} (try {_ammoDequipTries}/{AmmoDequipMaxTries})");
        return AmmoPrep.Busy;
    }

    private static string LabelOf(AmmoCandidate a) => a.Untyped ? "ammo" : MissileAmmo.Label(a.AmmoType);

    // ── Ammo by element (R-20261121-163725-da49, 2026.11.19.1) ────────────────────────────────────
    // "Bows will swap correctly but not ammo": the ammo step chose a stack only for an empty slot or
    // ammo of another type, so after a bow-to-bow swap for a monster weak to Fire, the Cold arrows
    // the last bow shot stayed on. Now, with ammo the launcher can shoot already on, the stack
    // MissileAmmo.Choose would pick for this target is wielded instead when its element ranks
    // strictly better (the Monsters rule's damage type, then the target's weaknesses). Choose's own
    // order still comes first (the listed ammo, then infinite ammo), so this only moves between
    // stacks the player would be given anyway. At most one such swap per launcher every
    // AmmoElementSwapRestSec, so a target with two equal weaknesses can't flip it back and forth.
    internal const double AmmoElementSwapRestSec = 15;
    private readonly Dictionary<int, DateTime> _ammoElementSwapAt = new();

    /// <summary>The stack to put on instead of <paramref name="wielded"/> for <paramref name="target"/>, or null.</summary>
    private AmmoCandidate? BetterAmmoFor(int launcherId, WorldObject wo, int lt, IReadOnlyList<AmmoCandidate> pack,
        AmmoCandidate wielded, WorldObject? target, MonsterRule? rule, DateTime now)
    {
        if (target == null || AmmoTracker.PendingId != 0 || _ammoDequipPendingId != 0) return null;
        if (UniversalQuiverActive) return null;               // taken off, the quiver would shoot, not the better stack
        if (_ammoElementSwapAt.TryGetValue(launcherId, out var last) && (now - last).TotalSeconds < AmmoElementSwapRestSec) return null;
        string launcherElement = LauncherElement(launcherId, wo);
        var rank = AmmoRank(RuleElementOf(rule), WeaknessFor(target), AmmoElementOf(launcherId, launcherElement));
        var usable = pack.Where(a => a.Id == wielded.Id || !AmmoTracker.Resting(a.Id, now)).ToList();
        string owed = _ammoOwedFor == launcherId ? AmmoKindOf(launcherId) : "";
        var pick = MissileAmmo.Choose(lt, launcherElement, usable, rank, sameAs: owed);
        if (pick == null || pick.Id == wielded.Id) return null;
        if (owed.Length > 0 && MissileAmmo.SameKind(pick.Name, owed) && !MissileAmmo.SameKind(wielded.Name, owed))
        {
            _ammoElementSwapAt[launcherId] = now;
            _host.Log($"[EquipDiag] ammo: there is '{pick.Name}' again: 0x{(uint)wielded.Id:X8} '{wielded.Name}' -> 0x{(uint)pick.Id:X8} for 0x{(uint)launcherId:X8} '{wo.Name}'");
            return pick;
        }
        if (rank(ElementOrPierce(pick, launcherElement)) >= rank(ElementOrPierce(wielded, launcherElement))) return null;
        _ammoElementSwapAt[launcherId] = now;
        _host.Log($"[EquipDiag] ammo by element: '{target.Name}' takes {ElementOrPierce(pick, launcherElement)} better than " +
                  $"{ElementOrPierce(wielded, launcherElement)}: 0x{(uint)wielded.Id:X8} '{wielded.Name}' -> 0x{(uint)pick.Id:X8} '{pick.Name}' " +
                  $"for 0x{(uint)launcherId:X8} '{wo.Name}'");
        return pick;
    }

    private static string ElementOrPierce(AmmoCandidate a, string launcherElement)
    {
        string e = MissileAmmo.EffectiveElement(a, launcherElement);
        return e.Length > 0 ? e : "Pierce";
    }

    private void ArmAmmoFollowUp(int launcherId, DateTime now)
    {
        if (_ammoFollowUpFor == launcherId && now < _ammoFollowUpUntil) return;
        _ammoFollowUpFor = launcherId;
        _ammoFollowUpUntil = now.AddMilliseconds(AmmoFollowUpMs);
    }

    private void EndAmmoFollowUp() { _ammoFollowUpFor = 0; _ammoFollowUpUntil = DateTime.MinValue; }

    /// <summary>
    /// True while ChangeCombatMode(Missile) must wait for <paramref name="launcherId"/> (not yet
    /// read in hand): combat is swapping to it and it, or its ammo, isn't on yet. Each request in
    /// that window was bounced by the server (no launcher, or no ammo) and flickered the stance
    /// Missile/peace/Melee for the whole swap; it also stayed the outstanding server action for
    /// 2 s, which held the swap gate at its full 3 s per step (2026-10-11 14:45:11-17). Once the
    /// launcher reads in hand, the wielded branch sends the stance after the ammo is on.
    /// A thrown weapon: only while ammo is on its way into the pack for it. A launcher of an
    /// unknown type: false (as before).
    /// </summary>
    private bool LauncherSwapHoldsStance(int launcherId)
    {
        var lwo = _worldFilter[launcherId];
        int lt = LauncherTypeOf(lwo);
        if (lt == 0) return _ammoDequipPendingId != 0 && IsThrownWeapon(lwo);
        if (_peaceSwapFor == launcherId) return true;                              // swapping in peace: Missile once it and its ammo are on
        if (_ammoDequipPendingId != 0) return true;                                // old ammo going into the pack
        if (_ammoFollowUpFor == launcherId && AmmoSwapInProgress) return true;     // its ammo goes on once it lands
        if (SwapTracker.PendingId == launcherId) return true;                      // its wield is in flight
        var wielded = PackAmmo().FirstOrDefault(a => a.Wielded);
        return wielded != null && !MissileAmmo.Fits(lt, wielded.AmmoType);        // the wrong ammo is still on
    }

    /// <summary>
    /// Step 3, with <paramref name="launcherId"/> confirmed in hand. True while the attack should
    /// wait for an ammo step (the wrong ammo going into the pack, the new stack's wield in flight).
    /// <paramref name="canShoot"/>: ammo the launcher can shoot is on (or, for a thrown weapon or a
    /// launcher of unknown type, any ammo reads wielded, as before). With neither, no attack and no
    /// Missile stance go out (the caller holds the tick).
    /// </summary>
    private bool AmmoFollowUp(int launcherId, WorldObject target, MonsterRule? rule, out bool canShoot)
    {
        canShoot = false;
        DateTime now = RynthClock.Now;
        var wo = _worldFilter[launcherId];
        int lt = LauncherTypeOf(wo);
        // Combat's own swap to this launcher (PrepareAmmoFor armed it): the launcher landed.
        bool swapped = _ammoFollowUpFor == launcherId && now < _ammoFollowUpUntil;
        if (_ammoFollowUpFor != 0 && !swapped) EndAmmoFollowUp();
        if (wo == null || lt == 0)
        {
            canShoot = HasWieldedAmmo();                      // thrown (its own ammo), or a type not known: as before
            return false;
        }
        if (swapped) SwapTracker.Confirmed(launcherId, now);
        FoldServerAnswer(AmmoTracker, now);

        var pack = PackAmmo();
        // A stack it can shoot first: a stowed one whose stale record still reads wielded must not hide it.
        var wielded = pack.FirstOrDefault(a => a.Wielded && MissileAmmo.CanShoot(lt, a.AmmoType)) ?? pack.FirstOrDefault(a => a.Wielded);
        if (wielded != null && MissileAmmo.CanShoot(lt, wielded.AmmoType))
        {
            bool ours = swapped || AmmoTracker.PendingId != 0;
            AmmoTracker.Confirmed(wielded.Id, now);
            if (ours) _host.Log($"[EquipDiag] ammo in: 0x{(uint)wielded.Id:X8} '{wielded.Name}' for 0x{(uint)launcherId:X8} '{wo.Name}'");
            EndAmmoFollowUp();
            ClearAmmoDequip();
            _noAmmoSaid.Remove(launcherId);
            NoteAmmoOn(launcherId, wielded, pack, now);
            // A stack with a better element for this target (CombatManager.Ammo.cs, "Ammo by element"):
            // this one goes into the pack, and the empty slot's step below wields that one.
            if (BetterAmmoFor(launcherId, wo, lt, pack, wielded, target, rule, now) is { } better)
            {
                var prep = PutAmmoAway(wielded, launcherId,
                    $"for '{better.Name}' ({ElementOrPierce(better, LauncherElement(launcherId, wo))}, for '{target.Name}')", now);
                if (prep != AmmoPrep.Blocked) return true;   // the slot empties, then the better stack goes on
            }
            canShoot = true;
            return false;
        }

        // Our own dequip for another launcher's swap is still on its way: that swap goes on.
        if (_ammoDequipPendingId != 0 && _ammoDequipFor != launcherId
            && (now - _ammoDequipAt).TotalMilliseconds < AmmoDequipResolveMs + AmmoOffSettleMs)
            return true;

        if (wielded != null)
        {
            // The wrong ammo is on (another launcher's, after a swap by hand or a meta): it goes into the
            // pack first, the server refuses ammo of another type with this launcher in hand.
            var prep = PutAmmoAway(wielded, launcherId, $"for 0x{(uint)launcherId:X8} '{wo.Name}' in hand", now);
            if (prep == AmmoPrep.Blocked)
            {
                SayNoAmmo(launcherId, wo.Name, lt, $"the {LabelOf(wielded)} on ('{wielded.Name}') won't come off");
                return false;
            }
            return true;
        }
        if (!AmmoOffSettled(now)) return true;

        // An item reads in the ammunition slot that the pack walk can't place (no slot or type read):
        // leave it alone, as before.
        if (AmmoTracker.PendingId == 0 && HasWieldedAmmo()) { canShoot = true; return false; }

        // The Universal Quiver charm: the slot is empty, so the server shoots its infinite prismatic ammo. Nothing
        // is wielded (pack ammo would be used up first).
        if (AmmoTracker.PendingId == 0 && UniversalQuiverActive)
        {
            EndAmmoFollowUp();
            _noAmmoSaid.Remove(launcherId);
            if (!_quiverSaid)
            {
                _quiverSaid = true;
                _host.Log($"[EquipDiag] ammo: Universal Quiver charm on: 0x{(uint)launcherId:X8} '{wo.Name}' shoots with no {MissileAmmo.Label(lt)} on");
            }
            canShoot = true;
            return false;
        }

        var usable = pack.Where(a => !AmmoTracker.Resting(a.Id, now)).ToList();
        string launcherElement = LauncherElement(launcherId, wo);
        var elementRank = AmmoRank(RuleElementOf(rule), WeaknessFor(target), AmmoElementOf(launcherId, launcherElement));
        _ammoKind.TryGetValue(launcherId, out var kind);
        var pick = MissileAmmo.Choose(lt, launcherElement, usable, elementRank,
            demoteId: _ammoTakenOffFor == launcherId ? _ammoTakenOffId : 0, sameAs: kind?.Name ?? "");
        if (pick == null)
        {
            EndAmmoFollowUp();
            SayNoAmmo(launcherId, wo.Name, lt, usable.Count < pack.Count ? "the ammo there didn't wield" : "");
            return false;
        }

        // Ammo crafting wielded some a moment ago: give the server time to answer it.
        if (!swapped && AmmoTracker.PendingId == 0 && AmmoWieldedElsewhereAt is { } elsewhere
            && (now - elsewhere()).TotalMilliseconds < AmmoElsewhereGraceMs)
            return true;

        var step = AmmoTracker.Next(pick.Id, 0, now, WeaponName);
        if (AmmoTracker.Notice != null)
        {
            _host.Log($"[EquipDiag] {AmmoTracker.Notice}");
            AmmoTracker.Notice = null;
        }
        switch (step)
        {
            case WeaponSwapTracker.Step.Wait:
                return true;
            case WeaponSwapTracker.Step.Swap:
                if (_weaponSwapGate != null && !_weaponSwapGate.TryBeginSwap("combat-ammo")) return true;
                _host.UseFor(unchecked((uint)pick.Id), "Combat", "ammo for the missile weapon");
                if (_host.HasGetLastUseDone && _host.TryGetLastUseDone(out int uSeq, out _)) _swapUseDoneSeq = uSeq;
                if (_host.HasGetLastWeenieError && _host.TryGetLastWeenieError(out int wSeq, out _, out _, out _)) _swapWeenieSeq = wSeq;
                AmmoTracker.Sent(pick.Id, 0, now);
                _lastEquipTime = now;
                // The kind it was shooting is used up, and this one is no better for the target: a stand-in.
                if (kind != null && !kind.Infinite && !MissileAmmo.SameKind(pick.Name, kind.Name)
                    && !pack.Any(a => MissileAmmo.SameKind(a.Name, kind.Name))
                    && elementRank(ElementOrPierce(pick, launcherElement)) >= elementRank(ElementOrPierce(kind, launcherElement)))
                    OweAmmo(launcherId, kind, pick);
                _host.Log($"[EquipDiag] ammo: wielding 0x{(uint)pick.Id:X8} '{pick.Name}'{(pick.Infinite ? " (infinite)" : "")} for 0x{(uint)launcherId:X8} '{wo.Name}' " +
                          $"(try {AmmoTracker.TriesFor(pick.Id)}/{AmmoTracker.MaxTries}{(swapped ? "" : ", none it can shoot was on")})");
                return true;
            case WeaponSwapTracker.Step.Hold:
                _host.Log($"[EquipDiag] ammo: not wielding 0x{(uint)pick.Id:X8} '{pick.Name}' ({AmmoTracker.HoldReason})");
                EndAmmoFollowUp();
                return false;
            default:
                EndAmmoFollowUp();
                return false;
        }
    }

    // ── Launcher swaps through peace mode (R-20261208-144857-31e2) ────────────────────────────────
    // A swap in a combat mode to a launcher whose ammo changes went through three or four stance
    // animations, 4.8-7.6 s from target lock to the first shot: the old ammo into the pack (ACE drops
    // Missile mode to peace when ammo leaves the slot), the launcher wield (ACE shuffles the stance,
    // Missile -> Melee -> Missile), the new ammo's wield (in Missile mode the client goes to peace for
    // it), then combat's own request back to Missile. ACE makes no stance change for any of these in
    // peace mode (RequiresStanceSwap is false, TryShuffleStance does nothing), so such a swap now asks
    // for peace first, puts the old ammo away, wields the launcher and its ammo there, and then makes
    // one Missile request (the wielded branch's usual one). The old ammo still goes into the pack
    // first: ACE refuses a launcher with ammo of another type (or of none) on, and refuses the new
    // ammo while the old launcher is still in hand, so the new stack can't simply replace it.
    // A swap that keeps the ammo on (same type), a thrown weapon, a launcher of unknown type, and
    // swaps to melee weapons and casters go as before. Peace not reached after PeaceSwapMaxTries
    // requests (or PeaceSwapGiveUpMs): the swap goes the old way for that launcher for PeaceSwapRestMin.
    private int _peaceSwapFor, _peaceSwapTries, _peaceSwapRestFor;
    private DateTime _peaceSwapStartedAt = DateTime.MinValue, _peaceSwapSentAt = DateTime.MinValue, _peaceSwapRestUntil = DateTime.MinValue;
    // The last tick that asked about the swap: one not asked about for PeaceSwapStaleMs was left (the
    // target died, combat stopped) and starts over, rather than counting its old tries and time.
    private DateTime _peaceSwapAskedAt = DateTime.MinValue;
    private const double PeaceSwapStaleMs = 1500;
    /// <summary>How long one peace request may take to read before it is sent again.</summary>
    private const double PeaceSwapResolveMs = 2500;
    private const int PeaceSwapMaxTries = 3;
    private const double PeaceSwapGiveUpMs = 10_000;
    private const double PeaceSwapRestMin = 2;

    private void EndPeaceSwap()
    {
        _peaceSwapFor = _peaceSwapTries = 0;
        _peaceSwapStartedAt = _peaceSwapSentAt = _peaceSwapAskedAt = DateTime.MinValue;
    }

    /// <summary>
    /// The ammunition slot must change for <paramref name="launcherId"/>: ammo on that it doesn't take
    /// (another type, or none: <see cref="PrepareAmmoFor"/> puts it away), or none on and a stack it
    /// can shoot in the pack. False for a thrown weapon or a launcher of unknown type.
    /// </summary>
    private bool AmmoChangesFor(int launcherId, out string what)
    {
        what = "";
        int lt = LauncherTypeOf(_worldFilter[launcherId]);
        if (lt == 0) return false;
        var pack = PackAmmo();
        var wielded = pack.FirstOrDefault(a => a.Wielded);
        if (wielded != null)
        {
            if (MissileAmmo.Fits(lt, wielded.AmmoType)) return false;   // same ammo: it stays on
            what = $"the {LabelOf(wielded)} on ('{wielded.Name}') comes off for {MissileAmmo.Label(lt)}";
            return true;
        }
        if (UniversalQuiverActive) return false;                       // the slot stays empty
        if (!pack.Any(a => MissileAmmo.CanShoot(lt, a.AmmoType))) return false;
        what = $"its {MissileAmmo.Label(lt)} go on";
        return true;
    }

    /// <summary>
    /// Called before combat's wield of <paramref name="launcherId"/> (not yet in hand). True while the
    /// tick waits for peace mode first (the request sent, or held by the pacing); false to go on with
    /// the wield as usual: already in peace (the wield then goes out from peace and the stance stays
    /// held, <see cref="LauncherSwapHoldsStance"/>), or a swap that doesn't go through peace.
    /// </summary>
    private bool LauncherSwapThroughPeace(int launcherId, int inHand)
    {
        DateTime now = RynthClock.Now;
        if (_peaceSwapFor != 0 && (_peaceSwapFor != launcherId || (now - _peaceSwapAskedAt).TotalMilliseconds > PeaceSwapStaleMs))
            EndPeaceSwap();                                                       // another weapon chosen meanwhile, or a swap left earlier
        _peaceSwapAskedAt = now;
        int mode = CurrentCombatMode;
        bool combatMode = mode == CombatMode.Melee || mode == CombatMode.Missile || mode == CombatMode.Magic;
        if (_peaceSwapFor == 0)
        {
            if (!combatMode || !_host.HasChangeCombatMode) return false;   // no mode call: nothing to ask peace with
            if (_peaceSwapRestFor == launcherId && now < _peaceSwapRestUntil) return false;
            if (!AmmoChangesFor(launcherId, out string what)) return false;
            _peaceSwapFor = launcherId;
            _peaceSwapTries = 0;
            _peaceSwapStartedAt = now;
            _peaceSwapSentAt = DateTime.MinValue;
            _host.Log($"[EquipDiag] swap: 0x{(uint)inHand:X8} '{WeaponName(inHand)}' -> 0x{(uint)launcherId:X8} '{WeaponName(launcherId)}' goes through peace mode " +
                      $"({what}; mode {CombatModeName(mode)}): the launcher and its ammo go on in peace, then one Missile request");
        }
        if (!combatMode) return false;   // in peace: the wield goes out below

        // Waiting here is an ammo swap, not a stall (the stall watchdog's no-ammo exemption).
        _lastMissileNoAmmoAt = now;
        if (_peaceSwapSentAt != DateTime.MinValue && (now - _peaceSwapSentAt).TotalMilliseconds < PeaceSwapResolveMs) return true;
        if (_peaceSwapTries >= PeaceSwapMaxTries || (now - _peaceSwapStartedAt).TotalMilliseconds >= PeaceSwapGiveUpMs)
        {
            _host.Log($"[EquipDiag] swap to 0x{(uint)launcherId:X8} '{WeaponName(launcherId)}': peace mode not reached " +
                      $"({_peaceSwapTries} request(s) in {(now - _peaceSwapStartedAt).TotalMilliseconds:0} ms, mode {CombatModeName(mode)}) — swapping in {CombatModeName(mode)} mode for {PeaceSwapRestMin:0} min");
            _peaceSwapRestFor = launcherId;
            _peaceSwapRestUntil = now.AddMinutes(PeaceSwapRestMin);
            EndPeaceSwap();
            return false;
        }
        // Held by the pacing (another action unanswered, the player's own cast): next tick, not a try.
        if (!_host.ChangeCombatModeFor(CombatMode.NonCombat, "Combat", "launcher swap: peace first, its ammo changes")) return true;
        _peaceSwapTries++;
        _peaceSwapSentAt = now;
        _host.Log($"[EquipDiag] swap: peace mode before 0x{(uint)launcherId:X8} '{WeaponName(launcherId)}' (mode {CombatModeName(mode)}, try {_peaceSwapTries}/{PeaceSwapMaxTries})");
        return true;
    }

    /// <summary>No ammo this launcher can shoot: logged and said in chat once (until ammo is on it again).</summary>
    private void SayNoAmmo(int launcherId, string launcherName, int lt, string why)
    {
        if (!_noAmmoSaid.Add(launcherId)) return;
        string label = MissileAmmo.Label(lt);
        string extra = why.Length > 0 ? $" ({why})" : "";
        _host.Log($"[EquipDiag] no {label} it can shoot for 0x{(uint)launcherId:X8} '{launcherName}'{extra} — holding its attacks");
        string crafting = _settings.EnableMissileCrafting ? " Missile crafting will try to make some." : "";
        _host.WriteToChat($"[RynthAi] No {label} for {launcherName}{extra}: not shooting with it.{crafting}", 2);
    }
}
