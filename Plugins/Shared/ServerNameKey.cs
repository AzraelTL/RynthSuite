using System;
using System.IO;

namespace RynthCore.Plugin.Shared;

/// <summary>
/// One server can reach the plugins under two spellings: the world name the server announces at
/// login ("InfiniteLeaftide") and the launcher profile name the engine falls back to when it
/// missed that announcement ("Infinite Leaftide"). Folders made under either spelling would split
/// one server's saves in two. The compact key, letters and digits only and lowercased, is the
/// same for both, so a folder saved under the other spelling can be found and used as it is.
/// Nothing here copies, moves or renames anything.
/// </summary>
internal static class ServerNameKey
{
    /// <summary>Letters and digits only, lowercased; a name with none keeps its trimmed, lowercased text.</summary>
    public static string Compact(string? name)
    {
        string s = (name ?? string.Empty).Trim();
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.Length > 0 ? sb.ToString() : s.ToLowerInvariant();
    }

    /// <summary>The two names are the same server (same compact key).</summary>
    public static bool Same(string? a, string? b) => Compact(a) == Compact(b);

    /// <summary>
    /// The folder under <paramref name="baseDir"/>, other than <paramref name="exact"/> and
    /// <paramref name="skip"/>, with the same compact key as <paramref name="exact"/> for which
    /// <paramref name="newestHeld"/> returns a time (it holds this character); the newest time
    /// wins. Null when there is none. Returns the folder's name, not its path.
    /// </summary>
    public static string? FindSibling(string baseDir, string exact, Func<string, DateTime?> newestHeld, string? skip = null)
    {
        string key = Compact(exact);
        if (key.Length == 0) return null;
        string? best = null;
        DateTime bestTime = DateTime.MinValue;
        try
        {
            if (!Directory.Exists(baseDir)) return null;
            foreach (string dir in Directory.GetDirectories(baseDir))
            {
                string name = Path.GetFileName(dir);
                if (name.Equals(exact, StringComparison.OrdinalIgnoreCase)) continue;
                if (skip != null && name.Equals(skip, StringComparison.OrdinalIgnoreCase)) continue;
                if (Compact(name) != key) continue;
                DateTime? held;
                try { held = newestHeld(dir); } catch { held = null; }
                if (held is not DateTime t) continue;
                if (best == null || t > bestTime) { best = name; bestTime = t; }
            }
        }
        catch { }
        return best;
    }

    /// <summary>The newest write time of the files matching <paramref name="pattern"/> in <paramref name="dir"/>, or null when there are none.</summary>
    public static DateTime? NewestFile(string dir, string pattern)
    {
        if (!Directory.Exists(dir)) return null;
        DateTime? newest = null;
        foreach (string f in Directory.GetFiles(dir, pattern))
        {
            DateTime t = File.GetLastWriteTimeUtc(f);
            if (newest == null || t > newest) newest = t;
        }
        return newest;
    }
}
