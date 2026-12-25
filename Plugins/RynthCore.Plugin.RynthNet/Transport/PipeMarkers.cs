// ============================================================================
//  RynthNet - Transport/PipeMarkers.cs
//  Finding the other nodes where \\.\pipe\ can't be listed (Wine: "Bad device
//  type", 2026-12-15, every scan, so RynthNet never found anyone).
//
//  Each node also leaves an empty file named after its pipe in
//  %LOCALAPPDATA%\RynthCore\RynthNet\pipes and deletes it when it stops.
//  Discovery reads that folder only when the pipe listing fails. A marker
//  whose process is gone is deleted when it is read. A marker is only a name:
//  the dialer checks the pipe it opens as before (same user, the pid in the
//  name), so a planted file gets nothing.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace RynthCore.Plugin.RynthNet.Transport;

internal static class PipeMarkers
{
    /// <summary>Tests: another folder for the markers.</summary>
    internal static string? FolderOverride;

    /// <summary>Tests: whether a process is running (default: Process.GetProcessById).</summary>
    internal static Func<int, bool>? IsAliveOverride;

    public static string Folder => FolderOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RynthCore", "RynthNet", "pipes");

    /// <summary>Leaves this node's marker. Never throws.</summary>
    public static void Add(string pipeName)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllBytes(Path.Combine(Folder, pipeName), Array.Empty<byte>());
        }
        catch { }
    }

    /// <summary>Deletes a marker (this node's when it stops, or one whose pipe is gone). Never throws.</summary>
    public static void Remove(string pipeName)
    {
        try { File.Delete(Path.Combine(Folder, pipeName)); } catch { }
    }

    /// <summary>
    /// The pipe names with a marker that start with <paramref name="head"/> and whose process
    /// (the pid <paramref name="pidOf"/> reads from the name) is running. Markers of processes that
    /// are gone are deleted. Never throws.
    /// </summary>
    public static List<string> List(string head, Func<string, int> pidOf)
    {
        var names = new List<string>();
        string[] files;
        try { files = Directory.Exists(Folder) ? Directory.GetFiles(Folder, head + "*") : Array.Empty<string>(); }
        catch { return names; }
        foreach (string path in files)
        {
            string name = Path.GetFileName(path);
            if (!name.StartsWith(head, StringComparison.Ordinal)) continue;
            int pid = pidOf(name);
            if (pid <= 0) continue;
            if (!IsAlive(pid)) { Remove(name); continue; }
            names.Add(name);
        }
        return names;
    }

    private static bool IsAlive(int pid)
    {
        if (IsAliveOverride != null) return IsAliveOverride(pid);
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }
}
