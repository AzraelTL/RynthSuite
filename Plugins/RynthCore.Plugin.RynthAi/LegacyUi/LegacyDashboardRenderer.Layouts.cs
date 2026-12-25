using System;
using System.Collections.Generic;
using System.IO;

namespace RynthCore.Plugin.RynthAi.LegacyUi;

// Named window layouts in the Loaded files drawer (2026-12-01, report R-20261127-150927-7938: "save your
// screen layout and load it on others via chat commands"; named layouts belong in the files drawer, easy
// to reach and change). The engine keeps them
// (/rc layout save|load|list|delete <name>, %LOCALAPPDATA%\RynthCore\layouts\_saved\<name>); this is the
// LAYOUT row: its list is that folder, picking one loads it on this character, and the row's "..." saves,
// saves as, renames, moves to Deleted and opens the folder. Which one this character last loaded or saved
// is kept beside its settings profiles (layout.txt), for the row to show.
internal sealed partial class LegacyDashboardRenderer
{
    /// <summary>Where the engine keeps named layouts (PanelLayoutPolicy.NamedFolder).</summary>
    internal static string LayoutsFolder => LayoutsFolderForTests ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RynthCore", "layouts", "_saved");

    /// <summary>Tests: their own folder, never the PC's real layouts.</summary>
    internal static string? LayoutsFolderForTests;

    private const string LayoutNameFile = "layout.txt";
    private readonly List<string> _layoutFiles = new();
    private string _layoutName = string.Empty;
    private DateTime _layoutFolderStamp;

    /// <summary>The named layout this character last loaded or saved ("" none).</summary>
    internal string LayoutName => _layoutName;

    /// <summary>Why <paramref name="name"/> can't name a layout, or null (the engine's own rule: PanelLayoutPolicy.LayoutNameProblem).</summary>
    internal static string? LayoutNameProblem(string? name)
    {
        string n = (name ?? string.Empty).Trim();
        if (n.Length == 0) return "Type a name for the layout first.";
        if (n.Length > 40) return "A layout name is at most 40 characters.";
        if (n.StartsWith('_')) return "A layout name can't start with _.";
        foreach (char ch in n)
            if (!(char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_' or '(' or ')' or '.' or '\''))
                return $"'{ch}' can't be in a layout name (letters, digits, spaces and - _ ( ) . ' can).";
        if (n.EndsWith('.')) return "A layout name can't end with a dot.";
        return null;
    }

    /// <summary>The named layouts in the folder (those with a panel_state.txt), sorted. Plugin tick.</summary>
    internal void RefreshLayoutFiles()
    {
        var names = new List<string>();
        try
        {
            if (Directory.Exists(LayoutsFolder))
                foreach (string dir in Directory.GetDirectories(LayoutsFolder))
                {
                    string n = Path.GetFileName(dir);
                    if (!n.StartsWith('_') && File.Exists(Path.Combine(dir, "panel_state.txt"))) names.Add(n);
                }
        }
        catch { }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        lock (_profileListsLock) { _layoutFiles.Clear(); _layoutFiles.AddRange(names); }
    }

    /// <summary>The layout this character last loaded or saved, from its folder (at login).</summary>
    private void ReadLayoutName()
    {
        _layoutName = string.Empty;
        try
        {
            string path = string.IsNullOrEmpty(_charFolder) ? string.Empty : Path.Combine(_charFolder, LayoutNameFile);
            if (path.Length > 0 && File.Exists(path)) _layoutName = File.ReadAllText(path).Trim();
        }
        catch { }
        RefreshLayoutFiles();
    }

    private void SetLayoutName(string name)
    {
        _layoutName = name.Trim();
        try
        {
            if (!string.IsNullOrEmpty(_charFolder))
            {
                Directory.CreateDirectory(_charFolder);
                File.WriteAllText(Path.Combine(_charFolder, LayoutNameFile), _layoutName);
            }
        }
        catch { }
    }

    /// <summary>The folder changed (a layout saved, renamed or deleted, here or by another client): list it again. Plugin tick.</summary>
    private void TickLayoutFolder()
    {
        if (FolderChanged(LayoutsFolder, ref _layoutFolderStamp)) RefreshLayoutFiles();
    }

    /// <summary>An engine command (/rc layout ...), as typed in chat. False when the engine can't take it.</summary>
    private bool LayoutCommand(string args)
    {
        try { return _host.HasInvokeChatParser && _host.InvokeChatParser("/rc layout " + args); }
        catch { return false; }
    }

    private bool LayoutExists(string name) => File.Exists(Path.Combine(LayoutsFolder, name.Trim(), "panel_state.txt"));

    /// <summary>Picked in the LAYOUT row: this character's windows become that layout. Plugin tick.</summary>
    internal ProfileResult LoadLayout(string name)
    {
        if (!LayoutExists(name)) { RefreshLayoutFiles(); return ProfileResult.Failed($"There's no saved layout '{name}' any more."); }
        if (!LayoutCommand("load " + name)) return ProfileResult.Failed("This RynthCore can't load layouts: update the core.");
        SetLayoutName(name);
        return ProfileResult.Done($"Loading the layout '{name}': your windows move to it in a moment.");
    }

    /// <summary>The LAYOUT row's "..." buttons. Plugin tick (RynthAiPlugin.RunProfileAction).</summary>
    internal ProfileResult LayoutAction(ProfileVerb verb, string? raw, bool replace)
    {
        string name = (raw ?? string.Empty).Trim();
        switch (verb)
        {
            case ProfileVerb.Save:
                if (_layoutName.Length == 0) return ProfileResult.Failed("No layout in use yet: type a name and use Save As.");
                return SaveLayout(_layoutName);
            case ProfileVerb.SaveAs:
            case ProfileVerb.New:
            {
                if (LayoutNameProblem(name) is string bad) return ProfileResult.Failed(bad);
                if (LayoutExists(name) && !replace && !name.Equals(_layoutName, StringComparison.OrdinalIgnoreCase))
                    return new ProfileResult(false, $"[RynthAi] There's a layout '{name}' already.", NeedsReplace: true);
                return SaveLayout(name);
            }
            case ProfileVerb.Rename:
            {
                if (_layoutName.Length == 0 || !LayoutExists(_layoutName)) return ProfileResult.Failed("No saved layout in use to rename.");
                if (LayoutNameProblem(name) is string bad) return ProfileResult.Failed(bad);
                if (LayoutExists(name)) return ProfileResult.Failed($"There's a layout '{name}' already.");
                try
                {
                    Directory.Move(Path.Combine(LayoutsFolder, _layoutName), Path.Combine(LayoutsFolder, name));
                }
                catch (Exception ex) { return ProfileResult.Failed($"Couldn't rename the layout: {ex.Message}"); }
                string was = _layoutName;
                SetLayoutName(name);
                RefreshLayoutFiles();
                return ProfileResult.Done($"Renamed the layout '{was}' to '{name}'.");
            }
            case ProfileVerb.Delete:
            {
                if (_layoutName.Length == 0 || !LayoutExists(_layoutName)) return ProfileResult.Failed("No saved layout in use to delete.");
                string was = _layoutName;
                if (!LayoutCommand("delete " + was)) return ProfileResult.Failed("This RynthCore can't delete layouts: update the core.");
                SetLayoutName(string.Empty);
                return ProfileResult.Done($"Moved the layout '{was}' to {Path.Combine(LayoutsFolder, "_deleted")} (nothing is erased).");
            }
            case ProfileVerb.Folder:
                return OpenProfileFolder(ProfileKind.Layout);
            default:
                return ProfileResult.Failed("Layouts have Save, Save As, Rename, Delete and Open folder.");
        }
    }

    private ProfileResult SaveLayout(string name)
    {
        if (!LayoutCommand("save " + name)) return ProfileResult.Failed("This RynthCore can't save layouts: update the core.");
        SetLayoutName(name);
        return ProfileResult.Done($"Saved your windows as the layout '{name}'. Any character on this PC can load it from the LAYOUT row, or with /rc layout load {name}.");
    }
}
