using System;
using System.Collections.Generic;
using RynthCore.Plugin.Shared;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi;

// Essences the character's Summoning is too low for (R-20261227-203301-b72d). The server answers such a use
// at once ("Your Summoning is too low to use that item's magic.") and starts no cooldown, but the summoner
// didn't know the line: it waited out the 8 s action timeout, parked the essence for 45 s and tried the next
// one, often too high as well, so a listed essence the character could use came out 10-30 s late or never.
//
//   * The answer ends the summon now, and the essence is left out until Summoning rises (a buff landing, a
//     level gained) or SkillRetryMs passes.
//   * An essence whose own requirement reads above Summoning goes behind the ones that can be used. It is
//     not left out on the read alone: a wrong read then costs one refused use, not the pet.
internal sealed partial class PetManager
{
    private const uint IntUseRequiresSkill = 366, IntUseRequiresSkillLevel = 367, IntUseRequiresSkillSpec = 368;
    private const int STypeSummoning = 54;
    /// <summary>An essence refused for skill is tried again after this, whatever Summoning reads.</summary>
    internal const long SkillRetryMs = 10 * 60_000;
    /// <summary>...and after this when the skill reads high enough (the answer may belong to another item, used by hand).</summary>
    internal const long SkillOddRetryMs = 60_000;

    // Essence -> Summoning when the server refused it (0: not readable), and when to try again anyway.
    private readonly Dictionary<int, (int Skill, long Until)> _tooHigh = new();
    private readonly HashSet<string> _tooHighSaid = new(StringComparer.OrdinalIgnoreCase);

    private int SummoningNow() => _skills == null ? 0 : _skills[AcSkillType.Summoning].Buffed;

    /// <summary>The Summoning level the essence's use asks for; 0 when it asks for none or isn't read yet.</summary>
    private int SummoningNeeded(int deviceId)
    {
        if (!_host.HasGetObjectIntProperty) return 0;
        uint id = unchecked((uint)deviceId);
        bool summoning = (_host.TryGetObjectIntProperty(id, IntUseRequiresSkill, out int s) && s == STypeSummoning)
                      || (_host.TryGetObjectIntProperty(id, IntUseRequiresSkillSpec, out int sp) && sp == STypeSummoning);
        return summoning && _host.TryGetObjectIntProperty(id, IntUseRequiresSkillLevel, out int need) && need > 0 ? need : 0;
    }

    /// <summary>The server refused this essence for skill, and Summoning hasn't risen since.</summary>
    private bool RefusedForSkill(int deviceId, long now)
    {
        if (!_tooHigh.TryGetValue(deviceId, out var r)) return false;
        if (now < r.Until && SummoningNow() <= r.Skill) return true;
        _tooHigh.Remove(deviceId);
        return false;
    }

    /// <summary>The same essences, the ones that read too high for Summoning last (each part keeps its order).</summary>
    private List<int> UsableFirst(List<int> ordered)
    {
        int have = SummoningNow();
        if (have <= 0 || ordered.Count < 2) return ordered;
        var usable = new List<int>(ordered.Count);
        var tooHigh = new List<int>();
        foreach (int id in ordered) (SummoningNeeded(id) > have ? tooHigh : usable).Add(id);
        usable.AddRange(tooHigh);
        return usable;
    }

    /// <summary>The server's "Your Summoning is too low to use that item's magic." for the summon in flight.</summary>
    private bool OnSummoningTooLow(string text)
    {
        if (!text.Contains("Summoning is too low to use", StringComparison.OrdinalIgnoreCase)) return false;
        int id = _activeDeviceId;
        if (id == 0) return false;
        long now = NowMs;
        int have = SummoningNow(), need = SummoningNeeded(id);
        bool odd = need > 0 && have >= need;
        if (_tooHigh.Count > 64) _tooHigh.Clear();
        _tooHigh[id] = (have, now + (odd ? SkillOddRetryMs : SkillRetryMs));
        _deviceCooldownUntil.Remove(id);                       // refused before it started a cooldown
        ActionPacer.NoteRefused(unchecked((uint)id));          // the use's answer: combat and buffs stop waiting on it
        _claimNewPetsUntil = 0;                                // no pet comes from it

        string name = _objectCache[id]?.Name is { Length: > 0 } n ? n : $"essence 0x{(uint)id:X8}";
        string levels = have > 0 && need > 0 ? $" ({have}, it needs {need})" : have > 0 ? $" ({have})" : "";
        _host.Log($"[RynthAi] Pet: the server refused '{name}' (0x{(uint)id:X8}): Summoning too low{levels}; left out until it rises, trying the next essence now.");
        if (_tooHighSaid.Add(name))
        {
            try { _host.WriteToChat($"[RynthAi] Pet: your Summoning{levels} can't use '{name}' yet; trying your other essences.", 2); } catch { }
        }
        GoIdle();
        _lastThinkAt = 0;
        return true;
    }
}
