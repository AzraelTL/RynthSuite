// ============================================================================
//  RynthSuite - Combat/BuffManager.HealOthers.cs
//  Heal Others (VTank's Recharge "Helper" lines, 2026-12-14): heal, restam and
//  remana fellowship members with Heal Other, Revitalize Other and Infuse Mana
//  Other, at Settings > Recharge > Heal Others.
//
//    Heal Others On          the switch (off by default: the three lines were
//                            in the panel and in metas long before anything
//                            acted on them, at 50 / 10 / 10)
//    Heal Others At          a member's health under this %: Heal Other
//    Re-stam Others At       stamina under it: Revitalize Other
//    Infuse Others At        mana under it: Infuse Mana Other, only while your
//                            own mana is over Infuse Others Min Own Mana (the
//                            spell gives away a quarter of yours)
//    Heal Others Range       a member further than this (or out of sight) is
//                            left alone
//    Top Off To (3 lines)    optional, 0 = off: Heal Others To, Re-stam Others To and
//                            Infuse Others To. A member who dipped under a line and was
//                            helped keeps being helped for that vital, after the line, until
//                            it reaches this % (a "to" not above its line is off). Dips come
//                            first; see FellowVitalsBook for when a run ends.
//
//  Who: fellowship members, from the server's fellowship events (FellowVitalsBook).
//  Order: your own vitals first (CheckVitals); then any member's health under its
//  line, the lowest first; then stamina, then mana. One cast per vitals step, through
//  the same cast step as your own vital spells (CastVital: the family park, the
//  wand swap / Magic stance, the pending-cast bookkeeping and the chat result line,
//  "You cast Heal Other VI on Bob and restore ...").
//
//  While a member is under a line and can be helped, vitals hold the arbiter's tick
//  (WantsVitalRecharge), as your own heal does, so a fight doesn't cast over it.
//  After a cast that member waits for its next update from the server; a step that
//  could do nothing (no spell known, no mana, refused) backs off a few seconds, so
//  an unhelpable member can't hold the bot.
// ============================================================================
using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

public partial class BuffManager
{
    public const string LabelHealOthers = "Healing others";

    private const double HealOthersBackoffMs = 3000;
    private const double HealOthersWantCacheMs = 250;

    internal FellowVitalsBook Fellows { get; } = new();

    /// <summary>
    /// The characters played in other clients on this computer ("Also heal my other clients",
    /// Combat/LocalClientVitals.cs), those in the fellowship left out: Fellows has them already.
    /// </summary>
    internal FellowVitalsBook Locals { get; } = new();

    /// <summary>
    /// The other clients' characters as they are now. A member's numbers are taken when they changed; one
    /// cast at whose numbers did not move stays held (as a fellowship member waits for the server's next
    /// update) for LocalClientVitals.HeldAfterCastMs, then is looked at again: a fizzle must not strand it.
    /// </summary>
    internal void SetLocalClients(IReadOnlyList<LocalVital> clients, DateTime now)
    {
        uint self = (uint)_host.GetPlayerId();
        var seen = new HashSet<uint>();
        foreach (LocalVital c in clients)
        {
            if (c.Id == 0 || c.Id == self || Fellows.TryGet(c.Id, out _)) continue;
            seen.Add(c.Id);
            bool known = Locals.TryGet(c.Id, out FellowVitalsBook.Member? m);
            bool changed = !known || m!.Health != c.Health || m.Stamina != c.Stamina || m.Mana != c.Mana
                           || m.MaxHealth != c.MaxHealth || m.MaxStamina != c.MaxStamina || m.MaxMana != c.MaxMana;
            if (changed || !m!.AwaitingUpdate || (now - m.CastAt).TotalMilliseconds >= LocalClientVitals.HeldAfterCastMs)
                Locals.Update(c.Id, c.Name, c.MaxHealth, c.MaxStamina, c.MaxMana, c.Health, c.Stamina, c.Mana, now);
        }
        if (Locals.Count == seen.Count) return;
        var gone = new List<uint>();
        foreach (var m in Locals.Members) if (!seen.Contains(m.Id)) gone.Add(m.Id);
        foreach (uint id in gone) Locals.Remove(id);
    }

    private DateTime _healOthersBackoffUntil = DateTime.MinValue;
    private DateTime _healOthersWantAt = DateTime.MinValue;
    private bool _healOthersWantCached;
    private string _healOthersLastNo = "";

    /// <summary>Casts sent at fellowship members (status, tests).</summary>
    internal int HealOthersCasts { get; private set; }

    /// <summary>What the last heal-others step did or why it couldn't (/ra healothers status).</summary>
    internal string HealOthersLast { get; private set; } = "";

    /// <summary>Base spell name for each vital.</summary>
    internal static string HealOthersSpell(FellowVital v) => v switch
    {
        FellowVital.Health => "Heal Other",
        FellowVital.Stamina => "Revitalize Other",
        _ => "Infuse Mana Other",
    };

    private bool HealOthersEnabled => _settings.IsMacroRunning && _settings.HealOthersOn
        && (_settings.HealOthersAt > 0 || _settings.RestamOthersAt > 0 || _settings.InfuseOthersAt > 0);

    /// <summary>The fellow to help now (null = none), with the lines and the range applied.</summary>
    private FellowVitalsBook.Member? PickFellow(out FellowVital vital) => PickFellow(out vital, out _);

    /// <summary>As above, and the book the member is in: the fellowship first, then (with the setting on) this computer's other clients.</summary>
    private FellowVitalsBook.Member? PickFellow(out FellowVital vital, out FellowVitalsBook book)
    {
        vital = FellowVital.Health;
        book = Fellows;
        bool locals = _settings.HealLocalClients && Locals.Count > 0;
        if (!HealOthersEnabled || (Fellows.Count == 0 && !locals)) return null;
        uint self = (uint)_host.GetPlayerId();
        // Infuse only while our own mana can spare it.
        int manaLine = _vitals.MaxMana > 0 && _vitals.ManaPct > _settings.InfuseOthersMinOwnMana ? _settings.InfuseOthersAt : 0;
        FellowVitalsBook.Member? m = Fellows.Count == 0 ? null
            : Fellows.Pick(self, _settings.HealOthersAt, _settings.RestamOthersAt, manaLine,
                _settings.HealOthersTo, _settings.RestamOthersTo, manaLine > 0 ? _settings.InfuseOthersTo : 0,
                RynthClock.Now, InReach, out vital);
        if (m != null || !locals) return m;
        book = Locals;
        return Locals.Pick(self, _settings.HealOthersAt, _settings.RestamOthersAt, manaLine,
            _settings.HealOthersTo, _settings.RestamOthersTo, manaLine > 0 ? _settings.InfuseOthersTo : 0,
            RynthClock.Now, InReach, out vital);
    }

    /// <summary>In sight and within Heal Others Range.</summary>
    private bool InReach(FellowVitalsBook.Member m)
    {
        var cache = _worldObjectCache;
        if (cache == null) return false;
        double d = cache.Distance(unchecked((int)_host.GetPlayerId()), unchecked((int)m.Id));
        return d < double.MaxValue && d <= Math.Max(1, _settings.HealOthersRange);
    }

    /// <summary>
    /// A fellowship member is under a Heal Others line and can be helped now (part of
    /// WantsVitalRecharge). Not while our own vitals want the tick, inside a back-off, or with the
    /// switch off. Cached a quarter second: the arbiter and the managers ask several times a tick.
    /// </summary>
    internal bool WantsHealOthersNow()
    {
        if (!HealOthersEnabled) return false;
        DateTime now = RynthClock.Now;
        if (now < _healOthersBackoffUntil) return false;
        if ((now - _healOthersWantAt).TotalMilliseconds < HealOthersWantCacheMs) return _healOthersWantCached;
        _healOthersWantAt = now;
        try { _healOthersWantCached = PickFellow(out _) != null; }
        catch { _healOthersWantCached = false; }
        return _healOthersWantCached;
    }

    /// <summary>
    /// The heal-others step, after our own vitals had nothing to do (HeartbeatCore). True when it
    /// acted or is mid-step (a wand swap): the tick is used. False: nothing to do, or it could do
    /// nothing (then it backs off).
    /// </summary>
    internal bool CheckOthersVitals()
    {
        if (!HealOthersEnabled || RynthClock.Now < _healOthersBackoffUntil) return false;
        FellowVitalsBook.Member? m = PickFellow(out FellowVital vital, out FellowVitalsBook book);
        if (m == null) return false;

        string baseName = HealOthersSpell(vital);
        int pct = m.Pct(vital);
        string who = m.Name.Length > 0 ? m.Name : $"0x{m.Id:X8}";
        string vitalWord = vital switch { FellowVital.Health => "health", FellowVital.Stamina => "stamina", _ => "mana" };

        // The highest level known, allowed by Life Magic, not refused for components, and payable now.
        uint mana = _vitals.CurrentMana;
        int spellId = _spellManager.GetDynamicSelfBuffId(baseName, AcSkillType.LifeMagic,
            id => LevelLacksComponents(id) || (_vitals.MaxMana > 0 && SpellManaCost(id) > mana));
        if (spellId == 0)
            return HealOthersNo($"{who}'s {vitalWord} is {pct}%, but no level of {baseName} can be cast now (not known, no components, or mana {mana})");

        string spellName = SpellTableStub.GetById(spellId)?.Name ?? baseName;
        bool handled = CastVital(spellId, m.Id, LabelHealOthers, baseName, out bool sent);
        if (sent)
        {
            book.NoteCast(m.Id, vital, pct, RynthClock.Now);
            HealOthersCasts++;
            _healOthersLastNo = "";
            HealOthersLast = $"{spellName} on {who} ({vitalWord} {pct}%)";
            _healOthersWantAt = DateTime.MinValue;   // the next ask re-picks (this member is held now)
            _host.Log($"[RynthAi] Heal Others: {spellName} on {who} ({vitalWord} {pct}%, line {LineFor(vital)}%).");
            return true;
        }
        if (handled) return true;   // a wand swap / Magic stance step is under way: the tick is used
        return HealOthersNo($"{spellName} on {who} ({vitalWord} {pct}%) not cast: {_vitalWhy}");
    }

    private int LineFor(FellowVital v) => v switch
    {
        FellowVital.Health => _settings.HealOthersAt,
        FellowVital.Stamina => _settings.RestamOthersAt,
        _ => _settings.InfuseOthersAt,
    };

    /// <summary>Nothing could be done: say why (once per reason) and back off.</summary>
    private bool HealOthersNo(string why)
    {
        _healOthersBackoffUntil = RynthClock.Now.AddMilliseconds(HealOthersBackoffMs);
        _healOthersWantCached = false;
        HealOthersLast = why;
        if (why != _healOthersLastNo)
        {
            _healOthersLastNo = why;
            _host.Log("[RynthAi] Heal Others: " + why + $"; trying again in {HealOthersBackoffMs / 1000:0} s.");
        }
        return false;
    }

    /// <summary>/ra healothers status: the switch, the lines and the members known.</summary>
    internal string HealOthersStatus()
    {
        var s = _settings;
        var sb = new System.Text.StringBuilder();
        sb.Append($"Heal Others {(s.HealOthersOn ? "on" : "off")}: heal under {s.HealOthersAt}%, re-stam under {s.RestamOthersAt}%, " +
                  $"infuse under {s.InfuseOthersAt}% (own mana over {s.InfuseOthersMinOwnMana}%), range {s.HealOthersRange} m. ");
        if (s.HealOthersTo > s.HealOthersAt || s.RestamOthersTo > s.RestamOthersAt || s.InfuseOthersTo > s.InfuseOthersAt)
            sb.Append($"Top off to: health {(s.HealOthersTo > s.HealOthersAt ? s.HealOthersTo + "%" : "off")}, stamina {(s.RestamOthersTo > s.RestamOthersAt ? s.RestamOthersTo + "%" : "off")}, " +
                      $"mana {(s.InfuseOthersTo > s.InfuseOthersAt ? s.InfuseOthersTo + "%" : "off")}. ");
        if (Fellows.Count == 0) sb.Append("No fellowship members known (the server sends them on joining and as their vitals change).");
        else
        {
            sb.Append($"{Fellows.Count} member(s): ");
            uint self = (uint)_host.GetPlayerId();
            bool first = true;
            foreach (var m in Fellows.Members)
            {
                if (m.Id == self) continue;
                if (!first) sb.Append("; ");
                first = false;
                string where = InReach(m) ? "in range" : "out of range or sight";
                sb.Append($"{(m.Name.Length > 0 ? m.Name : $"0x{m.Id:X8}")} H {m.Pct(FellowVital.Health)}% S {m.Pct(FellowVital.Stamina)}% M {m.Pct(FellowVital.Mana)}% ({where}{(m.AwaitingUpdate ? ", waiting for an update after a cast" : "")})");
            }
            sb.Append('.');
        }
        sb.Append($" My other clients: {(s.HealLocalClients ? "on" : "off")}");
        if (s.HealLocalClients)
        {
            if (Locals.Count == 0) sb.Append(" (none seen: each client must run this RynthAi build and have a character in the world)");
            foreach (var m in Locals.Members)
                sb.Append($"; {(m.Name.Length > 0 ? m.Name : $"0x{m.Id:X8}")} H {m.Pct(FellowVital.Health)}% S {m.Pct(FellowVital.Stamina)}% M {m.Pct(FellowVital.Mana)}% ({(InReach(m) ? "in range" : "out of range or sight")})");
        }
        sb.Append('.');
        if (HealOthersLast.Length > 0) sb.Append(" Last: " + HealOthersLast + ".");
        return sb.ToString();
    }
}
