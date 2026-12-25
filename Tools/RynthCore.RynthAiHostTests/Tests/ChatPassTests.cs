using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The chat pass (2026-12-11; players on Discord 2026-12-09/10: "any way to shorten and minimize chat
// output"). RynthAi's routine lines go through RoutineChat: a line whose Chat Messages switch is off
// goes to the log and the meta engine instead of chat, so a meta's chat rule still sees it.
internal static class ChatPassTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("chat pass: a line that is on goes to chat only", ShownGoesToChat);
        r.Add("chat pass: a line that is off goes to the log and the meta engine, not chat", HiddenGoesToLogAndMeta);
        r.Add("chat pass: a meta engine that throws doesn't lose the line from the log", MetaThrows);
        r.Add("chat pass: defaults are diagnostics and details off, progress notes on", Defaults);
        r.Add("chat pass: the switches are saved, sent to the engine's Settings and read back", SettingsTravel);
    }

    private sealed class Sinks
    {
        public readonly List<(string, int)> Chat = new();
        public readonly List<string> Log = new();
        public readonly List<(string, int)> Meta = new();
        public void Route(bool show, string line, int color, bool withMeta = true) =>
            RoutineChat.Route(show, line, color, (l, c) => Chat.Add((l, c)), Log.Add, withMeta ? (l, c) => Meta.Add((l, c)) : null);
    }

    private static void ShownGoesToChat()
    {
        var s = new Sinks();
        s.Route(true, "[RynthAi] Casting: Strength Self VII", 5);
        Check.True(s.Chat.Count == 1 && s.Chat[0] == ("[RynthAi] Casting: Strength Self VII", 5), "chat, in its colour");
        Check.True(s.Log.Count == 0 && s.Meta.Count == 0, "the meta engine sees it through the chat hook, not twice");
    }

    private static void HiddenGoesToLogAndMeta()
    {
        var s = new Sinks();
        s.Route(false, "[RynthAi] Nothing on Corpse of Drudge matches the loot profile.", 1);
        Check.True(s.Chat.Count == 0, "not in chat");
        Check.True(s.Log.Count == 1 && s.Log[0].StartsWith("[RynthAi] Nothing on ", StringComparison.Ordinal), "in the log");
        Check.True(s.Meta.Count == 1 && s.Meta[0] == ("[RynthAi] Nothing on Corpse of Drudge matches the loot profile.", 1),
            "the meta engine gets the same line and chat type (RynthSelfTest's 'Nothing on ' capture)");
        var noMeta = new Sinks();
        noMeta.Route(false, "[RynthAi] Magic System Online: 6000 spells loaded.", 1, withMeta: false);
        Check.True(noMeta.Chat.Count == 0 && noMeta.Log.Count == 1, "no meta engine yet (before login): the log only");
    }

    private static void MetaThrows()
    {
        var log = new List<string>();
        var chat = new List<string>();
        RoutineChat.Route(false, "[RynthAi] Rebuff complete.", 1, (l, _) => chat.Add(l), log.Add,
            (_, _) => throw new InvalidOperationException("boom"));
        Check.True(chat.Count == 0, "still not in chat");
        Check.True(log.Count == 2 && log[0] == "[RynthAi] Rebuff complete." && log[1].Contains("boom"), "the line and the failure are logged");
    }

    private static void Defaults()
    {
        var s = new LegacyUiSettings();
        Check.False(s.ChatCasting, "Show Casting: off (the game prints its own 'You cast ...')");
        Check.True(s.ChatLootDetails, "Show Loot Details: on");
        Check.True(s.ChatStatus, "Show Progress Notes: on");
        Check.True(s.ChatLootPickups && s.ChatLootRule, "the loot switches stay on");
        // An older settings file has none of them: the defaults apply.
        var old = JsonSerializer.Deserialize("{\"EnableLooting\":true}", RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.True(!old.ChatCasting && old.ChatLootDetails && old.ChatStatus, "a file without them gets the defaults");
    }

    private static void SettingsTravel()
    {
        var s = new LegacyUiSettings { ChatCasting = true, ChatLootDetails = true, ChatStatus = false };
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(s, RynthAiJsonContext.Default.LegacyUiSettings),
            RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.True(back.ChatCasting && back.ChatLootDetails && !back.ChatStatus, "saved and read back");

        var copy = typeof(LegacyDashboardRenderer).GetMethod("CopySettings", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dst = new LegacyUiSettings();
        copy.Invoke(null, new object[] { s, dst });
        Check.True(dst.ChatCasting && dst.ChatLootDetails && !dst.ChatStatus, "a profile switch copies them");

        // The engine's Settings > General > Chat Messages: sent as nullable fields; absent (an older engine) = unchanged.
        var live = new LegacyUiSettings();
        var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
        typeof(LegacyDashboardRenderer).GetField("_profileLoaded", Any)!.SetValue(dash, true);
        typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, live);
        typeof(LegacyDashboardRenderer).GetField("_advancedSettingsUi", Any)!.SetValue(dash, new LegacyAdvancedSettingsUi(live));
        var sent = JsonSerializer.Deserialize(dash.BuildSettingsJson(), RynthAiJsonContext.Default.SettingsBridgePayload)!;
        Check.True(sent.ChatCasting == false && sent.ChatLootDetails == true && sent.ChatStatus == true, "sent to the engine's Settings");
        dash.ApplySettingsJson("{\"PatrolOnLogin\":false}");
        Check.True(!live.ChatCasting && live.ChatLootDetails && live.ChatStatus, "an engine save without them leaves them");
        dash.ApplySettingsJson("{\"ChatCasting\":true,\"ChatLootDetails\":true,\"ChatStatus\":false}");
        Check.True(live.ChatCasting && live.ChatLootDetails && !live.ChatStatus, "an engine save with them sets them");

        // Metas: GetOpt / SetOpt.
        var ms = new LegacyUiSettings();
        var e = ExpressionTests.Engine(settings: ms);
        Check.Eq(e.Evaluate("vtsetsetting[ChatCasting, 1]"), "1", "metas: vtsetsetting knows it");
        Check.True(ms.ChatCasting, "and turns Show Casting on");
        Check.Eq(e.Evaluate("vtgetsetting[ChatStatus]"), "1", "vtgetsetting reads Show Progress Notes");
    }
}
