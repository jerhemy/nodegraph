using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime;
using NodeGraph.Workflows;

namespace NodeGraph.Desktop.Views;

/// <summary>
/// Every workflow at a glance: totals, then each workflow's triggers, Active switch, last run, recent runs and next
/// scheduled run, with Run, Duplicate and Delete. Refreshes every few seconds while it's showing.
/// </summary>
public sealed class DashboardPage : Border
{
    private const string Columns = "*,80,200,190,130,120";

    private readonly NodeGraphService _service;
    private readonly WrapPanel _tiles = new() { ItemSpacing = 12, LineSpacing = 12, Margin = new Thickness(0, 0, 0, 18) };
    private readonly StackPanel _rows = new();
    private readonly ContentControl _message = new();
    private readonly TextBox _search = new() { PlaceholderText = "Search workflows", Width = 260, BorderThickness = default, Background = Brushes.Transparent, Padding = new Thickness(0, 5) };
    private readonly Dictionary<string, Button> _filters = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Control _table;
    private readonly Control _emptyState;
    private Dashboard? _data;
    private string _filter = "all";
    private string _snapshot = "";
    private string? _busy;

    public DashboardPage(NodeGraphService service)
    {
        _service = service;

        var newButton = new Button { Classes = { "primary" }, Content = Icons.Label("file-plus", "New workflow"), VerticalAlignment = VerticalAlignment.Top };
        newButton.Click += (_, _) => NewWorkflowRequested?.Invoke();
        DockPanel.SetDock(newButton, Dock.Right);
        var header = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 16),
            Children = { newButton, new StackPanel { Spacing = 4, Children = { Ui.Text("Dashboard", "h1"), Ui.Text("Every workflow, its schedule and how its runs went. Refreshes every few seconds.", "muted") } } },
        };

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
        var filters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(12, 0, 0, 0) };
        foreach (var (key, label) in new[] { ("all", "All"), ("active", "Active"), ("inactive", "Inactive"), ("failing", "Failing") })
        {
            var button = new Button { Classes = { "nav" }, Content = label };
            button.Click += (_, _) =>
            {
                _filter = key;
                Render();
            };
            _filters[key] = button;
            filters.Children.Add(button);
        }

        _search.TextChanged += (_, _) => Render();
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10), Children = { search, filters } };

        var headings = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), Margin = new Thickness(16, 0, 16, 6) };
        var titles = new[] { "Workflow", "Active", "Last run", "Recent runs", "Next run", "" };
        for (var i = 0; i < titles.Length; i++)
        {
            var title = Ui.Text(titles[i].ToUpperInvariant(), "muted");
            title.FontSize = 10.5;
            title.FontWeight = FontWeight.SemiBold;
            Grid.SetColumn(title, i);
            headings.Children.Add(title);
        }

        _table = new StackPanel { Children = { controls, headings, new Border { Classes = { "card" }, Padding = default, ClipToBounds = true, Child = _rows } } };

        var create = new Button { Classes = { "primary" }, Content = Icons.Label("file-plus", "New workflow"), HorizontalAlignment = HorizontalAlignment.Center };
        create.Click += (_, _) => NewWorkflowRequested?.Invoke();
        _emptyState = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(24),
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new IconView { Icon = "workflow", Size = 28, Classes = { "muted" }, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = "No workflows yet", FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                    Ui.Text("Create one, add a trigger, and connect some nodes.", "muted"),
                    create,
                },
            },
        };

        Child = new ScrollViewer
        {
            Content = new StackPanel
            {
                MaxWidth = 1280,
                Margin = new Thickness(32, 24, 32, 48),
                Children = { header, _message, _tiles, _emptyState, _table },
            },
        };

        _timer.Tick += async (_, _) => await RefreshAsync();
        AttachedToVisualTree += async (_, _) =>
        {
            _snapshot = "";
            _timer.Start();
            await RefreshAsync();
        };
        DetachedFromVisualTree += (_, _) => _timer.Stop();
    }

    public event Action? NewWorkflowRequested;

    public event Action<string>? OpenWorkflowRequested;

    /// <summary>A run was clicked: the workflow's id and the run's id.</summary>
    public event Action<string, string>? OpenRunRequested;

    /// <summary>A workflow was activated, deactivated, duplicated or deleted here.</summary>
    public event Action<string>? WorkflowChanged;

    public async Task RefreshAsync()
    {
        try
        {
            _data = await _service.DashboardAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Notice($"Couldn't load the dashboard: {e.Message}", error: true);
            return;
        }

        Render();
    }

    private void Notice(string? text, bool error = false) =>
        _message.Content = text is null
            ? null
            : new Border { Classes = { error ? "run-error" : "notice" }, Margin = new Thickness(0, 0, 0, 14), Child = Ui.Text(text) };

    private void Render()
    {
        if (_data is null)
        {
            return;
        }

        foreach (var (key, button) in _filters)
        {
            button.Classes.Set("current", key == _filter);
        }

        var query = _search.Text?.Trim() ?? "";
        var shown = _data.Workflows
            .Where(w => query.Length == 0 || w.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || w.Triggers.Any(t => t.Detail?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
            .Where(w => _filter switch
            {
                "active" => w.Active,
                "inactive" => !w.Active,
                "failing" => w.LastRun?.Status == RunStatus.Failed,
                _ => true,
            })
            .OrderByDescending(w => w.Active)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Redraw only when something visible changed (times are shown to the minute), so clicks aren't lost.
        var snapshot = $"{_filter}|{query}|{_busy}|{DateTimeOffset.Now:yyyyMMddHHmm}|" + string.Join("|", _data.Workflows.Select(w =>
            $"{w.Id}:{w.Name}:{w.Active}:{w.Revision}:{w.RunningCount}:{w.LastRun?.Id}:{w.LastRun?.Status}:{w.RecentRuns.Count}:{w.NextRunAt}:{w.ErrorCount}"));
        if (snapshot == _snapshot)
        {
            return;
        }

        _snapshot = snapshot;
        RenderTiles(_data.Totals);

        _emptyState.IsVisible = _data.Workflows.Count == 0;
        _table.IsVisible = _data.Workflows.Count > 0;
        _rows.Children.Clear();
        if (shown.Count == 0)
        {
            var none = Ui.Text("No workflows match.", "muted");
            none.Margin = new Thickness(16, 14);
            _rows.Children.Add(none);
        }

        for (var i = 0; i < shown.Count; i++)
        {
            _rows.Children.Add(Row(shown[i], first: i == 0));
        }
    }

    private void RenderTiles(DashboardTotals totals)
    {
        _tiles.Children.Clear();
        _tiles.Children.Add(Tile("Workflows", totals.Workflows, null, null));
        _tiles.Children.Add(Tile("Active", totals.Active, totals.Workflows > 0 ? $"{totals.Workflows - totals.Active} inactive" : null, totals.Active > 0 ? "ok" : null));
        _tiles.Children.Add(Tile("Running now", totals.Running, null, totals.Running > 0 ? "accent" : null));
        _tiles.Children.Add(Tile("Runs, last 24 h", totals.RunsLast24h, totals.FailedLast24h > 0 ? $"{totals.FailedLast24h} failed" : "none failed", totals.FailedLast24h > 0 ? "danger" : null));
        _tiles.Children.Add(Tile("Last run failed", totals.Failing, totals.Failing > 0 ? "needs attention" : "all clear", totals.Failing > 0 ? "danger" : null));
    }

    private static Control Tile(string label, int value, string? detail, string? tone)
    {
        var number = new TextBlock { Text = value.ToString(), FontSize = 26, FontWeight = FontWeight.SemiBold };
        if (tone is not null)
        {
            number.Classes.Add("tone-" + tone);
        }

        var panel = new StackPanel { Spacing = 2, Children = { Ui.Text(label, "muted", "small"), number } };
        if (detail is not null)
        {
            panel.Children.Add(Ui.Text(detail, "muted", "small"));
        }

        return new Border { Classes = { "card" }, Width = 190, Padding = new Thickness(16, 12), Child = panel };
    }

    private Control Row(DashboardWorkflow w, bool first)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns) };
        var busy = _busy == w.Id;

        // Name, triggers, size and problems.
        var name = new Button { Classes = { "link" }, Content = new TextBlock { Text = w.Name, FontWeight = FontWeight.SemiBold, FontSize = 13.5 }, HorizontalAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(name, "Open in the editor");
        name.Click += (_, _) => OpenWorkflowRequested?.Invoke(w.Id);
        var meta = new List<Control>();
        if (w.Triggers.Count == 0)
        {
            meta.Add(Ui.Tag("No trigger", "warn"));
        }

        meta.AddRange(w.Triggers.Select(TriggerTag));
        meta.Add(Ui.Text($"{w.NodeCount} node{(w.NodeCount == 1 ? "" : "s")}", "muted", "small"));
        if (w.ErrorCount > 0)
        {
            meta.Add(Ui.Tag($"{w.ErrorCount} problem{(w.ErrorCount == 1 ? "" : "s")}", "danger"));
        }

        grid.Children.Add(new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 12, 0), Children = { name, Ui.Tags(meta) } });

        var active = new ToggleSwitch { IsChecked = w.Active, OnContent = null, OffContent = null, IsEnabled = !busy, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(active, w.Active ? "Active: schedules and webhooks fire" : w.ErrorCount > 0 ? "Fix the problems to activate" : "Inactive: only manual runs");
        active.IsCheckedChanged += async (_, _) => await SetActiveAsync(w, active.IsChecked == true);
        Grid.SetColumn(active, 1);
        grid.Children.Add(active);

        Control last;
        if (w.RunningCount > 0)
        {
            last = RunLink(w, w.RecentRuns.FirstOrDefault(), "running", "Running" + (w.RunningCount > 1 ? $" ({w.RunningCount})" : ""), null);
        }
        else if (w.LastRun is { } run)
        {
            last = RunLink(w, run, run.Status.ToString().ToLowerInvariant(), run.Status.ToString(),
                $"{run.Mode.ToString().ToLowerInvariant()} · {RunFormat.When(run.StartedAt)}" + (run.DurationMs is { } ms ? $" · {RunFormat.Duration(ms)}" : ""));
        }
        else
        {
            last = Ui.Text("Never run", "muted", "small");
        }

        last.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(last, 2);
        grid.Children.Add(last);

        // Recent runs: oldest on the left.
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        if (w.RecentRuns.Count == 0)
        {
            strip.Children.Add(Ui.Text("No runs", "muted", "small"));
        }

        foreach (var r in w.RecentRuns.Reverse())
        {
            var tick = new Border
            {
                Classes = { "tick", r.Status.ToString().ToLowerInvariant() },
                Width = 8,
                Height = 22,
                CornerRadius = new CornerRadius(2),
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            };
            ToolTip.SetTip(tick, $"{r.Status} · {r.Mode.ToString().ToLowerInvariant()} · {r.StartedAt.ToLocalTime():g}{(r.Error is null ? "" : "\n" + r.Error)}\nClick to show this run");
            tick.Tapped += (_, _) => OpenRunRequested?.Invoke(w.Id, r.Id);
            strip.Children.Add(tick);
        }

        Grid.SetColumn(strip, 3);
        grid.Children.Add(strip);

        var next = w.NextRunAt is { } at
            ? Ui.Text(Until(at), "small")
            : Ui.Text(w.Triggers.Any(t => t.Type == "core.schedule") ? "Inactive" : "—", "muted", "small");
        if (w.NextRunAt is { } when)
        {
            ToolTip.SetTip(next, when.ToLocalTime().ToString("F"));
        }

        next.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(next, 4);
        grid.Children.Add(next);

        var runNow = new Button { Classes = { "icon", "ghost" }, Content = new IconView { Icon = "play", Size = 15 }, IsEnabled = !busy && w.ErrorCount == 0 };
        ToolTip.SetTip(runNow, w.ErrorCount > 0 ? "Fix the problems to run" : "Run now (saved version)");
        runNow.Click += async (_, _) => await RunAsync(w);
        var duplicate = new Button { Classes = { "icon", "ghost" }, Content = new IconView { Icon = "copy", Size = 15 }, IsEnabled = !busy };
        ToolTip.SetTip(duplicate, "Duplicate");
        duplicate.Click += async (_, _) => await DuplicateAsync(w);
        var delete = new Button { Classes = { "icon", "ghost", "danger" }, Content = new IconView { Icon = "trash-2", Size = 15 }, IsEnabled = !busy };
        ToolTip.SetTip(delete, "Delete");
        delete.Click += async (_, _) => await DeleteAsync(w);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { runNow, duplicate, delete } };
        Grid.SetColumn(actions, 5);
        grid.Children.Add(actions);

        var row = new Border
        {
            Padding = new Thickness(16, 12),
            BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0),
            Classes = { "dash-row" },
            Child = grid,
        };
        if (w.Active)
        {
            row.Classes.Add("active");
        }

        return row;
    }

    private Control RunLink(DashboardWorkflow w, RunSummary? run, string state, string label, string? details)
    {
        var content = new StackPanel
        {
            Spacing = 2,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Ui.Dot(state), Ui.Text(label, "strong") } } },
        };
        if (details is not null)
        {
            content.Children.Add(Ui.Text(details, "muted", "small"));
        }

        if (run is null)
        {
            return content;
        }

        var button = new Button { Classes = { "link" }, Content = content, HorizontalAlignment = HorizontalAlignment.Left };
        button.Classes.Add("plain-link");
        ToolTip.SetTip(button, (run.Error is null ? "" : run.Error + "\n") + "Show this run");
        button.Click += (_, _) => OpenRunRequested?.Invoke(w.Id, run.Id);
        return button;
    }

    private static Control TriggerTag(DashboardTrigger trigger)
    {
        var (icon, label) = trigger.Type switch
        {
            "core.schedule" => ("clock", trigger.Detail ?? "Schedule"),
            "core.webhook" => ("webhook", trigger.Detail is { } d ? $"{d.Split(' ')[0]} …/{d.Split('/')[^1]}" : "Webhook"),
            "core.manual-trigger" => ("hand", "Manual"),
            _ => ("workflow", trigger.Name),
        };
        var tag = Ui.Tag(label, null, icon, $"{trigger.Name}{(trigger.Detail is null ? "" : ": " + trigger.Detail)}{(trigger.Disabled ? " (disabled)" : "")}");
        if (trigger.Disabled)
        {
            tag.Opacity = 0.5;
        }

        return tag;
    }

    private static string Until(DateTimeOffset at)
    {
        var seconds = (at - DateTimeOffset.Now).TotalSeconds;
        return seconds switch
        {
            < 60 => "in under a minute",
            < 3600 => $"in {Math.Round(seconds / 60)} min",
            < 86_400 => $"in {Math.Round(seconds / 3600)} h",
            _ => at.ToLocalTime().ToString("g"),
        };
    }

    private async Task ActAsync(DashboardWorkflow w, Func<Task<string?>> work)
    {
        _busy = w.Id;
        Render();
        try
        {
            if (await work() is { } message)
            {
                Notice(message);
            }

            WorkflowChanged?.Invoke(w.Id);
        }
        catch (RunRefusedException e)
        {
            Notice(e.Issues.Count > 0 ? $"{e.Message} {string.Join(" ", e.Issues.Select(i => i.Message))}" : e.Message, error: true);
        }
        catch (Exception e) when (e is WorkflowConflictException or KeyNotFoundException or IOException or UnauthorizedAccessException)
        {
            Notice(e.Message, error: true);
        }
        finally
        {
            _busy = null;
            _snapshot = "";
            await RefreshAsync();
        }
    }

    private Task SetActiveAsync(DashboardWorkflow w, bool active) => active == w.Active
        ? Task.CompletedTask
        : ActAsync(w, async () =>
        {
            await _service.SetActiveAsync(w.Id, active);
            return $"{w.Name} is now {(active ? "active" : "inactive")}.";
        });

    private async Task RunAsync(DashboardWorkflow w)
    {
        JsonObject? values = null;
        if (await _service.GetWorkflowAsync(w.Id) is { } definition
            && WorkflowInputs.ForManualRun(definition) is { Count: > 0 } inputs)
        {
            if (TopLevel.GetTopLevel(this) is not Window owner
                || await RunInputs.AskAsync(owner, w.Id, w.Name, inputs) is not { } given)
            {
                return;
            }

            values = given;
        }

        await ActAsync(w, async () =>
        {
            var workflow = await _service.GetWorkflowAsync(w.Id) ?? throw new KeyNotFoundException("That workflow no longer exists.");
            await _service.StartRunAsync(workflow, new RunRequest { Payload = values });
            return $"Started a run of {w.Name}.";
        });
    }

    private Task DuplicateAsync(DashboardWorkflow w) => ActAsync(w, async () =>
    {
        var source = await _service.GetWorkflowAsync(w.Id) ?? throw new KeyNotFoundException("That workflow no longer exists.");
        var copy = await _service.SaveWorkflowAsync(source with { Id = "", Revision = 0, Active = false, Name = $"{source.Name} (copy)" });
        return $"Created {copy.Workflow.Name}.";
    });

    private async Task DeleteAsync(DashboardWorkflow w)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner
            || !await Dialogs.ConfirmAsync(owner, "Delete workflow", $"Delete \"{w.Name}\" and its run history? This can't be undone.", "Delete", danger: true))
        {
            return;
        }

        await ActAsync(w, async () =>
        {
            await _service.DeleteWorkflowAsync(w.Id);
            return $"Deleted {w.Name}.";
        });
    }
}
