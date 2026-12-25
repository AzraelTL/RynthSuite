// The Ask tab's local search (a 2026-12-10 Discord idea: a lore and quest helper beside the map). A question is
// matched against RynthOracle's own notes (AskCorpus) with a small ranked text search: words are cut to lower-case
// letters and digits, common words dropped, a plural "s" taken off, and every note scored with BM25 (a quest's
// name counts more than its text). Pure: no game, no files, no network; the tests run it as it is.
using System;
using System.Collections.Generic;
using System.Text;

namespace RynthCore.Plugin.RynthOracle.Data;

/// <summary>Where a note comes from: the quest list (its flags), the quest guide's quests, or its contracts.</summary>
internal enum AskKind { QuestList, Guide, Contract }

/// <summary>One searchable note: a quest list entry, or one part of a guide quest (summary, walkthrough, rewards).</summary>
internal sealed class AskDoc
{
    public AskKind Kind;
    /// <summary>The quest's (or contract's) name.</summary>
    public string Title = "";
    /// <summary>Where in RynthOracle's data it is ("Quest list", "Guide: Walkthrough", ...), shown with the answer.</summary>
    public string Section = "";
    public string Text = "";
    /// <summary>What opens it: a quest flag (the Quests tab) or a Guide row key ("w:Title", "c:Title").</summary>
    public string NavKey = "";
}

/// <summary>A note that matched a question, its score and the sentence of it that matched best.</summary>
internal sealed record AskHit(AskDoc Doc, double Score, string Snippet);

/// <summary>Turns text into search words.</summary>
internal static class AskTokenizer
{
    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "to", "in", "on", "for", "and", "or", "is", "are", "was", "were", "be", "been",
        "how", "do", "does", "did", "what", "where", "who", "whom", "which", "when", "why", "i", "my", "me", "you",
        "your", "can", "could", "with", "at", "by", "from", "it", "its", "this", "that", "these", "those", "get",
        "there", "here", "some", "any", "about", "into", "as", "if", "so", "but", "not", "no", "will", "would",
        "should", "has", "have", "had", "he", "she", "they", "them", "his", "her", "their", "we", "us", "our",
        "tell", "please", "find", "need", "want", "know",
    };

    /// <summary>The search words of a text, in order (repeats kept: they count).</summary>
    public static List<string> Tokenize(string? text)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text)) return words;
        var sb = new StringBuilder(24);
        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch)) { sb.Append(char.ToLowerInvariant(ch)); continue; }
            // "Asheron's" is one word: an apostrophe inside a word is dropped, not a break.
            if ((ch == '\'' || ch == '’') && sb.Length > 0) continue;
            Flush(sb, words);
        }
        Flush(sb, words);
        return words;
    }

    private static void Flush(StringBuilder sb, List<string> words)
    {
        if (sb.Length == 0) return;
        string w = Stem(sb.ToString());
        sb.Clear();
        if (w.Length < 2 && !char.IsDigit(w[0])) return;
        if (Stop.Contains(w)) return;
        words.Add(w);
    }

    /// <summary>A light stem: "keys" and "key", "bodies" and "body" are one word ("glass" stays).</summary>
    internal static string Stem(string w)
    {
        if (w.Length > 4 && w.EndsWith("ies", StringComparison.Ordinal)) return w[..^3] + "y";
        if (w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) && !w.EndsWith("us", StringComparison.Ordinal))
            return w[..^1];
        return w;
    }
}

/// <summary>
/// A BM25 index over notes. A note's name words count <see cref="TitleWeight"/> times (BM25F with two fields
/// folded into one). Built once from a list of notes; searching does not change it.
/// </summary>
internal sealed class AskIndex
{
    public const double K1 = 1.2, B = 0.75, TitleWeight = 3.0;

    private readonly List<AskDoc> _docs;
    private readonly List<Dictionary<string, double>> _tf;
    private readonly double[] _len;
    private readonly Dictionary<string, int> _df = new(StringComparer.Ordinal);
    private readonly double _avgLen;

    public int Count => _docs.Count;

    public AskIndex(IEnumerable<AskDoc> docs)
    {
        _docs = new List<AskDoc>(docs);
        _tf = new List<Dictionary<string, double>>(_docs.Count);
        _len = new double[_docs.Count];
        double total = 0;
        for (int i = 0; i < _docs.Count; i++)
        {
            var tf = new Dictionary<string, double>(StringComparer.Ordinal);
            double len = 0;
            foreach (string w in AskTokenizer.Tokenize(_docs[i].Title)) { tf[w] = tf.GetValueOrDefault(w) + TitleWeight; len += TitleWeight; }
            foreach (string w in AskTokenizer.Tokenize(_docs[i].Text)) { tf[w] = tf.GetValueOrDefault(w) + 1; len++; }
            foreach (string w in tf.Keys) _df[w] = _df.GetValueOrDefault(w) + 1;
            _tf.Add(tf);
            _len[i] = len;
            total += len;
        }
        _avgLen = _docs.Count > 0 ? Math.Max(1.0, total / _docs.Count) : 1.0;
    }

    /// <summary>How rare a word is across the notes (BM25's idf, never below zero).</summary>
    public double Idf(string word)
    {
        int df = _df.GetValueOrDefault(word);
        double n = _docs.Count;
        return Math.Log(1.0 + (n - df + 0.5) / (df + 0.5));
    }

    /// <summary>
    /// The best notes for a question, best first: at most <paramref name="top"/>, at most
    /// <paramref name="perTitle"/> from one quest (so one long guide page doesn't fill the list). Ties go by name.
    /// </summary>
    public List<AskHit> Search(string question, int top = 5, int perTitle = 2)
    {
        var hits = new List<AskHit>();
        var terms = new List<string>();
        foreach (string w in AskTokenizer.Tokenize(question))
            if (!terms.Contains(w)) terms.Add(w);
        if (terms.Count == 0 || _docs.Count == 0 || top <= 0) return hits;

        var idf = new double[terms.Count];
        for (int t = 0; t < terms.Count; t++) idf[t] = Idf(terms[t]);

        var scored = new List<(int Doc, double Score)>();
        for (int i = 0; i < _docs.Count; i++)
        {
            Dictionary<string, double> tf = _tf[i];
            double score = 0;
            for (int t = 0; t < terms.Count; t++)
            {
                if (!tf.TryGetValue(terms[t], out double f)) continue;
                double norm = K1 * (1 - B + B * _len[i] / _avgLen);
                score += idf[t] * (f * (K1 + 1)) / (f + norm);
            }
            if (score > 0) scored.Add((i, score));
        }
        scored.Sort((a, b) =>
        {
            int c = b.Score.CompareTo(a.Score);
            if (c != 0) return c;
            c = string.Compare(_docs[a.Doc].Title, _docs[b.Doc].Title, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : a.Doc.CompareTo(b.Doc);
        });

        var perName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach ((int d, double s) in scored)
        {
            AskDoc doc = _docs[d];
            int n = perName.GetValueOrDefault(doc.Title);
            if (n >= perTitle) continue;
            perName[doc.Title] = n + 1;
            hits.Add(new AskHit(doc, s, Snippet(doc.Text, terms)));
            if (hits.Count >= top) break;
        }
        return hits;
    }

    public const int SnippetMax = 260;

    /// <summary>The sentence of a note with the most of the question's words (the first on a tie), cut to <see cref="SnippetMax"/>.</summary>
    internal static string Snippet(string text, IReadOnlyList<string> terms)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string best = "";
        int bestCount = -1;
        foreach (string part in Sentences(text))
        {
            var words = new HashSet<string>(AskTokenizer.Tokenize(part), StringComparer.Ordinal);
            int count = 0;
            foreach (string t in terms) if (words.Contains(t)) count++;
            if (count > bestCount) { best = part; bestCount = count; }
        }
        best = best.Trim();
        return best.Length <= SnippetMax ? best : best.Substring(0, SnippetMax - 3).TrimEnd() + "...";
    }

    private static IEnumerable<string> Sentences(string text)
    {
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            bool end = ch == '\n'
                || ((ch == '.' || ch == '!' || ch == '?' || ch == ';') && (i + 1 == text.Length || text[i + 1] == ' '))
                || (ch == '-' && i > 0 && text[i - 1] == ' ' && i + 1 < text.Length && text[i + 1] == ' ');
            if (!end) continue;
            string s = text.Substring(start, i - start + (ch == '-' || ch == '\n' ? 0 : 1)).Trim();
            if (s.Length > 0) yield return s;
            start = i + 1;
        }
        if (start < text.Length)
        {
            string s = text.Substring(start).Trim();
            if (s.Length > 0) yield return s;
        }
    }
}
