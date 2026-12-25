// SettingChangeLog.cs — says in the log what changed a watched setting.
//
// Problem report R-20261212-213054-ffcc: a player turned "Peace Mode When Idle" off and it kept coming
// back on. RynthAi logged no setting changes, so nothing named the cause. Every writer of a watched
// setting now notes who it is just before it writes (NoteSource / NoteCommand); the plugin tick calls
// Check(), which logs each change with the source noted in the last couple of seconds. When a meta turns
// a setting ON, the player also gets one chat line, at most once a minute per setting.
//
// Adding another watched bool setting is one line in the constructor's list.
using System;
using System.Collections.Generic;
using System.IO;

namespace RynthCore.Plugin.RynthAi.LegacyUi;

internal sealed class SettingChangeLog
{
    internal enum SourceKind { Unknown, Ui, Meta, Command, Panel, Profile }

    private sealed class Watched
    {
        public string Label = "";
        public Func<bool> Get = () => false;
        public bool Last;
        public long LastChatAt = long.MinValue;
        /// <summary>A meta turning this setting ON also says so in chat.</summary>
        public bool ChatWhenMetaTurnsOn;
    }

    /// <summary>How long a noted source stays valid for the next Check.</summary>
    internal const long NoteWindowMs = 2000;
    /// <summary>The same chat line is not repeated inside this.</summary>
    internal const long ChatEveryMs = 60_000;
    // A writer that sits inside another writer (a command that reaches a setter) must not replace the
    // more detailed note the outer one made a moment ago.
    private const long InnerNoteMs = 100;

    // ── Sources noted by writers (static: the writers have no handle on the watcher) ─────────────
    private static readonly object Gate = new();
    private static SourceKind _noteKind;
    private static string _noteText = "";
    private static long _noteAt = long.MinValue;
    [ThreadStatic] private static Func<string>? _metaScope;

    /// <summary>The clock the notes and the chat limit use (tests replace it).</summary>
    internal static Func<long> Clock = () => Environment.TickCount64;

    internal static void ResetForTests()
    {
        lock (Gate) { _noteKind = SourceKind.Unknown; _noteText = ""; _noteAt = long.MinValue; }
        _metaScope = null;
        Clock = () => Environment.TickCount64;
    }

    /// <summary>A meta's rule action is running: writers inside it are the meta's (describe: "meta 'X', state 'Y', ...").</summary>
    internal static IDisposable MetaScope(Func<string> describe)
    {
        var previous = _metaScope;
        _metaScope = describe;
        return new Scope(previous);
    }

    internal static bool InMetaScope => _metaScope != null;

    private sealed class Scope : IDisposable
    {
        private readonly Func<string>? _previous;
        private bool _done;
        public Scope(Func<string>? previous) { _previous = previous; }
        public void Dispose() { if (_done) return; _done = true; _metaScope = _previous; }
    }

    /// <summary>A writer names itself just before it changes a watched setting.</summary>
    internal static void NoteSource(SourceKind kind, string text)
    {
        lock (Gate) { _noteKind = kind; _noteText = text; _noteAt = Clock(); }
    }

    /// <summary>
    /// A command or expression sets a setting: a meta's when a rule action is running, else the player's
    /// own. <paramref name="what"/> is short and plain ("/vt opt set IdlePeaceMode true"). Keeps a
    /// note a moment old (the outer writer's, with more detail).
    /// </summary>
    internal static void NoteCommand(string what)
    {
        lock (Gate)
        {
            long now = Clock();
            if (_noteAt != long.MinValue && now - _noteAt <= InnerNoteMs) return;
        }
        if (_metaScope != null)
        {
            string ctx;
            try { ctx = _metaScope(); } catch { ctx = ""; }
            NoteSource(SourceKind.Meta, "a meta: " + Clip(what, 80) + (ctx.Length > 0 ? " (" + Clip(ctx, 160) + ")" : ""));
        }
        else NoteSource(SourceKind.Command, "a typed command or script: " + Clip(what, 80));
    }

    /// <summary>The settings the watcher logs, by RynthAi's name (a writer notes itself only for these).</summary>
    internal static bool IsWatched(string raName) => raName == "PeaceModeWhenIdle";

    /// <summary>
    /// Option-name writers (/vt opt, /ub opt, /mt opt): notes the command when <paramref name="optionName"/>
    /// (a VTank / MagTools alias or RynthAi's own name) is a watched setting; <paramref name="mapped"/> is the
    /// RynthAi name the alias maps to, or null.
    /// </summary>
    internal static void NoteOption(string optionName, string? mapped, string command)
    {
        if (IsWatched(mapped ?? optionName)) NoteCommand(command);
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";

    // ── The watcher ──────────────────────────────────────────────────────────────────────────────
    private readonly List<Watched> _watched = new();
    private readonly Action<string> _log;
    private readonly Action<string, int> _chat;
    private bool _baselined;

    public SettingChangeLog(LegacyUiSettings s, Action<string> log, Action<string, int> chat)
    {
        _log = log;
        _chat = chat;
        _watched.Add(new Watched { Label = "Peace Mode When Idle", Get = () => s.PeaceModeWhenIdle, ChatWhenMetaTurnsOn = true });
    }

    /// <summary>No profile is loaded (logout): the next profile load takes the baseline again.</summary>
    public void Reset() => _baselined = false;

    private static string OnOff(bool v) => v ? "ON" : "OFF";

    /// <summary>
    /// A profile was just loaded (login, a switch, /vt settings load): its values are the baseline, not
    /// changes. One line says what it holds, so a report shows it at login.
    /// </summary>
    public void ProfileLoaded(string profileName, string filePath, bool fresh)
    {
        string file = string.IsNullOrEmpty(filePath) ? "" : Path.GetFileName(filePath);
        long now = Clock();
        foreach (var w in _watched)
        {
            bool cur = w.Get();
            bool had = w.Last;
            bool changed = _baselined && had != cur;
            string where = fresh ? "a new profile" : file;
            string line = $"[RynthAi] Settings: profile '{profileName}' ({where}) loaded with {w.Label} {OnOff(cur)}";
            if (fresh) line += " (a new profile starts from defaults)";
            if (changed) line += $", was {OnOff(had)}";
            bool byMeta = false;
            if (changed && _metaScope != null)
            {
                byMeta = true;
                string ctx; try { ctx = _metaScope(); } catch { ctx = ""; }
                line += " (switched by a meta" + (ctx.Length > 0 ? ": " + Clip(ctx, 160) : "") + ")";
            }
            _log(line);
            if (byMeta && cur && !had) MetaChat(w, "a loaded settings profile, '" + profileName + "'", now);
            w.Last = cur;
        }
        _baselined = true;
        lock (Gate) { _noteAt = long.MinValue; }
    }

    /// <summary>Once per plugin tick: logs each watched setting that changed since the last look.</summary>
    public void Check()
    {
        if (!_baselined)
        {
            foreach (var w in _watched) w.Last = w.Get();
            return;   // before a profile loads: nothing to compare with yet
        }
        long now = Clock();
        foreach (var w in _watched)
        {
            bool cur = w.Get();
            if (cur == w.Last) continue;
            SourceKind kind; string text;
            lock (Gate)
            {
                bool fresh = _noteAt != long.MinValue && now - _noteAt <= NoteWindowMs;
                kind = fresh ? _noteKind : SourceKind.Unknown;
                text = fresh ? _noteText : "an unknown source (no change was noted)";
                _noteAt = long.MinValue;
            }
            _log($"[RynthAi] Settings: {w.Label} turned {OnOff(w.Last)} -> {OnOff(cur)} by {text}");
            if (cur && kind == SourceKind.Meta) MetaChat(w, text, now);
            w.Last = cur;
        }
    }

    private void MetaChat(Watched w, string source, long now)
    {
        if (!w.ChatWhenMetaTurnsOn) return;
        if (w.LastChatAt != long.MinValue && now - w.LastChatAt < ChatEveryMs) return;
        w.LastChatAt = now;
        string shortSource = source.StartsWith("a meta: ", StringComparison.Ordinal) ? source.Substring(8) : source;
        _chat($"[RynthAi] Your meta turned {w.Label} on ({Clip(shortSource, 110)}). Turn it off in the meta, or untick it in Settings, to keep it off.", 1);
    }
}
