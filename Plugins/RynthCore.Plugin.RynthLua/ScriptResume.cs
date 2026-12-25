using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RynthCore.Plugin.RynthLua;

/// <summary>
/// Resume after a hot reload (design doc §8 decision 3). Shutdown writes resume.{pid}.json with the
/// scripts the player started by hand (from a file, no autostart); the next Initialize keeps
/// that list only when the file comes from this same process and is under 60 s old, which
/// means a reload, not a new client; OnLoginComplete starts them after autostart.
/// One file per client (2026-12-20): every client on the install shares the DataFolder, and with a
/// single resume.json the last client to shut down overwrote the others' lists, so a reload that
/// came to all of them within seconds lost the scripts of all but one.
/// Utf8JsonWriter / JsonDocument only (no serialized types), every file step in try/catch.
/// </summary>
public sealed partial class RynthLuaPlugin
{
    private const long ResumeMaxAgeMs = 60_000;
    /// <summary>How long after Initialize the list waits for a login. A reload at character select
    /// doesn't start the scripts on whichever character logs in minutes later.</summary>
    private const long ResumeWaitMs = 120_000;
    private const int ResumeMaxScripts = 100;

    private List<string>? _resumePending;
    private long _resumePendingAt;
    /// <summary>Resume files of other clients (and the old shared resume.json) older than this are removed.</summary>
    private static readonly TimeSpan ResumeStaleAfter = TimeSpan.FromHours(1);

    /// <summary>Offline tests only: stands in for DataFolder\resume.{pid}.json when set.</summary>
    private string? ResumeFileOverride { get; set; }

    /// <summary>One file per client process: clients share the DataFolder, so one shared file lost scripts.</summary>
    internal static string ResumeFileName(int pid) => "resume." + pid + ".json";

    /// <summary>The shared file builds before 2026-12-20 wrote; read once, on the way over, never written.</summary>
    internal const string LegacyResumeFileName = "resume.json";

    private string ResumeFile => ResumeFileOverride ?? Path.Combine(DataFolder, ResumeFileName(Environment.ProcessId));

    // ── Shutdown ────────────────────────────────────────────────────────────

    /// <summary>Before StopAll: the running scripts to bring back after the reload.</summary>
    private List<string> CaptureResume()
        => ResumeCandidates(_scripts.Values, name =>
        {
            try { return AutostartOf(name); }
            catch { return "none"; }   // login skips anything already running, so no double start
        });

    /// <summary>Running, from a file (not the editor or /lua exec), and not autostart (those restart on their own).</summary>
    internal static List<string> ResumeCandidates(IEnumerable<ScriptContext> scripts, Func<string, string> autostartOf)
    {
        var list = new List<string>();
        foreach (ScriptContext ctx in scripts)
        {
            if (!ctx.Host.Loaded || ctx.Transient) continue;
            if (autostartOf(ctx.Name) != "none") continue;
            if (list.Exists(n => n.Equals(ctx.Name, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(ctx.Name);
            if (list.Count >= ResumeMaxScripts) break;
        }
        return list;
    }

    /// <summary>{"pid": n, "savedAtUtcMs": n, "scripts": [...]}, written even when empty so an older file can't bring scripts back.</summary>
    internal static bool WriteResumeFile(string path, IReadOnlyList<string> names, int pid, long savedAtUtcMs, Action<string> log)
    {
        string tmp = path + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("pid", pid);
                w.WriteNumber("savedAtUtcMs", savedAtUtcMs);
                w.WriteStartArray("scripts");
                foreach (string n in names) w.WriteStringValue(n);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            log("[RynthLua] can't write " + Path.GetFileName(path) + ": " + ex.Message);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>
    /// Reads and deletes the file. Returns the scripts when it is from process <paramref name="pid"/>
    /// and 0-60 s old, otherwise null (a new client, a stale or bad file, or no file).
    /// With <paramref name="leaveOthers"/> a file that is another client's stays where it is (the old
    /// shared resume.json: its owner may not have read it yet).
    /// </summary>
    internal static List<string>? ReadResumeFile(string path, int pid, long nowUtcMs, Action<string> log, bool leaveOthers = false)
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(path)) return null;
            bytes = File.ReadAllBytes(path);
        }
        catch { return null; }

        bool keepFile = false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(bytes);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("pid", out JsonElement p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out int filePid))
                return null;
            if (filePid != pid)
            {
                keepFile = leaveOthers;
                return null;
            }
            if (!root.TryGetProperty("savedAtUtcMs", out JsonElement t) || t.ValueKind != JsonValueKind.Number || !t.TryGetInt64(out long savedAt))
                return null;
            long age = nowUtcMs - savedAt;
            if (age < 0 || age > ResumeMaxAgeMs) return null;
            if (!root.TryGetProperty("scripts", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return null;
            var list = new List<string>();
            foreach (JsonElement e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.String) continue;
                string n = (e.GetString() ?? string.Empty).Trim();
                if (n.Length == 0 || list.Exists(x => x.Equals(n, StringComparison.OrdinalIgnoreCase))) continue;
                list.Add(n);
                if (list.Count >= ResumeMaxScripts) break;
            }
            return list;
        }
        catch (Exception ex)
        {
            log("[RynthLua] ignoring a bad " + Path.GetFileName(path) + ": " + ex.Message);
            return null;
        }
        finally
        {
            try { if (!keepFile && File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    // ── Initialize ──────────────────────────────────────────────────────────

    /// <summary>
    /// Removes resume files that nobody will read: the old shared resume.json and the files of clients
    /// that closed, once they are older than <see cref="ResumeStaleAfter"/>. This client's own file
    /// (<paramref name="keepPath"/>) and anything newer stay. Returns how many were removed.
    /// </summary>
    internal static int PruneResumeFiles(string dir, string keepPath, DateTime nowUtc, Action<string> log)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            string keep = Path.GetFullPath(keepPath);
            foreach (string pattern in new[] { "resume*.json", "resume*.json.tmp" })
            {
                foreach (string f in Directory.EnumerateFiles(dir, pattern))
                {
                    try
                    {
                        if (string.Equals(Path.GetFullPath(f), keep, StringComparison.OrdinalIgnoreCase)) continue;
                        if (nowUtc - File.GetLastWriteTimeUtc(f) <= ResumeStaleAfter) continue;
                        File.Delete(f);
                        removed++;
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            log("[RynthLua] can't tidy the old resume files: " + ex.Message);
        }
        return removed;
    }

    private void LoadResume()
    {
        int pid = Environment.ProcessId;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        List<string>? list = ReadResumeFile(ResumeFile, pid, now, s => Log(s));
        if (ResumeFileOverride == null)
        {
            // The generation that reloaded into this one may be the old build, which wrote the one shared resume.json
            // on its way out: take it when it is ours, leave it when it is another client's.
            list ??= ReadResumeFile(Path.Combine(DataFolder, LegacyResumeFileName), pid, now, s => Log(s), leaveOthers: true);
            PruneResumeFiles(DataFolder, ResumeFile, DateTime.UtcNow, s => Log(s));
        }
        if (list == null || list.Count == 0) return;
        _resumePending = list;
        _resumePendingAt = Environment.TickCount64;
        Log($"[RynthLua] resuming {list.Count} script(s) after a reload");
    }

    // ── OnLoginComplete (after RunAutostart) ────────────────────────────────

    private void ResumeScripts()
    {
        List<string>? list = _resumePending;
        _resumePending = null;
        if (list == null || list.Count == 0) return;
        if (Environment.TickCount64 - _resumePendingAt > ResumeWaitMs)
        {
            Log($"[RynthLua] not resuming {list.Count} script(s): the login came too long after the reload");
            return;
        }
        RunResume(list, name => _scripts.TryGetValue(name, out var c) && c.Host.Loaded, StartScript, s => Log(s));
    }

    /// <summary>Starts each script that isn't already running, each on its own. Returns how many started.</summary>
    internal static int RunResume(IReadOnlyList<string> names, Func<string, bool> isRunning, Func<string, string?> start, Action<string> log)
    {
        int started = 0;
        foreach (string name in names)
        {
            try
            {
                if (isRunning(name)) continue;   // autostart (or something else) already brought it back
                string? err = start(name);
                if (err == null) started++;
                log(err == null ? $"[RynthLua] Resumed {name}." : $"[RynthLua] Resume {name}: {err}");
            }
            catch (Exception ex)
            {
                log($"[RynthLua] Resume {name}: {ex.Message}");
            }
        }
        return started;
    }
}
