// The buff bot: a player tells this character the keyword ("buffs"), is checked (allowed, in range,
// not while the macro fights, room in the line), queued, told their place, and buffed in turn with
// the other-cast versions of the buff list; told when it's done, or why not. It pauses while the
// macro fights (the line waits), and checks the player is still in range before every cast, so it
// never casts on someone who walked away (they are told and dropped).
// Asked for in a 2026-12-11 Discord report. RynthAiPlugin.BuffBot.cs wires it to the game.
//
// Threads: tells arrive on the chat thread, Tick runs on the plugin tick; one lock covers both.
using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.Trade;

namespace RynthCore.Plugin.RynthAi.BuffBot;

/// <summary>What a cast attempt did.</summary>
public enum BuffBotCast
{
    /// <summary>It went out.</summary>
    Sent,
    /// <summary>Not now (the last cast is still resolving, the wand is going on): try again next tick.</summary>
    Wait,
    /// <summary>It can't go (the client refused it, no Magic stance): skip this spell.</summary>
    Failed,
}

/// <summary>What the buff bot needs from the game; RynthAi's is BuffBotHostGame, the tests use a fake.</summary>
public interface IBuffBotGame
{
    long NowMs { get; }

    /// <summary>A player in view with this name (any case), 0 when none.</summary>
    uint FindPlayer(string name);

    /// <summary>Meters from you to the object, below 0 when unknown.</summary>
    double DistanceTo(uint id);

    bool IsFellow(string name);

    /// <summary>The player is in your allegiance (same monarch); false when it can't be told.</summary>
    bool IsAllegianceMember(uint id);

    /// <summary>Why buffing must wait now (the macro is fighting), or "".</summary>
    string FightReason();

    /// <summary>The spell ids to cast on another player now (other-cast versions); empty when none.</summary>
    IReadOnlyList<int> SpellsToCast();

    BuffBotCast Cast(uint targetId, int spellId, out string why);

    string SpellName(int spellId);

    void Tell(string to, string message);

    void Log(string line);
}

public sealed class BuffBotManager
{
    /// <summary>A job is given up after this long (the asker is told).</summary>
    public const long JobTimeoutMs = 5 * 60_000;

    /// <summary>A second ask from the same player within this long gets no second answer.</summary>
    public const long RepeatTellMs = 5_000;

    /// <summary>A spell that keeps waiting this long is skipped.</summary>
    public const long SpellWaitMs = 20_000;

    private sealed class Job
    {
        public string Name = "";
        public long StartedMs;
        public List<int> Spells = new();
        public int Index;
        public int Sent, Failed;
        public long SpellSinceMs;
    }

    private readonly IBuffBotGame _game;
    private readonly Func<BuffBotSettings> _settings;
    private readonly object _gate = new();
    private readonly List<string> _queue = new();
    private readonly Dictionary<string, long> _lastAsk = new(StringComparer.OrdinalIgnoreCase);
    private Job? _job;
    private string _status = "off";

    public BuffBotManager(IBuffBotGame game, Func<BuffBotSettings> settings)
    {
        _game = game;
        _settings = settings;
    }

    /// <summary>One line for the settings page.</summary>
    public string Status { get { lock (_gate) return _status; } }

    /// <summary>The names waiting, in order (the one being buffed first).</summary>
    public IReadOnlyList<string> Line
    {
        get
        {
            lock (_gate)
            {
                var all = new List<string>();
                if (_job != null) all.Add(_job.Name);
                all.AddRange(_queue);
                return all;
            }
        }
    }

    /// <summary>True while a job holds the bot (nav and chores wait). False while paused for a fight.</summary>
    public bool HoldsBot { get; private set; }

    // ── Asking ────────────────────────────────────────────────────────────

    /// <summary>True when <paramref name="message"/> is the keyword (any case, an optional leading '!', trailing punctuation).</summary>
    public static bool IsKeyword(string? message, string keyword)
    {
        string m = (message ?? "").Trim();
        if (m.StartsWith('!')) m = m[1..].Trim();
        m = m.TrimEnd('!', '?', '.', ' ');
        string k = (keyword ?? "").Trim().TrimStart('!');
        return k.Length > 0 && string.Equals(m, k, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Why <paramref name="name"/> may not ask, or "" when they may.</summary>
    public static string NotAllowedReason(BuffBotSettings s, string name, Func<string, bool> isFellow, Func<bool> isAllegiance)
    {
        if (s.AnyoneMayAsk) return "";
        foreach (string a in s.AllowList ?? new List<string>())
            if (string.Equals(a?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)) return "";
        if (s.AllowFellowship && isFellow(name)) return "";
        if (s.AllowAllegiance && isAllegiance()) return "";
        return "you're not on my buff list";
    }

    /// <summary>A line of chat (chat thread). Only an incoming tell of the keyword does anything.</summary>
    public void OnChat(string? text, bool isTell)
    {
        if (!isTell || text == null) return;
        BuffBotSettings s = _settings();
        if (!s.Enabled) return;
        if (!TradeShopTellParse.TryParseTell(text, out string sender, out string message)) return;
        if (!IsKeyword(message, s.KeywordOrDefault)) return;
        lock (_gate) Ask(s, sender);
    }

    private void Ask(BuffBotSettings s, string name)
    {
        long now = _game.NowMs;
        if (_lastAsk.TryGetValue(name, out long last) && now - last < RepeatTellMs) return;   // no reply ping-pong
        _lastAsk[name] = now;
        PruneAsks(now);

        int place = Place(name);
        if (place > 0)
        {
            Reply(name, place == 1 ? "You're being buffed now." : $"You're already in line: number {place}.");
            return;
        }
        string no = NotAllowedReason(s, name, _game.IsFellow, () => _game.IsAllegianceMember(_game.FindPlayer(name)));
        if (no.Length > 0) { Refuse(name, no); return; }
        string fight = _game.FightReason();
        if (fight.Length > 0) { Refuse(name, "I'm busy in combat, ask again in a bit"); return; }
        if (!InRange(s, name, out string far)) { Refuse(name, far); return; }
        if (_queue.Count >= s.QueueLimit) { Refuse(name, "my line is full, ask again later"); return; }

        _queue.Add(name);
        place = Place(name);
        Reply(name, place == 1 ? "Buffing you now, stay close." : $"You're number {place} in line, stay close.");
        _game.Log($"[RynthAi] Buff bot: {name} asked, number {place} in line.");
    }

    private int Place(string name)
    {
        int p = 0;
        if (_job != null)
        {
            p++;
            if (Same(_job.Name, name)) return p;
        }
        foreach (string q in _queue)
        {
            p++;
            if (Same(q, name)) return p;
        }
        return 0;
    }

    private bool InRange(BuffBotSettings s, string name, out string why)
    {
        why = "";
        uint id = _game.FindPlayer(name);
        if (id == 0) { why = "I can't see you, come closer"; return false; }
        double d = _game.DistanceTo(id);
        if (d < 0) { why = "I can't see you, come closer"; return false; }
        if (d > s.Range) { why = $"you're out of range ({d:0} m, come within {s.Range:0} m)"; return false; }
        return true;
    }

    private void PruneAsks(long now)
    {
        if (_lastAsk.Count < 200) return;
        var old = new List<string>();
        foreach (var kv in _lastAsk) if (now - kv.Value > RepeatTellMs) old.Add(kv.Key);
        foreach (string k in old) _lastAsk.Remove(k);
    }

    // ── Buffing ───────────────────────────────────────────────────────────

    /// <summary>The plugin tick. True while a job holds the bot.</summary>
    public bool Tick()
    {
        lock (_gate)
        {
            HoldsBot = TickLocked();
            return HoldsBot;
        }
    }

    private bool TickLocked()
    {
        BuffBotSettings s = _settings();
        if (!s.Enabled)
        {
            if (_job != null || _queue.Count > 0)
            {
                foreach (string n in AllWaiting()) Reply(n, "Sorry, the buff bot was turned off.");
                _job = null;
                _queue.Clear();
            }
            _status = "off";
            return false;
        }

        string fight = _game.FightReason();
        if (fight.Length > 0)
        {
            _status = $"paused: {fight} ({Waiting()} waiting)";
            return false;
        }

        if (_job == null && !StartNext(s)) return false;
        Job job = _job!;
        long now = _game.NowMs;

        if (now - job.StartedMs > JobTimeoutMs)
        {
            Finish($"Sorry, that took too long; I stopped after {job.Sent} buff(s). Ask again if you need more.");
            return false;
        }
        // Never a cast on someone who walked away: checked before every one.
        if (!InRange(s, job.Name, out string far))
        {
            Finish($"Stopped: {far}. Ask again when you're close.");
            return false;
        }
        if (job.Index >= job.Spells.Count)
        {
            Finish(job.Failed == 0 ? $"Done: {job.Sent} buff(s)." : $"Done: {job.Sent} buff(s), {job.Failed} didn't go.");
            return false;
        }

        int spell = job.Spells[job.Index];
        uint id = _game.FindPlayer(job.Name);
        BuffBotCast r = _game.Cast(id, spell, out string why);
        switch (r)
        {
            case BuffBotCast.Sent:
                job.Sent++;
                Next(job, now);
                break;
            case BuffBotCast.Failed:
                job.Failed++;
                _game.Log($"[RynthAi] Buff bot: {_game.SpellName(spell)} on {job.Name} didn't go: {why}");
                Next(job, now);
                break;
            default:
                if (now - job.SpellSinceMs > SpellWaitMs)
                {
                    job.Failed++;
                    _game.Log($"[RynthAi] Buff bot: skipped {_game.SpellName(spell)} on {job.Name} after waiting: {why}");
                    Next(job, now);
                }
                break;
        }
        _status = $"buffing {job.Name}: {job.Index}/{job.Spells.Count} ({_queue.Count} waiting)";
        return true;
    }

    private static void Next(Job job, long now)
    {
        job.Index++;
        job.SpellSinceMs = now;
    }

    private bool StartNext(BuffBotSettings s)
    {
        while (_queue.Count > 0)
        {
            string name = _queue[0];
            _queue.RemoveAt(0);
            if (!InRange(s, name, out string far))
            {
                Reply(name, $"Skipped your turn: {far}. Ask again when you're close.");
                continue;
            }
            IReadOnlyList<int> spells = _game.SpellsToCast();
            if (spells.Count == 0)
            {
                Reply(name, "Sorry, I have no buffs I can cast on others right now.");
                continue;
            }
            long now = _game.NowMs;
            _job = new Job { Name = name, StartedMs = now, SpellSinceMs = now, Spells = new List<int>(spells) };
            for (int i = 0; i < _queue.Count; i++) Reply(_queue[i], $"You're now number {i + 2} in line.");
            _game.Log($"[RynthAi] Buff bot: buffing {name} ({spells.Count} spells).");
            return true;
        }
        _status = "on, waiting for a tell";
        return false;
    }

    private void Finish(string message)
    {
        if (_job == null) return;
        Reply(_job.Name, message);
        _game.Log($"[RynthAi] Buff bot: {_job.Name}: {message}");
        _job = null;
        _status = _queue.Count > 0 ? $"next: {_queue[0]}" : "on, waiting for a tell";
    }

    private int Waiting() => _queue.Count + (_job != null ? 1 : 0);

    private List<string> AllWaiting()
    {
        var all = new List<string>();
        if (_job != null) all.Add(_job.Name);
        all.AddRange(_queue);
        return all;
    }

    private void Refuse(string name, string why) => Reply(name, "Sorry, " + why + ".");

    private void Reply(string name, string message) => _game.Tell(name, message);

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
