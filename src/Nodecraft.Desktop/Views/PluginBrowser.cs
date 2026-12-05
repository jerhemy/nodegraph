using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Nodecraft.Runtime;
using Nodecraft.Runtime.Plugins;

namespace Nodecraft.Desktop.Views;

/// <summary>Plugins from the configured repositories (Nodecraft:Plugins:Repositories), to search and install.</summary>
public sealed class PluginBrowser : Border
{
    private readonly NodecraftService _service;
    private readonly TextBox _search = new() { PlaceholderText = "Search plugins", Width = 320, BorderThickness = default, Background = Brushes.Transparent, Padding = new Thickness(0, 5) };
    private readonly Button _refresh = new() { Content = Icons.Label("refresh-cw", "Refresh", 14) };
    private readonly TextBlock _source = Ui.Text("", "muted", "small");
    private readonly StackPanel _notes = new() { Spacing = 6 };
    private readonly StackPanel _list = new() { Spacing = 12 };
    private readonly HashSet<string> _open = [];
    private PluginCatalogResult? _catalog;
    private string? _busy;
    private string? _error;

    public PluginBrowser(NodecraftService service)
    {
        _service = service;
        var back = new Button { Classes = { "link" }, Content = Icons.Label("arrow-left", "Plugins", 13), HorizontalAlignment = HorizontalAlignment.Left };
        back.Click += (_, _) => Closed?.Invoke();

        var searchIcon = new IconView { Icon = "search", Size = 14, Classes = { "muted" }, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(searchIcon, Dock.Left);
        var search = new Border
        {
            Classes = { "search" },
            Padding = new Thickness(8, 0),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = new DockPanel { Children = { searchIcon, _search } },
        };
        _search.TextChanged += (_, _) => Render();
        ToolTip.SetTip(_refresh, "Read the repositories again");
        _refresh.Click += async (_, _) => await LoadAsync(refresh: true);
        _source.VerticalAlignment = VerticalAlignment.Center;
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { search, _refresh, _source } };

        Child = new ScrollViewer
        {
            Content = new StackPanel
            {
                MaxWidth = 1180,
                Margin = new Thickness(32, 24, 32, 48),
                Spacing = 12,
                Children =
                {
                    back,
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            Ui.Text("Browse plugins", "h1"),
                            Ui.Text("Plugins from the plugin repositories. Installing one copies its .cs file into your plugins folder and builds it; "
                                + "a plugin that downloads packages or programs waits for your approval first.", "muted"),
                        },
                    },
                    toolbar, _notes, _list,
                },
            },
        };

        AttachedToVisualTree += async (_, _) =>
        {
            _search.Focus();
            await LoadAsync(refresh: false);
        };
    }

    /// <summary>Back to the installed plugins.</summary>
    public event Action? Closed;

    /// <summary>A plugin was installed or updated (its name).</summary>
    public event Action<string>? Installed;

    private async Task LoadAsync(bool refresh)
    {
        _refresh.IsEnabled = false;
        if (_catalog is null)
        {
            _list.Children.Clear();
            _list.Children.Add(Ui.Text("Reading the plugin repositories…", "muted"));
        }

        try
        {
            _catalog = await _service.Catalog.ListAsync(refresh);
            _error = null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _error = $"Couldn't read the plugin repositories: {e.Message}";
        }
        finally
        {
            _refresh.IsEnabled = true;
        }

        Render();
    }

    private void Render()
    {
        _notes.Children.Clear();
        if (_error is not null)
        {
            _notes.Children.Add(Error(_error));
        }

        if (_catalog is not { } catalog)
        {
            return;
        }

        _source.Text = "From " + string.Join(", ", catalog.Repositories.Select(r => r.Name)) + $" · checked {RunFormat.When(catalog.FetchedAt)}";
        foreach (var repository in catalog.Repositories.Where(r => r.Error is not null))
        {
            _notes.Children.Add(Error($"{repository.Name}: {repository.Error}"));
        }

        _list.Children.Clear();
        if (catalog.Plugins.Count == 0)
        {
            if (!catalog.Repositories.Any(r => r.Error is not null))
            {
                _list.Children.Add(Empty(catalog.Repositories.Count == 0
                    ? "No plugin repositories are set up (Nodecraft:Plugins:Repositories)."
                    : "No plugins yet. Add a folder to the repository with the plugin's name.cs file and a README.md."));
            }

            return;
        }

        var query = _search.Text?.Trim();
        var shown = catalog.Plugins.Where(p => PluginCatalog.Matches(p, query)).ToList();
        if (shown.Count == 0)
        {
            _list.Children.Add(Ui.Text($"No plugins match “{query}”.", "muted"));
        }

        foreach (var plugin in shown)
        {
            _list.Children.Add(Card(plugin));
        }
    }

    private Control Card(CatalogPlugin plugin)
    {
        var key = $"{plugin.Repository}/{plugin.Name}";
        var title = new WrapPanel
        {
            ItemSpacing = 8,
            Children = { new TextBlock { Text = plugin.Title ?? plugin.Name, FontWeight = FontWeight.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center } },
        };
        if (plugin.Title is not null)
        {
            var file = Ui.Text($"{plugin.Name}.cs", "muted", "small", "mono");
            file.VerticalAlignment = VerticalAlignment.Center;
            ToolTip.SetTip(file, "Installed as this file name");
            title.Children.Add(file);
        }
        if (plugin.Version is { } version)
        {
            var text = Ui.Text($"v{version}", "muted", "small");
            text.VerticalAlignment = VerticalAlignment.Center;
            title.Children.Add(text);
        }

        if (plugin.Installed)
        {
            title.Children.Add(plugin.UpdateAvailable
                ? Ui.Tag($"Installed{(plugin.InstalledVersion is { } v ? $" v{v}" : "")} · update available", "warn")
                : Ui.Tag("Installed", "ok"));
        }

        var link = new Button { Classes = { "link" }, Content = Icons.Label("external-link", key, 12), HorizontalAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(link, plugin.Url);
        link.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
            {
                await launcher.LaunchUriAsync(new Uri(plugin.Url));
            }
        };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        if (!plugin.Installed || plugin.UpdateAvailable)
        {
            var install = new Button
            {
                Classes = { "primary" },
                Content = Icons.Label(_busy == key ? "loader-circle" : "download", plugin.Installed ? "Update" : "Install", 14),
                IsEnabled = _busy is null,
            };
            install.Click += async (_, _) => await InstallAsync(plugin);
            actions.Children.Add(install);
        }

        var chip = Ui.Chip("store", trigger: false, 32, 16);
        chip.Margin = new Thickness(0, 0, 12, 0);
        chip.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(chip, Dock.Left);
        DockPanel.SetDock(actions, Dock.Right);
        var head = new DockPanel
        {
            Children =
            {
                chip, actions,
                new StackPanel { Spacing = 4, Children = { title, Ui.Text(plugin.Summary ?? "No description.", "muted"), link } },
            },
        };

        var body = new StackPanel { Spacing = 10, Children = { head } };
        if (plugin.Packages.Count > 0 || plugin.Tools.Count > 0)
        {
            body.Children.Add(Ui.Tags(plugin.Packages.Select(p => Ui.Tag(p, null, "package", "NuGet package: approved on the Plugins page before it's downloaded"))
                .Concat(plugin.Tools.Select(t => Ui.Tag(t, null, "terminal", "Program it downloads: approved on the Plugins page first")))));
        }

        if (plugin.UnavailableTools.Count > 0)
        {
            body.Children.Add(Ui.Text($"No download for this computer's platform: {string.Join(", ", plugin.UnavailableTools)}. It won't load here.", "muted", "small"));
        }

        if (plugin.Readme is { Length: > 0 } readme)
        {
            var section = Ui.Collapsible(Ui.Text("README", "muted", "small"), () => new Border
            {
                Classes = { "log" },
                Margin = new Thickness(0, 6, 0, 0),
                Child = new SelectableTextBlock { Text = readme.Replace("\r\n", "\n").Trim(), TextWrapping = TextWrapping.Wrap },
            }, _open.Contains(key));
            if (section.Children[0] is Button toggle)
            {
                toggle.Click += (_, _) =>
                {
                    if (!_open.Remove(key))
                    {
                        _open.Add(key);
                    }
                };
            }

            body.Children.Add(section);
        }

        return new Border { Classes = { "card" }, Child = body };
    }

    private async Task InstallAsync(CatalogPlugin plugin)
    {
        var needs = plugin.Packages.Select(p => $"• NuGet package {p}").Concat(plugin.Tools.Select(t => $"• program {t}")).ToList();
        var text = "A plugin is C# code that runs inside Nodecraft with its permissions. Only install plugins you trust."
            + (plugin.Installed ? "\n\nThis replaces your copy of the plugin, including any changes you made to it." : "")
            + (needs.Count > 0 ? $"\n\nIt also needs these, which you approve on the Plugins page before anything is downloaded:\n\n{string.Join("\n", needs)}" : "");
        var verb = plugin.Installed ? "Update" : "Install";
        if (TopLevel.GetTopLevel(this) is not Window owner || !await Dialogs.ConfirmAsync(owner, $"{verb} {plugin.Title ?? plugin.Name} from {plugin.Repository}?", text, verb))
        {
            return;
        }

        _busy = $"{plugin.Repository}/{plugin.Name}";
        _error = null;
        Render();
        try
        {
            await _service.Catalog.InstallAsync(plugin.Repository, plugin.Name, plugin.Installed);
            Installed?.Invoke(plugin.Name);
        }
        catch (PluginCatalogException e)
        {
            _error = e.Message;
        }
        finally
        {
            _busy = null;
            Render();
        }
    }

    private static Border Error(string message) =>
        new() { Classes = { "run-error" }, Margin = default, Child = Ui.Text(message) };

    private static Control Empty(string text) => new Border
    {
        Classes = { "card" },
        Padding = new Thickness(24),
        Child = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new IconView { Icon = "store", Size = 28, Classes = { "muted" }, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = "No plugins", FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                Ui.Text(text, "muted"),
            },
        },
    };
}
