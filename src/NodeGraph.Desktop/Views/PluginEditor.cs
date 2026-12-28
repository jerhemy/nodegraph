using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NodeGraph.Runtime;
using NodeGraph.Runtime.Plugins;

namespace NodeGraph.Desktop.Views;

/// <summary>
/// Edits a single-file plugin: its source (errors underlined as you type, completion and hover, all against this
/// app's NodeGraph SDK), Save (which rebuilds it straight away), and the build's state and the problems underneath,
/// each a link to its line. A new plugin starts from a template and gets its name on first save.
/// </summary>
public sealed class PluginEditor : Border
{
    private readonly NodeGraphService _service;
    private readonly CodeEditor _code = new();
    private readonly TextBox _name = new() { Classes = { "title" }, Width = 220, FontSize = 15, PlaceholderText = "plugin-name" };
    private readonly TextBlock _fileName = new() { Classes = { "muted", "small" }, VerticalAlignment = VerticalAlignment.Center };
    private readonly ContentControl _state = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _save = new() { Classes = { "primary" }, Content = Icons.Label("save", "Save & build", 14) };
    private readonly Button _delete = new() { Classes = { "icon", "danger" }, Content = new IconView { Icon = "trash-2", Size = 15 } };
    private readonly StackPanel _problems = new() { Spacing = 4 };
    private readonly StackPanel _live = new() { Spacing = 4 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly DispatcherTimer _analyze = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private IReadOnlyList<CodeDiagnostic> _liveDiagnostics = [];
    private int _analysis;
    private string _savedText;
    private string _lastSnapshot = "";
    private string _templateFor;

    /// <summary>Edits the plugin <paramref name="name"/>, or a new one from the template when it is null.</summary>
    public PluginEditor(NodeGraphService service, string? name)
    {
        _service = service;
        var plugins = service.Plugins;
        IsNew = name is null;
        Name = name ?? plugins.UnusedName("my-plugin");
        _savedText = IsNew ? "" : plugins.ReadSource(Name) ?? "";
        _templateFor = Name;
        _code.Text = IsNew ? plugins.Template(Name) : _savedText;
        _name.Text = Name;
        _name.IsReadOnly = !IsNew;
        _name.IsVisible = IsNew;
        _delete.IsVisible = !IsNew;
        ToolTip.SetTip(_save, "Save and rebuild (Ctrl+S)");
        ToolTip.SetTip(_delete, "Delete plugin");

        var back = new Button { Classes = { "link" }, Content = Icons.Label("arrow-left", "Plugins", 13), HorizontalAlignment = HorizontalAlignment.Left };
        back.Click += async (_, _) => await CloseAsync();

        var external = new Button { Content = Icons.Label("folder-open", "Show in folder", 14) };
        ToolTip.SetTip(external, "Open the plugins folder, e.g. to edit this file in your IDE");
        external.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
            {
                await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(plugins.PluginsDirectory));
            }
        };

        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _name, _fileName, _state } };
        if (!IsNew)
        {
            title.Children.Insert(0, new TextBlock { Text = Name, FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { external, _delete, _save } };
        DockPanel.SetDock(actions, Dock.Right);
        var header = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 12),
            Children = { back, new DockPanel { Children = { actions, title } } },
        };
        DockPanel.SetDock(header, Dock.Top);

        var problems = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(12, 10),
            Margin = new Thickness(0, 12, 0, 0),
            MaxHeight = 220,
            Child = new ScrollViewer { Content = new StackPanel { Spacing = 8, Children = { _problems, _live } } },
        };
        DockPanel.SetDock(problems, Dock.Bottom);

        Child = new DockPanel
        {
            Margin = new Thickness(24, 16, 24, 20),
            Children = { header, problems, _code },
        };

        _name.TextChanged += (_, _) =>
        {
            FollowName();
            UpdateFileName();
        };
        _code.TextChanged += () =>
        {
            UpdateDirty();
            _analyze.Stop();
            _analyze.Start();
        };
        _analyze.Tick += async (_, _) =>
        {
            _analyze.Stop();
            await AnalyzeAsync();
        };
        _code.CompletionProvider = (text, position, ct) => plugins.Language.CompletionsAsync(AnalysisName, text, position, ct);
        _code.HoverProvider = (text, position, ct) => plugins.Language.HoverAsync(AnalysisName, text, position, ct);
        _save.Click += async (_, _) => await SaveAsync();
        _delete.Click += async (_, _) => await DeleteAsync();
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.S && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
            {
                e.Handled = true;
                await SaveAsync();
            }
        }, RoutingStrategies.Tunnel);

        _timer.Tick += (_, _) => RefreshStatus();
        AttachedToVisualTree += (_, _) =>
        {
            RefreshStatus(force: true);
            _timer.Start();
            _ = AnalyzeAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _timer.Stop();
            _analyze.Stop();
        };
        UpdateFileName();
        RefreshStatus(force: true);
    }

    /// <summary>The plugin's name; for a new one, what it will be saved as.</summary>
    public new string Name { get; private set; }

    /// <summary>Not saved yet (a new plugin).</summary>
    public bool IsNew { get; private set; }

    public bool Dirty => IsNew || _code.Text != _savedText;

    /// <summary>Focuses the name box of a new plugin, otherwise the code.</summary>
    public void FocusCode()
    {
        if (IsNew)
        {
            _name.Focus();
            _name.SelectAll();
        }
        else
        {
            _code.FocusEditor();
        }
    }

    /// <summary>The editor wants to go back to the plugin list (after asking about unsaved changes).</summary>
    public event Action? Closed;

    /// <summary>The source as it stands in the editor (tests use it).</summary>
    internal string Text
    {
        get => _code.Text;
        set => _code.Text = value;
    }

    /// <summary>While a new plugin's template is untouched, it follows the name (its node type ids start with it).</summary>
    private void FollowName()
    {
        var typed = _name.Text?.Trim() ?? "";
        if (IsNew && typed != _templateFor && PluginSource.IsValidName(typed) && _code.Text == _service.Plugins.Template(_templateFor))
        {
            _templateFor = typed;
            _code.Text = _service.Plugins.Template(typed);
        }
    }

    public async Task SaveAsync()
    {
        FollowName(); // TextChanged comes later than the typing
        var plugins = _service.Plugins;
        var name = IsNew ? _name.Text?.Trim() ?? "" : Name;
        if (!PluginSource.IsValidName(name))
        {
            ShowMessage("Give the plugin a name of letters, digits, '-', '_' or '.', starting with a letter or digit.", error: true);
            _name.Focus();
            return;
        }

        if (IsNew && (File.Exists(plugins.SourcePath(name)) || plugins.Get(name) is not null))
        {
            ShowMessage($"There's already a plugin called {name}. Pick another name.", error: true);
            _name.Focus();
            return;
        }

        try
        {
            var text = _code.Text;
            await Task.Run(() => plugins.SaveSource(name, text));
            _savedText = text;
            if (IsNew)
            {
                IsNew = false;
                Name = name;
                _name.IsReadOnly = true;
                _delete.IsVisible = true;
            }

            UpdateFileName();
            UpdateDirty();
            Saved?.Invoke();
            RefreshStatus(force: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowMessage($"Couldn't save: {e.Message}", error: true);
        }
    }

    /// <summary>Saved (the plugin list should show it).</summary>
    public event Action? Saved;

    /// <summary>Goes back to the list, asking first about unsaved changes. False if the user chose to stay.</summary>
    public async Task<bool> CloseAsync()
    {
        var changed = IsNew ? _code.Text != _service.Plugins.Template(_templateFor) : _code.Text != _savedText;
        if (changed && TopLevel.GetTopLevel(this) is Window window
            && !await Dialogs.ConfirmAsync(window, "Unsaved changes", $"Discard your changes to {(IsNew ? "this new plugin" : Name)}?", "Discard", danger: true))
        {
            return false;
        }

        Closed?.Invoke();
        return true;
    }

    private async Task DeleteAsync()
    {
        if (IsNew || TopLevel.GetTopLevel(this) is not Window window
            || !await Dialogs.ConfirmAsync(window, "Delete plugin", $"Delete {Name}.cs? Its nodes stop working in any workflow that uses them. This can't be undone.", "Delete", danger: true))
        {
            return;
        }

        try
        {
            _service.Plugins.DeleteSource(Name);
            Saved?.Invoke();
            Closed?.Invoke();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"Couldn't delete: {e.Message}", error: true);
        }
    }

    private void UpdateFileName()
    {
        var name = IsNew ? _name.Text?.Trim() : Name;
        _fileName.Text = string.IsNullOrEmpty(name) ? "" : $"{name}.cs{(IsNew ? " · not saved yet" : "")}";
        ToolTip.SetTip(_fileName, string.IsNullOrEmpty(name) ? null : _service.Plugins.SourcePath(name));
    }

    private void UpdateDirty() => _save.Classes.Set("dirty", Dirty);

    /// <summary>The build's state, and its errors and warnings as links to their lines. Redrawn only when they change.</summary>
    private void RefreshStatus(bool force = false)
    {
        var status = IsNew ? null : _service.Plugins.Get(Name);
        var snapshot = status is null ? (IsNew ? "new" : "none")
            : $"{status.State}:{status.BuiltAt}:{status.LoadedAt}:{status.Message}:{status.Diagnostics.Count}:{string.Join(",", status.NodeTypes)}";
        if (!force && snapshot == _lastSnapshot)
        {
            return;
        }

        _lastSnapshot = snapshot;
        _problems.Children.Clear();
        _timer.Interval = TimeSpan.FromMilliseconds(status?.State == "building" ? 700 : 2000);

        if (status is null)
        {
            _state.Content = IsNew ? Ui.Tag("New", "accent") : Ui.Tag("Not found", "warn");
            _problems.Children.Add(Ui.Text(IsNew
                ? "Name the plugin and save: NodeGraph builds it and its nodes appear in the Nodes pane. Errors show up here."
                : "This plugin's file isn't in the plugins folder any more.", "muted", "small"));
            return;
        }

        var (label, tone) = status.State switch
        {
            "loaded" => ("Loaded", "ok"),
            "needsApproval" => ("Needs approval", "warn"),
            "building" => ("Building…", "accent"),
            "built" => ("Built", "ok"),
            "failed" => ("Failed", "danger"),
            "removed" => ("Removed", "warn"),
            _ => (status.State, "warn"),
        };
        _state.Content = Ui.Tag(label, tone, status.State == "building" ? "loader-circle" : null);

        if (status.State == "loaded")
        {
            _problems.Children.Add(Ui.Text(status.NodeTypes.Count == 0
                ? "Built and loaded, but it has no [Node] classes."
                : $"Built and loaded: {string.Join(", ", status.NodeTypes)}.", "muted", "small"));
        }
        else if (status.State == "needsApproval")
        {
            var unapproved = status.Packages.Where(p => !p.Approved).Select(p => $"{p.Id} {p.Version}").ToList();
            var approve = new Button { Classes = { "primary" }, Content = Icons.Label("shield-check", "Approve & build", 14), HorizontalAlignment = HorizontalAlignment.Left };
            approve.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is Window window && await Dialogs.ConfirmAsync(window, "Approve packages",
                        $"Download and use {string.Join(", ", unapproved)} from NuGet for {Name}?", "Approve & build"))
                {
                    _service.Plugins.Approve(Name);
                    RefreshStatus(force: true);
                }
            };
            _problems.Children.Add(Ui.Text($"Its NuGet packages need your approval before anything is downloaded: {string.Join(", ", unapproved)}.", "muted", "small"));
            _problems.Children.Add(approve);
        }
        else if (status.Message is { Length: > 0 } message && status.State != "building")
        {
            _problems.Children.Add(Ui.Text(message, status.State == "failed" ? "error" : "muted", "small"));
        }
        else if (status.State == "building")
        {
            _problems.Children.Add(Ui.Text("Building… the first build of a plugin can take a little while.", "muted", "small"));
        }

        // The build's compiler errors are also found as you type (listed below); show the ones that aren't, such as
        // restore errors, or anything the build saw differently.
        var live = _liveDiagnostics.Select(d => (d.Line, d.Code)).ToHashSet();
        var buildOnly = status.Diagnostics.Where(d => d.Line is null || !live.Contains((d.Line.Value, d.Code))).ToList();
        if (buildOnly.Count > 0 && _liveDiagnostics.Count > 0)
        {
            _problems.Children.Add(Ui.Text("From the last build:", "muted", "small"));
        }

        foreach (var d in buildOnly.OrderBy(d => d.Severity == "error" ? 0 : 1).ThenBy(d => d.Line ?? 0))
        {
            _problems.Children.Add(Problem(d.Severity == "error", d.Line, d.Column, d.Code, d.Message));
        }
    }

    /// <summary>The name the language service knows this plugin by (a new one's packages were never built).</summary>
    private string AnalysisName => !IsNew ? Name : _name.Text?.Trim() is { } typed && PluginSource.IsValidName(typed) ? typed : "new-plugin";

    /// <summary>Checks the text as it stands (off the UI thread); the result is used only if the text hasn't changed since.</summary>
    private async Task AnalyzeAsync()
    {
        var text = _code.Text;
        var name = AnalysisName;
        var version = ++_analysis;
        IReadOnlyList<CodeDiagnostic> diagnostics;
        try
        {
            diagnostics = await Task.Run(() => _service.Plugins.Language.DiagnosticsAsync(name, text));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _live.Children.Clear();
            _live.Children.Add(Ui.Text($"Couldn't check the code as you type: {e.Message}", "muted", "small"));
            return;
        }

        if (version != _analysis || text != _code.Text)
        {
            return;
        }

        _liveDiagnostics = diagnostics;
        _code.SetDiagnostics(diagnostics, text);
        RenderLive();
        RefreshStatus(force: true);
    }

    private void RenderLive()
    {
        _live.Children.Clear();
        var errors = _liveDiagnostics.Count(d => d.Severity == "error");
        var warnings = _liveDiagnostics.Count - errors;
        _live.Children.Add(Ui.Text(
            errors + warnings == 0 ? "No problems found as you type."
            : $"As you type: {Count(errors, "error")}{(warnings > 0 ? $", {Count(warnings, "warning")}" : "")}.",
            "muted", "small"));
        foreach (var d in _liveDiagnostics.Take(200))
        {
            _live.Children.Add(Problem(d.Severity == "error", d.Line, d.Column, d.Code, d.Message));
        }

        static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
    }

    /// <summary>One problem; with a line, a link that puts the caret there.</summary>
    private Control Problem(bool error, int? line, int? column, string? code, string message)
    {
        var text = $"{(line is { } l ? $"Line {l}{(column is { } col ? $", col {col}" : "")}: " : "")}{(code is null ? "" : code + " ")}{message}";
        var row = new DockPanel
        {
            Children =
            {
                Docked(new IconView { Icon = error ? "circle-alert" : "triangle-alert", Size = 13, Classes = { error ? "error" : "warn" }, Margin = new Thickness(0, 2, 6, 0), VerticalAlignment = VerticalAlignment.Top }, Dock.Left),
                Ui.Text(text, error ? "error" : "warn", "small"),
            },
        };
        if (line is not { } target)
        {
            return row;
        }

        var link = new Button { Classes = { "link", "plain-link" }, Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(link, "Go to the line");
        link.Click += (_, _) => _code.GoTo(target, column ?? 1);
        return link;
    }

    private void ShowMessage(string text, bool error)
    {
        _lastSnapshot = "";
        _problems.Children.Clear();
        _problems.Children.Add(Ui.Text(text, error ? "error" : "muted", "small"));
    }

    private static T Docked<T>(T control, Dock dock) where T : Control
    {
        DockPanel.SetDock(control, dock);
        return control;
    }
}
