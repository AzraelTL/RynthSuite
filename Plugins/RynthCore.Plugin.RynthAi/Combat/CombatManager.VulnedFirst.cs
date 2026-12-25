// ============================================================================
//  RynthAi - Combat/CombatManager.VulnedFirst.cs
//  "Vulned monsters first" (2026-12-21, setting VulnedFirst, off by default): in a
//  group with one vuln caster, the others attack what is vulned. The server never
//  says what a fellow targets or which spells are on a monster, but it sends every
//  client near it the effect a spell plays on its target (message 0xF755: object,
//  effect, speed), and in the game's spell table each vulnerability, and Imperil,
//  has an effect of its own. Whoever cast it counts, this character included.
// ============================================================================
using System;
using System.Collections.Concurrent;

namespace RynthCore.Plugin.RynthAi;

public partial class CombatManager
{
    // When each monster was last seen getting one (Environment.TickCount64). Written off the tick.
    private readonly ConcurrentDictionary<int, long> _vulnedAt = new();
    private const long VulnedMs = 4 * 60 * 1000;   // about how long the higher levels last
    private const int VulnedMax = 512;

    /// <summary>The target effects of Fire, Piercing, Blade, Acid, Cold and Lightning Vulnerability, and of
    /// Bludgeoning Vulnerability and Imperil (the same one), from the spell table.</summary>
    internal static bool IsVulnEffect(uint effect) => effect is 44 or 46 or 48 or 50 or 52 or 54 or 56;

    /// <summary>A play-effect message's body (object id, effect id, speed). Any thread.</summary>
    internal void NoteEffect(ReadOnlySpan<byte> body)
    {
        if (body.Length < 8 || !IsVulnEffect(BitConverter.ToUInt32(body[4..]))) return;
        if (_vulnedAt.Count >= VulnedMax) _vulnedAt.Clear();
        int id = BitConverter.ToInt32(body);
        if (!IsVulned(id)) _host.Log($"[CombatTarget] vulned: 0x{(uint)id:X8} (effect {BitConverter.ToUInt32(body[4..])})");
        _vulnedAt[id] = Environment.TickCount64;
    }

    internal bool IsVulned(int id) => _vulnedAt.TryGetValue(id, out long at) && Environment.TickCount64 - at < VulnedMs;

    private bool AnyVulnedCandidate(int topPriority, double range)
    {
        if (!_settings.VulnedFirst || _vulnedAt.IsEmpty) return false;
        foreach (var c in _scannedTargets)
            if (c.Distance <= range && PriorityOf(c.Id) >= topPriority && IsVulned(c.Id)) return true;
        return false;
    }
}
