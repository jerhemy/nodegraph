using Microsoft.Win32;

namespace Nodecraft.Desktop.Tests;

public sealed class StartWithComputerTests
{
    [Fact]
    public void The_command_starts_this_copy_in_the_tray()
    {
        var command = StartWithComputer.Command();

        Assert.Equal(Environment.ProcessPath, command[0]);
        Assert.Equal(StartWithComputer.MinimizedArgument, command[^1]);
    }

    [Fact]
    public void Windows_command_lines_quote_paths_with_spaces()
    {
        Assert.Equal(@"""C:\Program Files\Nodecraft\Nodecraft.exe"" --minimized",
            StartWithComputer.WindowsCommandLine([@"C:\Program Files\Nodecraft\Nodecraft.exe", "--minimized"]));
        Assert.Equal(@"C:\Nodecraft\Nodecraft.exe --minimized", StartWithComputer.WindowsCommandLine([@"C:\Nodecraft\Nodecraft.exe", "--minimized"]));
    }

    [Fact]
    public void Linux_autostart_entry_quotes_its_command()
    {
        var entry = StartWithComputer.DesktopEntry(["/home/pi/My Apps/Nodecraft/Nodecraft", "--minimized"]);

        Assert.Contains("[Desktop Entry]", entry);
        Assert.Contains("Type=Application", entry);
        Assert.Contains("Exec=\"/home/pi/My Apps/Nodecraft/Nodecraft\" --minimized", entry);
    }

    [Fact]
    public void Mac_launch_agent_runs_at_load_with_escaped_arguments()
    {
        var plist = StartWithComputer.LaunchAgent(["/Applications/R&D/Nodecraft", "--minimized"]);

        Assert.Contains("<string>/Applications/R&amp;D/Nodecraft</string>", plist);
        Assert.Contains("<string>--minimized</string>", plist);
        Assert.Contains("<key>RunAtLoad</key>", plist);
        Assert.Contains("<true/>", plist);
    }

    [Fact]
    public void Turning_it_on_and_off_writes_and_removes_the_entry()
    {
        // A throwaway key and folder, so the test never touches the real sign-in entries.
        var key = $@"Software\NodecraftTests\{Guid.NewGuid():N}\Run";
        var home = Path.Combine(Path.GetTempPath(), "nodecraft-home-" + Guid.NewGuid().ToString("N"));
        var (oldKey, oldHome) = (StartWithComputer.WindowsRunKey, StartWithComputer.HomeDirectory);
        StartWithComputer.WindowsRunKey = key;
        StartWithComputer.HomeDirectory = home;
        try
        {
            Assert.False(StartWithComputer.IsEnabled());

            StartWithComputer.Set(true);
            Assert.True(StartWithComputer.IsEnabled());
            if (OperatingSystem.IsWindows())
            {
                using var run = Registry.CurrentUser.OpenSubKey(key)!;
                Assert.EndsWith(StartWithComputer.MinimizedArgument, (string)run.GetValue(StartWithComputer.EntryName)!);
            }

            StartWithComputer.Set(false);
            Assert.False(StartWithComputer.IsEnabled());
            StartWithComputer.Set(false); // already off: fine
        }
        finally
        {
            StartWithComputer.WindowsRunKey = oldKey;
            StartWithComputer.HomeDirectory = oldHome;
            if (OperatingSystem.IsWindows())
            {
                Registry.CurrentUser.DeleteSubKeyTree(key.Substring(0, key.LastIndexOf('\\')), throwOnMissingSubKey: false);
                using var parent = Registry.CurrentUser.OpenSubKey(@"Software\NodecraftTests");
                if (parent is { SubKeyCount: 0, ValueCount: 0 })
                {
                    parent.Dispose();
                    Registry.CurrentUser.DeleteSubKey(@"Software\NodecraftTests", throwOnMissingSubKey: false);
                }
            }

            if (Directory.Exists(home))
            {
                Directory.Delete(home, recursive: true);
            }
        }
    }
}
