using System;
using System.IO;
using RynthCore.Plugin.RynthNet.Transport;

namespace RynthNet.Tests;

// 2026-12-15: under Wine \\.\pipe\ can't be listed ("Bad device type"), so RynthNet never found the
// other characters. Each node leaves a marker file named after its pipe; discovery reads them when the
// listing fails. Markers of processes that are gone are deleted when read.
internal static partial class Program
{
    private static void MarkerChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rynthnet-markers-" + Guid.NewGuid().ToString("N"));
        PipeMarkers.FolderOverride = dir;
        PipeMarkers.IsAliveOverride = pid => pid != 222;
        try
        {
            const string head = "RynthNet.1.abcd.";
            static int PidOf(string name)
            {
                string rest = name.Substring(head.Length);
                int dot = rest.IndexOf('.');
                return dot > 0 && int.TryParse(rest.AsSpan(0, dot), out int pid) ? pid : 0;
            }
            Check(PipeMarkers.List(head, PidOf).Count == 0, "no folder yet: no markers, no error");
            PipeMarkers.Add(head + "111.0123456789abcdef");
            PipeMarkers.Add(head + "222.0123456789abcdef");
            PipeMarkers.Add("RynthNet.1.other.333.0123456789abcdef");
            var names = PipeMarkers.List(head, PidOf);
            Check(names.Count == 1 && names[0] == head + "111.0123456789abcdef", "a running process's marker is listed; another namespace's is not");
            Check(!File.Exists(Path.Combine(dir, head + "222.0123456789abcdef")), "the marker of a process that is gone is deleted");
            Check(File.Exists(Path.Combine(dir, "RynthNet.1.other.333.0123456789abcdef")), "another namespace's marker is left alone");
            PipeMarkers.Remove(head + "111.0123456789abcdef");
            Check(PipeMarkers.List(head, PidOf).Count == 0, "a node's marker goes when it stops");
            PipeMarkers.Remove(head + "111.0123456789abcdef");
            Check(true, "removing a marker twice doesn't throw");
        }
        finally
        {
            PipeMarkers.FolderOverride = null;
            PipeMarkers.IsAliveOverride = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
