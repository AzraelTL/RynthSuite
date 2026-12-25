using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// 2026-12-24 (a test run): another program had the settings profile open for a moment as Rynth read it. That counted as a
// broken file: at login the copy from the save before was used and written over the profile, on a profile switch the
// settings of the one just left ran under the new name. A file in use is waited for, never replaced.
internal static class ProfileLockTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("profile in use: held for a moment at login, the character's own settings load all the same", BriefAtLogin);
        r.Add("profile in use: held longer, nothing loads and nothing is written until it is free, then its own settings load", LongAtLogin);
        r.Add("profile in use: held past the wait, the copy from the save before runs and the file is left alone", PastTheWait);
        r.Add("profile in use: held past the wait, a setting changed is saved, and what the file held is kept as the .bak", PastTheWaitChanged);
        r.Add("profile in use: a switch to it is refused and says so; the profile in use stays and saves to its own file", SwitchRefused);
        r.Add("profile in use: a save asked for waits a moment for it", SaveWaits);
        r.Add("profile saves: one asked for in chat and the autosave on the plugin's thread at the same time both succeed", SavesTakeTurns);
        r.Add("profile switch: the autosave on the plugin's thread never writes one profile's settings into the other's file", SwitchAndAutosave);
        r.Add("profile new and renamed: the autosave on the plugin's thread neither resets the profile left nor brings the old name back", NewAndRenameAndAutosave);
        r.Add("profile broken (cut off): the copy from the save before is put back, as before", BrokenStillRestored);
    }

    private sealed class Scratch : IDisposable
    {
        private readonly string? _buffs = BuffProfileStore.FolderOverride;
        private readonly long _wait = LegacyDashboardRenderer.ProfileInUseWaitMs;
        public readonly string CharDir;

        public Scratch(string name)
        {
            string root = Path.Combine(Program.TempRoot, "profile-lock", name);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            Directory.CreateDirectory(root);
            LegacyDashboardRenderer.ProfilesBase = Path.Combine(root, "SettingsProfiles");
            LegacyDashboardRenderer.MonstersBase = Path.Combine(root, "MonsterProfiles");
            BuffProfileStore.FolderOverride = Path.Combine(root, "BuffProfiles");
            CharDir = Path.Combine(LegacyDashboardRenderer.ProfilesBase, "TestWorld", "Tester");
        }

        public string File(string profile) => Path.Combine(CharDir, profile + ".json");
        public int Unreadable => Directory.GetFiles(CharDir, "*.unreadable-*").Length;

        public void Dispose()
        {
            BuffProfileStore.FolderOverride = _buffs;
            LegacyDashboardRenderer.ProfileInUseWaitMs = _wait;
        }
    }

    private static LegacyDashboardRenderer New(out LegacyUiSettings s)
    {
        FakeHost.Reset();
        DataWriteGuard.Reset();
        FakeHost.WorldName = "TestWorld";
        var dash = new LegacyDashboardRenderer(FakeHost.Create());
        FakeHost.WorldName = "TestWorld";
        s = (LegacyUiSettings)typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.GetValue(dash)!;
        return dash;
    }

    /// <summary>Default saved with a range of 20, then 33: its .bak holds 20.</summary>
    private static void SavedTwice(Scratch t)
    {
        var dash = New(out var s);
        dash.LoadSettings("Tester");
        s.MonsterRange = 20;
        Check.True(dash.SaveProfileNow(ProfileKind.Settings).Ok, "saved once");
        s.MonsterRange = 33;
        Check.True(dash.SaveProfileNow(ProfileKind.Settings).Ok, "saved twice");
        Check.True(File.Exists(t.File("Default") + ".bak"), "the save before is kept");
    }

    private static FileStream Hold(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    private static void BriefAtLogin()
    {
        using var t = new Scratch("brief");
        SavedTwice(t);
        var dash = New(out var s);
        var held = Hold(t.File("Default"));
        var free = Task.Run(() => { Thread.Sleep(100); held.Dispose(); });
        dash.LoadSettings("Tester");
        free.Wait();
        Check.Eq(s.MonsterRange, 33, "its own range, not the one from the save before");
        Check.True(dash.ProfileLoaded, "loaded");
        Check.Eq(t.Unreadable, 0, "not taken for a broken file");
    }

    private static void LongAtLogin()
    {
        using var t = new Scratch("long");
        SavedTwice(t);
        byte[] before = File.ReadAllBytes(t.File("Default"));
        var dash = New(out var s);
        s.MonsterRange = 77; s.PatrolOnLogin = true;   // the character before
        using (Hold(t.File("Default")))
        {
            dash.LoadSettings("Tester");
            Check.False(dash.ProfileLoaded, "not loaded");
            Check.Eq(dash.CharFolder, "", "the plugin's late settings retry comes back for it");
            Check.False(s.PatrolOnLogin, "nothing of the character before runs meanwhile");
            Check.False(s.IsMacroRunning, "the macro is off");
            s.MonsterRange = 5;
            dash.TickAutoSave();
            for (int i = 0; i < 3; i++) dash.LoadSettings("Tester");
            Check.Eq(FakeHost.Chat.Count(l => l.Contains("in use by another program")), 1, "said once, not at every try");
        }
        Check.True(File.ReadAllBytes(t.File("Default")).SequenceEqual(before), "the file is as it was");
        dash.LoadSettings("Tester");
        Check.True(dash.ProfileLoaded, "free again: loaded");
        Check.Eq(s.MonsterRange, 33, "with its own settings");
        Check.Eq(t.Unreadable, 0, "no copy set aside");
    }

    private static void PastTheWait()
    {
        using var t = new Scratch("past");
        SavedTwice(t);
        byte[] before = File.ReadAllBytes(t.File("Default"));
        LegacyDashboardRenderer.ProfileInUseWaitMs = 0;
        var dash = New(out var s);
        using (Hold(t.File("Default"))) dash.LoadSettings("Tester");
        Check.True(dash.ProfileLoaded, "the character isn't left without settings");
        Check.Eq(s.MonsterRange, 20, "the save before");
        dash.TickAutoSave();
        Check.True(File.ReadAllBytes(t.File("Default")).SequenceEqual(before), "nothing changed, nothing written over the file");
        Check.Eq(t.Unreadable, 0, "no copy set aside");
        // A logout, a client close and a profile switch save without anything having changed.
        dash.SaveSettings();
        Check.True(File.ReadAllBytes(t.File("Default")).SequenceEqual(before), "nor by a logout");
        File.WriteAllBytes(t.File("Hunt"), before);
        Check.Eq(dash.LoadProfile("Hunt"), "Loaded profile 'Hunt'.", "switched away");
        Check.True(File.ReadAllBytes(t.File("Default")).SequenceEqual(before), "nor by a switch to another profile");
        Check.Eq(dash.LoadProfile("Default"), "Loaded profile 'Default'.", "and back");
        Check.Eq(s.MonsterRange, 33, "the file, free again, loads with its own settings");
        s.MonsterRange = 34;
        dash.SaveSettings();
        Check.True(File.ReadAllText(t.File("Default")).Contains("\"MonsterRange\": 34"), "and saves as ever");
    }

    private static void PastTheWaitChanged()
    {
        using var t = new Scratch("past-changed");
        SavedTwice(t);
        LegacyDashboardRenderer.ProfileInUseWaitMs = 0;
        var dash = New(out var s);
        using (Hold(t.File("Default"))) dash.LoadSettings("Tester");
        s.MonsterRange = 21;
        dash.SaveSettings();
        Check.True(File.ReadAllText(t.File("Default")).Contains("\"MonsterRange\": 21"), "a change is saved");
        Check.True(File.ReadAllText(t.File("Default") + ".bak").Contains("\"MonsterRange\": 33"), "and what the file held is its .bak");
    }

    private static void SwitchRefused()
    {
        using var t = new Scratch("switch");
        SavedTwice(t);
        var dash = New(out var s);
        dash.LoadSettings("Tester");
        Check.True(dash.SaveProfileAs(ProfileKind.Settings, "Hunt", replace: false).Ok, "Save As Hunt");
        s.MonsterRange = 60;
        Check.True(dash.SaveProfileNow(ProfileKind.Settings).Ok, "Hunt saved");
        byte[] before = File.ReadAllBytes(t.File("Default"));
        using (Hold(t.File("Default")))
        {
            string said = dash.LoadProfile("Default");
            Check.True(RynthAiPlugin.ResultFailed(said) && said.Contains("in use by another program"), "a failure, with the reason: " + said);
            Check.Eq(s.SelectedProfile, "Hunt", "still on Hunt");
            Check.Eq(s.MonsterRange, 60, "with Hunt's settings");
        }
        s.MonsterRange = 61;
        dash.TickAutoSave();
        Check.True(File.ReadAllBytes(t.File("Default")).SequenceEqual(before), "Default's file is as it was");
        Check.True(File.ReadAllText(t.File("Hunt")).Contains("61"), "the change went to Hunt's");
        Check.Eq(dash.LoadProfile("Default"), "Loaded profile 'Default'.", "free again: loaded");
        Check.Eq(s.MonsterRange, 33, "with its own settings");
    }

    private static void SaveWaits()
    {
        using var t = new Scratch("save");
        SavedTwice(t);
        var dash = New(out var s);
        dash.LoadSettings("Tester");
        s.MonsterRange = 44;
        var held = Hold(t.File("Default"));
        var free = Task.Run(() => { Thread.Sleep(100); held.Dispose(); });
        var saved = dash.SaveProfileNow(ProfileKind.Settings);
        free.Wait();
        Check.True(saved.Ok, "saved: " + saved.Text);
        var again = New(out var s2);
        again.LoadSettings("Tester");
        Check.Eq(s2.MonsterRange, 44, "on disk");
        Check.False(Directory.GetFiles(t.CharDir, "*.tmp").Any(), "no half-written file left");
    }

    private static void BrokenStillRestored()
    {
        using var t = new Scratch("broken");
        SavedTwice(t);
        File.WriteAllText(t.File("Default"), "{ \"MonsterRange\": 3");
        var dash = New(out var s);
        dash.LoadSettings("Tester");
        Check.True(dash.ProfileLoaded, "loaded");
        Check.Eq(s.MonsterRange, 20, "the save before");
        Check.Eq(t.Unreadable, 1, "the broken one set aside");
        Check.True(File.ReadAllText(t.File("Default")).Contains("20"), "and the copy put back");
    }

    // ── Two threads (2026-12-24, a test run): commands typed in chat run on the game's thread, the autosave on the plugin's ──

    /// <summary>Runs <paramref name="work"/> with the autosave ticking on another thread, as the plugin's tick does.</summary>
    private static void WithAutosave(LegacyDashboardRenderer dash, Action work)
    {
        bool stop = false;
        Exception? failed = null;
        var pump = new Thread(() =>
        {
            try { while (!Volatile.Read(ref stop)) dash.TickAutoSave(); }
            catch (Exception ex) { failed = ex; }
        });
        pump.Start();
        try { work(); }
        finally { Volatile.Write(ref stop, true); pump.Join(); }
        Check.True(failed == null, "the autosave threw nothing: " + failed);
    }

    private static int RangeIn(string path)
        => int.Parse(System.Text.RegularExpressions.Regex.Match(File.ReadAllText(path), "\"MonsterRange\": *(\\d+)").Groups[1].Value);

    private static void SavesTakeTurns()
    {
        using var t = new Scratch("turns");
        var dash = New(out var s);
        dash.LoadSettings("Tester");
        string failed = "";
        WithAutosave(dash, () =>
        {
            for (int i = 1; i <= 150 && failed.Length == 0; i++)
            {
                s.MonsterRange = i;
                var r = dash.SaveProfileNow(ProfileKind.Settings);
                if (!r.Ok) failed = $"save {i}: {r.Text}";
            }
        });
        Check.Eq(failed, "", "every save asked for is written");
        dash.TickAutoSave();
        Check.Eq(RangeIn(t.File("Default")), 150, "the last value is on disk");
        Check.Eq(Directory.GetFiles(t.CharDir, "*.tmp").Length, 0, "no temporary file left");
    }

    private static void SwitchAndAutosave()
    {
        using var t = new Scratch("switch-autosave");
        var dash = New(out var s);
        dash.LoadSettings("Tester");
        s.MonsterRange = 11;
        dash.SaveSettings();
        dash.SaveAsProfile("Hunt");
        s.MonsterRange = 22;
        dash.SaveSettings();
        string mixed = "";
        WithAutosave(dash, () =>
        {
            for (int i = 0; i < 60 && mixed.Length == 0; i++)
            {
                string to = i % 2 == 0 ? "Default" : "Hunt";
                string said = dash.LoadProfile(to);
                int want = to == "Default" ? 11 : 22;
                if (s.MonsterRange != want) mixed = $"switch {i} to {to}: range {s.MonsterRange} in use, not {want} ({said})";
            }
        });
        int a = RangeIn(t.File("Default")), b = RangeIn(t.File("Hunt"));
        Check.True(mixed.Length == 0 && a == 11 && b == 22, $"each file holds its own settings: Default {a} (11), Hunt {b} (22). {mixed}");
    }

    private static void NewAndRenameAndAutosave()
    {
        using var t = new Scratch("new-autosave");
        var dash = New(out var s);
        dash.LoadSettings("Tester");
        string wrong = "";
        for (int i = 0; i < 20 && wrong.Length == 0; i++)
        {
            string had = $"Had{i}", now = $"Now{i}", fresh = $"Fresh{i}";
            dash.SaveAsProfile(had);
            s.MonsterRules.Clear();
            s.MonsterRules.Add(new MonsterRule { Name = "Default" });
            s.MonsterRules.Add(new MonsterRule { Name = "Drudge" });
            dash.SaveSettings();
            WithAutosave(dash, () =>
            {
                var renamed = dash.RenameProfile(ProfileKind.Settings, now);
                var made = dash.NewFreshSettingsProfile(fresh);
                if (!renamed.Ok || !made.Ok) wrong = $"round {i}: {renamed.Text} / {made.Text}";
            });
            if (File.Exists(t.File(had))) wrong += $" round {i}: the old name is back";
            if (!File.ReadAllText(t.File(now)).Contains("Drudge")) wrong += $" round {i}: the profile left lost its monsters";
        }
        Check.Eq(wrong, "", "renamed once, and the profile left keeps its lists");
    }
}
