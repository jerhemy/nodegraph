using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NodeGraph.Abstractions;
using NodeGraph.Desktop.Canvas;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime;
using NodeGraph.Runtime.Storage;
using NodeGraph.Workflows;

namespace NodeGraph.Desktop.Views;

/// <summary>
/// The app window: a header (pages and the open workflow's actions), the page, and a status bar. The editor page has
/// a tab per open workflow above the Nodes pane, canvas and inspector.
/// </summary>
public sealed class MainWindow : Window
{
    private const double MinPaneWidth = 180;
    private const double MaxPaneWidth = 560;

    private readonly AppSettings _settings;
    private readonly string[] _args;
    private Backend? _backend;
    private NodeRegistry? _registry;
    private bool _saving;
    private bool _closing;
    private readonly DispatcherTimer _validateTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    // Open workflows, one tab each; _tab is the one showing (null when none are open).
    private readonly List<WorkflowTab> _tabs = [];
    private WorkflowTab? _tab;
    private IReadOnlyList<WorkflowSummary> _workflowList = [];

    private EditorGraph? Graph => _tab?.Graph;

    private readonly GraphCanvas _canvas = new();
    private readonly Palette _palette;
    private readonly Inspector _inspector = new();
    private readonly TextBox _name = new() { Classes = { "title" }, Width = 260, FontSize = 13, PlaceholderText = "Workflow name" };
    private readonly Button _delete = new() { Classes = { "icon", "danger" }, Content = new IconView { Icon = "trash-2", Size = 15 } };
    private readonly Button _runButton = new() { Classes = { "run" } };
    private readonly Button _save = new() { Classes = { "primary" }, Content = Icons.Label("save", "Save") };
    private readonly Border _hover = new() { Classes = { "hover-tip" }, IsVisible = false, IsHitTestVisible = false };
    private readonly Border _empty = new() { IsHitTestVisible = false };
    private readonly Border _noTabs = new() { Classes = { "no-tabs" }, IsVisible = false };

    private readonly StackPanel _tabList = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _tabScroller;
    private readonly Button _newTab = new IconButton("plus", "New workflow (Ctrl+T)") { Classes = { "tab-action" } };
    private readonly Button _openTab = new() { Classes = { "tab-action", "tab-open" }, Content = Icons.Label("folder-open", "Open", 13) };

    private readonly TextBlock _status = new() { Classes = { "status-text" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _problems = new() { Classes = { "status", "problems" } };
    private readonly Button _schedules = new() { Classes = { "status" }, IsVisible = false };
    private readonly Button _webhooks = new() { Classes = { "status" }, IsVisible = false };
    private readonly Button _nodeTypes = new() { Classes = { "status" }, IsVisible = false };
    private readonly Button _dataFolder = new() { Classes = { "status" }, IsVisible = false, Content = Icons.Label("folder", "Data", 12) };

    // Pages: the dashboard, the editor and settings.
    private readonly ContentControl _page = new();
    private readonly Control _workspace;
    private readonly ColumnDefinition _paletteColumn;
    private readonly ColumnDefinition _inspectorColumn;
    private CredentialsPage? _credentialsPage;
    private PluginsPage? _pluginsPage;
    private SettingsPage? _settingsPage;
    private DashboardPage? _dashboardPage;

    // The tray icon: NodeGraph keeps running there when the window is closed, so schedules and webhooks keep firing.
    private TrayIcon? _tray;
    private readonly NativeMenuItem _trayStatus = new("Starting…") { IsEnabled = false };
    private readonly NativeMenuItem _keepRunning = new("Keep running when the window is closed") { ToggleType = MenuItemToggleType.CheckBox };
    private readonly NativeMenuItem _startAtSignIn = new("Start NodeGraph when you sign in") { ToggleType = MenuItemToggleType.CheckBox };
    private readonly DispatcherTimer _trayTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Button _navDashboard = new() { Classes = { "nav" }, Content = Icons.Label("layout-dashboard", "Dashboard", 14), IsEnabled = false };
    private readonly Button _navWorkflows = new() { Classes = { "nav", "current" }, Content = Icons.Label("workflow", "Editor", 14) };
    private readonly Button _navSettings = new() { Classes = { "nav" }, Content = Icons.Label("settings", "Settings", 14), IsEnabled = false };
    private readonly StackPanel _editorLeft = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _editorRight = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private string _currentPage = "workflows";

    /// <summary>The tab, node and credential slot that asked for a new credential ("+ New" in the inspector).</summary>
    private (WorkflowTab Tab, string NodeId, string Slot)? _pendingCredential;

    public MainWindow(AppSettings settings, string[] args)
    {
        _settings = settings;
        _args = args;
        Title = "NodeGraph";
        Width = 1440;
        Height = 880;
        MinWidth = 960;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _palette = new Palette(_canvas);
        _paletteColumn = new ColumnDefinition(new GridLength(Math.Clamp(settings.PaletteWidth ?? 236, MinPaneWidth, MaxPaneWidth))) { MinWidth = MinPaneWidth, MaxWidth = MaxPaneWidth };
        _inspectorColumn = new ColumnDefinition(new GridLength(Math.Clamp(settings.InspectorWidth ?? 330, 260, MaxPaneWidth + 160))) { MinWidth = 260, MaxWidth = MaxPaneWidth + 160 };
        _tabScroller = new ScrollViewer
        {
            Content = _tabList,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        _workspace = Workspace();
        _page.Content = _workspace;
        Content = new DockPanel
        {
            Children = { Toolbar(), StatusBar(), _page },
        };

        Wire();
        UpdateToolbar();
        _inspector.Show(null, null);
        CreateTray();
        Dispatcher.UIThread.Post(async () => await StartBackendAsync());
    }

    /// <summary>NodeGraph running in this window; null until it has started (tests use it).</summary>
    internal Backend? Backend => _backend;

    /// <summary>The open workflow tabs' names, in order (tests use it).</summary>
    internal IReadOnlyList<string> TabNames => _tabs.Select(t => t.Name).ToList();

    /// <summary>The showing tab's name, or null (tests use it).</summary>
    internal string? CurrentTabName => _tab?.Name;

    private void CreateTray()
    {
        var icon = Logo.CreateIcon();
        if (icon is not null)
        {
            Icon = icon;
        }

        var open = new NativeMenuItem("Open NodeGraph");
        open.Click += (_, _) => ShowFromTray();
        var dashboard = new NativeMenuItem("Dashboard");
        dashboard.Click += (_, _) =>
        {
            ShowFromTray();
            ShowPage("dashboard");
        };
        _keepRunning.IsChecked = _settings.CloseAction != "quit";
        _keepRunning.Click += (_, _) =>
        {
            _settings.CloseAction = _settings.CloseAction == "quit" ? "tray" : "quit";
            _settings.Save();
            _keepRunning.IsChecked = _settings.CloseAction == "tray";
        };
        _startAtSignIn.IsVisible = StartWithComputer.IsSupported;
        _startAtSignIn.IsChecked = StartWithComputer.IsSupported && StartWithComputer.IsEnabled();
        _startAtSignIn.Click += (_, _) => ToggleStartAtSignIn();
        var quit = new NativeMenuItem("Quit NodeGraph");
        quit.Click += async (_, _) => await QuitAsync();

        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(dashboard);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_trayStatus);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_keepRunning);
        menu.Items.Add(_startAtSignIn);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quit);

        try
        {
            _tray = new TrayIcon { Icon = icon, ToolTipText = "NodeGraph", Menu = menu, IsVisible = true };
            _tray.Clicked += (_, _) => ShowFromTray();
            if (Application.Current is { } app)
            {
                TrayIcon.SetIcons(app, [_tray]);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or PlatformNotSupportedException)
        {
            // No tray on this desktop: opening NodeGraph again still brings the window back.
            _tray = null;
        }

        _trayTimer.Tick += async (_, _) => await UpdateTrayAsync();
    }

    /// <summary>
    /// Turns starting at sign-in on or off. It starts NodeGraph in the tray, so this also turns on keeping it running
    /// when the window is closed (otherwise there'd be no way to keep schedules going without the window open).
    /// </summary>
    internal void ToggleStartAtSignIn()
    {
        var enable = !StartWithComputer.IsEnabled();
        try
        {
            StartWithComputer.Set(enable);
            if (enable && _settings.CloseAction != "tray")
            {
                _settings.CloseAction = "tray";
                _settings.Save();
                _keepRunning.IsChecked = true;
            }

            SetStatus(enable ? "NodeGraph will start in the tray when you sign in" : "NodeGraph won't start when you sign in");
        }
        catch (IOException e)
        {
            SetStatus(e.Message, error: true);
            ShowFromTray();
        }

        _startAtSignIn.IsChecked = StartWithComputer.IsEnabled();
    }

    /// <summary>Brings the window back from the tray (or from behind other windows).</summary>
    public void ShowFromTray()
    {
        if (_closing)
        {
            return;
        }

        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    /// <summary>
    /// The tray's status line and tooltip, and the status bar's schedule summary: how many workflows are active and
    /// when the next one runs.
    /// </summary>
    private async Task UpdateTrayAsync()
    {
        if (_backend is null || _closing)
        {
            return;
        }

        try
        {
            var dashboard = await _backend.Service.DashboardAsync();
            var totals = dashboard.Totals;
            var active = $"{totals.Active} active workflow{(totals.Active == 1 ? "" : "s")}";
            var running = totals.Running > 0 ? $" · {totals.Running} running" : "";
            var next = "";
            if (dashboard.Workflows.Where(w => w.NextRunAt is not null).Min(w => w.NextRunAt) is { } at)
            {
                var minutes = Math.Max(0, (at - DateTimeOffset.Now).TotalMinutes);
                next = minutes < 1 ? " · next run now" : minutes < 90 ? $" · next run in {Math.Round(minutes)} min" : $" · next run {at.ToLocalTime():t}";
            }

            var text = active + running + next;
            _trayStatus.Header = text;
            if (_tray is not null)
            {
                _tray.ToolTipText = $"NodeGraph · {text}";
            }

            _schedules.Content = Icons.Label("clock", $"{totals.Active} active{running}{next}", 12);
            ToolTip.SetTip(_schedules, $"{text}. Open the dashboard");
            _schedules.IsVisible = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _trayStatus.Header = "Couldn't read the workflows";
        }
    }

    /// <summary>Stops NodeGraph (schedules, webhooks, running workflows) and exits, after asking about unsaved edits.</summary>
    public async Task QuitAsync()
    {
        if (_closing)
        {
            return;
        }

        var dirty = _tabs.Where(t => t.Dirty).ToList();
        if (dirty.Count > 0)
        {
            ShowFromTray();
            var what = dirty.Count == 1 ? $"\"{dirty[0].Name}\"" : $"{dirty.Count} workflows";
            if (!await Dialogs.ConfirmAsync(this, "Unsaved changes", $"Quit without saving your changes to {what}?", "Quit without saving", danger: true))
            {
                return;
            }
        }

        _closing = true;
        _trayTimer.Stop();
        SetStatus("Stopping…");
        IsEnabled = false;
        if (_backend is not null)
        {
            try
            {
                await _backend.DisposeAsync();
            }
            catch (Exception)
            {
                // Quitting anyway: anything still running stops with the process.
            }
        }

        if (_tray is not null)
        {
            _tray.IsVisible = false;
            _tray.Dispose();
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
        else
        {
            Close();
        }
    }

    private Control Toolbar()
    {
        var brand = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Children = { new Logo(), new TextBlock { Text = "NodeGraph", FontWeight = FontWeight.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center } },
        };

        ToolTip.SetTip(_delete, "Delete workflow");
        ToolTip.SetTip(_save, "Save (Ctrl+S)");

        var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, 10, 0), Children = { _navDashboard, _navWorkflows, _navSettings } };
        _editorLeft.Children.Add(_name);
        _editorRight.Children.AddRange([_delete, _runButton, _save]);
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { brand, nav, _editorLeft } };
        DockPanel.SetDock(left, Dock.Left);
        DockPanel.SetDock(_editorRight, Dock.Right);

        var bar = new Border
        {
            Classes = { "panel" },
            Height = 48,
            Padding = new Thickness(12, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel { VerticalAlignment = VerticalAlignment.Center, LastChildFill = false, Children = { left, _editorRight } },
        };
        DockPanel.SetDock(bar, Dock.Top);
        return bar;
    }

    /// <summary>
    /// The status bar: the latest message on the left; on the right the open workflow's problems, the schedules,
    /// the webhook address, how many node types are loaded and the data folder.
    /// </summary>
    private Control StatusBar()
    {
        ToolTip.SetTip(_problems, "Show problems");
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _problems, _schedules, _webhooks, _nodeTypes, _dataFolder },
        };
        DockPanel.SetDock(right, Dock.Right);
        _status.Margin = new Thickness(6, 0, 12, 0);

        var bar = new Border
        {
            Classes = { "statusbar" },
            Child = new DockPanel { Children = { right, _status } },
        };
        DockPanel.SetDock(bar, Dock.Bottom);
        return bar;
    }

    private Control Workspace()
    {
        // Canvas overlays: an empty-state hint, port/node details under the pointer, and zoom controls.
        _empty.Child = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "Start with a trigger", FontSize = 15, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = "Drag Manual Trigger, Schedule or Webhook from the left, then add the steps after it.", Classes = { "muted" }, HorizontalAlignment = HorizontalAlignment.Center },
            },
        };

        var newWorkflow = new Button { Classes = { "primary" }, Content = Icons.Label("plus", "New workflow") };
        newWorkflow.Click += (_, _) => NewTab();
        var openWorkflow = new Button { Content = Icons.Label("folder-open", "Open a workflow") };
        openWorkflow.Flyout = OpenMenu();
        _noTabs.Child = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "No workflow open", FontSize = 15, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Children = { newWorkflow, openWorkflow } },
            },
        };

        _hover.HorizontalAlignment = HorizontalAlignment.Center;
        _hover.VerticalAlignment = VerticalAlignment.Bottom;
        _hover.Margin = new Thickness(60, 0, 60, 14);

        IconButton ZoomButton(string icon, string tip, Action action)
        {
            var button = new IconButton(icon, tip);
            button.Click += (_, _) => action();
            return button;
        }

        var zoom = new Border
        {
            Classes = { "zoom-controls" },
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(14),
            Child = new StackPanel
            {
                Children =
                {
                    ZoomButton("zoom-in", "Zoom in", () => _canvas.ZoomBy(1.2)),
                    ZoomButton("zoom-out", "Zoom out", () => _canvas.ZoomBy(1 / 1.2)),
                    ZoomButton("scan", "Fit view (F)", _canvas.FitView),
                },
            },
        };

        // The Nodes pane and the inspector are resizable: drag the splitter on their inner edge.
        // They sit just outside each pane, over the canvas edge, so they never cover the panes' scrollbars.
        var paletteSplitter = new GridSplitter { Classes = { "pane-splitter" }, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, -5, 0), ResizeDirection = GridResizeDirection.Columns };
        var inspectorSplitter = new GridSplitter { Classes = { "pane-splitter" }, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-5, 0, 0, 0), ResizeDirection = GridResizeDirection.Columns };
        ToolTip.SetTip(paletteSplitter, "Drag to resize");
        ToolTip.SetTip(inspectorSplitter, "Drag to resize");
        paletteSplitter.DragCompleted += (_, _) => SavePaneWidths();
        inspectorSplitter.DragCompleted += (_, _) => SavePaneWidths();

        var canvasArea = new Panel { Children = { _canvas, _empty, _hover, zoom, _noTabs } };
        Grid.SetColumn(canvasArea, 1);
        Grid.SetColumn(_inspector, 2);
        Grid.SetColumn(inspectorSplitter, 2);
        var columns = new ColumnDefinitions { _paletteColumn, new ColumnDefinition(GridLength.Star), _inspectorColumn };
        var panes = new Grid { ColumnDefinitions = columns, Children = { _palette, canvasArea, _inspector, paletteSplitter, inspectorSplitter } };

        // The tab strip: a tab per open workflow, then New and Open.
        _openTab.Flyout = OpenMenu();
        ToolTip.SetTip(_openTab, "Open a saved workflow in a tab");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(4, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Children = { _newTab, _openTab } };
        _tabScroller.PointerWheelChanged += (_, e) =>
        {
            // Mouse wheels scroll vertically; scroll the tabs sideways instead.
            _tabScroller.Offset = new Vector(Math.Max(0, _tabScroller.Offset.X - e.Delta.Y * 60), 0);
            e.Handled = true;
        };
        var strip = new Border
        {
            Classes = { "tabstrip" },
            Child = new DockPanel { LastChildFill = false, Children = { _tabScroller, actions } },
        };
        DockPanel.SetDock(_tabScroller, Dock.Left);
        DockPanel.SetDock(actions, Dock.Left);
        DockPanel.SetDock(strip, Dock.Top);
        return new DockPanel { Children = { strip, panes } };
    }

    /// <summary>The list of saved workflows to open in a tab; already-open ones are ticked and switch to their tab.</summary>
    private MenuFlyout OpenMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        menu.Opening += (_, _) =>
        {
            var items = new List<MenuItem>();
            foreach (var workflow in _workflowList.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
            {
                var open = _tabs.Any(t => t.Id == workflow.Id);
                var item = new MenuItem
                {
                    Header = workflow.Active ? $"{workflow.Name}  · active" : workflow.Name,
                    Icon = open ? new IconView { Icon = "check", Size = 13 } : null,
                };
                var id = workflow.Id;
                item.Click += async (_, _) => await OpenWorkflowAsync(id);
                items.Add(item);
            }

            if (items.Count == 0)
            {
                items.Add(new MenuItem { Header = "No saved workflows yet", IsEnabled = false });
            }

            menu.ItemsSource = items;
        };
        return menu;
    }

    private void SavePaneWidths()
    {
        _settings.PaletteWidth = Math.Round(_paletteColumn.ActualWidth);
        _settings.InspectorWidth = Math.Round(_inspectorColumn.ActualWidth);
        _settings.Save();
    }

    private void Wire()
    {
        _save.Click += async (_, _) => await SaveAsync();
        _newTab.Click += (_, _) => NewTab();
        _delete.Click += async (_, _) => await DeleteAsync();
        _runButton.Click += async (_, _) =>
        {
            if (_tab?.Running == true)
            {
                StopRun();
            }
            else
            {
                await RunAsync(null);
            }
        };
        _problems.Click += (_, _) =>
        {
            ShowPage("workflows");
            _canvas.ClearSelection();
            ShowSelection();
        };
        _schedules.Click += (_, _) => ShowPage("dashboard");
        _nodeTypes.Click += (_, _) => ShowSettings("plugins");
        _dataFolder.Click += async (_, _) =>
        {
            if (_backend is not null && TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
            {
                await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(_backend.Home));
            }
        };
        _webhooks.Click += async (_, _) =>
        {
            if (_backend?.WebhookBase is { } address && Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(address);
                SetStatus($"Copied {address}");
            }
        };
        _name.LostFocus += (_, _) => RenameWorkflow();
        _name.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                RenameWorkflow();
                _canvas.Focus();
            }
        };

        _palette.AddRequested += AddNode;
        _canvas.SelectionChanged += ShowSelection;
        _canvas.HoverTextChanged += text =>
        {
            _hover.Child = text is null ? null : Ui.Text(text, "small");
            _hover.IsVisible = text is not null;
        };
        _inspector.SelectNodeRequested += id =>
        {
            _canvas.Select(id);
            _canvas.CenterOn(id);
        };
        _inspector.OpenRunRequested += async id => await OpenRunAsync(id);
        _inspector.RunToHereRequested += async id => await RunAsync(id);
        _inspector.DeleteNodeRequested += _canvas.DeleteSelection;
        _inspector.NewCredentialRequested += (nodeId, slot, type) =>
        {
            var tab = _tab;
            ShowSettings("credentials");
            _pendingCredential = tab is null ? null : (tab, nodeId, slot);
            _credentialsPage?.OpenNew(type);
        };
        _navDashboard.Click += (_, _) => ShowPage("dashboard");
        _navWorkflows.Click += (_, _) => ShowPage("workflows");
        _navSettings.Click += (_, _) => ShowPage("settings");

        _validateTimer.Tick += (_, _) =>
        {
            _validateTimer.Stop();
            Validate();
        };
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        // NodeGraph starts with the window, shown or not (at sign-in it stays in the tray).
        Closing += OnClosing;
    }

    private void UpdateToolbar()
    {
        var tab = _tab;
        var issues = tab?.Issues ?? [];
        var errors = issues.Count(i => i.Severity == IssueSeverity.Error);
        var warnings = issues.Count - errors;
        var running = tab?.Running == true;
        _problems.Classes.Set("errors", errors > 0);
        _problems.Classes.Set("warnings", errors == 0 && warnings > 0);
        _problems.Content = Icons.Label(errors > 0 ? "circle-alert" : warnings > 0 ? "triangle-alert" : "circle-check",
            errors + warnings == 0 ? "No problems" : $"{Plural(errors, "error")}, {Plural(warnings, "warning")}", 12);
        _problems.IsVisible = tab is not null && _currentPage == "workflows";

        _runButton.Classes.Set("stop", running);
        _runButton.Content = running ? Icons.Label("square", "Stop", 14) : Icons.Label("play", "Run");
        _runButton.IsEnabled = tab is not null && (running || errors == 0);
        ToolTip.SetTip(_runButton, running ? "Stop the run" : errors > 0 ? "Fix the errors to run" : "Run the workflow (Ctrl+Enter)");

        _save.IsEnabled = tab is not null && !_saving;
        _newTab.IsEnabled = _backend is not null;
        _openTab.IsEnabled = _backend is not null;
        _delete.IsEnabled = !string.IsNullOrEmpty(tab?.Id);
        _name.IsEnabled = tab is not null;

        _empty.IsVisible = tab?.Graph is { Nodes.Count: 0 };
        _noTabs.IsVisible = tab is null && _backend is not null;
        var dirty = _tabs.Any(t => t.Dirty);
        Title = $"{(dirty ? "● " : "")}{(tab is null ? "NodeGraph" : tab.Name + " — NodeGraph")}";
        foreach (var each in _tabs)
        {
            each.Update(each == tab);
        }
    }

    /// <summary>Starts NodeGraph inside the app (loading and building plugins can take a moment), then reopens the tabs.</summary>
    private async Task StartBackendAsync()
    {
        SetStatus("Starting…");
        try
        {
            _backend = await Task.Run(() => Backend.StartAsync(_args));
        }
        catch (Exception e)
        {
            SetStatus($"NodeGraph couldn't start: {e.Message}", error: true);
            ShowFromTray();
            await Dialogs.ConfirmAsync(this, "NodeGraph couldn't start", e.Message, "OK");
            return;
        }

        _inspector.WebhookBase = _backend.WebhookBase;
        _credentialsPage = new CredentialsPage(_backend.Service);
        _credentialsPage.Changed += async () => await RefreshCredentialsAsync();
        _credentialsPage.Created += OnCredentialCreated;
        _pluginsPage = new PluginsPage(_backend.Service);
        _settingsPage = new SettingsPage(_credentialsPage, _pluginsPage);
        _dashboardPage = new DashboardPage(_backend.Service);
        _dashboardPage.NewWorkflowRequested += () =>
        {
            NewTab();
            ShowPage("workflows");
        };
        _dashboardPage.OpenWorkflowRequested += async id => await OpenFromDashboardAsync(id, null);
        _dashboardPage.OpenRunRequested += async (id, runId) => await OpenFromDashboardAsync(id, runId);
        _dashboardPage.WorkflowChanged += async id => await OnWorkflowChangedElsewhereAsync(id);
        _navDashboard.IsEnabled = true;
        _navSettings.IsEnabled = true;
        await RefreshCredentialsAsync();
        _registry = new NodeRegistry(_backend.NodeTypes());
        _palette.SetRegistry(_registry);
        // Plugins can add, update or remove node types while the app runs: refresh the palette when they change.
        _backend.Registry.Changed += _ => Dispatcher.UIThread.Post(RefreshNodeTypes);
        ShowBackendStatus();

        // Reopen the tabs from last time (the saved workflows that still exist), showing the one that was showing.
        var list = await RefreshWorkflowsAsync();
        var reopen = _settings.OpenWorkflowIds.Where(id => list.Any(w => w.Id == id)).Distinct().ToList();
        if (reopen.Count == 0 && (list.FirstOrDefault(w => w.Id == _settings.LastWorkflowId) ?? list.FirstOrDefault()) is { } first)
        {
            reopen.Add(first.Id);
        }

        foreach (var id in reopen)
        {
            await OpenWorkflowAsync(id, activate: false);
        }

        if (_tabs.Count == 0)
        {
            NewTab();
        }
        else
        {
            Activate(_tabs.FirstOrDefault(t => t.Id == _settings.LastWorkflowId) ?? _tabs[0]);
        }

        SetStatus("Ready");
        ShowPage("dashboard");
        _trayTimer.Start();
        await UpdateTrayAsync();
    }

    /// <summary>The status bar's webhook address, node type count and data folder.</summary>
    private void ShowBackendStatus()
    {
        if (_backend is null)
        {
            return;
        }

        var webhookWarning = _backend.WebhookNote is not null;
        _webhooks.Content = Icons.Label(webhookWarning ? "triangle-alert" : "webhook", _backend.WebhookBase ?? "Webhooks off", 12);
        _webhooks.Classes.Set("warn", webhookWarning);
        ToolTip.SetTip(_webhooks, (_backend.WebhookNote is { } note ? note + "\n" : "")
            + (_backend.WebhookBase is null ? "Webhooks aren't available." : $"Webhook URLs start with {_backend.WebhookBase}. Click to copy."));
        _webhooks.IsVisible = true;

        _nodeTypes.Content = Icons.Label("box", Plural(_registry?.All.Count ?? 0, "node type"), 12);
        ToolTip.SetTip(_nodeTypes, "Loaded node types, built in and from plugins. Open the plugins settings");
        _nodeTypes.IsVisible = _registry is not null;

        ToolTip.SetTip(_dataFolder, $"Data: {_backend.Home}\nClick to open the folder");
        _dataFolder.IsVisible = true;
    }

    /// <summary>Opens a workflow from the dashboard in its tab (opening one if needed), and optionally one of its runs.</summary>
    private async Task OpenFromDashboardAsync(string id, string? runId)
    {
        if (!await OpenWorkflowAsync(id))
        {
            return;
        }

        ShowPage("workflows");
        if (runId is not null)
        {
            await OpenRunAsync(runId);
        }
    }

    /// <summary>
    /// The dashboard changed a workflow (activated, duplicated, deleted): refresh the list, and reload its tab when it
    /// has no unsaved edits (otherwise saving reports the conflict), or close it when the workflow is gone.
    /// </summary>
    private async Task OnWorkflowChangedElsewhereAsync(string id)
    {
        if (_backend is null)
        {
            return;
        }

        var list = await RefreshWorkflowsAsync();
        if (_tabs.FirstOrDefault(t => t.Id == id) is { Dirty: false } tab)
        {
            if (list.Any(w => w.Id == id))
            {
                await ReloadAsync(tab);
            }
            else
            {
                RemoveTab(tab);
            }
        }

        await UpdateTrayAsync();
    }

    private void RefreshNodeTypes()
    {
        if (_backend is null)
        {
            return;
        }

        _registry = new NodeRegistry(_backend.NodeTypes());
        _palette.SetRegistry(_registry);

        // Re-create each tab's graph against the new node types, keeping the unsaved edits.
        foreach (var tab in _tabs)
        {
            var dirty = tab.Dirty;
            var graph = EditorGraph.Load(tab.Graph.ToDefinition(), _registry);
            tab.SetGraph(graph, () => OnGraphChanged(tab));
            tab.Dirty = dirty;
        }

        if (_tab is { } current)
        {
            var viewport = _canvas.Viewport;
            ShowTab(current);
            _canvas.Viewport = viewport;
            Validate();
        }

        _ = RefreshCredentialsAsync(); // plugins can add credential types too
        ShowBackendStatus();
        SetStatus($"Node types updated · {_registry.All.Count} node types");
    }

    private async Task<IReadOnlyList<WorkflowSummary>> RefreshWorkflowsAsync()
    {
        _workflowList = await _backend!.ListWorkflowsAsync();
        return _workflowList;
    }

    /// <summary>A new, unsaved workflow in a new tab.</summary>
    private void NewTab()
    {
        if (_registry is null)
        {
            return;
        }

        var tab = AddTab(EditorGraph.Empty(_registry));
        Activate(tab);
        ShowPage("workflows");
        _name.Focus();
        _name.SelectAll();
    }

    /// <summary>Shows a saved workflow's tab, opening it in a new tab first if it isn't open. False if it couldn't be read.</summary>
    private async Task<bool> OpenWorkflowAsync(string id, bool activate = true)
    {
        if (_backend is null || _registry is null)
        {
            return false;
        }

        if (_tabs.FirstOrDefault(t => t.Id == id) is { } open)
        {
            if (activate)
            {
                Activate(open);
                ShowPage("workflows");
            }

            return true;
        }

        try
        {
            var graph = EditorGraph.Load(await _backend.GetWorkflowAsync(id), _registry);
            var tab = AddTab(graph);
            tab.Runs = await _backend.ListRunsAsync(id);
            if (activate)
            {
                Activate(tab);
                ShowPage("workflows");
            }

            return true;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or IOException)
        {
            SetStatus(e.Message, error: true);
            return false;
        }
    }

    private WorkflowTab AddTab(EditorGraph graph)
    {
        var tab = new WorkflowTab(graph);
        tab.SetGraph(graph, () => OnGraphChanged(tab));
        tab.SelectRequested += () => Activate(tab);
        tab.CloseRequested += async () => await CloseTabAsync(tab);
        // Open a new tab next to the showing one.
        var index = _tab is null ? _tabs.Count : _tabs.IndexOf(_tab) + 1;
        _tabs.Insert(index, tab);
        _tabList.Children.Insert(index, tab.View);
        SaveOpenTabs();
        UpdateToolbar();
        return tab;
    }

    /// <summary>Switches the editor to a tab, keeping the zoom and pan of the one it leaves.</summary>
    private void Activate(WorkflowTab tab)
    {
        if (_tab == tab)
        {
            return;
        }

        RenameWorkflow(); // a half-typed name belongs to the tab being left
        if (_tab is not null)
        {
            _tab.Viewport = _canvas.Viewport;
        }

        ShowTab(tab);
        if (tab.Viewport is { } viewport)
        {
            _canvas.Viewport = viewport;
        }
        else
        {
            Dispatcher.UIThread.Post(_canvas.FitView, DispatcherPriority.Background);
        }

        if (tab.Issues.Count == 0 && (tab.Graph.Nodes.Count > 0 || !string.IsNullOrEmpty(tab.Id)))
        {
            Validate();
        }

        if (!string.IsNullOrEmpty(tab.Id))
        {
            _settings.LastWorkflowId = tab.Id;
            _settings.Save();
        }

        tab.View.BringIntoView();
    }

    /// <summary>Puts a tab's graph, issues and run on the canvas and inspector.</summary>
    private void ShowTab(WorkflowTab? tab)
    {
        _tab = tab;
        _canvas.IssuesByNode = IssuesByNode(tab?.Issues ?? []);
        _canvas.Run = tab?.Run;
        _canvas.Graph = tab?.Graph;
        _name.Text = tab?.Graph.Meta.Name;
        _inspector.SetIssues(tab?.Issues ?? []);
        _inspector.SetRun(tab?.Run, tab?.Runs ?? [], tab?.Running == true);
        ShowSelection();
        UpdateToolbar();
    }

    /// <summary>Closes a tab, asking first when it has unsaved changes; a run it started is stopped.</summary>
    private async Task CloseTabAsync(WorkflowTab tab)
    {
        if (tab.Dirty)
        {
            Activate(tab);
            if (!await Dialogs.ConfirmAsync(this, "Unsaved changes", $"Close \"{tab.Name}\" without saving your changes?", "Close without saving", danger: true))
            {
                return;
            }
        }

        if (tab.Running && tab.ActiveRunId is { } runId)
        {
            _backend?.CancelRun(runId);
        }

        RemoveTab(tab);
    }

    private void RemoveTab(WorkflowTab tab)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        tab.ActiveRunId = null; // stops following its run
        _tabs.RemoveAt(index);
        _tabList.Children.Remove(tab.View);
        if (_pendingCredential?.Tab == tab)
        {
            _pendingCredential = null;
        }

        if (_tab == tab)
        {
            _tab = null;
            var next = _tabs.Count == 0 ? null : _tabs[Math.Min(index, _tabs.Count - 1)];
            if (next is null)
            {
                ShowTab(null);
            }
            else
            {
                Activate(next);
            }
        }

        SaveOpenTabs();
        UpdateToolbar();
    }

    /// <summary>Reloads a saved tab from disk (it was changed elsewhere), keeping its place and view.</summary>
    private async Task ReloadAsync(WorkflowTab tab)
    {
        if (_backend is null || _registry is null || string.IsNullOrEmpty(tab.Id))
        {
            return;
        }

        try
        {
            var graph = EditorGraph.Load(await _backend.GetWorkflowAsync(tab.Id), _registry);
            tab.SetGraph(graph, () => OnGraphChanged(tab));
            tab.Dirty = false;
            tab.Issues = [];
            if (tab == _tab)
            {
                var viewport = _canvas.Viewport;
                ShowTab(tab);
                _canvas.Viewport = viewport;
                Validate();
            }
            else
            {
                UpdateToolbar();
            }
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or IOException)
        {
            SetStatus(e.Message, error: true);
        }
    }

    private void SaveOpenTabs()
    {
        _settings.OpenWorkflowIds = _tabs.Where(t => !string.IsNullOrEmpty(t.Id)).Select(t => t.Id).ToList();
        _settings.Save();
    }

    private void CycleTab(int step)
    {
        if (_tabs.Count > 1 && _tab is not null)
        {
            Activate(_tabs[(_tabs.IndexOf(_tab) + step + _tabs.Count) % _tabs.Count]);
        }
    }

    private void OnGraphChanged(WorkflowTab tab)
    {
        tab.Dirty = true;
        if (tab == _tab)
        {
            _validateTimer.Stop();
            _validateTimer.Start();
        }

        UpdateToolbar();
    }

    private void Validate()
    {
        if (_backend is not null && _tab is { } tab)
        {
            ShowIssues(tab, _backend.Validate(tab.Graph.ToDefinition()));
        }
    }

    private static Dictionary<string, List<ValidationIssue>> IssuesByNode(IEnumerable<ValidationIssue> issues) =>
        issues.Where(i => i.NodeId is not null).GroupBy(i => i.NodeId!).ToDictionary(g => g.Key, g => g.ToList());

    private void ShowIssues(WorkflowTab tab, IReadOnlyList<ValidationIssue> issues)
    {
        tab.Issues = issues.ToList();
        if (tab == _tab)
        {
            _canvas.IssuesByNode = IssuesByNode(tab.Issues);
            _canvas.InvalidateVisual();
            _inspector.SetIssues(tab.Issues);
        }

        UpdateToolbar();
    }

    private async Task SaveAsync()
    {
        if (_backend is null || _tab is not { } tab || _saving)
        {
            return;
        }

        RenameWorkflow();
        _saving = true;
        UpdateToolbar();
        try
        {
            var result = await _backend.SaveWorkflowAsync(tab.Graph.ToDefinition());
            tab.Graph.Meta = result.Workflow with { Nodes = [], Connections = [] };
            tab.Dirty = false;
            _settings.LastWorkflowId = result.Workflow.Id;
            SaveOpenTabs();
            await RefreshWorkflowsAsync();
            ShowIssues(tab, result.Issues);
            SetStatus($"Saved {tab.Name} · revision {result.Workflow.Revision}");
            if (tab == _tab)
            {
                ShowSelection(); // the workflow header shows the new id and revision
            }
        }
        catch (WorkflowConflictException e)
        {
            if (await Dialogs.ConfirmAsync(this, "Changed elsewhere",
                    $"{e.Message} Reload revision {e.CurrentRevision}? Your unsaved changes here will be lost.", "Reload"))
            {
                await ReloadAsync(tab);
            }
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            SetStatus($"Couldn't save: {e.Message}", error: true);
        }
        finally
        {
            _saving = false;
            UpdateToolbar();
        }
    }

    private async Task DeleteAsync()
    {
        if (_backend is null || _tab is not { } tab || string.IsNullOrEmpty(tab.Id))
        {
            return;
        }

        if (!await Dialogs.ConfirmAsync(this, "Delete workflow",
                $"Delete \"{tab.Name}\" and its run history? This can't be undone.", "Delete", danger: true))
        {
            return;
        }

        try
        {
            await _backend.DeleteWorkflowAsync(tab.Id);
            RemoveTab(tab);
            await RefreshWorkflowsAsync();
            SetStatus($"Deleted {tab.Name}");
            await UpdateTrayAsync();
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            SetStatus($"Couldn't delete: {e.Message}", error: true);
        }
    }

    /// <summary>
    /// Runs the showing tab's current state (saved or not); with a target, only that node and what it depends on.
    /// The run belongs to its tab: switching tabs while it goes keeps it going, and its tab shows it when you come back.
    /// </summary>
    private async Task RunAsync(string? targetNodeId)
    {
        if (_backend is null || _tab is not { } tab || tab.Running)
        {
            return;
        }

        var definition = tab.Graph.ToDefinition();
        JsonObject? values = null;
        if (WorkflowInputs.ForManualRun(definition) is { Count: > 0 } inputs)
        {
            tab.Running = true; // no second run while the form is open
            try
            {
                values = await RunInputs.AskAsync(this, definition.Id is { Length: > 0 } id ? id : $"unsaved:{tab.Name}", tab.Name, inputs);
            }
            finally
            {
                tab.Running = false;
            }

            if (values is null)
            {
                return;
            }
        }

        tab.Running = true;
        SetStatus(targetNodeId is null ? $"Running {tab.Name}…" : "Running to the selected node…");
        UpdateToolbar();
        try
        {
            var runId = await _backend.StartRunAsync(definition, targetNodeId, values);
            tab.ActiveRunId = runId;

            // Node badges update as the run goes.
            RunRecord? record;
            do
            {
                await Task.Delay(150);
                if (tab.ActiveRunId != runId)
                {
                    return;
                }

                record = await _backend.GetRunAsync(runId);
                if (record is not null)
                {
                    ShowRun(tab, record);
                }
            }
            while (record is null || record.Status is RunStatus.Queued or RunStatus.Running);

            var failedNode = record.Error?.NodeId is { } id ? record.Nodes.GetValueOrDefault(id)?.Name : null;
            var prefix = tab == _tab ? "Run" : $"{tab.Name}: run";
            SetStatus(record.Status switch
            {
                RunStatus.Succeeded => $"{prefix} succeeded · {RunFormat.Duration(record.DurationMs)}",
                RunStatus.Cancelled => $"{prefix} cancelled",
                _ => $"{prefix} failed{(failedNode is null ? "" : $" at {failedNode}")}: {record.Error?.Message ?? "unknown error"}",
            }, error: record.Status == RunStatus.Failed);

            if (!string.IsNullOrEmpty(tab.Id))
            {
                tab.Runs = await _backend.ListRunsAsync(tab.Id);
            }
        }
        catch (RunRefusedException e)
        {
            if (e.Issues.Count > 0)
            {
                ShowIssues(tab, e.Issues);
            }

            SetStatus($"Can't run: {e.Message}", error: true);
        }
        finally
        {
            tab.Running = false;
            if (tab == _tab)
            {
                _inspector.SetRun(tab.Run, tab.Runs, false);
            }

            UpdateToolbar();
        }
    }

    private void StopRun()
    {
        if (_tab?.ActiveRunId is { } runId)
        {
            _backend?.CancelRun(runId);
        }
    }

    private async Task OpenRunAsync(string runId)
    {
        if (_backend is null || _tab is not { } tab)
        {
            return;
        }

        if (await _backend.GetRunAsync(runId) is { } record)
        {
            tab.ActiveRunId = null;
            ShowRun(tab, record);
            SetStatus($"Showing the run from {record.StartedAt.ToLocalTime():g}");
        }
        else
        {
            SetStatus("That run is no longer stored.", error: true);
        }
    }

    private void ShowRun(WorkflowTab tab, RunRecord record)
    {
        tab.Run = record;
        if (tab == _tab)
        {
            _canvas.Run = record;
            _inspector.SetRun(record, tab.Runs, tab.Running);
        }
    }

    private void AddNode(NodeDescriptor descriptor, Point? at)
    {
        if (Graph is not { } graph)
        {
            return;
        }

        var node = graph.AddNode(descriptor, at ?? GraphCanvas.SnapPoint(_canvas.ViewCenter));
        _canvas.Select(node.Id);
        _canvas.Focus();
    }

    private void RenameWorkflow()
    {
        var name = _name.Text?.Trim();
        if (Graph is { } graph && !string.IsNullOrEmpty(name) && name != graph.Meta.Name)
        {
            graph.Meta = graph.Meta with { Name = name };
            graph.RaiseChanged();
        }
    }

    private void ShowSelection()
    {
        _inspector.Show(Graph, _canvas.SelectedNode);
        _inspector.SetIssues(_tab?.Issues ?? []);
        _inspector.SetRun(_tab?.Run, _tab?.Runs ?? [], _tab?.Running == true);
    }

    /// <summary>Switches between "dashboard", the editor ("workflows") and "settings".</summary>
    private void ShowPage(string page)
    {
        if (page != "settings")
        {
            _pendingCredential = null;
        }

        _currentPage = page;
        _navDashboard.Classes.Set("current", page == "dashboard");
        _navWorkflows.Classes.Set("current", page == "workflows");
        _navSettings.Classes.Set("current", page == "settings");
        _editorLeft.IsVisible = page == "workflows";
        _editorRight.IsVisible = page == "workflows";
        _page.Content = page switch
        {
            "settings" when _settingsPage is not null => _settingsPage,
            "dashboard" when _dashboardPage is not null => _dashboardPage,
            _ => _workspace,
        };

        if (page == "settings")
        {
            _settingsPage?.ShowSection(_settingsPage.Section); // refreshes credentials
        }
        else if (page == "workflows")
        {
            _canvas.Focus();
        }

        UpdateToolbar();
    }

    /// <summary>Opens settings at "credentials" or "plugins".</summary>
    private void ShowSettings(string section)
    {
        _settingsPage?.ShowSection(section);
        ShowPage("settings");
    }

    private async Task RefreshCredentialsAsync()
    {
        if (_backend is null)
        {
            return;
        }

        try
        {
            _inspector.SetCredentials(await _backend.Service.ListCredentialsAsync(), _backend.Service.CredentialTypes());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SetStatus($"Couldn't load credentials: {e.Message}", error: true);
        }
    }

    /// <summary>A credential made from a node's "+ New": go back to that node's tab and pick it for the node.</summary>
    private void OnCredentialCreated(Runtime.Storage.CredentialSummary credential)
    {
        if (_pendingCredential is not { } pending || !_tabs.Contains(pending.Tab) || pending.Tab.Graph.Find(pending.NodeId) is not { } node)
        {
            return;
        }

        Activate(pending.Tab);
        var credentials = new Dictionary<string, string>(node.Config.Credentials) { [pending.Slot] = credential.Id };
        pending.Tab.Graph.Update(node, node.Config with { Credentials = credentials });
        ShowPage("workflows");
        _canvas.Select(node.Id);
        _canvas.CenterOn(node.Id);
        SetStatus($"Created {credential.Name} and picked it for {node.Config.Name}");
    }

    private async void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (_currentPage != "workflows")
        {
            return;
        }

        var command = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (!command)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.S:
                e.Handled = true;
                await SaveAsync();
                break;
            case Key.Enter:
                e.Handled = true;
                await RunAsync(null);
                break;
            case Key.T:
                e.Handled = true;
                NewTab();
                break;
            case Key.W when _tab is { } tab:
                e.Handled = true;
                await CloseTabAsync(tab);
                break;
            case Key.Tab:
                e.Handled = true;
                CycleTab(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
                break;
        }
    }

    /// <summary>
    /// Closing the window keeps NodeGraph running in the tray (schedules and webhooks keep firing) or quits, as chosen
    /// the first time. Unsaved edits stay in the hidden window.
    /// </summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closing || e.CloseReason == WindowCloseReason.OSShutdown)
        {
            return; // quitting, or the computer is shutting down
        }

        e.Cancel = true;
        var action = _settings.CloseAction;
        if (action is null)
        {
            action = await Dialogs.ChooseAsync(this, "Keep NodeGraph running?",
                "Schedules and webhooks only run while NodeGraph is running. Keep it running in the system tray when you close the window?\n\n"
                + "You can change this from the tray icon's menu. If your desktop doesn't show tray icons, open NodeGraph again to bring this window back.",
                "Quit", "Keep running") switch
            {
                "Quit" => "quit",
                "Keep running" => "tray",
                _ => null,
            };
            if (action is null)
            {
                return;
            }

            _settings.CloseAction = action;
            _settings.Save();
            _keepRunning.IsChecked = action == "tray";
        }

        if (action == "tray")
        {
            Hide();
            return;
        }

        await QuitAsync();
    }

    private void SetStatus(string text, bool error = false)
    {
        _status.Text = text;
        _status.Classes.Set("error", error);
        ToolTip.SetTip(_status, text);
    }

    private static string Plural(int count, string word) => $"{count} {word}{(count == 1 ? "" : "s")}";
}

/// <summary>A square toolbar button with just an icon and a tooltip.</summary>
public sealed class IconButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    public IconButton(string icon, string tip)
    {
        Classes.Add("icon");
        Content = new IconView { Icon = icon, Size = 15 };
        ToolTip.SetTip(this, tip);
    }
}
