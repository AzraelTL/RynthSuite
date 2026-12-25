// The Ask tab's AI answer (off by default). Only when the player turns it on and saves their own API key, a question
// and the notes the local search found for it (AskSearch) are sent to an OpenAI-compatible chat-completions endpoint
// (base URL and model are the player's; OpenRouter by default), with a short system prompt that tells the model to
// answer from those notes only and to say when they don't cover the question. Nothing else is sent.
//
// The key: encrypted with Windows DPAPI for this Windows user (ProtectedData, CurrentUser, an entropy constant of
// RynthOracle's) and kept in rynthoracle.json as base64; decrypted only to build a request; never logged or shown.
// The call runs on a background task with a timeout and a Cancel; the pump thread only starts it and takes the result.
// NativeAOT-safe: the request is written with Utf8JsonWriter and the reply read with JsonDocument.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RynthCore.Plugin.RynthOracle.Data;

/// <summary>The saved API key, encrypted for this Windows user.</summary>
internal static class AskKeyStore
{
    // Changing this makes every saved key unreadable (the player enters it again).
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RynthOracle.Ask.ApiKey.v1");

    /// <summary>The key encrypted (DPAPI, CurrentUser) as base64; empty in, empty out.</summary>
    public static string Protect(string? key)
    {
        key = (key ?? "").Trim();
        if (key.Length == 0) return "";
        byte[] plain = Encoding.UTF8.GetBytes(key);
        try { return Convert.ToBase64String(ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>The key back, or false (nothing saved, another Windows user's or PC's copy, or a damaged value).</summary>
    public static bool TryUnprotect(string? stored, out string key)
    {
        key = "";
        if (string.IsNullOrEmpty(stored)) return false;
        try
        {
            byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser);
            try { key = Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            return key.Length > 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Building the chat-completions request and reading its reply. Pure but for the HTTP types.</summary>
internal static class AskAiClient
{
    public const string DefaultBaseUrl = "https://openrouter.ai/api/v1";
    public const string DefaultModel = "openrouter/auto";
    /// <summary>A note's text is cut to this many characters in the request.</summary>
    public const int NoteMax = 1500;
    public const int MaxTokens = 500;

    public const string SystemPrompt =
        "You answer questions about the game Asheron's Call for a player, using only the numbered notes supplied with "
        + "the question (from the player's quest helper). Answer briefly and plainly, and name the note(s) you used. "
        + "If the notes do not cover the question, say that the notes don't cover it instead of guessing.";

    /// <summary>
    /// The chat-completions URL for a base URL ("https://host/api/v1" -> ".../chat/completions"), or null when it
    /// isn't usable: https only, except http to this PC (a local model server).
    /// </summary>
    public static Uri? Endpoint(string? baseUrl)
    {
        string b = (baseUrl ?? "").Trim().TrimEnd('/');
        if (b.Length == 0) return null;
        if (b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) b = b[..^"/chat/completions".Length];
        if (!Uri.TryCreate(b + "/chat/completions", UriKind.Absolute, out Uri? u)) return null;
        if (u.Scheme == Uri.UriSchemeHttps) return u;
        if (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback) return u;
        return null;
    }

    /// <summary>The host a base URL sends to, for the tab's notice ("openrouter.ai"); "" when it isn't usable.</summary>
    public static string HostOf(string? baseUrl) => Endpoint(baseUrl)?.Host ?? "";

    /// <summary>The user message: the notes, numbered, then the question.</summary>
    public static string UserMessage(string question, IReadOnlyList<AskHit> hits)
    {
        var sb = new StringBuilder();
        sb.Append("Notes:\n");
        for (int i = 0; i < hits.Count; i++)
        {
            AskDoc d = hits[i].Doc;
            string text = d.Text.Length <= NoteMax ? d.Text : d.Text.Substring(0, NoteMax) + "...";
            sb.Append('[').Append(i + 1).Append("] ").Append(d.Title).Append(" (").Append(d.Section).Append(")\n")
              .Append(text).Append("\n\n");
        }
        sb.Append("Question: ").Append(question.Trim());
        return sb.ToString();
    }

    /// <summary>The request body (JSON): model, the system prompt, the notes and question, a short answer.</summary>
    public static string Body(string model, string question, IReadOnlyList<AskHit> hits)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("model", model.Trim().Length > 0 ? model.Trim() : DefaultModel);
            w.WriteStartArray("messages");
            w.WriteStartObject();
            w.WriteString("role", "system");
            w.WriteString("content", SystemPrompt);
            w.WriteEndObject();
            w.WriteStartObject();
            w.WriteString("role", "user");
            w.WriteString("content", UserMessage(question, hits));
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteNumber("temperature", 0.2);
            w.WriteNumber("max_tokens", MaxTokens);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static HttpRequestMessage Request(Uri endpoint, string key, string body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    /// <summary>The answer in a reply (choices[0].message.content), or the error it gives.</summary>
    public static (bool Ok, string Text) ParseReply(HttpStatusCode status, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement r = doc.RootElement;
            if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("choices", out JsonElement ch) && ch.ValueKind == JsonValueKind.Array
                && ch.GetArrayLength() > 0 && ch[0].TryGetProperty("message", out JsonElement m)
                && m.TryGetProperty("content", out JsonElement c) && c.ValueKind is JsonValueKind.String or JsonValueKind.Array)
            {
                string text = ContentText(c).Trim();
                return text.Length > 0 ? (true, text) : (false, "The provider sent an empty answer.");
            }
            if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("error", out JsonElement e))
            {
                string msg = e.ValueKind == JsonValueKind.String ? e.GetString() ?? ""
                    : e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out JsonElement em) && em.ValueKind == JsonValueKind.String ? em.GetString() ?? "" : "";
                return (false, $"The provider said ({(int)status}): {Cut(msg)}");
            }
        }
        catch (JsonException) { }
        return (false, (int)status >= 400 ? $"The provider answered {(int)status} {status}." : "The provider's reply couldn't be read.");
    }

    private static string Cut(string s) => s.Length <= 300 ? s : s.Substring(0, 297) + "...";

    // message.content: a string, or a list of parts ([{"type": "text", "text": "..."}, ...]) as some providers
    // send it. The text parts are joined as they are; a part with no text (a picture) adds nothing, and a
    // "thinking" or "reasoning" part is not the answer.
    private static string ContentText(JsonElement c)
    {
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        var sb = new StringBuilder();
        foreach (JsonElement part in c.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
            if (part.ValueKind != JsonValueKind.Object) continue;
            if (part.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String
                && type.GetString() is "thinking" or "reasoning") continue;
            if (part.TryGetProperty("text", out JsonElement t) && t.ValueKind == JsonValueKind.String) sb.Append(t.GetString());
            else if (part.TryGetProperty("content", out JsonElement inner) && inner.ValueKind == JsonValueKind.String) sb.Append(inner.GetString());
        }
        return sb.ToString();
    }
}

/// <summary>What one AI question needs from the settings, taken on the pump thread.</summary>
internal readonly record struct AskAiConfig(bool On, string BaseUrl, string Model, string ProtectedKey);

/// <summary>
/// One AI question at a time, on a background task. Start and TakeResult are called on the pump thread; the task
/// only writes its own result. A new question or Cancel stops the one under way.
/// </summary>
internal sealed class AskAiSession
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(45);

    private readonly Func<HttpMessageInvoker> _http;
    private readonly bool _ownsHttp;
    private readonly TimeSpan _timeout;
    private CancellationTokenSource? _cts;
    private Task<(bool Ok, string Text)>? _task;

    /// <summary>Requests built (for the tests: the AI-off path never builds one).</summary>
    public int RequestsBuilt { get; private set; }
    public bool Running => _task != null;
    public string Answer { get; private set; } = "";
    public string Error { get; private set; } = "";
    /// <summary>The question the answer (or the error) is for.</summary>
    public string Question { get; private set; } = "";

    /// <summary>
    /// <paramref name="http"/> is the tests' fake handler. Null: a handler of its own per question, disposed when the
    /// call ends (nothing pooled outlives it, so a hot reload can unload the plugin).
    /// </summary>
    public AskAiSession(Func<HttpMessageInvoker>? http = null, TimeSpan? timeout = null)
    {
        _ownsHttp = http == null;
        _http = http ?? (() => new HttpMessageInvoker(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        }, disposeHandler: true));
        _timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>
    /// Sends a question and its notes when AI answers are on, a key is saved and readable, the base URL is usable and
    /// there are notes. False (with <see cref="Error"/> saying why, or nothing when AI is off) when nothing was sent.
    /// </summary>
    public bool Start(AskAiConfig cfg, string question, IReadOnlyList<AskHit> hits)
    {
        Cancel();
        Answer = "";
        Error = "";
        Question = question.Trim();
        if (!cfg.On) return false;
        if (Question.Length == 0) return false;
        if (hits.Count == 0) { Error = "No notes matched, so nothing was sent to the AI."; return false; }
        Uri? endpoint = AskAiClient.Endpoint(cfg.BaseUrl);
        if (endpoint == null) { Error = "The base URL isn't usable: it needs https:// (or http:// to this PC)."; return false; }
        if (!AskKeyStore.TryUnprotect(cfg.ProtectedKey, out string key))
        {
            Error = cfg.ProtectedKey.Length == 0 ? "No API key saved: enter yours below." : "The saved key can't be read on this Windows user: clear it and enter it again.";
            return false;
        }

        HttpRequestMessage req = AskAiClient.Request(endpoint, key, AskAiClient.Body(cfg.Model, Question, hits));
        key = "";
        RequestsBuilt++;
        HttpMessageInvoker http = _http();
        var cts = new CancellationTokenSource(_timeout);
        _cts = cts;
        _task = Task.Run(() => SendAsync(http, req, cts.Token));
        return true;
    }

    private async Task<(bool Ok, string Text)> SendAsync(HttpMessageInvoker http, HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            using (req)
            using (HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false))
            {
                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return AskAiClient.ParseReply(resp.StatusCode, json);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancel drops the task, so only the timeout is ever read here.
            return (false, $"No answer within {_timeout.TotalSeconds:0} s.");
        }
        catch (HttpRequestException ex)
        {
            return (false, "Couldn't reach the provider: " + ex.Message);
        }
        catch (Exception ex)
        {
            return (false, "The AI request failed: " + ex.GetType().Name);
        }
        finally
        {
            if (_ownsHttp) http.Dispose();
        }
    }

    /// <summary>Stops the question under way (its result is dropped).</summary>
    public void Cancel()
    {
        if (_task == null) return;
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        _task = null;
        Error = "Cancelled.";
    }

    /// <summary>Takes a finished answer into <see cref="Answer"/> / <see cref="Error"/>. True when one arrived.</summary>
    public bool TakeResult()
    {
        if (_task is not { IsCompleted: true } t) return false;
        _task = null;
        _cts?.Dispose();
        _cts = null;
        (bool ok, string text) = t.Status == TaskStatus.RanToCompletion ? t.Result : (false, "The AI request failed.");
        if (ok) Answer = text; else Error = text;
        return true;
    }
}
