using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;

[assembly: InternalsVisibleTo("RynthNav.RouteEditor.UiTests")]

namespace RynthNav.RouteEditor;

internal static class Program
{
    /// <summary>The editor's own settings and log; ROUTEEDITOR_HOME moves them (the UI tests use a temp folder).</summary>
    internal static readonly string SettingsDir =
        Environment.GetEnvironmentVariable("ROUTEEDITOR_HOME") is { Length: > 0 } home ? home
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RynthNav.RouteEditor");
    internal static readonly string LogPath = Path.Combine(SettingsDir, "RouteEditor.log");

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);

    /// <summary>A windowed exe has no console: borrow the parent's, unless the output already goes to a pipe or file.</summary>
    private static void UseConsole()
    {
        IntPtr h = GetStdHandle(-11);   // STD_OUTPUT_HANDLE
        if (h == IntPtr.Zero || h == new IntPtr(-1)) AttachConsole(-1);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"UNHANDLED: {e.ExceptionObject}");
        if (HasArg(args, "selftest"))
        {
            UseConsole();
            return SelfTest.Run(Arg(args, "ac"));
        }
        if (HasArg(args, "render"))
        {
            UseConsole();
            return RenderCli.Run(args);
        }
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return 0;
        }
        catch (Exception ex)
        {
            Log($"FATAL: {ex}");
            throw;
        }
    }

    internal static bool HasArg(string[] args, string name) =>
        args.Any(a => a.Equals("--" + name, StringComparison.OrdinalIgnoreCase) || a.Equals("/" + name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The value after /name or --name.</summary>
    internal static string? Arg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals("--" + name, StringComparison.OrdinalIgnoreCase) || args[i].Equals("/" + name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    internal static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}\n");
        }
        catch { /* best effort */ }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
