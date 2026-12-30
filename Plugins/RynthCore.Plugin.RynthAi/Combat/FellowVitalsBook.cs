// ============================================================================
//  RynthSuite - Combat/FellowVitalsBook.cs
//  The fellowship members' vitals, from the server's fellowship game events:
//    0x02BE  the whole fellowship (every member, with max and current vitals)
//    0x02C0  one member changed (ACE sends one whenever a member's vitals change)
//    0x00A3 / 0x00A4  a member quit / was dismissed
//    0x02BF  the fellowship was disbanded
//  Read by Heal Others (BuffManager.HealOthers.cs). Pure: no host, so tests drive it.
//
//  Held after a cast: once RynthAi casts at a member, that member's numbers are old
//  until the server sends the member again. Until then the member is not picked, so a
//  heal that landed (or a server that stopped sending) can't make RynthAi cast again
//  and again at a stale low number. Pump thread only.
//  The hold has a limit (2026-12-28): a heal that fizzled changes nothing, so the server
//  sends nothing, and the member was never helped again. After HoldLimitMs the member is a
//  pick again; each cast that goes unanswered doubles the limit, so a server that sends
//  nothing at all costs few casts.
//
//  Top off (2026-12-18, optional, off by default): a member who dipped under a line and was
//  cast on stays a pick for that vital after the line, until it reaches the line's "to" level
//  (Heal Others Top Off To and its two twins). The run ends when the vital reaches "to", when the
//  last cast was longer than TopOffHoldMs ago, when a cast showed no gain, or when the member
//  leaves or dies. Dips (under a line) are always picked before any top-off. With every "to" at
//  0 (or not above its line) nothing here is reached and the picks are exactly those of Heal
//  Others without it.
// ============================================================================
using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi;

internal enum FellowVital { Health, Stamina, Mana }

internal sealed class FellowVitalsBook
{
    internal sealed class Member
    {
        public uint Id;
        public string Name = "";
        public uint MaxHealth, MaxStamina, MaxMana;
        public uint Health, Stamina, Mana;
        public DateTime UpdatedAt;
        public DateTime CastAt = DateTime.MinValue;   // RynthAi's last cast at this member
        public int Unanswered;                        // casts in a row with no update from the server after them

        /// <summary>The top-off run for each vital (Health, Stamina, Mana).</summary>
        internal readonly TopOffRun[] TopOff = new TopOffRun[3];

        public int Pct(FellowVital v) => v switch
        {
            FellowVital.Health => Percent(Health, MaxHealth),
            FellowVital.Stamina => Percent(Stamina, MaxStamina),
            _ => Percent(Mana, MaxMana),
        };

        private static int Percent(uint cur, uint max) => max == 0 ? 100 : (int)Math.Min(100, cur * 100L / max);

        /// <summary>Cast at since the server last sent this member: its numbers are from before that cast.</summary>
        public bool AwaitingUpdate => CastAt != DateTime.MinValue && UpdatedAt <= CastAt;

        /// <summary>Held after a cast: waiting for an update, and not yet for HoldLimitMs (doubled per unanswered cast).</summary>
        public bool Held(DateTime now) => AwaitingUpdate
            && (now - CastAt).TotalMilliseconds < HoldLimitMs * (1 << Math.Clamp(Unanswered - 1, 0, HoldDoublings));
    }

    /// <summary>A member's top-off run for one vital: begun by a cast, ended as the class comment says.</summary>
    internal struct TopOffRun
    {
        public bool On;
        public int LevelAtCast;
        public DateTime CastAt;
    }

    /// <summary>A top-off run with no cast for this long lapses (the member walked off, or healed himself).</summary>
    internal const double TopOffHoldMs = 30000;

    /// <summary>How long a member with no update after a cast is held (a cast and the server's answer take about 3 s).</summary>
    internal const double HoldLimitMs = 6000;
    private const int HoldDoublings = 3;   // 6, 12, 24, then 48 s

    private readonly Dictionary<uint, Member> _members = new();

    /// <summary>When the server last sent any member (ourselves included): the updates are coming.</summary>
    public DateTime LastHeardAt { get; private set; } = DateTime.MinValue;

    /// <summary>A member cast at longer than <paramref name="ms"/> ago with no update since.</summary>
    public bool AnyAwaitingLongerThan(double ms, DateTime now)
    {
        foreach (Member m in _members.Values)
            if (m.AwaitingUpdate && (now - m.CastAt).TotalMilliseconds >= ms) return true;
        return false;
    }

    public int Count => _members.Count;
    public IEnumerable<Member> Members => _members.Values;

    public bool TryGet(uint id, out Member m) => _members.TryGetValue(id, out m!);

    /// <summary>0x02BE: the members are exactly these (those gone are dropped; casts already held stay held).</summary>
    public void SetAll(IEnumerable<(uint Id, string Name, uint MaxH, uint MaxS, uint MaxM, uint H, uint S, uint M)> fellows, DateTime now)
    {
        var seen = new HashSet<uint>();
        foreach (var f in fellows)
        {
            seen.Add(f.Id);
            Update(f.Id, f.Name, f.MaxH, f.MaxS, f.MaxM, f.H, f.S, f.M, now);
        }
        var gone = new List<uint>();
        foreach (uint id in _members.Keys) if (!seen.Contains(id)) gone.Add(id);
        foreach (uint id in gone) _members.Remove(id);
    }

    /// <summary>0x02C0 (or one entry of 0x02BE): a member's current numbers.</summary>
    public void Update(uint id, string name, uint maxH, uint maxS, uint maxM, uint h, uint s, uint m, DateTime now)
    {
        if (id == 0) return;
        if (!_members.TryGetValue(id, out Member? mem)) _members[id] = mem = new Member { Id = id };
        if (!string.IsNullOrEmpty(name)) mem.Name = name;
        mem.MaxHealth = maxH; mem.MaxStamina = maxS; mem.MaxMana = maxM;
        mem.Health = h; mem.Stamina = s; mem.Mana = m;
        mem.UpdatedAt = now;
        mem.Unanswered = 0;
        LastHeardAt = now;
    }

    public void Remove(uint id) => _members.Remove(id);

    public void Clear() => _members.Clear();

    /// <summary>RynthAi cast at <paramref name="id"/>: hold it until the server sends it again (or the limit passes).</summary>
    public void NoteCast(uint id, DateTime now)
    {
        if (!_members.TryGetValue(id, out Member? m)) return;
        m.CastAt = now;
        m.Unanswered++;
    }

    /// <summary>As above, and the cast's vital and the % it was cast at start or extend that vital's top-off run.</summary>
    public void NoteCast(uint id, FellowVital vital, int pctAtCast, DateTime now)
    {
        if (!_members.TryGetValue(id, out Member? m)) return;
        m.CastAt = now;
        m.Unanswered++;
        m.TopOff[(int)vital] = new TopOffRun { On = true, LevelAtCast = pctAtCast, CastAt = now };
    }

    /// <summary>
    /// The member to help now and which vital: health first (any member under its line, the lowest
    /// first), then stamina, then mana. Skips <paramref name="selfId"/>, members with no vitals read,
    /// dead ones (health 0), members held after a cast, and those <paramref name="usable"/> refuses
    /// (out of range or out of sight). A line of 0 is off.
    /// </summary>
    public Member? Pick(uint selfId, int healLine, int stamLine, int manaLine, Func<Member, bool> usable, out FellowVital vital)
        => Pick(selfId, healLine, stamLine, manaLine, 0, 0, 0, DateTime.MinValue, usable, out vital);

    /// <summary>
    /// <see cref="Pick(uint,int,int,int,Func{Member,bool},out FellowVital)"/>, and then, only when no member is under a
    /// line, the members still being topped off: for a vital whose "to" is above its line, the member
    /// (cast on for that vital within <see cref="TopOffHoldMs"/>) under "to", the lowest first.
    /// </summary>
    public Member? Pick(uint selfId, int healLine, int stamLine, int manaLine, int healTo, int stamTo, int manaTo,
                        DateTime now, Func<Member, bool> usable, out FellowVital vital)
    {
        foreach (var (v, line) in new[] { (FellowVital.Health, healLine), (FellowVital.Stamina, stamLine), (FellowVital.Mana, manaLine) })
        {
            if (line <= 0) continue;
            Member? best = null;
            int bestPct = int.MaxValue;
            foreach (Member m in _members.Values)
            {
                if (m.Id == selfId || m.MaxHealth == 0 || m.Health == 0 || m.Held(now)) continue;
                if (v == FellowVital.Stamina && m.MaxStamina == 0) continue;
                if (v == FellowVital.Mana && m.MaxMana == 0) continue;
                int pct = m.Pct(v);
                if (pct >= line || pct >= bestPct) continue;
                if (!usable(m)) continue;
                best = m;
                bestPct = pct;
            }
            if (best != null) { vital = v; return best; }
        }

        if (healTo > healLine || stamTo > stamLine || manaTo > manaLine)
        {
            foreach (var (v, line, to) in new[] { (FellowVital.Health, healLine, healTo), (FellowVital.Stamina, stamLine, stamTo), (FellowVital.Mana, manaLine, manaTo) })
            {
                if (line <= 0 || to <= line) continue;
                Member? best = null;
                int bestPct = int.MaxValue;
                foreach (Member m in _members.Values)
                {
                    if (m.Id == selfId || m.MaxHealth == 0 || m.Health == 0 || m.Held(now)) continue;
                    if (v == FellowVital.Stamina && m.MaxStamina == 0) continue;
                    if (v == FellowVital.Mana && m.MaxMana == 0) continue;
                    ref TopOffRun run = ref m.TopOff[(int)v];
                    if (!run.On) continue;
                    int pct = m.Pct(v);
                    // Reached "to", lapsed, or the last cast showed no gain (a full or resisted heal): the run is over.
                    if (pct >= to || (now - run.CastAt).TotalMilliseconds > TopOffHoldMs || pct <= run.LevelAtCast)
                    {
                        run.On = false;
                        continue;
                    }
                    if (pct < line || pct >= bestPct) continue;   // still under its line: the dips pass left it (out of reach)
                    if (!usable(m)) continue;
                    best = m;
                    bestPct = pct;
                }
                if (best != null) { vital = v; return best; }
            }
        }

        vital = FellowVital.Health;
        return null;
    }
}
