// ============================================================================
//  RynthAi - Editors/EditorBackend.cs
//  The Meta and Loot Editor windows' data, from RynthAi itself. In the engine
//  the same JSON came through RynthAi's exports (RynthPluginGetMetaJson,
//  RynthPluginSendMetaCommand, RynthPluginLootEdit*); here the windows call
//  what those exports call, in process, with the same JSON both ways, so the
//  moved code and its tests stay as they were.
//
//  UiSources: the two sources the hub (UiDataHub, stepped at the end of RynthAi's
//  tick) polls while a window is open. LootEditorLaunch: the external Avalonia
//  Loot Editor (RynthCore's Tools\LootEditor), as the engine started it.
// ============================================================================

using System;
using System.IO;
using System.Runtime.InteropServices;

namespace RynthCore.Plugin.RynthAi.Editors;

/// <summary>What the export bridge called. Plugin tick thread (the hub's step).</summary>
internal interface IEditorBackend
{
    string? MetaJson();
    void MetaCommand(string json);
    int LootRevision();
    string? LootStateJson();
    string? LootRuleJson(int index);
    string? LootVocabJson();
    void LootCommand(string json);
    /// <summary>"Why this loot rule?": RynthAi's /ra loot why window, for the selected item. Any thread.</summary>
    void LootWhy();
    string? NavJson();
    void NavCommand(string json);
    /// <summary>What RynthPluginGetSettingsJson answers (null or "{}" before the character's profile loads).</summary>
    string? SettingsJson();
    /// <summary>Changed settings fields only, laid over RynthAi's own (RynthPluginSetSettingsJson).</summary>
    void SettingsChanged(string json);
    /// <summary>RynthPluginApplyRemoteCommand(action, value): queued for RynthAi's tick. Any thread.</summary>
    void RemoteCommand(string action, string value);
}

internal static class UiSources
{
    public static readonly NavSettingsSource NavSettings = new();
    public static readonly MetaSource Meta = new();
    public static readonly LootEditSource LootEdit = new();
    public static readonly NavSource Nav = new();

    static UiSources()
    {
        // The engine's order.
        UiDataHub.Register(NavSettings);
        UiDataHub.Register(Meta);
        UiDataHub.Register(LootEdit);
        UiDataHub.Register(Nav);
    }

    /// <summary>Registers the sources with the hub (the static constructor). Initialize.</summary>
    public static void EnsureRegistered() { _ = Meta; }
}

internal static class LootEditorLaunch
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ShellExecuteW(IntPtr hwnd, string verb, string file, string? args, string? dir, int show);

    /// <summary>Starts RynthCore's external Loot Editor on <paramref name="profilePath"/> (empty: none). Its own STA thread.</summary>
    public static void Start(string? profilePath)
    {
        try
        {
            string exe = Path.Combine(RynthCore.Install.RynthInstallPaths.CoreDir, "Tools", "LootEditor", "RynthCore.LootEditor.exe");
            if (!File.Exists(exe)) exe = @"C:\Games\RynthCore\Tools\LootEditor\RynthCore.LootEditor.exe";
            if (!File.Exists(exe))
            {
                RynthLog.UI($"the external Loot Editor isn't there (looked for {exe}).");
                return;
            }
            string? args = string.IsNullOrEmpty(profilePath) ? null : $"\"{profilePath}\"";
            IntPtr r = ShellExecuteW(IntPtr.Zero, "open", exe, args, Path.GetDirectoryName(exe), 1 /* SW_SHOWNORMAL */);
            RynthLog.UI($"external Loot Editor {(r.ToInt64() > 32 ? "started" : $"failed to start (code {r.ToInt64()})")}: {exe} {args}");
        }
        catch (Exception ex)
        {
            RynthLog.UI($"the external Loot Editor's start threw {ex.GetType().Name}: {ex.Message}");
        }
    }
}
