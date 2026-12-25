using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Meta;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// Problem report R-20261212-213054-ffcc: "Peace Mode When Idle" kept coming back on and nothing in the
// log said what turned it on. SettingChangeLog logs every change with the writer's noted source, and a
// meta that turns it ON also says so in chat (once a minute).
internal static class SettingChangeLogTests
{
    public static void Register(Runner r)
    {
        r.Add("setting log: a meta turning Peace Mode When Idle on is logged with the meta source, one chat line, not twice inside a minute", MetaTurnsOn);
        r.Add("setting log: a /vt opt set inside a meta action names the command and the meta", VtOptInsideMeta);
        r.Add("setting log: the settings window checkbox is logged with the UI source and no chat", UiChange);
        r.Add("setting log: a change nobody noted says an unknown source", UnknownSource);
        r.Add("setting log: a note older than 2 s is not blamed", StaleNote);
        r.Add("setting log: a typed /vt opt set is logged as a typed command, no chat", TypedCommand);
        r.Add("setting log: a profile load logs the loaded value and is not a change", ProfileLoadIsNotAChange);
        r.Add("setting log: a new profile says it starts from defaults", FreshProfileLine);
        r.Add("setting log: a profile that comes with a meta's switch and turns it on is logged and chatted", MetaSwitchesProfile);
    }

    private static long _now;

    private sealed class Rig
    {
        public readonly LegacyUiSettings S = new();
        public readonly List<string> Log = new();
        public readonly List<string> Chat = new();
        public readonly SettingChangeLog W;
        public Rig(bool startOn)
        {
            SettingChangeLog.ResetForTests();
            _now = 1_000_000;
            SettingChangeLog.Clock = () => _now;
            S.PeaceModeWhenIdle = startOn;
            W = new SettingChangeLog(S, Log.Add, (t, c) => Chat.Add(t));
            W.ProfileLoaded("Default", "C:\\x\\Default.json", false);
            Log.Clear();
        }
        public int LogCount(string part) { int n = 0; foreach (var l in Log) if (l.Contains(part)) n++; return n; }
    }

    private static void MetaTurnsOn()
    {
        var rig = new Rig(startOn: false);
        using (SettingChangeLog.MetaScope(() => "meta 'Hunter', state 'Start', rule: Expression"))
        {
            SettingChangeLog.NoteCommand("/vt opt set IdlePeaceMode true");
            rig.S.PeaceModeWhenIdle = true;
        }
        rig.W.Check();
        Check.Eq(rig.Log.Count, 1, "one log line");
        Check.True(rig.Log[0].StartsWith("[RynthAi] Settings: Peace Mode When Idle turned OFF -> ON by a meta: /vt opt set IdlePeaceMode true"), "the line names the change and the meta command: " + rig.Log[0]);
        Check.True(rig.Log[0].Contains("meta 'Hunter', state 'Start'"), "and the meta and its state");
        Check.Eq(rig.Chat.Count, 1, "one chat line");
        Check.True(rig.Chat[0].StartsWith("[RynthAi] Your meta turned Peace Mode When Idle on (") && rig.Chat[0].EndsWith("Turn it off in the meta, or untick it in Settings, to keep it off."), "the chat line: " + rig.Chat[0]);

        // Off, then the meta turns it on again 10 s later: logged again, no second chat line.
        _now += 5000; rig.S.PeaceModeWhenIdle = false; rig.W.Check();
        _now += 5000;
        using (SettingChangeLog.MetaScope(() => "meta 'Hunter', state 'Start'"))
        {
            SettingChangeLog.NoteCommand("/vt opt set IdlePeaceMode true");
            rig.S.PeaceModeWhenIdle = true;
        }
        rig.W.Check();
        Check.Eq(rig.LogCount("OFF -> ON"), 2, "the second change is logged");
        Check.Eq(rig.Chat.Count, 1, "but no second chat line inside a minute");

        // A minute on it speaks again.
        _now += 5000; rig.S.PeaceModeWhenIdle = false; rig.W.Check();
        _now += 61_000;
        using (SettingChangeLog.MetaScope(() => "meta 'Hunter', state 'Start'"))
        {
            SettingChangeLog.NoteCommand("setsetting x");
            rig.S.PeaceModeWhenIdle = true;
        }
        rig.W.Check();
        Check.Eq(rig.Chat.Count, 2, "after a minute, a new chat line");
    }

    private static void VtOptInsideMeta()
    {
        FakeHost.Reset();
        var rig = new Rig(startOn: false);
        var m = new MetaManager(rig.S, FakeHost.Create(), new PlayerVitalsCache());
        m.SetRaCommandHandler(_ => { });
        using (SettingChangeLog.MetaScope(() => "meta 'Hunter', state 'Loot'"))
            m.TryHandleVtCommand("/vt opt set IdlePeaceMode true");
        Check.True(rig.S.PeaceModeWhenIdle, "the option was set");
        rig.W.Check();
        Check.Eq(rig.Log.Count, 1, "one log line");
        Check.True(rig.Log[0].Contains("by a meta: /vt opt set idlepeacemode true") && rig.Log[0].Contains("meta 'Hunter', state 'Loot'"), rig.Log[0]);
        Check.Eq(rig.Chat.Count, 1, "chat says the meta did it");

        // The same through a meta expression.
        rig.S.PeaceModeWhenIdle = false; rig.W.Check(); rig.Log.Clear(); rig.Chat.Clear();
        _now += 120_000;
        using (SettingChangeLog.MetaScope(() => "meta 'Hunter', state 'Loot'"))
            m.Expressions.Evaluate("vtsetsetting[IdlePeaceMode,`1`]");
        rig.W.Check();
        Check.True(rig.Log.Count == 1 && rig.Log[0].Contains("by a meta: /vt opt set") && rig.Log[0].Contains("meta 'Hunter'"), "an expression inside a meta is the meta's: " + string.Join("|", rig.Log));
    }

    private static void UiChange()
    {
        var rig = new Rig(startOn: false);
        SettingChangeLog.NoteSource(SettingChangeLog.SourceKind.Ui, "the Peace Mode When Idle checkbox in the RynthAi settings window");
        rig.S.PeaceModeWhenIdle = true;
        rig.W.Check();
        Check.Eq(rig.Log.Count, 1, "one line");
        Check.Eq(rig.Log[0], "[RynthAi] Settings: Peace Mode When Idle turned OFF -> ON by the Peace Mode When Idle checkbox in the RynthAi settings window", "the line");
        Check.Eq(rig.Chat.Count, 0, "no chat for the player's own click");

        rig.W.Check();
        Check.Eq(rig.Log.Count, 1, "an unchanged value logs nothing");
        SettingChangeLog.NoteSource(SettingChangeLog.SourceKind.Ui, "the checkbox");
        rig.S.PeaceModeWhenIdle = false;
        rig.W.Check();
        Check.True(rig.Log[1].Contains("turned ON -> OFF by the checkbox"), "off is logged too: " + rig.Log[1]);
    }

    private static void UnknownSource()
    {
        var rig = new Rig(startOn: false);
        rig.S.PeaceModeWhenIdle = true;
        rig.W.Check();
        Check.Eq(rig.Log.Count, 1, "one line");
        Check.True(rig.Log[0].EndsWith("by an unknown source (no change was noted)"), rig.Log[0]);
        Check.Eq(rig.Chat.Count, 0, "no chat when the cause is not known to be a meta");
    }

    private static void StaleNote()
    {
        var rig = new Rig(startOn: false);
        SettingChangeLog.NoteSource(SettingChangeLog.SourceKind.Meta, "a meta: old");
        _now += 5000;
        rig.S.PeaceModeWhenIdle = true;
        rig.W.Check();
        Check.True(rig.Log[0].EndsWith("an unknown source (no change was noted)"), "a 5 s old note is not blamed: " + rig.Log[0]);
        Check.Eq(rig.Chat.Count, 0, "and no chat");
    }

    private static void TypedCommand()
    {
        FakeHost.Reset();
        var rig = new Rig(startOn: false);
        var m = new MetaManager(rig.S, FakeHost.Create(), new PlayerVitalsCache());
        m.SetRaCommandHandler(_ => { });
        m.TryHandleVtCommand("/vt opt set IdlePeaceMode true");
        rig.W.Check();
        Check.True(rig.Log.Count == 1 && rig.Log[0].Contains("by a typed command or script: /vt opt set idlepeacemode true"), string.Join("|", rig.Log));
        Check.Eq(rig.Chat.Count, 0, "no chat");
    }

    private static void ProfileLoadIsNotAChange()
    {
        var rig = new Rig(startOn: false);
        rig.S.PeaceModeWhenIdle = true;   // what the loaded profile holds
        rig.W.ProfileLoaded("Hunter", "C:\\Games\\Profiles\\Hunter.json", false);
        Check.Eq(rig.Log.Count, 1, "one line");
        Check.True(rig.Log[0].StartsWith("[RynthAi] Settings: profile 'Hunter' (Hunter.json) loaded with Peace Mode When Idle ON"), rig.Log[0]);
        Check.False(rig.Log[0].Contains("turned"), "it is not called a change");
        rig.W.Check();
        Check.Eq(rig.Log.Count, 1, "and the next tick finds nothing to log");
        Check.Eq(rig.Chat.Count, 0, "no chat");

        // The real loader: a profile on disk with it ON, then OFF.
        foreach (bool on in new[] { true, false })
        {
            string root = Path.Combine(Program.TempRoot, "settinglog-load", on ? "on" : "off");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            LegacyDashboardRenderer.ProfilesBase = Path.Combine(root, "SettingsProfiles");
            LegacyDashboardRenderer.MonstersBase = Path.Combine(root, "MonsterProfiles");
            FakeHost.Reset();
            FakeHost.WorldName = "TestWorld";
            var dash = new LegacyDashboardRenderer(FakeHost.Create());
            string dir = Path.Combine(LegacyDashboardRenderer.ProfilesBase, "TestWorld", "Tester");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "Default.json"),
                JsonSerializer.Serialize(new LegacyUiSettings { PeaceModeWhenIdle = on }, RynthAiJsonContext.Default.LegacyUiSettings));
            dash.LoadSettings("Tester");
            string want = "profile 'Default' (Default.json) loaded with Peace Mode When Idle " + (on ? "ON" : "OFF");
            int n = 0;
            foreach (var l in FakeHost.Logs) if (l.Contains(want)) n++;
            Check.Eq(n, 1, "login logs: " + want);
            int before = FakeHost.Logs.Count;
            dash.CheckSettingChanges();
            bool anyChange = false;
            for (int i = before; i < FakeHost.Logs.Count; i++) if (FakeHost.Logs[i].Contains("turned")) anyChange = true;
            Check.False(anyChange, "the first tick after the load logs no change");
        }
    }

    private static void FreshProfileLine()
    {
        var rig = new Rig(startOn: true);
        rig.W.ProfileLoaded("Default", "", true);
        Check.Eq(rig.Log.Count, 1, "one line");
        Check.True(rig.Log[0].Contains("(a new profile) loaded with Peace Mode When Idle ON (a new profile starts from defaults)"), rig.Log[0]);
    }

    private static void MetaSwitchesProfile()
    {
        var rig = new Rig(startOn: false);
        rig.S.PeaceModeWhenIdle = true;   // the profile the meta switched to holds it ON
        using (SettingChangeLog.MetaScope(() => "meta 'Hunter', state 'Town'"))
            rig.W.ProfileLoaded("Fighter", "C:\\x\\Fighter.json", false);
        Check.True(rig.Log.Count == 1 && rig.Log[0].Contains("loaded with Peace Mode When Idle ON, was OFF (switched by a meta: meta 'Hunter', state 'Town')"), string.Join("|", rig.Log));
        Check.Eq(rig.Chat.Count, 1, "chat says so");
        Check.True(rig.Chat[0].Contains("Fighter"), "and names the profile: " + rig.Chat[0]);
    }
}
