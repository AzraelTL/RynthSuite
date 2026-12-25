// What the Ask tab searches: only RynthOracle's own data. The quest list (the bundled list and the active server
// plugin's quest pack, merged in QuestCatalog) and the quest guide in use (the server plugin's guide and, when the
// player turned its feed on, the AC Community Wiki copy RynthOracle already keeps), each guide quest cut into its
// summary, walkthrough and rewards so an answer can say which part it came from. Nothing is fetched here.
using System;
using System.Collections.Generic;
using System.Text;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthOracle.Data;

internal static class AskCorpus
{
    public const string SectionQuestList = "Quest list";
    public const string SectionSummary = "Summary", SectionWalkthrough = "Walkthrough", SectionRewards = "Rewards";
    public const string SectionContract = "Contract";

    /// <summary>The notes of the quest list and the guide (either may be null or empty).</summary>
    public static List<AskDoc> Build(QuestCatalog? catalog, GuideSet? guide)
    {
        var docs = new List<AskDoc>();
        if (catalog != null) AddCatalog(docs, catalog);
        if (guide != null) AddGuide(docs, guide);
        return docs;
    }

    /// <summary>The quest list: one note per quest name (and server tag), its rows' texts together; it opens the first flag.</summary>
    private static void AddCatalog(List<AskDoc> docs, QuestCatalog catalog)
    {
        var byName = new Dictionary<string, (AskDoc Doc, HashSet<string> Seen, StringBuilder Text)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (Quest q in catalog.Quests)
        {
            if (q.IsNew || q.Name.Length == 0) continue;
            string key = q.Server + "|" + q.Name;
            if (!byName.TryGetValue(key, out var e))
            {
                string section = q.Server.Length > 0 ? SectionQuestList + " (" + q.Server + ")" : SectionQuestList;
                e = (new AskDoc { Kind = AskKind.QuestList, Title = q.Name, Section = section, NavKey = q.Flag },
                     new HashSet<string>(StringComparer.OrdinalIgnoreCase), new StringBuilder());
                byName[key] = e;
                order.Add(key);
            }
            string d = q.Details().Trim();
            if (d.Length > 0 && e.Seen.Add(d)) Append(e.Text, d);
        }
        foreach (string key in order)
        {
            var e = byName[key];
            e.Doc.Text = e.Text.ToString();
            docs.Add(e.Doc);
        }
    }

    private static void AddGuide(List<AskDoc> docs, GuideSet guide)
    {
        foreach (GuideQuest q in guide.Quests)
        {
            string from = guide.FromServer(q) ? "Server guide" : "Guide";
            string nav = "w:" + q.Title;

            var sum = new StringBuilder();
            Append(sum, q.Overview);
            Labeled(sum, "Level", q.Level);
            Labeled(sum, "Recommended level", q.RecommendedLevel);
            Labeled(sum, "Type", q.Type);
            Labeled(sum, "Starts with", q.StartsWith);
            Labeled(sum, "Starts at", q.StartsAt);
            Labeled(sum, "Repeat", q.Repeat);
            Labeled(sum, "Time to complete", q.TimeToComplete);
            Labeled(sum, "Society rank", guide.SocietyRankOf(q));
            Labeled(sum, "Kill task", q.KillTask);
            if (q.Categories.Count > 0) Labeled(sum, "Categories", string.Join(", ", q.Categories));
            Add(docs, AskKind.Guide, q.Title, from + ": " + SectionSummary, sum, nav);

            var walk = new StringBuilder();
            foreach (GuideStep s in q.Steps)
            {
                Append(walk, s.Text);
                foreach (string n in s.Notes) Append(walk, n);
                if (s.Coords.Count > 0) Labeled(walk, "At", string.Join(", ", s.Coords));
                if (s.Items.Count > 0) Labeled(walk, "Items", string.Join(", ", s.Items));
                if (s.Stamps.Count > 0) Labeled(walk, "Stamps", string.Join(", ", s.Stamps));
            }
            Add(docs, AskKind.Guide, q.Title, from + ": " + SectionWalkthrough, walk, nav);

            var rew = new StringBuilder();
            if (q.Rewards.Count > 0) Labeled(rew, "Rewards", string.Join(", ", q.Rewards));
            if (q.Loot.Count > 0) Labeled(rew, "Loot", string.Join(", ", q.Loot));
            Add(docs, AskKind.Guide, q.Title, from + ": " + SectionRewards, rew, nav);
        }
        foreach (GuideContract c in guide.Contracts)
        {
            var t = new StringBuilder();
            Append(t, c.Description);
            Labeled(t, "Level", c.Level);
            Labeled(t, "Comes from", c.Where);
            if (c.Quests.Count > 0) Labeled(t, "For", string.Join(", ", c.Quests));
            Add(docs, AskKind.Contract, c.Name.Length > 0 ? c.Name : c.Title, "Guide: " + SectionContract, t, "c:" + c.Title);
        }
    }

    private static void Add(List<AskDoc> docs, AskKind kind, string title, string section, StringBuilder text, string nav)
    {
        if (text.Length == 0) return;
        docs.Add(new AskDoc { Kind = kind, Title = title, Section = section, Text = text.ToString(), NavKey = nav });
    }

    private static void Labeled(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) Append(sb, label + ": " + value.Trim() + ".");
    }

    /// <summary>A sentence on its own line (the snippet picker breaks on lines).</summary>
    private static void Append(StringBuilder sb, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(text.Trim());
    }
}
