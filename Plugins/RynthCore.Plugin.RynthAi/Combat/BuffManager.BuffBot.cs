using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.BuffBot;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// The buff bot's casts (BuffBot/BuffBotManager.cs): one spell on another player, through the same
/// gates buffing's own casts wait on (a cast still resolving, a pending self buff or heal, the
/// too-busy backoff, the client's busy count) and the same wand swap / Magic stance. The cast is
/// tracked like buffing's (CastTracker), so the next one waits for the server to finish it.
/// </summary>
public partial class BuffManager
{
    /// <summary>The spells the buff bot would cast now for <paramref name="buffs"/> (empty: the buff list): other-cast ids.</summary>
    internal List<int> BuffBotSpellIds(IReadOnlyList<string>? buffs, out List<string> missing)
    {
        IEnumerable<string> names = buffs != null && buffs.Count > 0 ? buffs : BuildDynamicBuffList();
        var selfIds = new List<int>();
        foreach (string raw in names)
        {
            string name = (raw ?? "").Trim();
            if (name.Length == 0) continue;
            int exact = SpellDatabase.GetIdByName(name);
            int id = exact != 0 ? exact : _spellManager.GetDynamicSelfBuffId(name, SkillForBuff(name), LevelLacksComponents);
            if (id != 0 && IsLastingBuff(id)) selfIds.Add(id);
        }
        bool warm = _spellManager.IsKnownSnapshotWarm;
        return BuffBotSpells.OtherVersions(selfIds,
            id => (!warm || _spellManager.IsKnownSpellId(id)) && !LevelLacksComponents(id), out missing);
    }

    /// <summary>One buff bot cast of <paramref name="spellId"/> on <paramref name="targetId"/>.</summary>
    internal BuffBotCast CastForBuffBot(uint targetId, int spellId, out string why)
    {
        why = "";
        if (targetId == 0) { why = "no target"; return BuffBotCast.Failed; }
        if (!_host.HasCastSpell) { why = "this RynthCore can't cast"; return BuffBotCast.Failed; }
        if (_pendingSpellId != 0) { why = "a buff or heal of yours is resolving"; return BuffBotCast.Wait; }
        if (IsAwaitingCastResolution()) { why = "the last cast is still resolving"; return BuffBotCast.Wait; }
        if (RynthClock.Now < _busyBackoffUntil) { why = "the server said too busy"; return BuffBotCast.Wait; }
        if (BusyCount > 0) { why = "the client is busy"; return BuffBotCast.Wait; }
        if (!EnsureMagicMode(forBuff: true))
        {
            if (_wandSwapExhausted || _magicModeBlocked) { why = "couldn't switch to Magic mode"; return BuffBotCast.Failed; }
            why = "getting the wand out";
            return BuffBotCast.Wait;
        }
        string name = SpellDatabase.GetSpellNameOrId(spellId);
        bool ok = _host.CastSpellFor(targetId, spellId, "BuffBot", name + " (buff bot)");
        _lastCastAttempt = RynthClock.Now;
        if (!ok) { why = "the client refused the cast"; return BuffBotCast.Failed; }
        NoteCastIssued(spellId);
        return BuffBotCast.Sent;
    }
}
