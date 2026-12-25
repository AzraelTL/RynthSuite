using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace RynthNav.RouteEditor;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Program.Log($"DISPATCHER: {e.Exception}");
            e.Handled = false;
        };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            string? file = desktop.Args?.FirstOrDefault(a => a.EndsWith(".nav", StringComparison.OrdinalIgnoreCase));
            desktop.MainWindow = new MainWindow(file);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
