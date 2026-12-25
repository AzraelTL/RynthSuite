using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// Item and player buff timers keyed to the character's Age (int property 125, seconds played), a
// 2026-12-17 #rynthsuite Discord ask: enchantments don't run down while a character is logged out, so
// timers saved as wall-clock ticks read as long expired after a logout and the banes, Impenetrability
// and the other item spells were cast again. The age clock, the line format, and the restore
// (immediate, deferred until the age reads, live reads and this session's casts winning, old lines).
internal static class BuffTimerAgeTests
{
    private const uint Player = 0x50000E01;
    private const uint AgeKey = 125;
    private const string Spell = "Impenetrability VI";
    private const string Bane = "Flame Bane VI";
    private const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Register(Runner r)
    {
        r.Add("buff timers by age: the clock adds the time since a read, takes a changed read as the new anchor, ignores 0", Clock);
        r.Add("buff timers by age: expiry age and wall-clock time convert both ways; the line format round-trips; old lines are not age lines", Arithmetic);
        r.Add("buff timers by age: a long logout does not expire an item timer (the age only advances in game)", LongLogout);
        r.Add("buff timers by age: time played between the save and the next login counts against the timer; an expired one stays gone", PlayedTimeCounts);
        r.Add("buff timers by age: age unreadable at load - the lines wait, survive a save, and restore once it reads", DeferredRestore);
        r.Add("buff timers by age: this session's casts and the live enchantment read win over restored lines", LiveWins);
        r.Add("buff timers by age: old-format lines load as before; no readable age saves the old format", OldFormat);
        r.Add("buff timers by age: a hot reload (carried over session) restores by the wall-clock ticks in the line", HotReload);
    }

    private static int Family(string name) => new SpellInfo(0, name).Family;

    private static BuffManager Make()
    {
        FakeHost.Reset();
        var host = FakeHost.Create(Player);
        var s = new LegacyUiSettings { EnableBuffing = true };
        var sm = new SpellManager(host, s);
        return new BuffManager(host, s, sm, new PlayerVitalsCache());
    }

    private static string Folder(string leaf)
    {
        string f = Path.Combine(Program.TempRoot, "bufftimerage", leaf);
        Directory.CreateDirectory(f);
        foreach (string x in Directory.GetFiles(f)) File.Delete(x);
        return f;
    }

    private static string[] Saved(string folder) => File.ReadAllLines(Path.Combine(folder, "bufftimers.txt"));

    private static void Clock()
    {
        var c = new CharacterAgeClock();
        var t0 = new DateTime(2026, 12, 18, 12, 0, 0);
        Check.False(c.TryNow(t0, out _), "nothing read yet");
        c.Observe(0, t0);
        Check.False(c.TryNow(t0, out _), "a 0 is not an age");
        c.Observe(90_000, t0);
        Check.True(c.TryNow(t0.AddSeconds(30), out double a), "read");
        Check.Eq((long)a, 90_030L, "age = read + time since");
        c.Observe(90_000, t0.AddSeconds(30));   // the same value again: anchor stays
        c.TryNow(t0.AddSeconds(60), out a);
        Check.Eq((long)a, 90_060L, "a repeat of the same value does not move the anchor");
        c.Observe(90_100, t0.AddSeconds(60));   // the server sent a new value
        c.TryNow(t0.AddSeconds(70), out a);
        Check.Eq((long)a, 90_110L, "a changed value is the new anchor");
    }

    private static void Arithmetic()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0);
        long expAge = BuffTimerAge.ToAge(50_000, now, now.AddMinutes(45));
        Check.Eq(expAge, 52_700L, "45 minutes ahead of age 50000");
        Check.Eq(BuffTimerAge.FromAge(50_000, now, expAge), now.AddMinutes(45), "and back");
        Check.Eq(BuffTimerAge.FromAge(50_600, now, expAge), now.AddMinutes(35), "10 minutes played later: 35 minutes left");
        Check.Eq((long)BuffTimerAge.RemainingSeconds(52_800, expAge), -100L, "past expiry is negative");

        string line = BuffTimerAge.Format(BuffTimerAge.ItemTag, 0, 77, now.AddMinutes(-5), now.AddMinutes(45), 6, Spell, 50_000, now);
        Check.True(BuffTimerAge.TryParse(line.Split('|'), out AgedTimerLine t), "item line parses: " + line);
        Check.Eq(t.Tag, BuffTimerAge.ItemTag, "tag"); Check.Eq(t.Family, 77, "family"); Check.Eq(t.Level, 6, "level");
        Check.Eq(t.Name, Spell, "name"); Check.Eq(t.ExpiresAge, 52_700L, "expiry age"); Check.Eq(t.CastAge, 49_700L, "cast age");
        Check.Eq(t.ExpiresTicks, now.AddMinutes(45).Ticks, "wall ticks kept for a hot reload");

        string shield = BuffTimerAge.Format(BuffTimerAge.ShieldTag, 0x80000123u, 5, now, now.AddMinutes(30), 6, Bane, 1000, now);
        Check.True(BuffTimerAge.TryParse(shield.Split('|'), out AgedTimerLine sh), "shield line parses");
        Check.Eq(sh.Id, 0x80000123u, "shield id");

        string ram = BuffTimerAge.Format(BuffTimerAge.RamTag, 0, 9, now, now.AddMinutes(20), 7, "Strength Self VII", 1000, now);
        Check.True(BuffTimerAge.TryParse(ram.Split('|'), out AgedTimerLine rm), "ram line parses");
        Check.Eq(rm.ExpiresAge, 2200L, "ram expiry age");

        Check.False(BuffTimerAge.TryParse(new[] { "item", "1", "2", "3", "6", "x" }, out _), "an old item line is not an age line");
        Check.False(BuffTimerAge.TryParse("ram|9|123|7|Strength Self VII".Split('|'), out _), "an old ram line is not an age line");
        Check.False(BuffTimerAge.TryParse("itemage|x|1|2|3|4|5|6|Name".Split('|'), out _), "a bad number is refused");
        Check.False(BuffTimerAge.TryParse("itemage|0|1|2".Split('|'), out _), "a short line is refused");
    }

    private static void PutItem(BuffManager b, string spell, DateTime cast, DateTime expires)
    {
        var dict = typeof(BuffManager).GetField("_itemSpellTimers", F)!.GetValue(b)!;
        var recType = typeof(BuffManager).GetNestedType("ItemSpellRecord", BindingFlags.NonPublic)!;
        object rec = Activator.CreateInstance(recType)!;
        recType.GetField("CastAt")!.SetValue(rec, cast);
        recType.GetField("ExpiresAt")!.SetValue(rec, expires);
        recType.GetField("SpellName")!.SetValue(rec, spell);
        recType.GetField("SpellLevel")!.SetValue(rec, 6);
        dict.GetType().GetMethod("set_Item")!.Invoke(dict, new[] { (object)Family(spell), rec });
    }

    private static DateTime? ItemExpiry(BuffManager b, string spell)
    {
        var dict = typeof(BuffManager).GetField("_itemSpellTimers", F)!.GetValue(b)!;
        object?[] args = { Family(spell), null };
        if (!(bool)dict.GetType().GetMethod("TryGetValue")!.Invoke(dict, args)!) return null;
        return (DateTime)args[1]!.GetType().GetField("ExpiresAt")!.GetValue(args[1])!;
    }

    private static DateTime? RamExpiry(BuffManager b, string spell)
    {
        var dict = typeof(BuffManager).GetField("_ramBuffTimers", F)!.GetValue(b)!;
        object?[] args = { Family(spell), null };
        if (!(bool)dict.GetType().GetMethod("TryGetValue")!.Invoke(dict, args)!) return null;
        return (DateTime)args[1]!.GetType().GetField("Expiration")!.GetValue(args[1])!;
    }

    private static string SaveSession(string leaf, int age, DateTime now, int minutesLeft)
    {
        string folder = Folder(leaf);
        RynthClock.TestNow = () => now;
        var b = Make();
        FakeHost.Ints[(Player, AgeKey)] = age;
        b.SetTimerPath(folder);
        PutItem(b, Spell, now.AddMinutes(-15), now.AddMinutes(minutesLeft));
        b.SaveBuffTimers();
        return folder;
    }

    private static void LongLogout()
    {
        var saved = new DateTime(2026, 12, 18, 12, 0, 0);
        try
        {
            string folder = SaveSession("longlogout", 80_000, saved, 45);
            string[] lines = Saved(folder);
            Check.True(lines.Any(l => l.StartsWith("itemage|", StringComparison.Ordinal)), "saved as an age line: " + string.Join(" / ", lines));

            // Ten hours later, same age (nothing played while logged out): 45 minutes left, not expired.
            DateTime later = saved.AddHours(10);
            RynthClock.TestNow = () => later;
            var b = Make();
            FakeHost.Ints[(Player, AgeKey)] = 80_000;
            b.SetTimerPath(folder);
            DateTime? exp = ItemExpiry(b, Spell);
            Check.True(exp.HasValue, "the item timer is restored after a 10 hour logout");
            Check.Eq((exp!.Value - later).TotalMinutes, 45.0, "with its 45 minutes");
        }
        finally { RynthClock.TestNow = null; }
    }

    private static void PlayedTimeCounts()
    {
        var saved = new DateTime(2026, 12, 18, 12, 0, 0);
        try
        {
            string folder = SaveSession("played", 80_000, saved, 45);
            DateTime later = saved.AddDays(1);
            RynthClock.TestNow = () => later;
            var b = Make();
            FakeHost.Ints[(Player, AgeKey)] = 80_000 + 600;   // 10 minutes played since the save
            b.SetTimerPath(folder);
            Check.Eq((ItemExpiry(b, Spell)!.Value - later).TotalMinutes, 35.0, "35 minutes left");

            var gone = Make();
            FakeHost.Ints[(Player, AgeKey)] = 80_000 + 46 * 60;
            gone.SetTimerPath(folder);
            Check.False(ItemExpiry(gone, Spell).HasValue, "played past its expiry: not restored");
        }
        finally { RynthClock.TestNow = null; }
    }

    private static void DeferredRestore()
    {
        var saved = new DateTime(2026, 12, 18, 12, 0, 0);
        try
        {
            string folder = SaveSession("deferred", 80_000, saved, 45);
            DateTime later = saved.AddHours(5);
            RynthClock.TestNow = () => later;
            var b = Make();                       // Age not readable yet
            b.SetTimerPath(folder);
            Check.False(ItemExpiry(b, Spell).HasValue, "nothing guessed");
            Check.Eq(b.PendingAgeTimerLines, 1, "the line waits");
            b.SaveBuffTimers();
            Check.True(Saved(folder).Any(l => l.StartsWith("itemage|", StringComparison.Ordinal)), "a save while waiting keeps the line");

            FakeHost.Ints[(Player, AgeKey)] = 80_300;
            b.ResolvePendingAgeTimers();
            Check.Eq(b.PendingAgeTimerLines, 0, "restored once the age reads");
            Check.Eq((ItemExpiry(b, Spell)!.Value - later).TotalMinutes, 40.0, "45 minutes less the 5 played");
        }
        finally { RynthClock.TestNow = null; }
    }

    private static void LiveWins()
    {
        var saved = new DateTime(2026, 12, 18, 12, 0, 0);
        try
        {
            string folder = Folder("livewins");
            RynthClock.TestNow = () => saved;
            var a = Make();
            FakeHost.Ints[(Player, AgeKey)] = 80_000;
            a.SetTimerPath(folder);
            PutItem(a, Spell, saved.AddMinutes(-15), saved.AddMinutes(45));
            a.SaveBuffTimers();
            var ramInfo = typeof(BuffManager).GetNestedType("RamTimerInfo", BindingFlags.NonPublic)!;
            object ram = Activator.CreateInstance(ramInfo)!;
            ramInfo.GetField("Expiration")!.SetValue(ram, saved.AddMinutes(20));
            ramInfo.GetField("SpellLevel")!.SetValue(ram, 7);
            ramInfo.GetField("SpellName")!.SetValue(ram, "Strength Self VII");
            var ramDict = typeof(BuffManager).GetField("_ramBuffTimers", F)!.GetValue(a)!;
            ramDict.GetType().GetMethod("set_Item")!.Invoke(ramDict, new[] { (object)Family("Strength Self VII"), ram });
            a.SaveBuffTimers();
            Check.True(Saved(folder).Any(l => l.StartsWith("ramage|", StringComparison.Ordinal)), "the player timer is an age line too");

            // Plain restore brings both back.
            var plain = Make();
            FakeHost.Ints[(Player, AgeKey)] = 80_000;
            plain.SetTimerPath(folder);
            Check.True(RamExpiry(plain, "Strength Self VII").HasValue, "player timer restored");
            Check.True(ItemExpiry(plain, Spell).HasValue, "item timer restored");

            // Age unreadable at load, so the lines wait; meanwhile a cast is made this session and the
            // live read has run. Neither is overwritten when the age comes.
            FakeHost.Ints.Remove((Player, AgeKey));
            var c = Make();
            c.MarkLiveBuffsReadyForTests();
            c.SetTimerPath(folder);
            Check.Eq(c.PendingAgeTimerLines, 2, "both lines wait");
            PutItem(c, Spell, saved, saved.AddMinutes(90));
            FakeHost.Ints[(Player, AgeKey)] = 80_000;
            c.ResolvePendingAgeTimers();
            Check.Eq((ItemExpiry(c, Spell)!.Value - saved).TotalMinutes, 90.0, "this session's cast kept");
            Check.False(RamExpiry(c, "Strength Self VII").HasValue, "no player timer over a live read");
        }
        finally { RynthClock.TestNow = null; }
    }

    private static void OldFormat()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0);
        try
        {
            RynthClock.TestNow = () => now;
            string folder = Folder("oldformat");
            File.WriteAllLines(Path.Combine(folder, "bufftimers.txt"), new[]
            {
                $"item|{Family(Spell)}|{now.AddMinutes(-10).Ticks}|{now.AddMinutes(50).Ticks}|6|{Spell}",
                $"ram|{Family("Strength Self VII")}|{now.AddMinutes(20).Ticks}|7|Strength Self VII",
                $"{Family(Bane)}|{now.AddMinutes(-1).Ticks}|6|{Bane}",
            });
            var b = Make();                       // no age readable: old lines load immediately anyway
            b.SetTimerPath(folder);
            Check.Eq((ItemExpiry(b, Spell)!.Value - now).TotalMinutes, 50.0, "old item line");
            Check.Eq((RamExpiry(b, "Strength Self VII")!.Value - now).TotalMinutes, 20.0, "old ram line");
            Check.False(RamExpiry(b, Bane).HasValue, "an old expired line stays expired");
            Check.Eq(b.PendingAgeTimerLines, 0, "nothing waits");
            b.SaveBuffTimers();
            Check.True(Saved(folder).Any(l => l.StartsWith("item|", StringComparison.Ordinal)), "no age: saved in the old format");
            Check.False(Saved(folder).Any(l => l.StartsWith("itemage|", StringComparison.Ordinal)), "no age line without an age");

            // With an age, the next save upgrades the lines.
            FakeHost.Ints[(Player, AgeKey)] = 5_000;
            b.SaveBuffTimers();
            Check.True(Saved(folder).Any(l => l.StartsWith("itemage|", StringComparison.Ordinal)), "readable age: saved as age lines");
        }
        finally { RynthClock.TestNow = null; }
    }

    private static void HotReload()
    {
        var saved = new DateTime(2026, 12, 18, 12, 0, 0);
        try
        {
            string folder = SaveSession("hotreload", 80_000, saved, 45);
            DateTime later = saved.AddMinutes(20);
            RynthClock.TestNow = () => later;
            var b = Make();
            b.CarriedOverSession = true;
            FakeHost.Ints.Remove((Player, AgeKey));
            b.SetTimerPath(folder);
            Check.Eq(b.PendingAgeTimerLines, 0, "nothing waits on the age");
            Check.Eq((ItemExpiry(b, Spell)!.Value - later).TotalMinutes, 25.0, "the wall-clock ticks: 25 minutes left");
        }
        finally { RynthClock.TestNow = null; }
    }
}
