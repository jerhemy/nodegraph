using Avalonia;
using Avalonia.Controls;

namespace NodeGraph.Desktop;

internal static class Program
{
    /// <summary>This NodeGraph's claim on its data folder; null in tests.</summary>
    internal static SingleInstance? Instance { get; private set; }

    /// <summary>Started at sign-in (<c>--minimized</c>): stay in the tray instead of opening the window.</summary>
    internal static bool StartMinimized { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        StartMinimized = args.Contains(StartWithComputer.MinimizedArgument, StringComparer.OrdinalIgnoreCase);
        args = args.Where(a => !a.Equals(StartWithComputer.MinimizedArgument, StringComparison.OrdinalIgnoreCase)).ToArray();

        // One NodeGraph per data folder: a second launch shows the running one's window instead.
        var (data, _) = Backend.ResolveFolders(args);
        using var instance = SingleInstance.TryStart(data);
        if (instance is null)
        {
            return 0;
        }

        Instance = instance;

        // If NodeGraph starts at sign-in, point that at this copy (it may have been moved or updated).
        StartWithComputer.Refresh();

        // NodeGraph keeps running in the tray when its window is closed, so only Quit ends it.
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
