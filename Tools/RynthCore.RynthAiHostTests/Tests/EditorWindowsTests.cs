using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RynthCore.Engine.UI.Sections;
using RynthCore.Plugin.RynthAi.Editors;
using RynthCore.Plugin.RynthAi.Huds;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The Meta, Loot Editor and Nav windows RynthAi draws itself since 2026-12-10 (Editors/, moved from
// RynthCore's engine): the manifest takes over the engine panels by their titles, and the Nav
// window's settings saves send only what it changed, into RynthAi's own settings.
internal static class EditorWindowsTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("editor windows: Meta, Loot Editor and Nav take over the engine panels by title, sized as the engine's; not declared without the engine's windows", Manifest);
        r.Add("editor windows: a Nav window save sends only the fields it changed, and RynthAi applies them over its own", NavSettingsSave);
    }

    private static void Manifest()
    {
        string json = SectionsManifest.Build(SectionsManifest.Views(), SectionsManifest.OwnSections, editors: true);
        SectionManifest m = SectionManifestParser.Parse("RynthAi", json, out string error);
        Check.Eq(error, string.Empty, "the manifest parses");
        foreach (var (id, title, surface, w, h) in new[]
        {
            ("meta", "Meta", "window:meta", 440, 540),
            ("looteditor", "Loot Editor", "window:looteditor", 600, 560),
            ("nav", "Nav", "window:nav", 400, 680),
        })
        {
            SectionWindowDecl? d = m.Windows.SingleOrDefault(x => x.Id == id);
            Check.True(d != null, id + ": declared");
            Check.Eq(d!.Title, title, id + ": the engine panel's title");
            Check.Eq(d.Surface, surface, id + ": surface");
            Check.True(d.TakeOver, id + ": takes the engine panel's place");
            Check.False(d.Bar, id + ": no bar button");
            Check.Eq(((int)d.Width, (int)d.Height), (w, h), id + ": the engine panel's size");
        }
        string plain = SectionsManifest.Build(SectionsManifest.Views(), SectionsManifest.OwnSections);
        Check.False(plain.Contains("window:nav") || plain.Contains("window:meta"), "not declared when the engine can't host them");
    }

    private static void NavSettingsSave()
    {
        var s = new LegacyUiSettings();
        var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
        typeof(LegacyDashboardRenderer).GetField("_profileLoaded", Any)!.SetValue(dash, true);
        typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, s);
        typeof(LegacyDashboardRenderer).GetField("_advancedSettingsUi", Any)!.SetValue(dash, new LegacyAdvancedSettingsUi(s));

        NavSettings? snap = JsonSerializer.Deserialize(dash.BuildSettingsJson(), NavSettingsJsonContext.Default.NavSettings);
        Check.True(snap != null, "RynthAi's settings JSON reads as the Nav window's fields");
        Check.Eq(snap!.DunPatrolCoverage, s.DunPatrolCoverage, "patrol coverage read");
        Check.Eq(snap.DunPatrolSkipDeadEnds, s.DunPatrolSkipDeadEnds, "dead ends read");
        Check.True(snap.OutdoorHuntRange.HasValue && snap.HuntOnLogin.HasValue, "the hunt options are there (RynthAi sends them)");

        Check.Null(NavSettingsCommands.ChangedFieldsJson(snap), "a snapshot itself (no base): never sent");
        NavSettings copy = snap.Clone();
        Check.Null(NavSettingsCommands.ChangedFieldsJson(copy), "nothing changed: nothing sent");
        int coverage = (snap.DunPatrolCoverage + 1) % 4;
        copy.DunPatrolCoverage = coverage;
        copy.PatrolOnLogin = !snap.PatrolOnLogin;
        string? sent = NavSettingsCommands.ChangedFieldsJson(copy.Clone());
        Check.True(sent != null, "a change is sent");
        using (JsonDocument doc = JsonDocument.Parse(sent!))
        {
            var names = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
            Check.Eq(string.Join(",", names), "DunPatrolCoverage,PatrolOnLogin", "only the changed fields");
        }

        float reach = s.FollowNavMin;
        dash.ApplySettingsJson(sent!);
        Check.Eq(s.DunPatrolCoverage, coverage, "RynthAi applied the coverage");
        Check.Eq(s.PatrolOnLogin, copy.PatrolOnLogin, "and Patrol On Login");
        Check.Eq(s.FollowNavMin, reach, "a field not sent keeps its value");
    }
}
