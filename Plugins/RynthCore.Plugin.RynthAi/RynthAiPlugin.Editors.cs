// RynthAiPlugin.Editors.cs — the Meta, Loot Editor and Nav windows (Editors/, moved from RynthCore's
// engine on 2026-12-10, docs/PLUGIN_WINDOWS.md "Moving an engine panel into its plugin").
//
// The sections manifest declares both with the engine panels' exact titles and "takeOver", so on
// an engine with the faces they take those panels' places (saved spot and size, open state, text
// size, hotkeys, /rc meta, /rc looteditor and /rc nav, the dashboard's buttons); on an older engine the
// window is refused and RynthCore's own editor stays. Hosts without the engine's faces (rynth-host)
// simply show them.
//
// The windows read the same JSON the engine read through RynthAi's exports, from the same calls
// (EditorBackend), polled by Editors/UiDataHub at the end of each tick (after the queued meta edits
// were applied at its start, as the engine's hub stepped right after the plugin tick). Shown /
// hidden: a window drawn is shown; one not drawn for a second (closed) is hidden on the tick.
using System;
using System.Numerics;
using System.Threading;
using ImGuiNET;
using RynthCore.Plugin.RynthAi.Editors;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    internal const string MetaEditorTitle = MetaFace.Title, MetaEditorSurface = "window:meta";
    internal const string LootEditorTitle = LootEditorFace.Title, LootEditorSurface = "window:looteditor";
    internal const string NavWindowTitle = NavFace.Title, NavWindowSurface = "window:nav";
    private const long EditorHiddenAfterMs = 1000;
    // A Loot Editor call that throws goes to NoteLootEditorFailure (RynthAiPlugin.LootEditorFailure.cs).

    private sealed class EditorWindow
    {
        public readonly IImGuiPanel Face;
        public readonly ShownLatch Latch;
        public long DrawnMs = long.MinValue / 2;   // render thread writes, tick reads
        public int Failures;

        public EditorWindow(IImGuiPanel face)
        {
            Face = face;
            Latch = new ShownLatch(face.OnShown, face.OnHidden);
        }
    }

    private EditorWindow? _metaWindow, _lootEditorWindow, _navWindow;   // render thread creates

    /// <summary>The windows go in the sections manifest on an engine with plugin windows (v89).</summary>
    private bool EditorWindowsWanted => Host.HasUiTheme && Host.HasSetPanelOpen;

    /// <summary>Initialize: the editors' host and data (Editors/EditorHost.cs).</summary>
    private void InitEditors() => EditorHost.Init(Host, new EditorBackend(this));

    /// <summary>
    /// The tick (TickStep.Editors): hide a window that stopped drawing (closed), then the hub's step
    /// (queued window commands, then the polls of the open windows' data).
    /// </summary>
    private void TickEditors()
    {
        long now = Environment.TickCount64;
        foreach (EditorWindow? w in new[] { _metaWindow, _lootEditorWindow, _navWindow })
            if (w != null && w.Latch.IsShown && now - Volatile.Read(ref w.DrawnMs) > EditorHiddenAfterMs)
                w.Latch.Hide();
        UiDataHub.Step();
    }

    /// <summary>RynthPluginRenderEmbed "window:meta": the Meta window. 1 drawn, 0 not ready, -2 failed.</summary>
    internal int RenderMetaEditor(bool popped, out Vector2 want) =>
        RenderEditor(ref _metaWindow, () => new MetaFace(), "RenderMetaEditor", out want);

    /// <summary>RynthPluginRenderEmbed "window:looteditor": the Loot Editor window. 1 drawn, 0 not ready, -2 failed.</summary>
    internal int RenderLootEditor(bool popped, out Vector2 want) =>
        RenderEditor(ref _lootEditorWindow, () => new LootEditorFace(), "RenderLootEditor", out want);

    /// <summary>RynthPluginRenderEmbed "window:nav": the Nav window (Route, Follow, Patrol, Hunt). 1 drawn, 0 not ready, -2 failed.</summary>
    internal int RenderNavWindow(bool popped, out Vector2 want) =>
        RenderEditor(ref _navWindow, () => new NavFace(), "RenderNavWindow", out want);

    private int RenderEditor(ref EditorWindow? slot, Func<IImGuiPanel> make, string what, out Vector2 want)
    {
        want = default;
        if (!_initialized || Host.ImGuiContext == IntPtr.Zero) return 0;
        IntPtr previous = ImGui.GetCurrentContext();
        ImGui.SetCurrentContext(EmbedContext());
        EditorWindow? w = slot;
        try
        {
            w = slot ??= new EditorWindow(make());
            Volatile.Write(ref w.DrawnMs, Environment.TickCount64);
            w.Latch.Show();
            w.Face.Draw();
            w.Failures = 0;
            return 1;
        }
        catch (Exception ex)
        {
            RynthLog.Exception(LogCat.UI, ex, what);
            return w != null && ++w.Failures >= 3 ? -2 : 0;
        }
        finally
        {
            ImGui.SetCurrentContext(previous);
        }
    }

    /// <summary>What the engine's export bridge called, for the windows (Editors/EditorBackend.cs). Plugin tick.</summary>
    private sealed class EditorBackend : IEditorBackend
    {
        private readonly RynthAiPlugin _p;
        public EditorBackend(RynthAiPlugin plugin) => _p = plugin;

        public string? MetaJson() => _p._dashboard?.BuildMetaJson();
        public void MetaCommand(string json) => _p._dashboard?.HandleMetaCommand(json);

        // As the exports did: a throw says why in chat once (an older core's loot library).
        public int LootRevision() => Loot(() => _p.LootEditor.Revision(), 0);
        public string? LootStateJson() => Loot<string?>(() => _p.LootEditor.StateJson(), null);
        public string? LootRuleJson(int index) => Loot<string?>(() => _p.LootEditor.RuleJson(index), null);
        public string? LootVocabJson() => Loot<string?>(() => _p.LootEditor.VocabJson(), null);
        public void LootCommand(string json) => Loot(() => { _p.LootEditor.Command(json); return 0; }, 0);

        public void LootWhy() => _p.EnqueueRemoteCommand(LootWhyAction, "show");

        public string? NavJson() => _p._dashboard?.BuildNavJson();
        public void NavCommand(string json) => PluginExports.ApplyNavCommand(json);
        public string? SettingsJson() => _p._dashboard is { ProfileLoaded: true } d ? d.BuildSettingsJson() : null;
        public void SettingsChanged(string json) => _p._dashboard?.ApplySettingsJson(json);
        public void RemoteCommand(string action, string value) => _p.EnqueueRemoteCommand(action, value);

        private T Loot<T>(Func<T> call, T failed)
        {
            try { return call(); }
            catch (Exception ex)
            {
                try { _p.NoteLootEditorFailure(ex); } catch { }
                return failed;
            }
        }
    }
}
