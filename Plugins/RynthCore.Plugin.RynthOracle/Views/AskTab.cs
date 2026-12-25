// The Ask tab (a 2026-12-10 Discord idea): a lore and quest helper. A question is matched against RynthOracle's own
// notes on this PC (AskCorpus: the quest list with the server plugin's pack, and the quest guide in use) by a small
// ranked search (AskSearch); the best notes show with where they come from, and a click opens that quest in the
// Quests or Guide tab. Nothing leaves the PC.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using RynthCore.Plugin.RynthOracle.Data;
using RynthCore.Plugin.RynthOracle.Ui;

namespace RynthCore.Plugin.RynthOracle.Views;

internal sealed partial class OracleView
{
    public const int AskTop = 5;
    private const int AskMaxLen = 300;

    private string _askText = "";
    private string _askAsked = "";
    private List<AskHit> _askHits = new();
    private AskIndex? _askIndex;
    private string _askIndexKey = "";
    // The notes are indexed off the pump thread (a big wiki guide is thousands of notes); a question asked
    // meanwhile waits in _askPending and is answered when the index is ready (AskTick).
    private Task<AskIndex>? _askBuild;
    private string _askBuildKey = "";
    private bool _askPending;
    private string _askMsg = "";
    private string _askKeyDraft = "";

    /// <summary>The AI answer (off by default, Data\AskAi.cs). Settable for the tests (a fake HTTP handler).</summary>
    internal AskAiSession AskAi { get; set; } = new();

    private AskAiConfig AskAiConfigNow() => new(_c.Settings.AskAiOn, _c.Settings.AskAiBaseUrl, _c.Settings.AskAiModel, _c.Settings.AskAiKey);

    /// <summary>With AI answers on: sends the question and its notes (nothing when off, or with no notes).</summary>
    private void AskAiStart() => AskAi.Start(AskAiConfigNow(), _askAsked, _askHits);

    /// <summary>Stops an AI question under way (the plugin's shutdown).</summary>
    internal void AskShutdown() => AskAi.Cancel();

    private string AskKey() => $"{_c.Catalog.Revision}|{_c.Catalog.Quests.Count}|{_c.ServerGuide.Revision}|{_c.Wiki.Revision}";

    /// <summary>The notes the search reads, built now on this thread (the tests; the page uses <see cref="AskTick"/>).</summary>
    internal AskIndex AskNotes()
    {
        string key = AskKey();
        if (_askIndex == null || key != _askIndexKey)
        {
            _askIndexKey = key;
            _askIndex = new AskIndex(AskCorpus.Build(_c.Catalog, GuideSources()));
        }
        return _askIndex;
    }

    /// <summary>
    /// Keeps the notes current without blocking: starts an index build when the data changed (only once the tab
    /// has been used), takes a finished one and answers a waiting question. True when the page has something new.
    /// </summary>
    internal bool AskTick()
    {
        bool changed = AskAi.TakeResult();
        if (_askIndex == null && !_askPending) return changed;   // the tab hasn't been used: nothing is built
        if (_askBuild is { IsCompleted: true } done)
        {
            _askBuild = null;
            if (done.Status == TaskStatus.RanToCompletion)
            {
                _askIndex = done.Result;
                _askIndexKey = _askBuildKey;
                _askMsg = "";
            }
            else
            {
                // Not retried by itself (no rebuild every tick): Refresh tries again.
                _askMsg = "Couldn't read the notes: " + (done.Exception?.InnerException?.Message ?? "unknown error") + " Press Refresh to try again.";
                _askPending = false;
            }
            changed = true;
        }
        string key = AskKey();
        if (_askBuild == null && (_askIndex == null || key != _askIndexKey) && key != _askBuildKey)
        {
            _askBuildKey = key;
            List<AskDoc> docs = AskCorpus.Build(_c.Catalog, GuideSources());   // a snapshot, read on this thread
            _askBuild = Task.Run(() => new AskIndex(docs));
        }
        if (_askPending && _askIndex != null && _askBuild == null)
        {
            _askPending = false;
            _askHits = _askIndex.Search(_askAsked, AskTop);
            AskAiStart();
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Searches the notes for a question (the Ask button, Enter, the tests). Without a current index the question
    /// waits for the build (<paramref name="wait"/> builds it here instead, for the tests).
    /// </summary>
    internal List<AskHit> Ask(string question, bool wait = false)
    {
        _askText = question ?? "";
        _askAsked = _askText.Trim();
        _askPending = false;
        AskAi.Cancel();
        if (_askAsked.Length == 0) { _askHits = new List<AskHit>(); return _askHits; }
        if (wait) AskNotes();
        if (_askIndex != null && _askIndexKey == AskKey())
        {
            _askHits = _askIndex.Search(_askAsked, AskTop);
            AskAiStart();
        }
        else { _askHits = new List<AskHit>(); _askPending = true; AskTick(); }
        return _askHits;
    }

    private RefreshResult RefreshAsk()
    {
        _askIndexKey = "";
        _askBuildKey = "";
        if (_askAsked.Length > 0) _askPending = true;
        else if (_askIndex == null) _askPending = true;
        AskTick();
        return new RefreshResult("The search notes are being rebuilt.");
    }

    private void DrawAsk(UiWindow w)
    {
        w.InputText("##ask", "a.q", _askText, AskMaxLen, (s, enter) => { _askText = s; if (enter) Ask(s); });
        w.Tooltip("A question about a quest: who starts it, where, what it gives, how often it repeats. Press Enter or Ask.");
        w.SameLine();
        w.Button("Ask", "a.go", () => Ask(_askText), small: true);
        string from = GuideSources().IsEmpty ? "the quest list" : "the quest list and the quest guide";
        w.TextDisabled(_askIndex != null
            ? $"Searches RynthOracle's own notes on this PC: {_askIndex.Count} ({from})."
            : $"Searches RynthOracle's own notes on this PC ({from}).");

        if (_c.Settings.AskAiOn)
        {
            string host = AskAiClient.HostOf(_c.Settings.AskAiBaseUrl);
            w.TextColored(UiColors.Yellow, $"AI answers on: each question and its notes are sent to {(host.Length > 0 ? host : "the provider")}.");
        }
        if (_askMsg.Length > 0) w.TextColored(UiColors.Red, _askMsg);
        DrawAskAnswers(w);
        DrawAskAiSettings(w);
    }

    private void DrawAskAnswers(UiWindow w)
    {
        if (_askAsked.Length == 0) return;
        w.Separator();
        if (_askPending)
        {
            w.TextDisabled("Reading the notes...");
            return;
        }
        DrawAskAiAnswer(w);
        if (_askHits.Count == 0)
        {
            w.TextWrapped("Nothing in RynthOracle's notes matches that. Try a quest's name, an NPC, an item or a place.");
            return;
        }
        for (int i = 0; i < _askHits.Count; i++)
        {
            AskHit h = _askHits[i];
            AskDoc d = h.Doc;
            w.Selectable(Cut(d.Title, 40), "a.r." + i, false, () => OpenAskHit(d), 270f);
            w.Tooltip("Open it in the " + (d.Kind == AskKind.QuestList ? "Quests" : "Guide") + " tab.");
            w.SameLine();
            w.TextDisabled(d.Section);
            if (h.Snippet.Length > 0) w.TextWrapped(h.Snippet);
            w.Spacing();
        }
    }

    /// <summary>The AI answer to the last question (with AI answers on): under way, the answer, or why there is none.</summary>
    private void DrawAskAiAnswer(UiWindow w)
    {
        AskAiSession ai = AskAi;
        if (!_c.Settings.AskAiOn || ai.Question.Length == 0 || ai.Question != _askAsked) return;
        if (ai.Running)
        {
            w.TextColored(UiColors.Yellow, "Asking the AI...");
            w.SameLine();
            w.SmallButton("Cancel", "a.ai.cancel", () => ai.Cancel());
        }
        else if (ai.Answer.Length > 0)
        {
            w.TextColored(UiColors.Gold, "AI answer (from the notes below; check it in game):");
            w.TextWrapped(ai.Answer);
        }
        else if (ai.Error.Length > 0) w.TextColored(UiColors.Red, ai.Error);
        w.Spacing();
    }

    /// <summary>AI answers: off by default; the notice, the provider, the model and the key (never shown once saved).</summary>
    private void DrawAskAiSettings(UiWindow w)
    {
        OracleSettings s = _c.Settings;
        w.Spacing();
        if (!w.CollapsingHeader(s.AskAiOn ? "AI answers (on)" : "AI answers (off)", "a.ai", defaultOpen: false)) return;
        w.Checkbox("Also ask an AI, with my own API key", "a.ai.on", s.AskAiOn, v => { s.AskAiOn = v; s.Save(); if (!v) AskAi.Cancel(); });
        string host = AskAiClient.HostOf(s.AskAiBaseUrl);
        w.TextColored(UiColors.Yellow, "AI mode sends your question and the notes found for it to "
            + (host.Length > 0 ? host : "the provider below") + ". Nothing else is sent; off, nothing leaves this PC.");
        w.InputText("Base URL", "a.ai.url", s.AskAiBaseUrl, 200, v => { s.AskAiBaseUrl = v.Trim(); s.Save(); });
        w.Tooltip("An OpenAI-compatible endpoint (\"/chat/completions\" is added). https:// only, or http:// to this PC. Default: "
                  + AskAiClient.DefaultBaseUrl);
        if (host.Length == 0) w.TextColored(UiColors.Red, "That base URL isn't usable: it needs https:// (or http:// to this PC).");
        w.InputText("Model", "a.ai.model", s.AskAiModel, 120, v => { s.AskAiModel = v.Trim(); s.Save(); });
        w.Tooltip("The provider's model name. Default: " + AskAiClient.DefaultModel);
        if (s.AskAiKey.Length > 0)
        {
            w.TextDisabled("API key saved (encrypted for this Windows user).");
            w.SameLine();
            w.SmallButton("Clear", "a.ai.clear", () => { s.AskAiKey = ""; s.Save(); AskAi.Cancel(); });
        }
        else
        {
            w.InputText("API key", "a.ai.key", _askKeyDraft, 256, (v, enter) => { _askKeyDraft = v; if (enter) SaveAskKey(); }, UiFormat.InputPassword);
            w.Tooltip("Your own key for the provider. Kept encrypted for this Windows user, never shown or logged.");
            w.SameLine();
            w.SmallButton("Save key", "a.ai.save", SaveAskKey);
        }
    }

    private void SaveAskKey()
    {
        string protectedKey = AskKeyStore.Protect(_askKeyDraft);
        _askKeyDraft = "";
        if (protectedKey.Length == 0) return;
        _c.Settings.AskAiKey = protectedKey;
        _c.Settings.Save();
    }

    /// <summary>Opens a note's quest: a quest list entry in the Quests tab, a guide quest or contract in the Guide tab.</summary>
    internal void OpenAskHit(AskDoc d)
    {
        if (d.Kind == AskKind.QuestList) ShowQuestFlag(d.NavKey, d.Title);
        else ShowGuide(d.Kind == AskKind.Contract ? GuideList.Contracts : GuideList.All, d.NavKey);
    }
}
