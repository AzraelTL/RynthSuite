using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The settings folder is named after the world name the engine reports. After an engine hot
// reload or a plugin reload in world the server doesn't announce the name again and the engine
// fell back to the launcher's profile name, spelled differently ("Infinite Leaftide" against the
// announced "InfiniteLeaftide"). RynthAi then opened an empty Infinite_Leaftide folder and the
// character's settings looked gone. Now a folder of another spelling of the same server (same
// compact key) that holds the character is used as it is; nothing is copied or renamed.
internal static class ServerFolderTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("server folder: the other spelling's folder holding the character is used, nothing copied", SiblingReused);
        r.Add("server folder: no folder holds the character, the spelling's own folder is used", NoSiblingNormalFolder);
        r.Add("server folder: two other spellings hold the character, the newest settings win", TwoSiblingsNewest);
        r.Add("server folder: the spelling's own folder with the character wins over a newer sibling", ExactFolderWins);
        r.Add("server folder: the compact key (letters and digits, lowercased)", CompactKey);
    }

    private sealed class Scratch : IDisposable
    {
        private readonly string? _buffs = BuffProfileStore.FolderOverride;
        public readonly string Root;

        public Scratch(string name)
        {
            Root = Path.Combine(Program.TempRoot, "server-folder", name);
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            Directory.CreateDirectory(Root);
            LegacyDashboardRenderer.ProfilesBase = Path.Combine(Root, "SettingsProfiles");
            LegacyDashboardRenderer.MonstersBase = Path.Combine(Root, "MonsterProfiles");
            BuffProfileStore.FolderOverride = Path.Combine(Root, "BuffProfiles");
        }

        /// <summary>A saved Default profile for the character under <paramref name="folder"/>, Ground Loot on (off by default).</summary>
        public string SaveProfile(string folder, string character, DateTime writtenUtc)
        {
            string path = Path.Combine(LegacyDashboardRenderer.ProfilesBase, folder, character, "Default.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var s = new LegacyUiSettings { EnableGroundLoot = true };
            File.WriteAllText(path, JsonSerializer.Serialize(s, RynthAiJsonContext.Default.LegacyUiSettings));
            File.SetLastWriteTimeUtc(path, writtenUtc);
            return path;
        }

        public bool Exists(string folder) => Directory.Exists(Path.Combine(LegacyDashboardRenderer.ProfilesBase, folder));

        public void Dispose() => BuffProfileStore.FolderOverride = _buffs;
    }

    /// <summary>A fresh dashboard logging <paramref name="character"/> in while the engine reports <paramref name="world"/>.</summary>
    private static string Login(string world, string character, out LegacyUiSettings s)
    {
        FakeHost.Reset();
        DataWriteGuard.Reset();
        FakeHost.WorldName = world;
        var dash = new LegacyDashboardRenderer(FakeHost.Create());
        FakeHost.WorldName = world;
        dash.LoadSettings(character);
        s = (LegacyUiSettings)typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.GetValue(dash)!;
        string folder = (string)typeof(LegacyDashboardRenderer).GetField("_serverFolder", Any)!.GetValue(dash)!;
        FakeHost.WorldName = "";
        return folder;
    }

    private static void SiblingReused()
    {
        using var t = new Scratch("sibling");
        string saved = t.SaveProfile("InfiniteLeaftide", "Tester", DateTime.UtcNow.AddHours(-1));
        string before = File.ReadAllText(saved);

        string folder = Login("Infinite Leaftide", "Tester", out var s);
        Check.Eq(folder, "InfiniteLeaftide", "the announced spelling's folder is used");
        Check.True(s.EnableGroundLoot, "the character's saved settings loaded (not a fresh default profile)");
        Check.False(t.Exists("Infinite_Leaftide"), "no Infinite_Leaftide folder was made (nothing copied)");
        Check.Eq(File.ReadAllText(saved), before, "the profile file is unchanged");
    }

    private static void NoSiblingNormalFolder()
    {
        using var t = new Scratch("none");
        t.SaveProfile("InfiniteLeaftide", "Tester", DateTime.UtcNow);

        string folder = Login("Infinite Leaftide", "Newcomer", out var s);
        Check.Eq(folder, "Infinite_Leaftide", "a character no folder holds gets the spelling's own folder");
        Check.False(s.EnableGroundLoot, "and starts from defaults");

        folder = Login("Conquest", "Tester", out _);
        Check.Eq(folder, "Conquest", "another server never borrows a folder");
    }

    private static void TwoSiblingsNewest()
    {
        using var t = new Scratch("two");
        t.SaveProfile("InfiniteLeaftide", "Tester", DateTime.UtcNow.AddDays(-3));
        t.SaveProfile("Infinite-Leaftide", "Tester", DateTime.UtcNow.AddDays(-1));
        Check.Eq(Login("Infinite Leaftide", "Tester", out _), "Infinite-Leaftide", "the folder with the newest settings file wins");

        using var t2 = new Scratch("two-reversed");
        t2.SaveProfile("InfiniteLeaftide", "Tester", DateTime.UtcNow.AddDays(-1));
        t2.SaveProfile("Infinite-Leaftide", "Tester", DateTime.UtcNow.AddDays(-3));
        Check.Eq(Login("Infinite Leaftide", "Tester", out _), "InfiniteLeaftide", "the other way round");
    }

    private static void ExactFolderWins()
    {
        using var t = new Scratch("exact");
        t.SaveProfile("Infinite_Leaftide", "Tester", DateTime.UtcNow.AddDays(-5));
        t.SaveProfile("InfiniteLeaftide", "Tester", DateTime.UtcNow);
        Check.Eq(Login("Infinite Leaftide", "Tester", out _), "Infinite_Leaftide", "the character's folder under this spelling is kept");
        Check.Eq(Login("InfiniteLeaftide", "Tester", out _), "InfiniteLeaftide", "and the announced spelling keeps its own");
    }

    private static void CompactKey()
    {
        Check.Eq(ServerNameKey.Compact("Infinite Leaftide"), "infiniteleaftide", "spaces go, lowercased");
        Check.Eq(ServerNameKey.Compact(" Infinite_Leaftide "), "infiniteleaftide", "underscores and padding go");
        Check.True(ServerNameKey.Same("InfiniteLeaftide", "infinite-leaftide"), "hyphen spelling is the same server");
        Check.False(ServerNameKey.Same("Aelrynth", "Conquest"), "two servers stay two");
        Check.Eq(ServerNameKey.Compact("--"), "--", "a name with no letters or digits keeps its text");
    }
}
