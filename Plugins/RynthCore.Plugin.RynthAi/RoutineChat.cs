using System;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// RynthAi's routine chat lines (the chat pass of 2026-12-11, players on Discord 2026-12-09/10:
/// "any way to shorten and minimize chat output"). Each kind of line has a switch in Settings >
/// General > Chat Messages, or none at all for a pure diagnostic, which only goes to the log.
/// <para>
/// A line that isn't shown in chat still goes to the log and to the meta engine (<see cref="MetaFeed"/>),
/// the way <c>SayLooted</c> does it for the Looted line: a meta's Chat Message rule (or RynthSelfTest's
/// ChatCapture on "Nothing on ") still sees it. Warnings, errors and command replies never come here.
/// </para>
/// </summary>
internal static class RoutineChat
{
    /// <summary>The meta engine's chat input (MetaManager.HandleChat), set by the plugin while it has one.
    /// A line shown in chat reaches it on its own, through the chat hook.</summary>
    internal static Action<string, int>? MetaFeed;

    /// <summary>A line with a switch: chat when <paramref name="show"/>, else the log and the meta engine.</summary>
    public static void Write(RynthCoreHost host, bool show, string line, int color = CommandReply.OkColor) =>
        Route(show, line, color, (l, c) => host.WriteToChat(l, c), host.Log, MetaFeed);

    /// <summary>A pure diagnostic (spells loaded, buff timers read at login): the log and the meta engine only.</summary>
    public static void Diagnostic(RynthCoreHost host, string line, int color = CommandReply.OkColor) =>
        Route(false, line, color, (l, c) => host.WriteToChat(l, c), host.Log, MetaFeed);

    /// <summary>The rule itself (tests call it with their own sinks).</summary>
    internal static void Route(bool show, string line, int color,
        Action<string, int> chat, Action<string> log, Action<string, int>? meta)
    {
        if (show) { chat(line, color); return; }
        log(line);
        if (meta == null) return;
        try { meta(line, color); }
        catch (Exception ex) { log($"[RynthAi] Chat line to the meta failed: {ex.Message}"); }
    }
}
