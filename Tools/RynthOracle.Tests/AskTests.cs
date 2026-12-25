using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using ImGuiNET;
using RynthCore.Plugin.RynthOracle;
using RynthCore.Plugin.RynthOracle.Data;
using RynthCore.Plugin.RynthOracle.Ui;
using RynthCore.Plugin.RynthOracle.Views;

namespace RynthOracle.Tests
{
    /// <summary>
    /// The Ask tab (2026-12-11): the tokenizer, the BM25 ranking over made-up notes, the notes built from the quest
    /// list and the guide, and the page (search on Enter, a click opens the quest) through the engine's parser.
    /// </summary>
    internal static partial class Program
    {
        private static void AskSearch()
        {
            // ── Words ──
            List<string> words = AskTokenizer.Tokenize("Where do I get the Shiny Keys for Asheron's Castle? (12.3N)");
            Check(words.SequenceEqual(new[] { "shiny", "key", "asheron", "castle", "12", "3n" }), "tokens: " + string.Join(",", words));
            Check(AskTokenizer.Stem("bodies") == "body" && AskTokenizer.Stem("glass") == "glass" && AskTokenizer.Stem("status") == "status",
                  "the light stem leaves -ss and -us words alone");
            Check(AskTokenizer.Tokenize("how do you do it?").Count == 0, "a question of common words only has no search words");

            // ── Ranking ──
            var docs = new List<AskDoc>
            {
                new() { Title = "Gem Quest", Text = "Bring the red gem to the sage. The sage lives in Sampletown." },
                new() { Title = "Sage Errand", Text = "Visit the sage." },
                new() { Title = "Long Walk", Text = string.Join(" ", Enumerable.Repeat("walk far through the hills", 40)) + " gem" },
                new() { Title = "Unrelated", Text = "Nothing about that here." },
            };
            var idx = new AskIndex(docs);
            List<AskHit> hits = idx.Search("red gem");
            Check(hits.Count == 2 && hits[0].Doc.Title == "Gem Quest", "the note with both words (one in its name) is first: " + string.Join(",", hits.Select(h => h.Doc.Title)));
            Check(hits[0].Snippet.StartsWith("Bring the red gem"), "the snippet is the sentence that matched: " + hits[0].Snippet);
            Check(idx.Idf("gem") < idx.Idf("red"), "a rarer word weighs more");
            Check(idx.Search("sage")[0].Doc.Title == "Sage Errand", "a word in the name beats the same word in the text");
            Check(idx.Search("gem")[^1].Doc.Title == "Long Walk", "a long note with the word once ranks below a short one");
            Check(idx.Search("dragon").Count == 0 && idx.Search("").Count == 0 && idx.Search("the of and").Count == 0, "no match, no hits");
            Check(new AskIndex(Array.Empty<AskDoc>()).Search("gem").Count == 0, "an empty index answers nothing");
            Check(idx.Search("sage", top: 1).Count == 1, "top caps the hits");
            var same = new AskIndex(new[]
            {
                new AskDoc { Title = "One", Section = "a", Text = "gem" }, new AskDoc { Title = "One", Section = "b", Text = "gem" },
                new AskDoc { Title = "One", Section = "c", Text = "gem" }, new AskDoc { Title = "Two", Text = "gem" },
            });
            Check(same.Search("gem", top: 5, perTitle: 2).Count(h => h.Doc.Title == "One") == 2, "at most two parts of one quest");
            List<AskHit> again = idx.Search("red gem");
            Check(again.Select(h => h.Doc.Title).SequenceEqual(hits.Select(h => h.Doc.Title)), "the same question gives the same order");
            Check(AskIndex.Snippet(new string('x', 500), new[] { "x" }).Length == AskIndex.SnippetMax, "a long sentence is cut");

            // ── The notes: the quest list and the guide ──
            OracleContext c = Context();
            c.Wiki.Use(SampleGuide());
            var view = new OracleView(c);
            var sw = Stopwatch.StartNew();
            AskIndex notes = view.AskNotes();
            sw.Stop();
            Console.WriteLine($"  Ask: {notes.Count} notes indexed in {sw.ElapsedMilliseconds} ms");
            List<AskDoc> built = AskCorpus.Build(c.Catalog, view.GuideSources());
            Check(built.Any(d => d.Kind == AskKind.QuestList && d.Title == "Attribute and Skill Redistribution" && d.NavKey.Length > 0 && d.Section == AskCorpus.SectionQuestList),
                  "a quest list entry is a note that opens its flag");
            Check(built.Count(d => d.Kind == AskKind.QuestList && d.Title == "Broker Contracts" && d.Section == AskCorpus.SectionQuestList) == 1,
                  "the rows of one quest name are one note");
            Check(built.Any(d => d.Kind == AskKind.QuestList && d.Section.StartsWith(AskCorpus.SectionQuestList + " (")), "the server pack's quests are notes, tagged");
            Check(built.Any(d => d.Kind == AskKind.Guide && d.Title == "Test Daily Errand" && d.Section == "Guide: " + AskCorpus.SectionWalkthrough && d.Text.Contains("Sample Fang")),
                  "a guide quest's walkthrough is a note");
            Check(built.Any(d => d.Kind == AskKind.Guide && d.Title == "Test Daily Errand" && d.Section == "Guide: " + AskCorpus.SectionRewards),
                  "and its rewards");
            Check(built.Any(d => d.Kind == AskKind.Contract && d.NavKey == "c:Contract for Test Daily Errand"), "a contract is a note");
            Check(AskCorpus.Build(null, null).Count == 0, "no data, no notes");

            List<AskHit> fang = view.Ask("where do I loot the sample fang?", wait: true);
            Check(fang.Count > 0 && fang[0].Doc.Title == "Test Daily Errand", "the guide quest answers a question about its item: " + string.Join(",", fang.Select(h => h.Doc.Title + "/" + h.Doc.Section)));
            Check(view.Ask("attribute redistribution", wait: true)[0].Doc.Title == "Attribute and Skill Redistribution", "the quest list answers by name");

            // ── Opening an answer ──
            AskDoc quest = built.First(d => d.Kind == AskKind.QuestList && d.Title == "Attribute and Skill Redistribution");
            view.OpenAskHit(quest);
            Check(view.Tab == OracleView.TabQuests, "a quest list note opens the Quests tab");
            view.OpenAskHit(built.First(d => d.Kind == AskKind.Guide && d.Title == "Test Daily Errand"));
            Check(view.Tab == OracleView.TabGuide, "a guide note opens the Guide tab");

            // ── The page ──
            Check((uint)ImGuiInputTextFlags.EnterReturnsTrue == UiFormat.InputEnterReturnsTrue && (uint)ImGuiInputTextFlags.Password == UiFormat.InputPassword,
                  "the input flags are ImGui's");
            var fresh = new OracleView(c);
            var host = new UiHost();
            UiWindow main = host.Add(new UiWindow("RynthOracle/Oracle", "Oracle") { Visible = true, DefaultWidth = 620, DefaultHeight = 560 });
            Check(fresh.VisibleTabs().Contains(OracleView.TabAsk) && fresh.VisibleTabs()[^1] == OracleView.TabAbout, "the Ask tab is there, before About");
            c.Settings.TabName = OracleView.TabAsk;
            main.Begin(); fresh.Draw(main); main.End();
            ParseAll(host, "ask (empty)", out int emptyOps);
            Check(emptyOps > 5 && Encoding.UTF8.GetString(main.Body).Contains("Searches RynthOracle's own notes"), $"the empty Ask page: {emptyOps} ops");
            main.MarkSubmitted(true);
            // Typing, then Enter: the engine sends the text with submitted = 1.
            byte[] q = Encoding.UTF8.GetBytes("sample fang");
            var payload = new byte[3 + q.Length];
            payload[0] = 1;
            payload[1] = (byte)q.Length;
            q.CopyTo(payload, 3);
            Apply(host, Event(UiFormat.EvText, 500, main.Hash, main.KeyOf("a.q"), payload));
            main.Begin(); fresh.Draw(main); main.End();
            Check(Encoding.UTF8.GetString(main.Body).Contains("Reading the notes"), "the first question waits for the notes, indexed off the pump thread");
            main.MarkSubmitted(true);
            var waited = Stopwatch.StartNew();
            while (!fresh.AskTick() && waited.ElapsedMilliseconds < 20_000) System.Threading.Thread.Sleep(5);
            Check(!fresh.AskTick(), "the notes are ready and stay so while nothing changes");
            main.Begin(); fresh.Draw(main); main.End();
            ParseAll(host, "ask (answered)", out int ops);
            string body = Encoding.UTF8.GetString(main.Body);
            Check(ops > 5 && ops < 1400 && body.Contains("Test Daily Errand") && body.Contains("Guide: Walkthrough"), $"Enter searches; the answers show with their source ({ops} ops)");
            main.MarkSubmitted(true);
            Apply(host, Event(UiFormat.EvClicked, 501, main.Hash, main.KeyOf("a.r.0"), new byte[] { 1, 0, 0 }));
            Check(fresh.Tab == OracleView.TabGuide, "a click on an answer opens its quest");
            c.Settings.TabName = OracleView.TabQuests;
        }
    }
}
