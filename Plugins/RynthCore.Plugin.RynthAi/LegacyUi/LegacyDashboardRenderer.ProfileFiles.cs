using System;
using System.Collections.Generic;
using System.IO;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.Shared;

namespace RynthCore.Plugin.RynthAi.LegacyUi;

/// <summary>The kinds of profile the Loaded files drawer lists (the numbers of <see cref="LegacyDashboardRenderer.SelectProfileAtIndex"/>).</summary>
internal enum ProfileKind { Nav = 0, Loot = 1, Meta = 2, Settings = 3, Buffs = 4, Layout = 5 }

/// <summary>What a profile button or its /ra verb does.</summary>
internal enum ProfileVerb { Save, SaveAs, New, Rename, Delete, Folder, Edit, ClearMonsters }

/// <summary>
/// The result of a profile button or verb: the chat line ("[RynthAi] ..."), whether it worked, and
/// for Save As onto another file, that it needs the player's yes first (nothing was written).
/// </summary>
internal readonly record struct ProfileResult(bool Ok, string Text, bool NeedsReplace = false)
{
    public static ProfileResult Done(string text) => new(true, "[RynthAi] " + text);
    public static ProfileResult Failed(string text) => new(false, "[RynthAi] " + text);
}

/// <summary>
/// What the profile row shows: the name in use, its file, unsaved changes, the folder; for the
/// settings profile, its Monsters rules other than Default (-1 for the other kinds).
/// </summary>
internal sealed record ProfileFileInfo(string Name, string Path, bool HasFile, bool Unsaved, string Folder, int MonsterRules = -1);

// The Loaded files drawer's profile buttons (2026-11-11): Save, Save As, New, Rename, Move to
// Deleted and Open folder for the settings profile, the nav, the meta and the loot profile, and
// the /ra verbs that do the same. The loads and saves are the ones the pickers and the commands
// already use (SaveRoute, LoadNavByName, LoadMetaByName, SaveAsProfile, the meta's Save As);
// ProfileFileOps does the renames and the moves into Deleted. Plugin tick, except ProfileInfo.
internal sealed partial class LegacyDashboardRenderer
{
    internal static readonly string[] NavExtensions = NewProfileFiles.NavExtensions;
    internal static readonly string[] MetaExtensions = NewProfileFiles.MetaExtensions;
    internal static readonly string[] LootExtensions = { ".utl", ".json" };
    internal static readonly string[] SettingsExtensions = { ".json" };

    /// <summary>The settings profile everyone has: it can't be renamed or moved to Deleted.</summary>
    internal const string DefaultProfileName = "Default";

    /// <summary>
    /// Files in the character's folder that aren't settings profiles (RefreshProfilesList skips
    /// them): a settings profile can't take one of these names.
    /// </summary>
    internal static bool IsReservedSettingsName(string name) =>
        name.Equals("settings", StringComparison.OrdinalIgnoreCase)
        || name.Equals("monsters", StringComparison.OrdinalIgnoreCase)
        || name.Equals("metamanager", StringComparison.OrdinalIgnoreCase);

    internal static string KindWord(ProfileKind k) => k switch
    {
        ProfileKind.Nav => "nav",
        ProfileKind.Loot => "loot profile",
        ProfileKind.Meta => "meta",
        ProfileKind.Settings => "settings profile",
        ProfileKind.Layout => "layout",
        _ => "buff profile",
    };

    internal static IReadOnlyList<string> ExtensionsOf(ProfileKind k) => k switch
    {
        ProfileKind.Nav => NavExtensions,
        ProfileKind.Loot => LootExtensions,
        ProfileKind.Meta => MetaExtensions,
        _ => SettingsExtensions,
    };

    /// <summary>The folder the kind's picker lists (settings: this character's folder; empty before login).</summary>
    internal string ProfileFolder(ProfileKind k) => k switch
    {
        ProfileKind.Nav => _navFolder,
        ProfileKind.Loot => _lootFolder,
        ProfileKind.Meta => _metaFolder,
        ProfileKind.Settings => _charFolder ?? string.Empty,
        ProfileKind.Layout => LayoutsFolder,
        _ => BuffProfileStore.Folder,
    };

    /// <summary>A route from a file (not a meta's embedded nav, not /ra navheading's, not none).</summary>
    private static bool IsNavFile(string? path) => !string.IsNullOrEmpty(path) && path[0] != '<';

    /// <summary>The file the kind uses now; empty when there is none.</summary>
    internal string ProfilePath(ProfileKind k) => k switch
    {
        ProfileKind.Nav => IsNavFile(_settings.CurrentNavPath) ? _settings.CurrentNavPath : string.Empty,
        ProfileKind.Loot => _settings.CurrentLootPath ?? string.Empty,
        ProfileKind.Meta => _settings.CurrentMetaPath ?? string.Empty,
        ProfileKind.Settings => _settingsFilePath ?? string.Empty,
        ProfileKind.Layout => _layoutName.Length > 0 ? Path.Combine(LayoutsFolder, _layoutName, "panel_state.txt") : string.Empty,
        _ => _settings.CurrentBuffProfilePath ?? string.Empty,
    };

    /// <summary>
    /// The row's header: the name in use and whether it has unsaved changes. Any thread (plain
    /// field reads, as ReadDashboardFiles). Settings profiles, navs with a file and metas with a file
    /// save every change on their own, so they are unsaved only when there is no file to save to
    /// (or the meta's last save failed). The Loot Editor's and the Spells window's edits are added by
    /// the plugin.
    /// </summary>
    internal ProfileFileInfo ProfileInfo(ProfileKind k)
    {
        string path = ProfilePath(k);
        bool hasFile = path.Length > 0;   // no disk look: the menu reads this every frame (a missing file is said by the button)
        string name = path.Length > 0 ? Path.GetFileNameWithoutExtension(path) : "None";
        bool unsaved = false;
        int monsterRules = -1;
        switch (k)
        {
            case ProfileKind.Settings:
                name = _settings.SelectedProfile ?? DefaultProfileName;
                // The count only (any thread: the list isn't walked); EnsureDefaultRule keeps one Default row.
                monsterRules = Math.Max(0, (_settings.MonsterRules?.Count ?? 1) - 1);
                break;
            case ProfileKind.Nav:
            {
                string nav = _settings.CurrentNavPath ?? string.Empty;
                int points = _settings.CurrentRoute?.Points.Count ?? 0;
                if (nav.StartsWith("<embedded:", StringComparison.Ordinal) && nav.EndsWith('>'))
                    name = nav[10..^1] + " (in the meta)";
                else if (nav.Length > 0 && nav[0] == '<')
                    name = nav.Trim('<', '>') + " route";
                else if (nav.Length == 0 && points > 0)
                    name = "Unsaved route";
                unsaved = nav.Length == 0 && points > 0;
                break;
            }
            case ProfileKind.Meta:
                if (path.Length == 0 && _settings.MetaRules.Count > 0) name = "Unsaved meta";
                unsaved = _settings.MetaUnsaved || (path.Length == 0 && _settings.MetaRules.Count > 0);
                break;
            case ProfileKind.Buffs:
                if (path.Length == 0) name = BuiltInBuffProfileLabel;
                break;
            case ProfileKind.Layout:
                name = _layoutName.Length > 0 ? _layoutName : "None";
                break;
        }
        return new ProfileFileInfo(name, path, hasFile, unsaved, ProfileFolder(k), monsterRules);
    }

    // ── Save ─────────────────────────────────────────────────────────────

    /// <summary>The Save button and /ra &lt;kind&gt; save: writes the profile in use to its file now.</summary>
    internal ProfileResult SaveProfileNow(ProfileKind k)
    {
        switch (k)
        {
            case ProfileKind.Settings:
            {
                if (string.IsNullOrEmpty(_settingsFilePath)) return ProfileResult.Failed("Not logged in: no settings profile to save.");
                string name = _settings.SelectedProfile ?? DefaultProfileName;
                return SaveSettingsNow(out string reason, callerShows: true)
                    ? ProfileResult.Done($"Saved settings profile '{name}' ({Path.GetFileName(_settingsFilePath)}). It also saves every change on its own.")
                    : ProfileResult.Failed($"Couldn't save settings profile '{name}': {reason}");
            }
            case ProfileKind.Nav:
            {
                string msg = SaveRoute(null);
                return new ProfileResult(!RynthAiPlugin.ResultFailed(msg), msg);
            }
            case ProfileKind.Meta:
            {
                if (string.IsNullOrEmpty(_settings.CurrentMetaPath))
                    return ProfileResult.Failed("This meta has no file yet: type a name and use Save As (or /ra meta saveas <name>).");
                bool ok = _metaSaver.SaveCurrent("Save button");
                if (ok) { RefreshMetaFiles(); SaveSettings(); }   // a .met is saved as the .af beside it
                return ok ? ProfileResult.Done(_metaSaver.LastText + ".") : ProfileResult.Failed("Meta " + _metaSaver.LastText);
            }
            case ProfileKind.Loot:
                return ProfileResult.Failed("Loot profiles are saved in the Loot Editor (its Save button).");
            default:
                return ProfileResult.Failed("Buff profiles are saved in the Spells window (its Save button).");
        }
    }

    // ── Save As ──────────────────────────────────────────────────────────

    /// <summary>
    /// The Save As button and /ra &lt;kind&gt; saveas &lt;name&gt;: the profile in use saved under a
    /// new name, which is then the one in use (a loot profile: a copy of its file). Onto another
    /// file only with <paramref name="replace"/> (the button's confirm); that file's old copy is
    /// kept in Deleted first. Without it the result asks (<see cref="ProfileResult.NeedsReplace"/>).
    /// </summary>
    internal ProfileResult SaveProfileAs(ProfileKind k, string? raw, bool replace)
    {
        if (k == ProfileKind.Buffs) return ProfileResult.Failed("Buff profiles: change the name in the Spells window and Save to make a copy.");
        string? why = ProfileFileOps.CleanName(raw, ExtensionsOf(k), out string name);
        if (why != null) return ProfileResult.Failed($"Can't use '{name}' as a {KindWord(k)} name: {why}.");
        if (k == ProfileKind.Settings && IsReservedSettingsName(name))
            return ProfileResult.Failed($"Can't use '{name}' as a settings profile name: RynthAi keeps its own {name}.json there.");

        string current = ProfilePath(k), target, folder = ProfileFolder(k);
        switch (k)
        {
            case ProfileKind.Settings:
                if (string.IsNullOrEmpty(_charFolder)) return ProfileResult.Failed("Not logged in: settings profiles are per character.");
                target = GetProfileFilePath(name);
                break;
            case ProfileKind.Nav:
                target = Path.Combine(folder, name + ".nav");
                break;
            case ProfileKind.Meta:
                target = Path.Combine(folder, name + ".af");   // new metas are .af (a .met is never written)
                break;
            default:   // Loot: a copy of the file in use
                if (current.Length == 0 || !File.Exists(current))
                    return ProfileResult.Failed("No loot profile in use to copy. New makes a blank one in the Loot Editor.");
                string ext = Path.GetExtension(current);
                target = Path.Combine(folder, name + (ext.Length > 0 ? ext : ".utl"));
                if (ProfileFileOps.SamePath(target, current))
                    return ProfileResult.Failed($"{Path.GetFileName(target)} is the loot profile in use already; pick another name.");
                break;
        }

        if (ProfileFileOps.WouldReplace(target, current))
        {
            if (!replace)
                return new ProfileResult(false,
                    $"[RynthAi] {Path.GetFileName(target)} already exists. Replace it? (its old copy is kept in {ProfileFileOps.DeletedFolderName})",
                    NeedsReplace: true);
            if (!ProfileFileOps.CopyToDeleted(target, RynthClock.Now, out _, out string keepError))
                return ProfileResult.Failed($"Not saved: couldn't keep a copy of {Path.GetFileName(target)} first ({keepError}).");
        }

        switch (k)
        {
            case ProfileKind.Settings:
            {
                // Says what the copy carries over: the Monsters rules come with it (2026-11-27,
                // R-20261127-124531-b5d3: a T11 profile made this way fought with the T10 rules).
                string from = _settings.SelectedProfile ?? DefaultProfileName;
                bool replacing = File.Exists(target) && !ProfileFileOps.SamePath(target, current);
                string r = SaveAsProfile(name);
                if (!r.StartsWith("Saved profile", StringComparison.Ordinal)) return ProfileResult.Failed(r);
                string copy = $"a copy of '{from}' ({MonsterRuleCount(NamedMonsterRules(_settings.MonsterRules))})";
                return ProfileResult.Done(replacing
                    ? $"Profile '{name}' replaced with {copy}."
                    : $"New profile '{name}': {copy}.");
            }
            case ProfileKind.Nav:
            {
                string msg = SaveRoute(name);
                return new ProfileResult(!RynthAiPlugin.ResultFailed(msg), msg);
            }
            case ProfileKind.Meta:
                return SaveMetaAs(target)
                    ? ProfileResult.Done($"Saved the meta as {Path.GetFileName(target)}; every change now saves to it.")
                    : ProfileResult.Failed("Meta " + _metaSaver.LastText);
            default:
            {
                string from = current;
                if (!DataWriteGuard.TrySave("the loot profile", target, () => File.Copy(from, target, overwrite: true), out string copyWhy, callerShows: true))
                    return ProfileResult.Failed($"Couldn't copy {Path.GetFileName(from)} to {Path.GetFileName(target)}: {copyWhy}");
                _settings.CurrentLootPath = target;
                RefreshLootFiles();
                SaveSettings();
                return ProfileResult.Done($"Copied {Path.GetFileName(from)} to {Path.GetFileName(target)}; RynthAi loots with {Path.GetFileName(target)} now.");
            }
        }
    }

    /// <summary>The meta's Save As (the Meta panel's save_file and the drawer's button): written to <paramref name="path"/>, which is then its file.</summary>
    private bool SaveMetaAs(string path)
    {
        if (!_metaSaver.SaveTo(path, "Save As", callerShows: true)) return false;
        _settings.CurrentMetaPath = path;
        RefreshMetaFiles();   // the picker lists (and selects) the new file
        SaveSettings();
        return true;
    }

    // ── New ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The New button and /ra nav|meta|settings new &lt;name&gt;: a blank nav (Circular, no points) or meta
    /// (one state "Default", no rules), loaded; a fresh settings profile (<see cref="NewFreshSettingsProfile"/>).
    /// Never over an existing one (that is picked in the list).
    /// Loot profiles: <see cref="NewLootProfilePath"/>, opened in the Loot Editor by the plugin.
    /// </summary>
    internal ProfileResult NewProfile(ProfileKind k, string? raw)
    {
        switch (k)
        {
            case ProfileKind.Nav:
            {
                string? why = ProfileFileOps.CleanName(raw, NavExtensions, out string name);
                if (why != null) return ProfileResult.Failed($"Can't use '{name}' as a nav name: {why}.");
                if (File.Exists(Path.Combine(_navFolder, name + ".nav")))
                    return ProfileResult.Failed($"Nav '{name}' already exists. Pick it in the NAV list to load it, or use another name.");
                string msg = LoadNavByName(name);
                return new ProfileResult(msg.Contains("Created new nav", StringComparison.Ordinal), msg);
            }
            case ProfileKind.Meta:
            {
                string msg = LoadMetaByName(raw ?? string.Empty, createOnly: true);
                return new ProfileResult(msg.Contains("Created new meta", StringComparison.Ordinal), msg);
            }
            case ProfileKind.Settings:
                return NewFreshSettingsProfile(raw);
            case ProfileKind.Buffs:
                return ProfileResult.Failed("New buff profiles are made in the Spells window (its New button).");
            default:
                return ProfileResult.Failed("New loot profiles are made in the Loot Editor.");
        }
    }

    /// <summary>
    /// LootProfiles\&lt;name&gt;.utl for a new loot profile: null when it can be made (nothing is
    /// written: the Loot Editor's Save creates it), else why not.
    /// </summary>
    internal string? NewLootProfilePath(string? raw, out string path)
    {
        path = string.Empty;
        string? why = ProfileFileOps.CleanName(raw, LootExtensions, out string name);
        if (why != null) return $"Can't use '{name}' as a loot profile name: {why}.";
        string utl = Path.Combine(_lootFolder, name + ".utl");
        if (File.Exists(utl) || File.Exists(Path.Combine(_lootFolder, name + ".json")))
            return $"Loot profile '{name}' already exists. Pick it in the LOOT list, or use another name.";
        path = utl;
        return null;
    }

    // ── A new settings profile: a copy, or fresh ─────────────────────────
    //
    // 2026-11-27 (R-20261127-124531-b5d3): a new settings profile was always a copy of the one in
    // use, and since 2026-11-18 the Monsters rules belong to the profile, so a T11 profile made from
    // the T10 one had every T10 monster rule in it. The PROFILE menu now asks what a new profile
    // starts from: a copy of the one in use (Save As, as before), or fresh (New): the Monsters list
    // down to its Default row, no weapons or consumables (they fill from the pack, as a character's
    // first profile does), every other setting as it is. The buffs aren't touched: the buff profile
    // is a shared file the settings only name, not a list the profile owns.

    /// <summary>The Monsters rules other than the catch-all Default row.</summary>
    internal static int NamedMonsterRules(List<MonsterRule>? rules)
    {
        int n = 0;
        if (rules != null)
            foreach (MonsterRule r in rules)
                if (!r.Name.Equals("Default", StringComparison.OrdinalIgnoreCase)) n++;
        return n;
    }

    private static string MonsterRuleCount(int n) => n == 1 ? "1 monster rule" : $"{n} monster rules";

    /// <summary>
    /// A new list holding only <paramref name="rules"/>' Default row, as it is (a new one, as
    /// <see cref="LegacyUiSettings.EnsureDefaultRule"/> makes it, when there is none). A new list,
    /// not the old one emptied, so combat or a panel reading the old one is never cut short.
    /// </summary>
    internal static List<MonsterRule> DefaultRuleOnly(List<MonsterRule>? rules)
    {
        MonsterRule? keep = null;
        if (rules != null)
            foreach (MonsterRule r in rules)
                if (r.Name.Equals("Default", StringComparison.OrdinalIgnoreCase)) { keep = r; break; }
        return new List<MonsterRule> { keep ?? new MonsterRule { Name = "Default", Priority = 1, DamageType = "Auto", WeaponId = 0 } };
    }

    /// <summary>
    /// What a fresh profile leaves out, on <paramref name="s"/> (nothing is saved): the Monsters
    /// rules but Default, the weapons and other items, the consumables, and the old per-profile buff
    /// list (BuffRules, which nothing reads any more). Weapons and consumables are filled from the
    /// pack afterwards (ProfileItemsChecked off, see TickPackSetup).
    /// </summary>
    internal static void ResetForFreshProfile(LegacyUiSettings s)
    {
        s.MonsterRules = DefaultRuleOnly(s.MonsterRules);
        s.ItemRules = new List<ItemRule>();
        s.ConsumableRules = new List<ConsumableRule>();
        s.BuffRules = new List<BuffRule>();
        s.ProfileItemsChecked = false;
    }

    /// <summary>
    /// The PROFILE menu's New (Start from: Fresh) and /ra settings new &lt;name&gt;: a new settings
    /// profile with the settings in use but none of their monsters or items (<see cref="ResetForFreshProfile"/>),
    /// which is then the one in use; its weapons fill from the pack once the inventory has loaded.
    /// The profile left keeps everything: its last changes are saved first. Never over an existing one.
    /// </summary>
    internal ProfileResult NewFreshSettingsProfile(string? raw)
    {
        string? why = ProfileFileOps.CleanName(raw, SettingsExtensions, out string name);
        if (why != null) return ProfileResult.Failed($"Can't use '{name}' as a settings profile name: {why}.");
        if (IsReservedSettingsName(name))
            return ProfileResult.Failed($"Can't use '{name}' as a settings profile name: RynthAi keeps its own {name}.json there.");
        if (string.IsNullOrEmpty(_charFolder) || string.IsNullOrEmpty(_settingsFilePath))
            return ProfileResult.Failed("Not logged in: settings profiles are per character.");
        if (File.Exists(GetProfileFilePath(name)))
            return ProfileResult.Failed($"Settings profile '{name}' already exists. Pick it under PROFILE, or use another name.");

        CheckAndSave();   // the profile left keeps its last changes (and nothing of the reset below)
        using var exchanging = ExchangingSettings();
        var monsters = _settings.MonsterRules;
        var items = _settings.ItemRules;
        var consumables = _settings.ConsumableRules;
        var buffs = _settings.BuffRules;
        bool itemsChecked = _settings.ProfileItemsChecked;
        ResetForFreshProfile(_settings);

        string r = SaveAsProfile(name);
        if (!r.StartsWith("Saved profile", StringComparison.Ordinal))
        {
            // Not written: the profile in use gets its lists back (autosave would save the reset into it).
            _settings.MonsterRules = monsters;
            _settings.ItemRules = items;
            _settings.ConsumableRules = consumables;
            _settings.BuffRules = buffs;
            _settings.ProfileItemsChecked = itemsChecked;
            return ProfileResult.Failed(r);
        }

        SaveMonstersFile();   // the Monsters file (and the Monster Editor) hold the new profile's Default row
        _packSetup = PackSetup.FillNew;
        _packSetupStart = 0;
        _packLastCount = -1;
        _packNextPoll = 0;
        return ProfileResult.Done($"New profile '{name}': fresh (no monsters or items; weapons fill from your pack).");
    }

    // ── The Monsters list's Clear list ───────────────────────────────────

    // ── First-run setup's profile ────────────────────────────────────────

    private string _charName = string.Empty;   // as the game gives it (LoadSettings)

    /// <summary>The first-run setup's profile: the character's full name, tidied as profile names are.</summary>
    internal string FirstRunProfileName
    {
        get
        {
            if (string.IsNullOrEmpty(_charFolder)) return string.Empty;
            ProfileFileOps.CleanName(_charName, SettingsExtensions, out string name);
            return name;
        }
    }

    /// <summary>This character has the first-run setup's profile (it was set up on another profile than the one in use).</summary>
    internal bool HasFirstRunProfile => FirstRunProfileName.Length > 0 && File.Exists(GetProfileFilePath(FirstRunProfileName));

    /// <summary>
    /// First-run setup's Done: the profile in use (its last changes saved first, then left as it is)
    /// is saved as <see cref="FirstRunProfileName"/> (replacing an older one) and put in use, as Save As
    /// does; <paramref name="apply"/> then changes it, and it is saved with its Monsters file.
    /// </summary>
    internal ProfileResult SaveFirstRunProfile(Action apply)
    {
        string? why = ProfileFileOps.CleanName(FirstRunProfileName, SettingsExtensions, out string name);
        if (string.IsNullOrEmpty(_settingsFilePath)) return ProfileResult.Failed("Not logged in: settings profiles are per character.");
        if (why != null || IsReservedSettingsName(name)) return ProfileResult.Failed($"Can't use '{name}' as a settings profile name.");
        CheckAndSave();
        string r = SaveAsProfile(name);
        if (!r.StartsWith("Saved profile", StringComparison.Ordinal)) return ProfileResult.Failed(r);
        apply();
        SaveMonstersFile();
        SaveSettings();
        return ProfileResult.Done(name);
    }

    /// <summary>
    /// The Monsters list's Clear list (the PROFILE menu's Clear list, after its yes, and the plugin
    /// export for the engine's Damage panel): every rule but the
    /// Default row removed from the profile in use, saved to the profile and the Monsters file
    /// (2026-11-27, R-20261127-124531-b5d3: a list copied into a new profile was cleared one rule at a time).
    /// </summary>
    internal ProfileResult ClearMonsterRules()
    {
        if (string.IsNullOrEmpty(_settingsFilePath)) return ProfileResult.Failed("Not logged in: no Monsters list to clear.");
        int removed = NamedMonsterRules(_settings.MonsterRules);
        _settings.MonsterRules = DefaultRuleOnly(_settings.MonsterRules);
        SaveSettings();
        SaveMonstersFile();
        string profile = _settings.SelectedProfile ?? DefaultProfileName;
        return ProfileResult.Done(removed == 0
            ? $"The Monsters list of profile '{profile}' has only its Default row; nothing to clear."
            : $"Cleared the Monsters list of profile '{profile}': removed {MonsterRuleCount(removed)}; the Default row stays.");
    }

    /// <summary><see cref="ClearMonsterRules"/>, said in chat (the plugin export the engine's button calls).</summary>
    public void ClearMonsterRulesAndSay()
    {
        ProfileResult r = ClearMonsterRules();
        _host.WriteToChat(r.Text, r.Ok ? 1 : 2);
    }

    // ── Rename ───────────────────────────────────────────────────────────

    /// <summary>The Rename button and /ra &lt;kind&gt; rename &lt;name&gt;: the file in use gets the new name and stays in use.</summary>
    internal ProfileResult RenameProfile(ProfileKind k, string? raw)
    {
        if (k == ProfileKind.Buffs) return ProfileResult.Failed("Buff profiles are renamed in the Spells window.");
        string current = ProfilePath(k);
        if (current.Length == 0 || !File.Exists(current))
            return ProfileResult.Failed($"No {KindWord(k)} file in use to rename.");
        if (k == ProfileKind.Settings && string.Equals(_settings.SelectedProfile, DefaultProfileName, StringComparison.OrdinalIgnoreCase))
            return ProfileResult.Failed("The Default settings profile keeps its name; Save As makes a copy under another name.");

        string? why = ProfileFileOps.CleanName(raw, ExtensionsOf(k), out string name);
        if (why != null) return ProfileResult.Failed($"Can't use '{name}' as a {KindWord(k)} name: {why}.");
        if (k == ProfileKind.Settings && (IsReservedSettingsName(name) || name.Equals(DefaultProfileName, StringComparison.OrdinalIgnoreCase)))
            return ProfileResult.Failed($"Can't rename a settings profile to '{name}': that name is taken by RynthAi.");

        string target = Path.Combine(Path.GetDirectoryName(current) ?? ProfileFolder(k), name + Path.GetExtension(current));
        string oldName = Path.GetFileName(current);
        using var exchanging = ExchangingSettings();   // an autosave now would bring the old name back
        if (!ProfileFileOps.Rename(current, target, out string error))
            return ProfileResult.Failed($"Couldn't rename {oldName} to {Path.GetFileName(target)}: {error}.");

        switch (k)
        {
            case ProfileKind.Settings:
                _settings.SelectedProfile = name;
                _settingsFilePath = target;
                WriteActiveProfile(name);
                RefreshProfilesList();
                break;
            case ProfileKind.Nav:
                _settings.CurrentNavPath = target;
                RefreshNavFiles();
                SaveSettings();
                break;
            case ProfileKind.Meta:
                _settings.CurrentMetaPath = target;
                RefreshMetaFiles();
                SaveSettings();
                break;
            default:
                _settings.CurrentLootPath = target;
                RefreshLootFiles();
                SaveSettings();
                break;
        }
        string note = k is ProfileKind.Nav or ProfileKind.Loot or ProfileKind.Meta
            ? " Metas that load it by its old name need the new one." : string.Empty;
        return ProfileResult.Done($"Renamed {oldName} to {Path.GetFileName(target)}; it is still the {KindWord(k)} in use.{note}");
    }

    // ── Move to Deleted ──────────────────────────────────────────────────

    /// <summary>
    /// The Delete button and /ra &lt;kind&gt; delete: the file in use is moved to the Deleted folder
    /// beside it (never deleted) and is no longer used: the nav, meta and loot profile become None,
    /// the settings switch to Default first.
    /// </summary>
    internal ProfileResult DeleteProfile(ProfileKind k)
    {
        if (k == ProfileKind.Buffs) return ProfileResult.Failed("Buff profiles are removed in the Spells window (its Delete button).");
        string current = ProfilePath(k);
        if (current.Length == 0 || !File.Exists(current))
            return ProfileResult.Failed($"No {KindWord(k)} file in use to move to {ProfileFileOps.DeletedFolderName}.");
        string file = Path.GetFileName(current);
        string folderName = Path.GetFileName(Path.GetDirectoryName(current) ?? string.Empty);

        string after;
        if (k == ProfileKind.Settings)
        {
            if (string.Equals(_settings.SelectedProfile, DefaultProfileName, StringComparison.OrdinalIgnoreCase))
                return ProfileResult.Failed("The Default settings profile can't be moved to Deleted; it is the one every character falls back to.");
            if (!SwitchProfile(DefaultProfileName, say: false))   // saves this profile's last changes first
                return ProfileResult.Failed("The Default settings profile is in use by another program, so nothing was moved; try again.");
            after = "the settings are the Default profile now";
        }
        else after = $"no {KindWord(k)} is in use now";

        if (!ProfileFileOps.MoveToDeleted(current, RynthClock.Now, out string moved, out string error))
            return ProfileResult.Failed($"Couldn't move {file} to {ProfileFileOps.DeletedFolderName}: {error}."
                + (k == ProfileKind.Settings ? " The settings are the Default profile now." : string.Empty));

        switch (k)
        {
            case ProfileKind.Settings:
                RefreshProfilesList();
                break;
            case ProfileKind.Nav:
                RefreshNavFiles();
                _selectedNavIdx = 0;   // "None": the route is cleared, as picking None does
                LoadSelectedNav();
                break;
            case ProfileKind.Meta:
                _metaUi.LoadMacroFile(string.Empty);   // as picking None
                RefreshMetaFiles();
                SaveSettings();
                break;
            default:
                _settings.CurrentLootPath = string.Empty;
                RefreshLootFiles();
                _settings.LootProfileIdx = 0;
                SaveSettings();
                break;
        }
        return ProfileResult.Done($"Moved {file} to {folderName}\\{ProfileFileOps.DeletedFolderName}\\{Path.GetFileName(moved)}; {after}. Move it back out of {ProfileFileOps.DeletedFolderName} to restore it.");
    }

    // ── Open folder ──────────────────────────────────────────────────────

    /// <summary>The Open folder button and /ra &lt;kind&gt; folder: Explorer on the kind's folder, the file in use selected.</summary>
    internal ProfileResult OpenProfileFolder(ProfileKind k)
    {
        string folder = ProfileFolder(k);
        if (string.IsNullOrEmpty(folder)) return ProfileResult.Failed("Not logged in: settings profiles are per character.");
        string current = ProfilePath(k);
        try
        {
            Directory.CreateDirectory(folder);
            string args = current.Length > 0 && File.Exists(current) ? $"/select,\"{current}\"" : $"\"{folder}\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
            return ProfileResult.Done($"Opened the {KindWord(k)} folder: {folder}");
        }
        catch (Exception ex)
        {
            return ProfileResult.Failed($"Couldn't open {folder}: {ex.Message}");
        }
    }
}
