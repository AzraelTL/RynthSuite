// ============================================================================
//  RynthSuite - Plugins/Shared/ClientDataFolder.cs
//  Where the game's .dat files are, for a plugin that reads them itself (RynthVision's
//  terrain, RynthAi's line of sight and spell components). Linked into each plugin that
//  needs it.
//
//  Why (2026-12-14): each plugin took the running program's folder. Inside acclient.exe
//  that is the AC install, but under rynth-host it is rynth-host.exe's own folder, so
//  slopes and water failed there although the link client names its folder in HELLO.
//  API v103's GetClientDataFolder says which folder the host uses: acclient.exe's in the
//  game, the client's datDir (or --ac-folder, or the default install) in rynth-host.
//  On an older host, or a folder without a portal dat, it falls back to the program's
//  folder as before; null lets the caller do its own search.
// ============================================================================

using System;
using System.IO;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.Shared;

internal static class ClientDataFolder
{
    /// <summary>The first of the host's folder and the program's folder that has a portal dat; null when neither has.</summary>
    public static string? Find(RynthCoreHost host)
    {
        string? fromHost = null;
        try { if (host.HasClientDataFolder) fromHost = host.GetClientDataFolder(); }
        catch { }

        string? fromProgram = null;
        try
        {
            string? exe = Environment.ProcessPath;
            fromProgram = string.IsNullOrEmpty(exe) ? null : Path.GetDirectoryName(exe);
        }
        catch { }

        foreach (string? dir in new[] { fromHost, fromProgram })
            if (HasPortalDat(dir)) return dir;
        return null;
    }

    private static bool HasPortalDat(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        try
        {
            return File.Exists(Path.Combine(dir, "client_portal.dat")) || File.Exists(Path.Combine(dir, "portal.dat"));
        }
        catch { return false; }
    }
}
