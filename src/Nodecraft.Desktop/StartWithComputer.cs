using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace Nodecraft.Desktop;

/// <summary>
/// Starts Nodecraft in the tray when you sign in, so schedules keep running after a restart. Uses each OS's per-user
/// mechanism, so no admin rights are needed: the Run key in the registry (Windows), a LaunchAgent (macOS), or an
/// autostart entry (Linux desktops that follow the XDG spec). Whether it's on is read from that entry, not from a
/// setting, so it stays true to what will actually happen.
/// </summary>
public static class StartWithComputer
{
    /// <summary>The argument Nodecraft is started with at sign-in: start in the tray without opening the window.</summary>
    public const string MinimizedArgument = "--minimized";

    // Overridable for tests, so they don't touch the real entries.
    internal static string WindowsRunKey { get; set; } = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal static string EntryName { get; set; } = "Nodecraft";
    internal static string HomeDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    public static bool IsEnabled()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsRunKey);
            return key?.GetValue(EntryName) is string;
        }

        return EntryFile() is { } file && File.Exists(file);
    }

    /// <summary>Turns starting at sign-in on or off, for Nodecraft as it's installed now.</summary>
    /// <exception cref="IOException">The entry couldn't be written or removed.</exception>
    public static void Set(bool enabled)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                SetWindows(enabled);
            }
            else if (EntryFile() is { } file)
            {
                if (enabled)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, OperatingSystem.IsMacOS() ? LaunchAgent(Command()) : DesktopEntry(Command()));
                }
                else if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException)
        {
            throw new IOException($"Couldn't change starting at sign-in: {e.Message}", e);
        }
    }

    /// <summary>When it's on, points the entry at this copy of Nodecraft (it may have been moved or updated).</summary>
    public static void Refresh()
    {
        try
        {
            if (IsEnabled())
            {
                Set(true);
            }
        }
        catch (IOException)
        {
            // Not worth interrupting startup for: the toggle in the tray menu reports problems when used.
        }
    }

    /// <summary>The program and arguments that start this copy of Nodecraft in the tray.</summary>
    internal static IReadOnlyList<string> Command()
    {
        var process = Environment.ProcessPath ?? throw new IOException("Can't tell where Nodecraft is installed.");

        // Run as "dotnet Nodecraft.dll" (no app host): start it the same way.
        return Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [process, Path.Combine(AppContext.BaseDirectory, "Nodecraft.dll"), MinimizedArgument]
            : [process, MinimizedArgument];
    }

    [SupportedOSPlatform("windows")]
    private static void SetWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(WindowsRunKey, writable: true);
        if (enabled)
        {
            key.SetValue(EntryName, WindowsCommandLine(Command()));
        }
        else
        {
            key.DeleteValue(EntryName, throwOnMissingValue: false);
        }
    }

    internal static string WindowsCommandLine(IReadOnlyList<string> command) =>
        string.Join(" ", command.Select(a => a.Contains(' ') || a.Contains('"') ? $"\"{a.Replace("\"", "\\\"")}\"" : a));

    private static string? EntryFile() =>
        OperatingSystem.IsMacOS() ? Path.Combine(HomeDirectory, "Library", "LaunchAgents", "app.nodecraft.plist")
        : OperatingSystem.IsLinux() ? Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config ? config : Path.Combine(HomeDirectory, ".config"), "autostart", "nodecraft.desktop")
        : null;

    /// <summary>An XDG autostart entry (GNOME, KDE, XFCE, Cinnamon, the Raspberry Pi desktop, …).</summary>
    internal static string DesktopEntry(IReadOnlyList<string> command) => $"""
        [Desktop Entry]
        Type=Application
        Name=Nodecraft
        Comment=Runs your Nodecraft workflows' schedules and webhooks
        Exec={string.Join(" ", command.Select(DesktopQuote))}
        Terminal=false
        X-GNOME-Autostart-enabled=true

        """;

    // Desktop entry Exec quoting: arguments with special characters go in double quotes, with ", `, $ and \ escaped.
    private static string DesktopQuote(string arg) =>
        arg.Any(c => char.IsWhiteSpace(c) || "\"'\\><~|&;$*?#()`".Contains(c))
            ? "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$") + "\""
            : arg;

    /// <summary>A per-user LaunchAgent that runs Nodecraft once at sign-in.</summary>
    internal static string LaunchAgent(IReadOnlyList<string> command) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key>
          <string>app.nodecraft</string>
          <key>ProgramArguments</key>
          <array>
        {string.Join("\n", command.Select(a => $"    <string>{SecurityElement.Escape(a)}</string>"))}
          </array>
          <key>RunAtLoad</key>
          <true/>
          <key>ProcessType</key>
          <string>Interactive</string>
        </dict>
        </plist>

        """;
}
