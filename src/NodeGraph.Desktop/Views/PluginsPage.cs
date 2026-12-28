using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NodeGraph.Runtime;
using NodeGraph.Runtime.Plugins;

namespace NodeGraph.Desktop.Views;

/// <summary>
/// The plugins in the plugins folder: their state, nodes, packages and build errors, with Approve and Rebuild.
/// Refreshes on its own while it's showing (every second and a half while something builds).
/// </summary>
public sealed class PluginsPage : Border
{
    private readonly NodeGraphService _service;
    private readonly StackPanel _list = new() { Spacing = 12 };
    private readonly ContentControl _message = new();
    private readonly DispatcherTimer _timer = new();
    private readonly HashSet<string> _expanded = [];
    private string _lastSnapshot = "";
    private readonly ScrollViewer _listView;

    public PluginsPage(NodeGraphService service)
    {
        _service = service;
        var open = new Button { Content = Icons.Label("folder-open", "Open plugins folder"), VerticalAlignment = VerticalAlignment.Top };
        ToolTip.SetTip(open, service.Plugins.PluginsDirectory);
        open.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
            {
                await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(service.Plugins.PluginsDirectory));
            }
        };
        var create = new Button { Classes = { "primary" }, Content = Icons.Label("plus", "New plugin", 14) };
        ToolTip.SetTip(create, "Write a new single-file plugin here, starting from a working example");
        create.Click += (_, _) => OpenEditor(null);
        var browse = new Button { Content = Icons.Label("store", "Browse plugins", 14) };
        ToolTip.SetTip(browse, "Search the plugin repositories and install plugins");
        browse.Click += (_, _) => OpenBrowser();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top, Children = { open, browse, create } };
        DockPanel.SetDock(buttons, Dock.Right);

        var header = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 16),
            Children =
            {
                buttons,
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        Ui.Text("Plugins", "h1"),
                        Ui.Text("Nodes from the plugins folder: single .cs files NodeGraph builds itself, or folders of build output. "
                            + "A file's #:package lines are its NuGet packages and its #:tool lines the programs it runs; they need your approval "
                            + "before anything is downloaded. Tools go in the plugin's own folder and are deleted with it. "
                            + "Adding, saving or deleting a plugin takes effect straight away.", "muted"),
                    },
                },
            },
        };

        _listView = new ScrollViewer
        {
            Content = new StackPanel
            {
                MaxWidth = 1180,
                Margin = new Thickness(32, 24, 32, 48),
                Children = { header, _message, _list },
            },
        };
        Child = _listView;

        _timer.Tick += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) =>
        {
            Refresh(force: true);
            _timer.Start();
        };
        DetachedFromVisualTree += (_, _) => _timer.Stop();
    }

    /// <summary>The plugin being edited, if the editor is showing instead of the list.</summary>
    public PluginEditor? Editor { get; private set; }

    /// <summary>Shows the editor for a single-file plugin, or for a new one when <paramref name="name"/> is null.</summary>
    public void OpenEditor(string? name)
    {
        var editor = new PluginEditor(_service, name);
        editor.Saved += () => Refresh(force: true);
        editor.Closed += () =>
        {
            Editor = null;
            Child = _listView;
            Refresh(force: true);
        };
        Editor = editor;
        Child = editor;
        Dispatcher.UIThread.Post(() => editor.FocusCode(), DispatcherPriority.Background);
    }

    /// <summary>Shows the plugin repositories' plugins, to search and install, instead of the list.</summary>
    public void OpenBrowser()
    {
        var browser = new PluginBrowser(_service);
        browser.Closed += () =>
        {
            Child = _listView;
            Refresh(force: true);
        };
        browser.Installed += _ =>
        {
            Child = _listView;
            Refresh(force: true);
        };
        Child = browser;
    }

    /// <summary>Re-reads the plugins; redraws only when something changed, so expanded sections and scrolling stay put.</summary>
    public void Refresh(bool force = false)
    {
        var plugins = _service.Plugins.Statuses;
        _timer.Interval = TimeSpan.FromMilliseconds(plugins.Any(p => p.State == "building") ? 1500 : 5000);

        var snapshot = string.Join("|", plugins.Select(p => $"{p.Name}:{p.State}:{p.Title}:{p.Version}:{p.LoadedVersion}:{p.BuiltAt}:{p.LoadedAt}:{p.Retiring.Count}:{p.Diagnostics.Count}:{p.Message}"));
        if (!force && snapshot == _lastSnapshot)
        {
            return;
        }

        _lastSnapshot = snapshot;
        _list.Children.Clear();
        if (plugins.Count == 0)
        {
            _list.Children.Add(new Border
            {
                Classes = { "card" },
                Padding = new Thickness(24),
                Child = new StackPanel
                {
                    Spacing = 6,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new IconView { Icon = "file-code-2", Size = 28, Classes = { "muted" }, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock { Text = "No plugins", FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                        Ui.Text("Install one with Browse plugins, write one with New plugin, or put a .cs file with [Node] classes in the plugins folder.", "muted"),
                    },
                },
            });
            return;
        }

        foreach (var plugin in plugins.OrderBy(p => p.Title ?? p.Name, StringComparer.OrdinalIgnoreCase))
        {
            _list.Children.Add(Card(plugin));
        }
    }

    private static (string Label, string Tone) State(string state) => state switch
    {
        "loaded" => ("Loaded", "ok"),
        "needsApproval" => ("Needs approval", "warn"),
        "building" => ("Building…", "accent"),
        "built" => ("Built", "ok"),
        "failed" => ("Failed", "danger"),
        "removed" => ("Removed", "warn"),
        _ => (state, "warn"),
    };

    private Control Card(PluginStatus plugin)
    {
        var file = Path.GetFileName(plugin.Path);
        var (label, tone) = State(plugin.State);

        // Title line: name, version and state; then what it is and when it was built and loaded.
        var title = new WrapPanel
        {
            ItemSpacing = 8,
            Children =
            {
                new TextBlock { Text = plugin.Title ?? plugin.Name, FontWeight = FontWeight.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        if (plugin.Version is { } version)
        {
            title.Children.Add(Ui.Text($"v{version}", "muted", "small"));
            ((TextBlock)title.Children[^1]).VerticalAlignment = VerticalAlignment.Center;
        }

        title.Children.Add(Ui.Tag(label, tone, plugin.State == "building" ? "loader-circle" : null));

        var facts = new List<string>
        {
            plugin.Description ?? (plugin.Kind == "file" ? "Single-file plugin" : "Folder plugin (build output)"),
            plugin.Kind == "file" ? file : $"{plugin.Name}/",
        };
        if (plugin.SdkVersion is { } sdk)
        {
            facts.Add($"SDK {sdk}");
        }

        if (plugin.BuiltAt is { } built && plugin.Kind == "file")
        {
            facts.Add($"built {RunFormat.When(built)}" + (plugin.BuildMs is { } ms ? $" in {RunFormat.Duration(ms)}" : ""));
        }

        if (plugin.LoadedAt is { } loaded)
        {
            facts.Add($"loaded {RunFormat.When(loaded)}");
        }

        if (plugin.LoadedVersion is { } running)
        {
            facts.Add($"running v{running}");
        }

        if (plugin.Retiring.Count > 0)
        {
            facts.Add("freeing " + string.Join(", ", plugin.Retiring.Select(r => $"v{r.Version ?? "?"}")));
        }

        var sub = Ui.Text(string.Join(" · ", facts), "muted", "small");
        ToolTip.SetTip(sub, plugin.Path);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        if (plugin.Kind == "file" && plugin.State == "needsApproval")
        {
            var approve = new Button { Classes = { "primary" }, Content = Icons.Label("shield-check", "Approve & build", 14) };
            approve.Click += async (_, _) => await ApproveAsync(plugin);
            actions.Children.Add(approve);
        }
        else if (plugin.Kind == "file" && plugin.State != "removed")
        {
            var rebuild = new Button { Content = Icons.Label("rotate-cw", "Rebuild", 14), IsEnabled = plugin.State != "building" };
            ToolTip.SetTip(rebuild, "Rebuild from scratch and re-resolve packages (refreshes the lock file)");
            rebuild.Click += (_, _) =>
            {
                _service.Plugins.Rebuild(plugin.Name);
                Refresh(force: true);
            };
            actions.Children.Add(rebuild);
        }

        if (plugin.Kind == "file" && File.Exists(plugin.Path))
        {
            var edit = new Button { Content = Icons.Label("pencil", "Edit", 14) };
            ToolTip.SetTip(edit, $"Edit {Path.GetFileName(plugin.Path)} here");
            edit.Click += (_, _) => OpenEditor(plugin.Name);
            actions.Children.Insert(0, edit);
        }

        var chip = Ui.Chip(plugin.Kind == "file" ? "file-code-2" : "folder-open", trigger: false, 32, 16);
        chip.Margin = new Thickness(0, 0, 12, 0);
        chip.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(chip, Dock.Left);
        DockPanel.SetDock(actions, Dock.Right);
        var head = new DockPanel { Children = { chip, actions, new StackPanel { Spacing = 4, Children = { title, sub } } } };

        var body = new StackPanel { Spacing = 10, Children = { head } };

        if (plugin.Message is { Length: > 0 } message && plugin.State != "loaded")
        {
            body.Children.Add(plugin.State == "failed"
                ? new Border { Classes = { "run-error" }, Margin = default, Child = Ui.Text(message) }
                : Ui.Text(message, "muted"));
        }

        var errors = plugin.Diagnostics.Where(d => d.Severity == "error").ToList();
        if (errors.Count > 0)
        {
            var list = new StackPanel { Spacing = 4 };
            foreach (var d in errors)
            {
                list.Children.Add(new DockPanel
                {
                    Children =
                    {
                        Docked(new IconView { Icon = "circle-alert", Size = 13, Classes = { "error" }, Margin = new Thickness(0, 2, 6, 0), VerticalAlignment = VerticalAlignment.Top }, Dock.Left),
                        new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Text = Location(file, d) + (d.Code is null ? "" : d.Code + " ") + d.Message },
                    },
                });
            }

            body.Children.Add(list);
        }

        if (plugin.State == "failed" && plugin.LogTail is { Length: > 0 } log)
        {
            body.Children.Add(Section(plugin, "log", Ui.Text("Build output", "strong"), () => LogBox(log)));
        }

        // Nodes and packages, side by side.
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        if (plugin.NodeTypes.Count > 0)
        {
            grid.Children.Add(new StackPanel
            {
                Spacing = 6,
                Margin = new Thickness(0, 0, 16, 0),
                Children = { Ui.H4("Nodes"), Ui.Tags(plugin.NodeTypes.Select(t => Ui.Tag(t))) },
            });
        }

        if (plugin.Kind == "file")
        {
            var packages = new StackPanel { Spacing = 6, Children = { Ui.H4("Packages") } };
            packages.Children.Add(plugin.Packages.Count == 0
                ? Ui.Text("None besides the NodeGraph SDK.", "muted", "small")
                : Ui.Tags(plugin.Packages.Select(p => Ui.Tag($"{p.Id} {p.Version}", p.Approved ? "ok" : "warn", "package", p.Approved ? "Approved" : "Not approved yet"))));

            var dependencies = plugin.Resolved.Where(r => r.Kind == "dependency").ToList();
            if (dependencies.Count > 0)
            {
                packages.Children.Add(Section(plugin, "deps",
                    Ui.Text($"Also brings in {dependencies.Count} package{(dependencies.Count == 1 ? "" : "s")}", "muted", "small"),
                    () => Ui.Tags(dependencies.Select(d => Ui.Tag($"{d.Id} {d.Version}")))));
            }

            if (plugin.Tools.Count > 0 || plugin.UnavailableTools.Count > 0)
            {
                var tools = Ui.H4("Tools");
                tools.Margin = new Thickness(0, 8, 0, 0);
                packages.Children.Add(tools);
                packages.Children.Add(Ui.Tags(plugin.Tools.Select(t => Ui.Tag(
                    $"{t.Name} {t.Version} · {new Uri(t.Url).Host}{(t.Downloaded ? " · downloaded" : "")}",
                    t.Approved ? "ok" : "warn", "terminal",
                    $"{t.Url}\nsha256 {t.Sha256}\n{(t.Downloaded ? "Downloaded to the plugin's own folder" : t.Approved ? "Approved, not downloaded yet" : "Not approved yet")}"))));
                if (plugin.UnavailableTools.Count > 0)
                {
                    packages.Children.Add(Ui.Text($"No download for this platform: {string.Join(", ", plugin.UnavailableTools)}.", "muted", "small"));
                }
            }

            Grid.SetColumn(packages, plugin.NodeTypes.Count > 0 ? 1 : 0);
            grid.Children.Add(packages);
        }

        foreach (var h4 in grid.Children.OfType<StackPanel>().Select(p => p.Children[0]).OfType<TextBlock>())
        {
            h4.Margin = new Thickness(0, 4, 0, 0);
        }

        if (grid.Children.Count > 0)
        {
            body.Children.Add(grid);
        }

        var warnings = plugin.Diagnostics.Where(d => d.Severity == "warning").ToList();
        if (warnings.Count > 0)
        {
            body.Children.Add(Section(plugin, "warnings",
                Ui.Text($"{warnings.Count} compiler warning{(warnings.Count == 1 ? "" : "s")}", "muted", "small"),
                () => LogBox(string.Join("\n", warnings.Select(w => Location(file, w) + (w.Code is null ? "" : w.Code + " ") + w.Message)))));
        }

        var card = new Border { Classes = { "card" }, Child = body };
        if (plugin.State == "failed")
        {
            card.Classes.Add("failed");
        }
        else if (plugin.State == "needsApproval")
        {
            card.Classes.Add("attention");
        }

        return card;
    }

    private static string Location(string file, PluginDiagnostic d) =>
        d.Line is { } line ? $"{file}:{line}{(d.Column is { } column ? $":{column}" : "")}  " : "";

    private static Control LogBox(string text) => new Border
    {
        Classes = { "log" },
        Margin = new Thickness(0, 6, 0, 0),
        Child = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = new SelectableTextBlock { Classes = { "mono" }, Text = text },
        },
    };

    /// <summary>A collapsible section whose open state survives the page redrawing.</summary>
    private Control Section(PluginStatus plugin, string key, Control header, Func<Control> content)
    {
        var id = $"{plugin.Name}/{key}";
        var section = Ui.Collapsible(header, content, _expanded.Contains(id));
        if (section.Children[0] is Button toggle)
        {
            toggle.Click += (_, _) =>
            {
                if (!_expanded.Remove(id))
                {
                    _expanded.Add(id);
                }
            };
        }

        return section;
    }

    private static T Docked<T>(T control, Dock dock) where T : Control
    {
        DockPanel.SetDock(control, dock);
        return control;
    }

    private async Task ApproveAsync(PluginStatus plugin)
    {
        var packages = plugin.Packages.Where(p => !p.Approved).Select(p => $"• {p.Id} {p.Version}").ToList();
        var tools = plugin.Tools.Where(t => !t.Approved).Select(t => $"• {t.Name} {t.Version}\n   {t.Url}").ToList();
        var text = (packages.Count > 0 ? $"NodeGraph will download these NuGet packages and build the plugin:\n\n{string.Join("\n", packages)}\n\n" : "")
            + (tools.Count > 0 ? $"It will download these programs into the plugin's own folder, for the plugin to run:\n\n{string.Join("\n", tools)}\n\n"
                + "Each download is checked against the SHA-256 the plugin pinned.\n\n" : "")
            + "Packages and tools can run code on this computer, so only approve ones from sources you trust.";
        if (TopLevel.GetTopLevel(this) is not Window owner || !await Dialogs.ConfirmAsync(owner, $"Approve {plugin.Title ?? plugin.Name}?", text, "Approve & build"))
        {
            return;
        }

        if (_service.Plugins.Approve(plugin.Name) is null)
        {
            _message.Content = new Border { Classes = { "run-error" }, Child = Ui.Text($"{plugin.Name} isn't in the plugins folder any more.") };
        }

        Refresh(force: true);
    }
}
