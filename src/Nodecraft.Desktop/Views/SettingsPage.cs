using Avalonia;
using Avalonia.Controls;

namespace Nodecraft.Desktop.Views;

/// <summary>Settings: a list of sections on the left (Credentials, Plugins) and the chosen one on the right.</summary>
public sealed class SettingsPage : DockPanel
{
    private readonly ContentControl _content = new();
    private readonly Dictionary<string, (Button Button, Control Page)> _sections = [];

    public SettingsPage(CredentialsPage credentials, PluginsPage plugins)
    {
        var nav = new StackPanel { Spacing = 2, Margin = new Thickness(10, 6, 10, 10) };
        var heading = Ui.H4("Settings");
        heading.Margin = new Thickness(8, 14, 0, 8);
        nav.Children.Add(heading);

        void Add(string key, string icon, string label, Control page)
        {
            var button = new Button { Classes = { "row", "settings-nav" }, Content = Icons.Label(icon, label, 14) };
            button.Click += (_, _) => ShowSection(key);
            nav.Children.Add(button);
            _sections[key] = (button, page);
        }

        Add("credentials", "key-round", "Credentials", credentials);
        Add("plugins", "puzzle", "Plugins", plugins);

        var side = new Border { Classes = { "panel" }, Width = 220, BorderThickness = new Thickness(0, 0, 1, 0), Child = nav };
        SetDock(side, Dock.Left);
        Children.Add(side);
        Children.Add(_content);
        ShowSection("credentials");
    }

    /// <summary>"credentials" or "plugins".</summary>
    public string Section { get; private set; } = "credentials";

    public void ShowSection(string section)
    {
        if (!_sections.TryGetValue(section, out var target))
        {
            return;
        }

        Section = section;
        foreach (var (key, (button, _)) in _sections)
        {
            button.Classes.Set("current", key == section);
        }

        _content.Content = target.Page;
        if (target.Page is CredentialsPage credentials)
        {
            _ = credentials.RefreshAsync();
        }
    }
}
