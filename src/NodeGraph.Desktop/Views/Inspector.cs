using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NodeGraph.Abstractions;
using NodeGraph.Desktop.Canvas;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;

namespace NodeGraph.Desktop.Views;

/// <summary>
/// The right-hand panel. With a node selected: its name, problems, last run, parameters, inputs and settings.
/// With nothing selected: the workflow's settings, problems, run history and tips. Like the web editor's inspector.
/// </summary>
public sealed class Inspector : Border
{
    private const int MaxItemsShown = 50;
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    private readonly ContentControl _header = new();
    private readonly StackPanel _body = new() { Margin = new Thickness(14, 4, 14, 24) };
    private readonly StackPanel _issues = new() { Spacing = 6 };
    private readonly StackPanel _run = new();

    private EditorGraph? _graph;
    private EditorNode? _node;
    private IReadOnlyList<ValidationIssue> _allIssues = [];
    private RunRecord? _runRecord;
    private IReadOnlyList<RunSummary> _runs = [];
    private bool _running;

    public Inspector()
    {
        Classes.Add("panel");
        BorderThickness = new Thickness(1, 0, 0, 0);
        var header = new Border { Classes = { "divider" }, Padding = new Thickness(12, 10), Child = _header };
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(new ScrollViewer { Content = _body });
        Child = root;
    }

    /// <summary>The address webhook URLs start with (e.g. http://this-pc:5180), shown in the workflow settings.</summary>
    public string? WebhookBase { get; set; }

    public event Action<string>? SelectNodeRequested;

    public event Action<string>? OpenRunRequested;

    public event Action<string>? RunToHereRequested;

    public event Action? DeleteNodeRequested;

    /// <summary>"+ New" next to a credential picker: the node, the slot, and the credential type to create.</summary>
    public event Action<string, string, string>? NewCredentialRequested;

    /// <summary>Saved credentials (no secrets), for the nodes' credential pickers.</summary>
    public IReadOnlyList<Runtime.Storage.CredentialSummary> Credentials { get; private set; } = [];

    public IReadOnlyList<CredentialTypeDescriptor> CredentialTypes { get; private set; } = [];

    /// <summary>Updates the credentials the pickers offer, redrawing the panel when a node is showing.</summary>
    public void SetCredentials(IReadOnlyList<Runtime.Storage.CredentialSummary> credentials, IReadOnlyList<CredentialTypeDescriptor> types)
    {
        Credentials = credentials;
        CredentialTypes = types;
        if (_node?.Descriptor?.Credentials.Count > 0)
        {
            Rebuild();
        }
    }

    /// <summary>
    /// A credential slot: a picker of saved credentials of the right type, "(none)" when it's optional, a warning
    /// when the chosen one is gone, and "+ New" to create one.
    /// </summary>
    private Control CredentialPicker(EditorNode node, CredentialDescriptor slot)
    {
        var typeName = CredentialTypes.FirstOrDefault(t => t.Type == slot.CredentialType)?.DisplayName ?? slot.CredentialType;
        var options = Credentials.Where(c => c.Type == slot.CredentialType).ToList();
        node.Config.Credentials.TryGetValue(slot.Slot, out var current);
        var missing = !string.IsNullOrEmpty(current) && options.All(c => c.Id != current);

        var items = new List<ComboBoxItem> { new() { Content = slot.Required ? "Choose a credential" : "(none)", Tag = "" } };
        items.AddRange(options.Select(c => new ComboBoxItem { Content = c.Source == "file" ? $"{c.Name} (credentials.json)" : c.Name, Tag = c.Id }));
        if (missing)
        {
            items.Add(new ComboBoxItem { Content = $"Missing: {current}", Tag = current });
        }

        var combo = new ComboBox
        {
            ItemsSource = items,
            SelectedItem = items.FirstOrDefault(i => (string?)i.Tag == (current ?? "")) ?? items[0],
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not ComboBoxItem { Tag: string id } || id == (current ?? ""))
            {
                return;
            }

            var credentials = new Dictionary<string, string>(node.Config.Credentials);
            if (id.Length == 0)
            {
                credentials.Remove(slot.Slot);
            }
            else
            {
                credentials[slot.Slot] = id;
            }

            current = id;
            Apply(node.Config with { Credentials = credentials }, rebuild: true);
        };

        var add = new Button { Classes = { "link" }, Content = "+ New", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        ToolTip.SetTip(add, $"Create a {typeName} credential and use it here");
        add.Click += (_, _) => NewCredentialRequested?.Invoke(node.Id, slot.Slot, slot.CredentialType);
        DockPanel.SetDock(add, Dock.Right);

        var hint = missing
            ? "The chosen credential doesn't exist any more. Pick another, or create one."
            : options.Count == 0 ? $"No {typeName} credentials yet: create one with + New." : null;
        var field = Ui.Field(typeName + (slot.Required ? " *" : ""), new DockPanel { Children = { add, combo } }, hint, slot.Slot);
        if (missing && field is StackPanel panel && panel.Children[^1] is TextBlock text)
        {
            text.Classes.Add("warn");
        }

        return field;
    }

    /// <summary>Shows a node (or the workflow when <paramref name="node"/> is null), rebuilding the whole panel.</summary>
    public void Show(EditorGraph? graph, EditorNode? node)
    {
        _graph = graph;
        _node = node;
        Rebuild();
    }

    /// <summary>Updates the problems in place, keeping focus in whatever field is being edited.</summary>
    public void SetIssues(IReadOnlyList<ValidationIssue> issues)
    {
        _allIssues = issues;
        RenderIssues();
    }

    /// <summary>Updates the run shown (and the history) in place.</summary>
    public void SetRun(RunRecord? run, IReadOnlyList<RunSummary> runs, bool running)
    {
        _runRecord = run;
        _runs = runs;
        _running = running;
        RenderRun();
    }

    private void Rebuild()
    {
        _body.Children.Clear();
        if (_graph is null)
        {
            _header.Content = Ui.Text("Not connected", "strong");
            _body.Children.Add(Ui.Hint("Enter your NodeGraph server's address at the top right and connect."));
            return;
        }

        if (_node is null)
        {
            BuildWorkflow(_graph);
        }
        else
        {
            BuildNode(_graph, _node);
        }

        RenderIssues();
        RenderRun();
    }

    private void BuildWorkflow(EditorGraph graph)
    {
        var meta = graph.Meta;
        _header.Content = new StackPanel
        {
            Children =
            {
                Ui.Text("Workflow", "strong"),
                Ui.Text(string.IsNullOrEmpty(meta.Id) ? "Not saved yet" : $"{meta.Id} · revision {meta.Revision}", "muted", "small"),
            },
        };

        var timezone = TimezonePicker.Create(meta.Settings.Timezone, $"This computer's ({LocalZone()})", value =>
        {
            graph.Meta = graph.Meta with { Settings = graph.Meta.Settings with { Timezone = value } };
            graph.RaiseChanged();
        });
        _body.Children.Add(new Border { Height = 12 });
        _body.Children.Add(Ui.Field("Timezone", timezone, "Used by Schedule triggers that don't set their own."));

        var active = new CheckBox { Content = "Active", IsChecked = meta.Active };
        active.IsCheckedChanged += (_, _) =>
        {
            graph.Meta = graph.Meta with { Active = active.IsChecked == true };
            graph.RaiseChanged();
        };
        _body.Children.Add(active);
        _body.Children.Add(Ui.Hint($"When active and saved, Schedule triggers fire on their cron and Webhook triggers answer at {WebhookBase}/hooks/{(string.IsNullOrEmpty(meta.Id) ? "<id>" : meta.Id)}/<path>, while NodeGraph is open."));

        _body.Children.Add(Ui.H4("Problems"));
        _body.Children.Add(_issues);
        _body.Children.Add(_run);

        _body.Children.Add(Ui.H4("Tips"));
        foreach (var tip in new[]
        {
            "Drag nodes from the left, or click one to add it.",
            "Drag from an output dot to an input dot to connect. Links between types that don't fit are refused.",
            "Square handles receive all items at once; round ones get one item at a time.",
            "Run executes the editor's current state, saved or not. Select a node to see its output.",
            "Expressions: {{ $json.field }}, {{ $('Node').item.json.x }}.",
            "Ctrl+S saves, Ctrl+Enter runs, F fits the view. Delete removes the selection. Drag empty space to pan, scroll to zoom.",
        })
        {
            var line = Ui.Text("•  " + tip, "muted");
            line.Margin = new Thickness(0, 0, 0, 4);
            _body.Children.Add(line);
        }
    }

    private void BuildNode(EditorGraph graph, EditorNode node)
    {
        var descriptor = node.Descriptor;
        var name = new TextBox { Text = node.Config.Name, Classes = { "title" }, FontSize = 14, Padding = new Thickness(6, 2), Margin = new Thickness(-6, 0, 0, 0) };
        name.LostFocus += (_, _) => Rename(name.Text);
        name.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter)
            {
                Rename(name.Text);
            }
        };

        var delete = new Button { Classes = { "icon", "danger", "ghost" }, Content = new IconView { Icon = "trash-2", Size = 15 }, VerticalAlignment = VerticalAlignment.Top };
        ToolTip.SetTip(delete, "Delete node (Delete)");
        delete.Click += (_, _) => DeleteNodeRequested?.Invoke();

        var chip = Ui.Chip(Icons.ForNode(descriptor?.Icon), node.IsTrigger);
        chip.Margin = new Thickness(0, 0, 10, 0);
        chip.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(chip, Dock.Left);
        DockPanel.SetDock(delete, Dock.Right);
        _header.Content = new DockPanel
        {
            Children =
            {
                chip,
                delete,
                new StackPanel
                {
                    Children =
                    {
                        name,
                        Ui.Text(descriptor is null ? $"Missing: {node.Config.Type} v{node.Config.TypeVersion}" : $"{descriptor.DisplayName} · {descriptor.Type} v{descriptor.Version}", "muted", "small"),
                    },
                },
            },
        };

        if (descriptor?.Description is { Length: > 0 } description)
        {
            var text = Ui.Hint(description);
            text.Margin = new Thickness(0, 10, 0, 0);
            _body.Children.Add(text);
        }

        _issues.Margin = new Thickness(0, 10, 0, 0);
        _body.Children.Add(_issues);
        _body.Children.Add(_run);

        if (descriptor is null)
        {
            _body.Children.Add(Ui.Hint($"The server has no node type {node.Config.Type} v{node.Config.TypeVersion}, so it can't be configured. Install or rebuild the plugin that provides it."));
            return;
        }

        var parameters = descriptor.Parameters.Where(p => EditorGraph.IsShown(p.ShowWhen, node.Config, descriptor)).ToList();
        if (parameters.Count > 0)
        {
            _body.Children.Add(Ui.H4("Parameters"));
            foreach (var parameter in parameters)
            {
                var editor = IsTimezone(parameter)
                    ? TimezonePicker.Create(EditorGraph.Text(EditorGraph.ParameterValue(node.Config, parameter)) is { Length: > 0 } zone ? zone : null,
                        string.IsNullOrEmpty(graph.Meta.Settings.Timezone) ? $"Workflow's (this computer's, {LocalZone()})" : $"Workflow's ({graph.Meta.Settings.Timezone})",
                        value =>
                        {
                            SetParameter(node, parameter.Name, value is null ? null : JsonValue.Create(value));
                            Apply(node.Config, rebuild: false);
                        })
                    : Editor(parameter.Type, parameter.Editor, EditorGraph.ParameterValue(node.Config, parameter),
                        value => SetParameter(node, parameter.Name, value), DrivesLayout(descriptor, parameter.Name));
                _body.Children.Add(Ui.Field(parameter.DisplayName + (parameter.Required ? " *" : ""), editor, parameter.Description, GraphCanvas.Describe(parameter.Type)));
            }
        }

        var inputs = node.Inputs.Where(p => !p.Implicit).ToList();
        if (inputs.Count > 0)
        {
            _body.Children.Add(Ui.H4("Inputs"));
            foreach (var input in inputs)
            {
                _body.Children.Add(Ui.Field(input.DisplayName + (input.Required ? " *" : ""), InputEditor(graph, node, input), input.Description,
                    GraphCanvas.Describe(input.Type) + (input.Cardinality == PortCardinality.Many ? " · all items" : "")));
            }
        }

        if (descriptor.Credentials.Count > 0)
        {
            _body.Children.Add(Ui.H4("Credentials"));
            foreach (var slot in descriptor.Credentials)
            {
                _body.Children.Add(CredentialPicker(node, slot));
            }
        }

        _body.Children.Add(Ui.H4("Settings"));
        var disabled = new CheckBox { Content = "Disabled (skip this node when running)", IsChecked = node.Config.Disabled };
        disabled.IsCheckedChanged += (_, _) => Apply(node.Config with { Disabled = disabled.IsChecked == true }, rebuild: false);
        var once = new CheckBox { Content = "Execute once (first item only)", IsChecked = node.Config.Settings.ExecuteOnce };
        once.IsCheckedChanged += (_, _) => Apply(node.Config with { Settings = node.Config.Settings with { ExecuteOnce = once.IsChecked == true } }, rebuild: false);
        var always = new CheckBox { Content = "Always output data (an empty item when there's none)", IsChecked = node.Config.Settings.AlwaysOutputData };
        always.IsCheckedChanged += (_, _) => Apply(node.Config with { Settings = node.Config.Settings with { AlwaysOutputData = always.IsChecked == true } }, rebuild: false);
        _body.Children.Add(new StackPanel { Children = { disabled, once, always } });

        var notes = new TextBox { Text = node.Config.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, PlaceholderText = "What this node is for" };
        notes.LostFocus += (_, _) =>
        {
            var value = string.IsNullOrWhiteSpace(notes.Text) ? null : notes.Text;
            if (value != node.Config.Notes)
            {
                Apply(node.Config with { Notes = value }, rebuild: false);
            }
        };
        _body.Children.Add(Ui.H4("Notes"));
        _body.Children.Add(notes);
        var id = Ui.Text(node.Id, "muted", "small");
        id.Margin = new Thickness(0, 12, 0, 0);
        _body.Children.Add(id);
    }

    private void Rename(string? text)
    {
        var value = text?.Trim();
        if (_node is not null && !string.IsNullOrEmpty(value) && value != _node.Config.Name)
        {
            Apply(_node.Config with { Name = value }, rebuild: false);
        }
    }

    private Control InputEditor(EditorGraph graph, EditorNode node, PortDescriptor input)
    {
        var incoming = graph.Connections.Where(c => c.ToNode == node.Id && c.ToPort == input.Name).ToList();
        if (incoming.Count > 0)
        {
            var sources = incoming.Select(c =>
            {
                var source = graph.Find(c.FromNode);
                var port = source?.Descriptor?.Outputs.FirstOrDefault(p => p.Name == c.FromPort)?.DisplayName ?? c.FromPort;
                return $"{source?.Config.Name ?? c.FromNode} › {port}{(c.Field is null ? "" : $" › {c.Field}")}";
            });
            return new Border
            {
                Classes = { "connected" },
                Child = Ui.Text("Connected to " + string.Join(", ", sources), "muted", "small"),
            };
        }

        node.Config.Inputs.TryGetValue(input.Name, out var current);
        var box = new TextBox
        {
            Text = current?.Expression ?? (current?.Value is { } v ? EditorGraph.Text(v) : null),
            PlaceholderText = "Value, or {{ expression }}",
        };
        box.LostFocus += (_, _) => SetInput(node, input, box.Text);
        return box;
    }

    private static bool DrivesLayout(NodeDescriptor descriptor, string parameter) =>
        descriptor.DynamicPorts
        || descriptor.Parameters.Any(p => p.ShowWhen?.Parameter == parameter)
        || descriptor.Inputs.Any(p => p.ShowWhen?.Parameter == parameter)
        || descriptor.Outputs.Any(p => p.ShowWhen?.Parameter == parameter);

    private void RenderIssues()
    {
        _issues.Children.Clear();
        var issues = _node is null ? _allIssues : _allIssues.Where(i => i.NodeId == _node.Id).ToList();
        if (_node is null && issues.Count == 0)
        {
            _issues.Children.Add(Ui.Text("No problems found.", "muted"));
        }

        foreach (var issue in issues)
        {
            _issues.Children.Add(Ui.Issue(issue, _node is null && issue.NodeId is { } id ? () => SelectNodeRequested?.Invoke(id) : null));
        }
    }

    private void RenderRun()
    {
        _run.Children.Clear();
        if (_graph is null)
        {
            return;
        }

        if (_node is null)
        {
            if (!string.IsNullOrEmpty(_graph.Meta.Id))
            {
                _run.Children.Add(Ui.H4("Runs"));
                _run.Children.Add(RunHistory());
            }

            return;
        }

        var node = _node;
        var record = _runRecord?.Nodes.GetValueOrDefault(node.Id);
        var runToHere = new Button { Content = Icons.Label("play", "Run to here", 13), Classes = { "run" }, IsEnabled = !_running, Padding = new Thickness(8, 3), MinHeight = 26 };
        ToolTip.SetTip(runToHere, "Run this node and the nodes it depends on");
        runToHere.Click += (_, _) => RunToHereRequested?.Invoke(node.Id);

        var heading = Ui.H4(record is null ? "Run" : "Last run");
        heading.VerticalAlignment = VerticalAlignment.Center;
        heading.Margin = default;
        DockPanel.SetDock(runToHere, Dock.Right);
        _run.Children.Add(new DockPanel { Margin = new Thickness(0, 18, 0, 8), Children = { runToHere, heading } });

        if (record is null)
        {
            _run.Children.Add(Ui.Hint(_runRecord is null ? "Run the workflow to see what this node receives and produces." : "This node didn't run."));
            return;
        }

        _run.Children.Add(RunNodeSection(record, node.Descriptor));
    }

    private Control RunNodeSection(NodeRunRecord record, NodeDescriptor? descriptor)
    {
        var panel = new StackPanel { Spacing = 2 };
        var details = new List<string>();
        if (record.DurationMs is { } ms && record.Status != NodeRunStatus.Running)
        {
            details.Add(RunFormat.Duration(ms));
        }

        if (record.Attempts > 1)
        {
            details.Add($"{record.Attempts} attempts");
        }

        panel.Children.Add(StatusLine(record.Status.ToString().ToLowerInvariant(), Label(record.Status.ToString()), string.Join(" · ", details)));
        if (record.SkipReason is { Length: > 0 } skip)
        {
            panel.Children.Add(Ui.Hint(skip + "."));
        }

        if (record.Error is { } error)
        {
            panel.Children.Add(new Border
            {
                Classes = { "run-error" },
                Child = new SelectableTextBlock
                {
                    Text = error.Message + (error.ItemIndex is { } index ? $" (item {index})" : ""),
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        string PortName(IReadOnlyList<PortDescriptor>? ports, string name) => ports?.FirstOrDefault(p => p.Name == name)?.DisplayName ?? name;

        if (record.Status == NodeRunStatus.Succeeded)
        {
            var outputs = descriptor?.Outputs.Select(o => o.Name).ToList() ?? record.Outputs?.Keys.ToList() ?? [];
            foreach (var port in outputs)
            {
                var count = record.OutputCounts?.GetValueOrDefault(port) ?? 0;
                var items = record.Outputs?.GetValueOrDefault(port) ?? [];
                panel.Children.Add(Ui.Collapsible(SummaryHeader(PortName(descriptor?.Outputs, port), count),
                    () => Items(items, count), outputs.Count == 1 || count > 0));
            }
        }

        if (record.Inputs is { Count: > 0 } inputs)
        {
            panel.Children.Add(Ui.Collapsible(SummaryHeader("Input", null), () =>
            {
                var list = new StackPanel { Spacing = 6 };
                foreach (var (port, items) in inputs)
                {
                    list.Children.Add(new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(0, 6, 0, 0),
                        Children = { Ui.Text(PortName(descriptor?.Inputs, port), "strong", "small"), Ui.CountChip(items.Count) },
                    });
                    list.Children.Add(Items(items, items.Count));
                }

                return list;
            }, open: false));
        }

        if (record.Logs is { Count: > 0 } logs)
        {
            panel.Children.Add(Ui.Collapsible(SummaryHeader("Logs", logs.Count), () =>
            {
                var list = new StackPanel { Margin = new Thickness(0, 4) };
                foreach (var log in logs)
                {
                    var line = new SelectableTextBlock
                    {
                        Classes = { "mono" },
                        TextWrapping = TextWrapping.Wrap,
                        Text = $"{log.At.ToLocalTime():HH:mm:ss}  {log.Message}",
                    };
                    if (log.Level is "warning")
                    {
                        line.Classes.Add("warn");
                    }
                    else if (log.Level is "error" or "critical")
                    {
                        line.Classes.Add("error");
                    }

                    list.Children.Add(line);
                }

                return list;
            }, open: false));
        }

        return panel;
    }

    private static Control SummaryHeader(string text, int? count)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = text, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center } } };
        if (count is { } n)
        {
            row.Children.Add(Ui.CountChip(n));
        }

        return row;
    }

    /// <summary>Items as pretty-printed JSON blocks, each numbered, like the web editor's item view.</summary>
    private static Control Items(IReadOnlyList<Item> items, int total)
    {
        var list = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        if (total == 0)
        {
            list.Children.Add(Ui.Text("No items.", "muted", "small"));
            return list;
        }

        var shown = items.Take(MaxItemsShown).ToList();
        for (var i = 0; i < shown.Count; i++)
        {
            var json = shown[i].Json;
            var index = Ui.Text(i.ToString(), "muted");
            index.FontSize = 10;
            index.Width = 18;
            index.VerticalAlignment = VerticalAlignment.Top;
            index.Margin = new Thickness(0, 1, 0, 0);
            DockPanel.SetDock(index, Dock.Left);
            list.Children.Add(new Border
            {
                Classes = { "item-json" },
                Child = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    Content = new DockPanel
                    {
                        Children =
                        {
                            index,
                            new SelectableTextBlock { Classes = { "mono" }, Text = json?.ToJsonString(Pretty) ?? "null" },
                        },
                    },
                },
            });
        }

        if (total > shown.Count)
        {
            list.Children.Add(Ui.Text($"Showing {shown.Count} of {total} items.", "muted", "small"));
        }

        return list;
    }

    private Control RunHistory()
    {
        var list = new StackPanel { Spacing = 2 };
        if (_runs.Count == 0)
        {
            list.Children.Add(Ui.Text("No runs yet. Click Run to try the workflow.", "muted"));
            return list;
        }

        foreach (var run in _runs)
        {
            var details = $"{run.Mode.ToString().ToLowerInvariant()} · {RunFormat.When(run.StartedAt)}" + (run.DurationMs is { } ms ? $" · {RunFormat.Duration(ms)}" : "");
            var row = new Button
            {
                Classes = { "row" },
                Padding = new Thickness(8, 6),
                Content = new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        StatusLine(run.Status.ToString().ToLowerInvariant(), Label(run.Status.ToString()), null),
                        Ui.Text(details, "muted", "small"),
                    },
                },
            };
            if (run.Id == _runRecord?.Id)
            {
                row.Classes.Add("current");
            }

            ToolTip.SetTip(row, (run.Error is null ? "" : run.Error + "\n") + "Show this run on the canvas");
            row.Click += (_, _) => OpenRunRequested?.Invoke(run.Id);
            list.Children.Add(row);
        }

        return list;
    }

    private static Control StatusLine(string state, string label, string? details)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 4), Children = { Ui.Dot(state), Ui.Text(label, "strong") } };
        if (!string.IsNullOrEmpty(details))
        {
            line.Children.Add(Ui.Text(details, "muted"));
        }

        return line;
    }

    private static string Label(string status) => status switch
    {
        "Succeeded" => "Succeeded",
        "Failed" => "Failed",
        "Running" => "Running",
        "Queued" => "Queued",
        "Cancelled" => "Cancelled",
        "Skipped" => "Skipped",
        _ => status,
    };

    /// <summary>A text parameter named "timezone" (the Schedule trigger's, or a plugin's) gets the timezone dropdown.</summary>
    private static bool IsTimezone(ParameterDescriptor parameter) =>
        parameter.Name.Equals("timezone", StringComparison.OrdinalIgnoreCase) && parameter.Type.Kind == PortKind.String
        && parameter.Editor?.Kind is null or EditorKind.Auto or EditorKind.Text;

    private static string LocalZone() =>
        TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
        : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : TimeZoneInfo.Local.Id;

    private static void SetParameter(EditorNode node, string name, JsonNode? value)
    {
        var parameters = new Dictionary<string, JsonNode?>(node.Config.Parameters);
        if (value is null)
        {
            parameters.Remove(name);
        }
        else
        {
            parameters[name] = value;
        }

        node.Config = node.Config with { Parameters = parameters };
    }

    private void SetInput(EditorNode node, PortDescriptor input, string? text)
    {
        var inputs = new Dictionary<string, InputValue>(node.Config.Inputs);
        if (string.IsNullOrEmpty(text))
        {
            inputs.Remove(input.Name);
        }
        else if (text.TrimStart().StartsWith("{{", StringComparison.Ordinal))
        {
            inputs[input.Name] = new InputValue { Expression = text };
        }
        else
        {
            inputs[input.Name] = new InputValue { Value = Literal(input.Type, text) };
        }

        var before = node.Config.Inputs;
        if (before.Count == inputs.Count && before.All(kv => inputs.TryGetValue(kv.Key, out var v) && v == kv.Value))
        {
            return;
        }

        Apply(node.Config with { Inputs = inputs }, rebuild: false);
    }

    /// <summary>Typed text as the port's type: numbers and booleans as JSON numbers/booleans, JSON kinds parsed.</summary>
    private static JsonNode? Literal(PortType type, string text) => type.Kind switch
    {
        PortKind.Integer when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => JsonValue.Create(i),
        PortKind.Number when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
        PortKind.Boolean when bool.TryParse(text, out var b) => JsonValue.Create(b),
        PortKind.Json or PortKind.Object or PortKind.List or PortKind.Any when TryParse(text) is { } json => json,
        _ => JsonValue.Create(text),
    };

    private static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Apply(WorkflowNode config, bool rebuild)
    {
        if (_graph is null || _node is null)
        {
            return;
        }

        _graph.Update(_node, config);
        if (rebuild)
        {
            Rebuild();
        }
    }

    /// <summary>A control for one value; <paramref name="set"/> receives the new value (null to clear it).</summary>
    private Control Editor(PortType type, EditorHint? hint, JsonNode? value, Action<JsonNode?> set, bool affectsLayout)
    {
        var kind = hint?.Kind ?? EditorKind.Auto;
        if (kind == EditorKind.Auto)
        {
            kind = type.Kind switch
            {
                PortKind.Boolean => EditorKind.Toggle,
                PortKind.Integer or PortKind.Number => EditorKind.Number,
                PortKind.Json or PortKind.Object or PortKind.List => EditorKind.Json,
                _ => EditorKind.Text,
            };
        }

        // Commit, then redraw the canvas (and this panel, when the value shows or hides other settings).
        void Commit(JsonNode? next)
        {
            set(next);
            if (_node is not null)
            {
                Apply(_node.Config, rebuild: affectsLayout);
            }
        }

        switch (kind)
        {
            case EditorKind.Toggle:
            {
                var box = new ToggleSwitch { IsChecked = value is JsonValue v && v.TryGetValue<bool>(out var b) && b, OnContent = "On", OffContent = "Off" };
                box.IsCheckedChanged += (_, _) => Commit(JsonValue.Create(box.IsChecked == true));
                return box;
            }

            case EditorKind.Select when hint?.Options is { Count: > 0 } options:
            {
                var combo = new ComboBox { ItemsSource = options, SelectedItem = options.FirstOrDefault(o => o == EditorGraph.Text(value)), HorizontalAlignment = HorizontalAlignment.Stretch };
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedItem is string selected && selected != EditorGraph.Text(value))
                    {
                        value = JsonValue.Create(selected);
                        Commit(value);
                    }
                };
                return combo;
            }

            case EditorKind.Number:
            {
                var box = new TextBox { Text = value is null ? null : EditorGraph.Text(value) };
                box.LostFocus += (_, _) =>
                {
                    var text = box.Text?.Trim();
                    if (string.IsNullOrEmpty(text))
                    {
                        box.Classes.Remove("invalid");
                        Commit(null);
                    }
                    else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    {
                        box.Classes.Remove("invalid");
                        Commit(type.Kind == PortKind.Integer && number == Math.Floor(number) ? JsonValue.Create((long)number) : JsonValue.Create(number));
                    }
                    else
                    {
                        box.Classes.Add("invalid");
                    }
                };
                return box;
            }

            case EditorKind.Fields:
                return new InputsEditor(value, Commit);

            case EditorKind.Json or EditorKind.KeyValue:
            {
                var box = Multiline(value?.ToJsonString(Pretty), monospace: true);
                box.LostFocus += (_, _) =>
                {
                    if (string.IsNullOrWhiteSpace(box.Text))
                    {
                        box.Classes.Remove("invalid");
                        Commit(null);
                    }
                    else if (TryParse(box.Text) is { } parsed)
                    {
                        box.Classes.Remove("invalid");
                        Commit(parsed);
                    }
                    else
                    {
                        box.Classes.Add("invalid"); // not valid JSON: keep the old value
                    }
                };
                return box;
            }

            default:
            {
                var multiline = kind is EditorKind.Multiline or EditorKind.Code;
                var text = value is null ? null : EditorGraph.Text(value);
                var box = multiline ? Multiline(text, monospace: kind == EditorKind.Code) : new TextBox { Text = text };
                box.LostFocus += (_, _) =>
                {
                    if (box.Text != text)
                    {
                        text = box.Text;
                        Commit(string.IsNullOrEmpty(box.Text) ? null : JsonValue.Create(box.Text));
                    }
                };
                return box;
            }
        }
    }

    private static TextBox Multiline(string? text, bool monospace)
    {
        var box = new TextBox
        {
            Text = text,
            AcceptsReturn = true,
            AcceptsTab = monospace,
            TextWrapping = monospace ? TextWrapping.NoWrap : TextWrapping.Wrap,
            MinHeight = 80,
            MaxHeight = 320,
        };
        if (monospace)
        {
            box.Classes.Add("mono");
        }

        return box;
    }
}
