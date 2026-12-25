using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.BuffBot;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The buff bot (BuffBot/BuffBotManager.cs, BuffBotSpells.cs): tell parsing, who may ask, the line's
// order and replies, other-cast spell selection on the real spell data, the pause while fighting,
// and never casting on someone who walked away. A fake game: nothing is cast or sent.
internal static class BuffBotTests
{
    public static void Register(Runner r)
    {
        r.Add("buff bot: tell parsing and the keyword", Tells);
        r.Add("buff bot: who may ask (anyone, allow-list, fellowship, allegiance)", Permissions);
        r.Add("buff bot: the line - order, places, refusals, one buff run after another", QueueOrder);
        r.Add("buff bot: other-cast spell versions from the spell data", OtherVersions);
        r.Add("buff bot: pauses while the macro fights, refuses asks in combat", PauseInCombat);
        r.Add("buff bot: never casts on someone who walked away", WalkedAway);
        r.Add("buff bot: settings save with the profile, off by default", Settings);
    }

    private sealed class FakeGame : IBuffBotGame
    {
        public long Now = 1_000_000;
        public readonly Dictionary<string, (uint Id, double Dist)> Players = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Fellows = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<uint> Allegiance = new();
        public string Fight = "";
        public List<int> Spells = new() { 1337, 1317 };
        public readonly List<(uint Target, int Spell)> Casts = new();
        public readonly List<(string To, string Msg)> Tells = new();
        public BuffBotCast NextResult = BuffBotCast.Sent;

        public long NowMs => Now;
        public uint FindPlayer(string name) => Players.TryGetValue(name, out var p) ? p.Id : 0;
        public double DistanceTo(uint id)
        {
            foreach (var v in Players.Values) if (v.Id == id) return v.Dist;
            return -1;
        }
        public bool IsFellow(string name) => Fellows.Contains(name);
        public bool IsAllegianceMember(uint id) => Allegiance.Contains(id);
        public string FightReason() => Fight;
        public IReadOnlyList<int> SpellsToCast() => Spells;
        public BuffBotCast Cast(uint targetId, int spellId, out string why)
        {
            why = NextResult == BuffBotCast.Sent ? "" : "fake";
            if (NextResult == BuffBotCast.Sent) Casts.Add((targetId, spellId));
            return NextResult;
        }
        public string SpellName(int spellId) => "spell " + spellId;
        public void Tell(string to, string message) => Tells.Add((to, message));
        public void Log(string line) { }

        public string LastTo(string name) => Tells.LastOrDefault(t => t.To == name).Msg ?? "";
    }

    private static (BuffBotManager Bot, FakeGame Game, BuffBotSettings S) Make()
    {
        var g = new FakeGame();
        var s = new BuffBotSettings { Enabled = true };
        g.Players["Alpha"] = (0x5000_0001, 5);
        g.Players["Bravo"] = (0x5000_0002, 10);
        g.Players["Charlie Fox"] = (0x5000_0003, 15);
        g.Players["Faraway"] = (0x5000_0009, 45);
        return (new BuffBotManager(g, () => s), g, s);
    }

    private static string Tell(string who, string msg) => $"{who} tells you, \"{msg}\"";

    private static void Tells()
    {
        Check.True(BuffBotManager.IsKeyword("buffs", "buffs"), "the keyword");
        Check.True(BuffBotManager.IsKeyword("  BUFFS ", "buffs"), "any case, spaces");
        Check.True(BuffBotManager.IsKeyword("!buffs", "buffs"), "a leading !");
        Check.True(BuffBotManager.IsKeyword("buffs please?", "buffs please"), "a custom keyword, trailing ?");
        Check.False(BuffBotManager.IsKeyword("buffs pls", "buffs"), "the whole tell, not a word in it");
        Check.False(BuffBotManager.IsKeyword("can I get buffs", "buffs"), "a sentence isn't the keyword");
        Check.False(BuffBotManager.IsKeyword("", "buffs"), "an empty tell");

        var (bot, g, s) = Make();
        bot.OnChat(Tell("Alpha", "buffs"), isTell: true);
        Check.Eq(bot.Line.Count, 1, "a plain tell of the keyword queues the sender");
        bot.OnChat("<Tell:IIDString:1342177282:Bravo>Bravo<\\Tell> tells you, \"Buffs\"", isTell: true);
        Check.True(bot.Line.Contains("Bravo"), "the client's name link is read for the sender");
        bot.OnChat(Tell("Charlie Fox", "buffs"), isTell: false);
        Check.False(bot.Line.Contains("Charlie Fox"), "only tells (not local chat) count");
        bot.OnChat("Charlie Fox says, \"buffs\"", isTell: true);
        Check.False(bot.Line.Contains("Charlie Fox"), "a say line isn't a tell");
        bot.OnChat("You tell Alpha, \"buffs\"", isTell: true);
        Check.Eq(bot.Line.Count, 2, "your own outgoing tell is not an ask");
        bot.OnChat(Tell("Charlie Fox", "Charlie Fox tells you, \"buffs\""), isTell: true);
        Check.False(bot.Line.Contains("Charlie Fox"), "a quoted tell inside the message doesn't count");

        s.Enabled = false;
        bot.OnChat(Tell("Charlie Fox", "buffs"), isTell: true);
        Check.False(bot.Line.Contains("Charlie Fox"), "off: nothing is answered");
        Check.False(g.Tells.Any(t => t.To == "Charlie Fox"), "off: no reply at all");
    }

    private static void Permissions()
    {
        var s = new BuffBotSettings();
        Func<string, bool> noFellow = _ => false;
        Check.Eq(BuffBotManager.NotAllowedReason(s, "Anyone", noFellow, () => false), "", "anyone may ask by default");
        s.AnyoneMayAsk = false;
        s.AllowFellowship = false;
        Check.True(BuffBotManager.NotAllowedReason(s, "Stranger", noFellow, () => false).Length > 0, "restricted: a stranger is refused");
        s.AllowList.Add("Friend Name");
        Check.Eq(BuffBotManager.NotAllowedReason(s, "friend name", noFellow, () => false), "", "the allow-list, any case");
        s.AllowFellowship = true;
        Check.Eq(BuffBotManager.NotAllowedReason(s, "Fellow", n => n == "Fellow", () => false), "", "a fellow when fellowship is ticked");
        Check.True(BuffBotManager.NotAllowedReason(s, "Monarchmate", noFellow, () => true).Length > 0, "allegiance needs its tick");
        s.AllowAllegiance = true;
        Check.Eq(BuffBotManager.NotAllowedReason(s, "Monarchmate", noFellow, () => true), "", "allegiance when ticked");

        var (bot, g, bs) = Make();
        bs.AnyoneMayAsk = false;
        bs.AllowFellowship = true;
        g.Fellows.Add("Bravo");
        bot.OnChat(Tell("Alpha", "buffs"), true);
        Check.Eq(bot.Line.Count, 0, "the bot refuses who may not ask");
        Check.True(g.LastTo("Alpha").StartsWith("Sorry") && g.LastTo("Alpha").Contains("not on my buff list"), "and says why");
        bot.OnChat(Tell("Bravo", "buffs"), true);
        Check.True(bot.Line.Contains("Bravo"), "a fellow is queued");
    }

    private static void QueueOrder()
    {
        var (bot, g, s) = Make();
        bot.OnChat(Tell("Alpha", "buffs"), true);
        Check.True(g.LastTo("Alpha").Contains("now"), "the first in an empty line hears it's now");
        bot.OnChat(Tell("Bravo", "buffs"), true);
        Check.True(g.LastTo("Bravo").Contains("number 2"), "the second hears number 2");
        bot.OnChat(Tell("Charlie Fox", "buffs"), true);
        Check.True(g.LastTo("Charlie Fox").Contains("number 3"), "the third hears number 3");
        g.Now += 1;
        bot.OnChat(Tell("Bravo", "buffs"), true);
        Check.Eq(g.Tells.Count(t => t.To == "Bravo"), 1, "a repeat ask within a few seconds gets no second reply");
        g.Now += BuffBotManager.RepeatTellMs + 1;
        bot.OnChat(Tell("Bravo", "buffs"), true);
        Check.True(g.LastTo("Bravo").Contains("already in line: number 2"), "a later repeat hears their place, not a second spot");
        Check.Eq(bot.Line.Count, 3, "three in line");

        bot.OnChat(Tell("Faraway", "buffs"), true);
        Check.True(g.LastTo("Faraway").Contains("out of range"), "out of range is refused with the distance");
        bot.OnChat(Tell("Nobody", "buffs"), true);
        Check.True(g.LastTo("Nobody").Contains("can't see you"), "someone not in view is refused");
        s.MaxQueue = 3;
        g.Players["Delta"] = (0x5000_0004, 3);
        bot.OnChat(Tell("Delta", "buffs"), true);
        Check.True(g.LastTo("Delta").Contains("line is full"), "a full line refuses");

        // Alpha first: both spells, on Alpha's id, then done.
        Check.True(bot.Tick(), "a job holds the bot");
        Check.True(bot.Tick(), "second spell");
        Check.Eq(g.Casts.Count, 2, "two casts");
        Check.True(g.Casts.All(c => c.Target == 0x5000_0001), "both on Alpha");
        Check.Eq(g.Casts[0].Spell, 1337, "in list order");
        Check.False(bot.Tick(), "the job ends");
        Check.True(g.LastTo("Alpha").StartsWith("Done: 2"), "Alpha hears done");
        // Bravo next (Charlie Fox moves up and is told).
        Check.True(bot.Tick(), "Bravo starts");
        Check.True(g.Tells.Any(t => t.To == "Charlie Fox" && t.Msg.Contains("now number 2")), "the line moving up is told");
        Check.Eq(g.Casts[2].Target, 0x5000_0002u, "Bravo second");
        // A cast that waits stays on the spell; a failed one is skipped and counted.
        g.NextResult = BuffBotCast.Wait;
        bot.Tick();
        Check.Eq(g.Casts.Count, 3, "a wait casts nothing");
        g.NextResult = BuffBotCast.Failed;
        bot.Tick();
        bot.Tick();
        Check.True(g.LastTo("Bravo").Contains("1 didn't go"), "a failed spell is skipped and reported");
        g.NextResult = BuffBotCast.Sent;
        bot.Tick(); bot.Tick(); bot.Tick();
        Check.True(g.Casts.Skip(3).All(c => c.Target == 0x5000_0003), "Charlie Fox last");
        Check.True(g.LastTo("Charlie Fox").StartsWith("Done"), "Charlie Fox done");
        Check.Eq(bot.Line.Count, 0, "the line is empty");
        Check.False(bot.Tick(), "nothing holds the bot when idle");

        // Turning it off tells the people waiting.
        bot.OnChat(Tell("Alpha", "buffs"), true);
        s.Enabled = false;
        bot.Tick();
        Check.True(g.LastTo("Alpha").Contains("turned off"), "off tells who was waiting");
        Check.Eq(bot.Line.Count, 0, "and empties the line");
    }

    private static void OtherVersions()
    {
        void Is(string self, string other)
        {
            int s = SpellDatabase.GetIdByName(self);
            Check.True(s != 0, $"{self} is in the data");
            int o = BuffBotSpells.OtherVersionOf(s);
            Check.Eq(SpellDatabase.GetSpellNameOrId(o), other, $"{self} -> {other}");
        }
        Is("Strength Self VI", "Strength Other VI");
        Is("Invulnerability Self VI", "Invulnerability Other VI");
        Is("Heavy Weapon Mastery Self VI", "Heavy Weapon Mastery Other VI");
        Is("Regeneration Self VI", "Regeneration Other VI");
        Is("Incantation of Strength Self", "Incantation of Strength Other");
        Is("Might of the Lugians", "Might of the 5 Mules");      // level 7 lore names: same family, power, components
        Is("Aura of Defense", "Web of Defense");
        Is("Strength Other VI", "Strength Other VI");            // already an other-cast spell: kept

        Check.Eq(BuffBotSpells.OtherVersionOf(SpellDatabase.GetIdByName("Impenetrability VI")), 0, "item spells have none");
        Check.Eq(BuffBotSpells.OtherVersionOf(0), 0, "no spell, none");

        // Two ids named "Incantation of Armor Other": the one the character can use is picked.
        int armorSelf = SpellDatabase.GetIdByName("Incantation of Armor Self");
        Check.Eq(BuffBotSpells.OtherVersionOf(armorSelf, id => id == 4290), 4290, "the usable one of two same-named");
        Check.Eq(BuffBotSpells.OtherVersionOf(armorSelf, id => id == 3976), 3976, "either");
        Check.Eq(BuffBotSpells.OtherVersionOf(armorSelf, _ => false), 0, "none usable: none");

        var ids = BuffBotSpells.OtherVersions(new[]
        {
            SpellDatabase.GetIdByName("Strength Self VI"), SpellDatabase.GetIdByName("Impenetrability VI"),
            SpellDatabase.GetIdByName("Strength Self VI"),
        }, null, out var missing);
        Check.Eq(ids.Count, 1, "repeats give one");
        Check.True(missing.Count == 1 && missing[0] == "Impenetrability VI", "what has no version is named");
    }

    private static void PauseInCombat()
    {
        var (bot, g, _) = Make();
        bot.OnChat(Tell("Alpha", "buffs"), true);
        bot.OnChat(Tell("Bravo", "buffs"), true);
        bot.Tick();
        Check.Eq(g.Casts.Count, 1, "one cast before the fight");

        g.Fight = "the macro is fighting";
        Check.False(bot.Tick(), "paused: holds nothing, so combat runs");
        Check.False(bot.Tick(), "still paused");
        Check.Eq(g.Casts.Count, 1, "no cast while fighting");
        Check.True(bot.Status.StartsWith("paused"), "the status says paused");
        Check.Eq(bot.Line.Count, 2, "the line waits");
        g.Players["Charlie Fox"] = (0x5000_0003, 2);
        bot.OnChat(Tell("Charlie Fox", "buffs"), true);
        Check.True(g.LastTo("Charlie Fox").Contains("busy in combat"), "an ask in a fight is refused as busy in combat");
        Check.Eq(bot.Line.Count, 2, "and not queued");

        g.Fight = "";
        Check.True(bot.Tick(), "after the fight it carries on");
        Check.Eq(g.Casts.Count, 2, "with Alpha's second spell");
        Check.Eq(g.Casts[1].Target, 0x5000_0001u, "on Alpha");
    }

    private static void WalkedAway()
    {
        var (bot, g, _) = Make();
        bot.OnChat(Tell("Alpha", "buffs"), true);
        bot.OnChat(Tell("Bravo", "buffs"), true);
        bot.Tick();
        g.Players["Alpha"] = (0x5000_0001, 40);   // walked off mid-job
        bot.Tick();
        Check.Eq(g.Casts.Count(c => c.Target == 0x5000_0001), 1, "no cast after Alpha walked away");
        Check.True(g.LastTo("Alpha").StartsWith("Stopped") && g.LastTo("Alpha").Contains("out of range"), "Alpha is told");
        g.Players.Remove("Bravo");                 // gone before their turn
        bot.Tick();
        Check.False(g.Casts.Any(c => c.Target == 0x5000_0002), "never on someone gone before their turn");
        Check.True(g.LastTo("Bravo").Contains("Skipped your turn"), "Bravo is told");
        Check.Eq(bot.Line.Count, 0, "both dropped");
    }

    private static void Settings()
    {
        var fresh = new LegacyUiSettings();
        Check.True(fresh.BuffBot != null && !fresh.BuffBot.Enabled, "a new profile: off");
        Check.Eq(fresh.BuffBot!.KeywordOrDefault, "buffs", "keyword buffs");
        Check.True(fresh.BuffBot.AnyoneMayAsk && fresh.BuffBot.Buffs.Count == 0, "anyone, the self-buff list");

        var s = new LegacyUiSettings();
        s.BuffBot.Enabled = true;
        s.BuffBot.Keyword = "bb";
        s.BuffBot.AnyoneMayAsk = false;
        s.BuffBot.AllowList.Add("Friend");
        s.BuffBot.Buffs.Add("Strength Self");
        s.BuffBot.RangeMeters = 12;
        string text = JsonSerializer.Serialize(s, RynthAiJsonContext.Default.LegacyUiSettings);
        LegacyUiSettings back = JsonSerializer.Deserialize(text, RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.True(back.BuffBot.Enabled && back.BuffBot.Keyword == "bb" && !back.BuffBot.AnyoneMayAsk, "on, keyword, restriction save");
        Check.True(back.BuffBot.AllowList.SequenceEqual(new[] { "Friend" }) && back.BuffBot.Buffs.SequenceEqual(new[] { "Strength Self" }), "lists save");
        Check.Near(back.BuffBot.Range, 12, 0.01, "range saves");

        var copy = typeof(LegacyDashboardRenderer).GetMethod("CopySettings", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dst = new LegacyUiSettings();
        copy.Invoke(null, new object[] { back, dst });
        Check.True(dst.BuffBot.Enabled && dst.BuffBot.Keyword == "bb", "a reload copies it");

        Check.Eq(new BuffBotSettings { RangeMeters = 1000 }.Range, BuffBotSettings.MaxRangeMeters, "range clamps");
        Check.Eq(new BuffBotSettings { Keyword = "  " }.KeywordOrDefault, "buffs", "a blank keyword is buffs");
    }
}
