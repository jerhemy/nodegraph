using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using NodeGraph.Desktop.Views;

namespace NodeGraph.Desktop;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(AppSettings.Load(), desktop.Args ?? []);

            // The main window is shown at startup, unless NodeGraph was started at sign-in: then it stays in the tray.
            if (!Program.StartMinimized)
            {
                desktop.MainWindow = window;
            }

            // Opening NodeGraph again while it runs (for example from the tray-less desktop) brings this window back.
            if (Program.Instance is { } instance)
            {
                instance.Activated += () => Dispatcher.UIThread.Post(window.ShowFromTray);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
