using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RynthCore.Plugin.RynthOracle;
using RynthCore.Plugin.RynthOracle.Data;
using RynthCore.Plugin.RynthOracle.Ui;
using RynthCore.Plugin.RynthOracle.Views;

namespace RynthOracle.Tests
{
    /// <summary>
    /// The Ask tab's AI answer (off by default): the key store's round trip, the request built for the endpoint (seen
    /// by a fake HTTP handler; no real call is ever made), the reply read, the timeout and Cancel, and the off path
    /// never building a request.
    /// </summary>
    internal static partial class Program
    {
        /// <summary>Records each request and answers with a canned reply (or waits until cancelled).</summary>
        private sealed class FakeHandler : HttpMessageHandler
        {
            public readonly List<(HttpRequestMessage Req, string Body)> Seen = new();
            public HttpStatusCode Status = HttpStatusCode.OK;
            public string Reply = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Loot the fang from the Sample Beast [1].\"}}]}";
            public bool Hang;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                string body = request.Content != null ? await request.Content.ReadAsStringAsync(ct) : "";
                lock (Seen) Seen.Add((request, body));
                if (Hang) await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(Status) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
            }
        }

        private static bool WaitFor(Func<bool> done, int ms = 10_000)
        {
            var sw = Stopwatch.StartNew();
            while (!done()) { if (sw.ElapsedMilliseconds > ms) return false; Thread.Sleep(5); }
            return true;
        }

        private static void AskAiMode()
        {
            const string Key = "sk-test-0123456789abcdef";

            // ── The key store (DPAPI, this Windows user) ──
            string stored = AskKeyStore.Protect(Key);
            Check(stored.Length > 0 && !stored.Contains(Key) && !stored.Contains("0123456789"), "the saved key is encrypted, not the key");
            Check(AskKeyStore.TryUnprotect(stored, out string back) && back == Key, "the key comes back for the same Windows user");
            Check(AskKeyStore.Protect("  ") == "" && !AskKeyStore.TryUnprotect("", out _), "no key in, nothing saved");
            Check(!AskKeyStore.TryUnprotect("bm90IGEga2V5", out string bad) && bad == "", "a damaged value reads as no key");

            // ── The settings: off by default, the key stored only encrypted ──
            var fresh = new OracleSettings();
            Check(!fresh.AskAiOn && fresh.AskAiKey == "" && fresh.AskAiBaseUrl == AskAiClient.DefaultBaseUrl, "AI answers are off by default, no key");
            fresh.AskAiOn = true;
            fresh.AskAiModel = "test/model";
            fresh.AskAiKey = stored;
            fresh.Save();
            string file = File.ReadAllText(OracleSettings.FilePath);
            var reread = new OracleSettings();
            reread.Load();
            Check(!file.Contains(Key) && reread.AskAiOn && reread.AskAiModel == "test/model" && reread.AskAiKey == stored, "the settings keep the encrypted key, never the key");
            new OracleSettings().Save();   // back to the defaults for the other tests

            // ── The endpoint ──
            Check(AskAiClient.Endpoint(AskAiClient.DefaultBaseUrl)?.ToString() == "https://openrouter.ai/api/v1/chat/completions", "the default endpoint");
            Check(AskAiClient.Endpoint("https://host.example/v1/")?.AbsolutePath == "/v1/chat/completions", "a trailing slash");
            Check(AskAiClient.Endpoint("https://host.example/v1/chat/completions")?.AbsolutePath == "/v1/chat/completions", "the full URL isn't doubled");
            Check(AskAiClient.Endpoint("http://host.example/v1") == null && AskAiClient.Endpoint("") == null && AskAiClient.Endpoint("not a url") == null,
                  "plain http to another machine, or no URL, isn't usable");
            Check(AskAiClient.Endpoint("http://localhost:11434/v1") != null && AskAiClient.Endpoint("http://127.0.0.1:8080/v1") != null, "http to this PC is (a local model server)");
            Check(AskAiClient.HostOf(AskAiClient.DefaultBaseUrl) == "openrouter.ai", "the notice names the host");

            // ── Notes and a question ──
            var hits = new List<AskHit>
            {
                new(new AskDoc { Title = "Test Daily Errand", Section = "Guide: Walkthrough", Text = "Kill the Sample Beast and loot its Sample Fang." }, 3.2, "loot"),
                new(new AskDoc { Title = "Long Note", Section = "Quest list", Text = new string('z', 4000) }, 1.0, ""),
            };
            var cfg = new AskAiConfig(true, "https://ai.example/api/v1", "test/model", stored);

            // ── The request, seen by a fake handler ──
            var fake = new FakeHandler();
            int made = 0;
            var ai = new AskAiSession(() => { made++; return new HttpMessageInvoker(fake, disposeHandler: false); });
            Check(ai.Start(cfg, "Where is the fang?", hits) && ai.Running, "AI on with a key: the question goes out");
            Check(WaitFor(() => ai.TakeResult()), "the answer comes back");
            Check(ai.Answer == "Loot the fang from the Sample Beast [1]." && ai.Error == "" && !ai.Running, "the answer is the reply's content");
            Check(fake.Seen.Count == 1 && made == 1 && ai.RequestsBuilt == 1, "one request");
            (HttpRequestMessage req, string body) = fake.Seen[0];
            Check(req.Method == HttpMethod.Post && req.RequestUri?.ToString() == "https://ai.example/api/v1/chat/completions", "POST to base URL + /chat/completions");
            Check(req.Headers.Authorization?.Scheme == "Bearer" && req.Headers.Authorization.Parameter == Key, "the key goes in the Authorization header only");
            Check(req.Content?.Headers.ContentType?.MediaType == "application/json", "JSON body");
            using (var doc = JsonDocument.Parse(body))
            {
                JsonElement r = doc.RootElement;
                JsonElement msgs = r.GetProperty("messages");
                Check(r.GetProperty("model").GetString() == "test/model" && msgs.GetArrayLength() == 2, "model and two messages");
                Check(msgs[0].GetProperty("role").GetString() == "system" && msgs[0].GetProperty("content").GetString() == AskAiClient.SystemPrompt,
                      "the system prompt first");
                Check(AskAiClient.SystemPrompt.Contains("only the numbered notes") && AskAiClient.SystemPrompt.Contains("don't cover it"),
                      "the prompt says: answer from the notes, say when they don't cover it");
                string user = msgs[1].GetProperty("content").GetString() ?? "";
                Check(msgs[1].GetProperty("role").GetString() == "user" && user.Contains("[1] Test Daily Errand (Guide: Walkthrough)")
                      && user.Contains("loot its Sample Fang") && user.EndsWith("Question: Where is the fang?"), "the notes, numbered with their source, then the question");
                Check(!user.Contains(new string('z', AskAiClient.NoteMax + 1)) && user.Contains(new string('z', AskAiClient.NoteMax) + "..."), "a long note is cut");
                Check(r.GetProperty("max_tokens").GetInt32() == AskAiClient.MaxTokens, "a short answer is asked for");
                Check(!body.Contains(Key), "the key is not in the body");
            }

            // ── Errors ──
            var bad401 = new FakeHandler { Status = HttpStatusCode.Unauthorized, Reply = "{\"error\":{\"message\":\"Invalid key\"}}" };
            var ai401 = new AskAiSession(() => new HttpMessageInvoker(bad401, false));
            ai401.Start(cfg, "q", hits);
            WaitFor(() => ai401.TakeResult());
            Check(ai401.Answer == "" && ai401.Error.Contains("401") && ai401.Error.Contains("Invalid key"), "a provider error shows: " + ai401.Error);
            Check(AskAiClient.ParseReply(HttpStatusCode.BadGateway, "<html>").Text.Contains("502"), "a reply that isn't JSON");
            var parts = AskAiClient.ParseReply(HttpStatusCode.OK,
                "{\"choices\":[{\"message\":{\"content\":[{\"type\":\"thinking\",\"text\":\"hm\"},{\"type\":\"text\",\"text\":\"Loot the \"},{\"type\":\"image_url\"},{\"type\":\"text\",\"text\":\"fang [1].\"}]}}]}");
            Check(parts.Ok && parts.Text == "Loot the fang [1].", "an answer sent as a list of parts is read: " + parts.Text);
            var noText = AskAiClient.ParseReply(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":[]}}]}");
            Check(!noText.Ok && noText.Text.Contains("empty answer"), "a list with no text is an empty answer: " + noText.Text);
            var hang = new FakeHandler { Hang = true };
            var slow = new AskAiSession(() => new HttpMessageInvoker(hang, false), TimeSpan.FromMilliseconds(150));
            slow.Start(cfg, "q", hits);
            Check(WaitFor(() => slow.TakeResult()) && slow.Error.StartsWith("No answer within"), "the timeout ends a call that hangs: " + slow.Error);
            var hang2 = new FakeHandler { Hang = true };
            var cancelled = new AskAiSession(() => new HttpMessageInvoker(hang2, false));
            cancelled.Start(cfg, "q", hits);
            cancelled.Cancel();
            Check(!cancelled.Running && cancelled.Error == "Cancelled." && !cancelled.TakeResult(), "Cancel stops it at once");

            // ── Nothing is built when it can't or mustn't be sent ──
            var never = new FakeHandler();
            int factory = 0;
            var guard = new AskAiSession(() => { factory++; return new HttpMessageInvoker(never, false); });
            Check(!guard.Start(cfg with { On = false }, "q", hits) && guard.Error == "", "AI off: nothing sent, nothing said");
            Check(!guard.Start(cfg, "q", new List<AskHit>()) && guard.Error.StartsWith("No notes matched"), "no notes: nothing sent");
            Check(!guard.Start(cfg with { ProtectedKey = "" }, "q", hits) && guard.Error.StartsWith("No API key"), "no key: nothing sent");
            Check(!guard.Start(cfg with { BaseUrl = "http://ai.example/v1" }, "q", hits) && guard.Error.Contains("base URL"), "an unusable URL: nothing sent");
            Check(guard.RequestsBuilt == 0 && factory == 0 && never.Seen.Count == 0, "none of those built a request");

            // ── The tab: off by default, asking never builds a request ──
            OracleContext c = Context();
            c.Wiki.Use(SampleGuide());
            var view = new OracleView(c);
            var offFake = new FakeHandler();
            int offMade = 0;
            view.AskAi = new AskAiSession(() => { offMade++; return new HttpMessageInvoker(offFake, false); });
            c.Settings.AskAiKey = stored;   // a key saved, but AI answers off
            c.Settings.AskAiOn = false;
            List<AskHit> local = view.Ask("sample fang", wait: true);
            Check(local.Count > 0 && view.AskAi.RequestsBuilt == 0 && offMade == 0 && offFake.Seen.Count == 0, "AI off: the local answers, and no request is ever built");

            var host = new UiHost();
            UiWindow main = host.Add(new UiWindow("RynthOracle/Oracle", "Oracle") { Visible = true, DefaultWidth = 620, DefaultHeight = 560 });
            c.Settings.TabName = OracleView.TabAsk;
            main.Begin(); view.Draw(main); main.End();
            ParseAll(host, "ask (AI off)", out int offOps);
            string offBody = Encoding.UTF8.GetString(main.Body);
            Check(offBody.Contains("AI answers (off)") && !offBody.Contains("AI answers on:"), $"the off page ({offOps} ops)");
            main.MarkSubmitted(true);

            // On: the question and its notes go out (to the fake), the answer shows, the notice names the host.
            c.Settings.AskAiOn = true;
            c.Settings.AskAiBaseUrl = "https://ai.example/api/v1";
            view.Ask("sample fang", wait: true);
            Check(view.AskAi.RequestsBuilt == 1 && WaitFor(() => view.AskTick()), "AI on: one request, its answer taken by the tick");
            main.Begin(); view.Draw(main); main.End();
            ParseAll(host, "ask (AI answer)", out int onOps);
            string onBody = Encoding.UTF8.GetString(main.Body);
            Check(onBody.Contains("AI answers on: each question and its notes are sent to ai.example") && onBody.Contains("Loot the fang from the Sample Beast"),
                  $"the notice and the answer ({onOps} ops)");
            Check(onOps > 5 && onOps < 1400, $"AI page: {onOps} ops");
            main.MarkSubmitted(true);

            // The key field: typed (masked), saved on Enter, then never drawn again; Clear forgets it.
            c.Settings.AskAiKey = "";
            Apply(host, Event(UiFormat.EvOpen, 600, main.Hash, main.KeyOf("a.ai"), new byte[] { 1 }));
            main.Begin(); view.Draw(main); main.End();
            ParseAll(host, "ask (AI settings open)", out _);
            main.MarkSubmitted(true);
            const string Typed = "sk-typed-key-777";
            byte[] tb = Encoding.UTF8.GetBytes(Typed);
            var payload = new byte[3 + tb.Length];
            payload[0] = 1;
            payload[1] = (byte)tb.Length;
            tb.CopyTo(payload, 3);
            Apply(host, Event(UiFormat.EvText, 601, main.Hash, main.KeyOf("a.ai.key"), payload));
            Check(c.Settings.AskAiKey.Length > 0 && AskKeyStore.TryUnprotect(c.Settings.AskAiKey, out string saved) && saved == Typed, "Enter saves the key, encrypted");
            main.Begin(); view.Draw(main); main.End();
            string keyBody = Encoding.UTF8.GetString(main.Body);
            Check(!keyBody.Contains(Typed) && keyBody.Contains("API key saved") && !File.ReadAllText(OracleSettings.FilePath).Contains(Typed),
                  "once saved the key is never drawn or written in the clear");
            main.MarkSubmitted(true);
            Apply(host, Event(UiFormat.EvClicked, 602, main.Hash, main.KeyOf("a.ai.clear"), new byte[] { 1, 0, 0 }));
            Check(c.Settings.AskAiKey == "", "Clear forgets the key");
            view.AskShutdown();
            c.Settings.AskAiOn = false;
            c.Settings.Save();
            c.Settings.TabName = OracleView.TabQuests;
        }
    }
}
