using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Nodecraft.Desktop.Canvas;
using Nodecraft.Engine.Runs;
using Nodecraft.Workflows;

namespace Nodecraft.Desktop.Views;

/// <summary>
/// One workflow open in the editor: its graph and unsaved state, validation issues, the run it shows, and its tab in
/// the tab strip. Each tab keeps its own run going while another tab is showing.
/// </summary>
internal sealed class WorkflowTab
{
    private readonly TextBlock _title = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200 };
    private readonly Ellipse _dot = new() { Classes = { "dot" }, Width = 7, Height = 7, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _close = new() { Classes = { "tab-close" }, Content = new IconView { Icon = "x", Size = 12 } };
    private Action? _onChanged;

    public WorkflowTab(EditorGraph graph)
    {
        Graph = graph;
        ToolTip.SetTip(_close, "Close (Ctrl+W)");
        DockPanel.SetDock(_dot, Dock.Left);
        DockPanel.SetDock(_close, Dock.Right);
        _close.Margin = new Thickness(8, 0, 0, 0);
        View = new Button
        {
            Classes = { "wf-tab" },
            Content = new DockPanel { Children = { _dot, _close, _title } },
        };

        // A middle click closes the tab, like in a browser.
        View.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Middle)
            {
                e.Handled = true;
                CloseRequested?.Invoke();
            }
        };
        View.Click += (_, _) => SelectRequested?.Invoke();
        _close.Click += (_, e) =>
        {
            e.Handled = true;
            CloseRequested?.Invoke();
        };
    }

    public EditorGraph Graph { get; private set; }

    /// <summary>The saved workflow's id; empty until it is first saved.</summary>
    public string Id => Graph.Meta.Id;

    public string Name => string.IsNullOrWhiteSpace(Graph.Meta.Name) ? "Untitled" : Graph.Meta.Name;

    public bool Dirty { get; set; }

    public List<ValidationIssue> Issues { get; set; } = [];

    public RunRecord? Run { get; set; }

    public IReadOnlyList<RunSummary> Runs { get; set; } = [];

    /// <summary>The run this tab is following as it goes; null when it shows a finished or past run.</summary>
    public string? ActiveRunId { get; set; }

    public bool Running { get; set; }

    /// <summary>The canvas zoom and pan when the tab was last showing; null until then (fit the view).</summary>
    public (double Zoom, Vector Pan)? Viewport { get; set; }

    /// <summary>The tab in the tab strip.</summary>
    public Button View { get; }

    public event Action? SelectRequested;

    public event Action? CloseRequested;

    /// <summary>Replaces the graph (node types changed), moving the change handler over to the new one.</summary>
    public void SetGraph(EditorGraph graph, Action onChanged)
    {
        if (_onChanged is not null)
        {
            Graph.Changed -= _onChanged;
        }

        Graph = graph;
        _onChanged = onChanged;
        Graph.Changed += onChanged;
    }

    /// <summary>Redraws the tab: name, unsaved/running dot, current or not.</summary>
    public void Update(bool current)
    {
        _title.Text = Name;
        View.Classes.Set("current", current);
        _dot.IsVisible = Dirty || Running;
        _dot.Classes.Set("running", Running);
        _dot.Classes.Set("dirty", Dirty && !Running);
        ToolTip.SetTip(View, (string.IsNullOrEmpty(Id) ? $"{Name} · not saved yet" : Name)
            + (Running ? " · running" : Dirty ? " · unsaved changes" : ""));
    }
}
