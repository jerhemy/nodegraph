using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;

namespace NodeGraph.Desktop.Canvas;

/// <summary>
/// The node canvas: draws the workflow and handles panning, zooming, selecting, moving and wiring nodes.
/// Everything is drawn directly (no control per node), which keeps large workflows fast.
/// </summary>
public sealed class GraphCanvas : Control
{
    public const double NodeWidth = 220;
    private const double HeaderHeight = 44;
    private const double RowHeight = 22;
    private const double BodyPad = 6;
    private const double PortRadius = 5;
    private const double GridSize = 20;
    private const double Snap = 10;
    private const double MinZoom = 0.2;
    private const double MaxZoom = 2.5;

    private static readonly Typeface Regular = new(FontFamily.Default);
    private static readonly Typeface Bold = new(FontFamily.Default, weight: FontWeight.SemiBold);
    private static readonly Typeface Italic = new(FontFamily.Default, FontStyle.Italic);

    private EditorGraph? _graph;
    private RunRecord? _run;
    private double _zoom = 1;
    private Vector _pan = new(60, 60);

    private readonly HashSet<string> _selectedNodes = [];
    private readonly HashSet<string> _selectedConnections = [];

    private enum Mode { None, Pan, Move, Connect }

    private Mode _mode;
    private Point _pressScreen;
    private Vector _panAtPress;
    private Dictionary<string, Point> _moveStart = [];
    private bool _moved;
    private PortHit? _connectFrom;
    private Point _pointer;
    private PortHit? _hoverPort;
    private string? _hoverText;

    private sealed record PortHit(EditorNode Node, PortDescriptor Port, bool IsOutput, Point Center);

    public GraphCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public EditorGraph? Graph
    {
        get => _graph;
        set
        {
            if (_graph is not null)
            {
                _graph.Changed -= InvalidateVisual;
            }

            _graph = value;
            _selectedNodes.Clear();
            _selectedConnections.Clear();
            if (_graph is not null)
            {
                _graph.Changed += InvalidateVisual;
            }

            SelectionChanged?.Invoke();
            InvalidateVisual();
        }
    }

    /// <summary>Validation issues from the server, by node id; nodes with errors get a red outline.</summary>
    public IReadOnlyDictionary<string, List<ValidationIssue>> IssuesByNode { get; set; } = new Dictionary<string, List<ValidationIssue>>();

    /// <summary>The run shown on the canvas: node badges, output counts and items per wire.</summary>
    public RunRecord? Run
    {
        get => _run;
        set
        {
            _run = value;
            InvalidateVisual();
        }
    }

    /// <summary>The zoom and pan, so switching between workflow tabs can put each one's view back.</summary>
    public (double Zoom, Vector Pan) Viewport
    {
        get => (_zoom, _pan);
        set
        {
            (_zoom, _pan) = (Math.Clamp(value.Zoom, MinZoom, MaxZoom), value.Pan);
            InvalidateVisual();
        }
    }

    public event Action? SelectionChanged;

    /// <summary>A description of what's under the pointer (a port's type, a node's issues), for the status bar.</summary>
    public event Action<string?>? HoverTextChanged;

    public IReadOnlyCollection<string> SelectedNodeIds => _selectedNodes;

    public EditorNode? SelectedNode => _selectedNodes.Count == 1 ? _graph?.Find(_selectedNodes.First()) : null;

    public Point ScreenToWorld(Point screen) => new((screen.X - _pan.X) / _zoom, (screen.Y - _pan.Y) / _zoom);

    /// <summary>Where a node added without a drop position goes: the middle of the view.</summary>
    public Point ViewCenter => ScreenToWorld(new Point(Bounds.Width / 2 - NodeWidth / 2 * _zoom, Bounds.Height / 2 - 40 * _zoom));

    public static Point SnapPoint(Point p) => new(Math.Round(p.X / Snap) * Snap, Math.Round(p.Y / Snap) * Snap);

    public void Select(string nodeId)
    {
        _selectedNodes.Clear();
        _selectedConnections.Clear();
        _selectedNodes.Add(nodeId);
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>Zooms and pans so every node is in view (at most 100%).</summary>
    public void FitView()
    {
        if (_graph is null || _graph.Nodes.Count == 0 || Bounds.Width < 1)
        {
            _zoom = 1;
            _pan = new Vector(60, 60);
            InvalidateVisual();
            return;
        }

        var bounds = _graph.Nodes.Select(NodeRect).Aggregate((a, b) => a.Union(b)).Inflate(40);
        _zoom = Math.Clamp(Math.Min(Bounds.Width / bounds.Width, Bounds.Height / bounds.Height), MinZoom, 1);
        _pan = new Vector(
            (Bounds.Width - bounds.Width * _zoom) / 2 - bounds.X * _zoom,
            (Bounds.Height - bounds.Height * _zoom) / 2 - bounds.Y * _zoom);
        InvalidateVisual();
    }

    /// <summary>Zooms around the middle of the view.</summary>
    public void ZoomBy(double factor)
    {
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var world = ScreenToWorld(center);
        _zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        _pan = new Vector(center.X - world.X * _zoom, center.Y - world.Y * _zoom);
        InvalidateVisual();
    }

    /// <summary>Pans so the node is in the middle of the view, keeping the zoom.</summary>
    public void CenterOn(string nodeId)
    {
        if (_graph?.Find(nodeId) is not { } node)
        {
            return;
        }

        var center = NodeRect(node).Center;
        _pan = new Vector(Bounds.Width / 2 - center.X * _zoom, Bounds.Height / 2 - center.Y * _zoom);
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        _selectedNodes.Clear();
        _selectedConnections.Clear();
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void DeleteSelection()
    {
        if (_graph is null)
        {
            return;
        }

        _graph.Remove(_selectedNodes.ToList(), _selectedConnections.ToList());
        _selectedNodes.Clear();
        _selectedConnections.Clear();
        SelectionChanged?.Invoke();
    }

    private static int Rows(EditorNode node) => Math.Max(node.Inputs.Count, node.Outputs.Count);

    private static Rect NodeRect(EditorNode node)
    {
        var rows = Rows(node);
        var height = HeaderHeight + (rows > 0 ? rows * RowHeight + BodyPad * 2 : 0);
        return new Rect(node.Position, new Size(NodeWidth, height));
    }

    private static Point PortCenter(EditorNode node, int index, bool output) => new(
        node.Position.X + (output ? NodeWidth : 0),
        node.Position.Y + HeaderHeight + BodyPad + index * RowHeight + RowHeight / 2);

    private IEnumerable<PortHit> Ports(EditorNode node)
    {
        var inputs = node.Inputs;
        for (var i = 0; i < inputs.Count; i++)
        {
            yield return new PortHit(node, inputs[i], false, PortCenter(node, i, false));
        }

        var outputs = node.Outputs;
        for (var i = 0; i < outputs.Count; i++)
        {
            yield return new PortHit(node, outputs[i], true, PortCenter(node, i, true));
        }
    }

    private PortHit? FindPort(EditorNode node, string port, bool output) =>
        Ports(node).FirstOrDefault(p => p.IsOutput == output && p.Port.Name == port);

    private static (Point C1, Point C2) Controls(Point from, Point to)
    {
        var d = Math.Max(50, Math.Abs(to.X - from.X) * 0.5);
        return (new Point(from.X + d, from.Y), new Point(to.X - d, to.Y));
    }

    private static Point Bezier(Point p0, Point c1, Point c2, Point p3, double t)
    {
        var u = 1 - t;
        return p0 * (u * u * u) + c1 * (3 * u * u * t) + c2 * (3 * u * t * t) + p3 * (t * t * t);
    }

    private PortHit? HitPort(Point world)
    {
        if (_graph is null)
        {
            return null;
        }

        var reach = Math.Max(9, 9 / _zoom);
        for (var i = _graph.Nodes.Count - 1; i >= 0; i--)
        {
            foreach (var port in Ports(_graph.Nodes[i]))
            {
                if (Distance(port.Center, world) <= reach)
                {
                    return port;
                }
            }
        }

        return null;
    }

    private EditorNode? HitNode(Point world)
    {
        if (_graph is null)
        {
            return null;
        }

        for (var i = _graph.Nodes.Count - 1; i >= 0; i--)
        {
            if (NodeRect(_graph.Nodes[i]).Contains(world))
            {
                return _graph.Nodes[i];
            }
        }

        return null;
    }

    private EditorConnection? HitConnection(Point world)
    {
        if (_graph is null)
        {
            return null;
        }

        var reach = Math.Max(6, 6 / _zoom);
        foreach (var c in _graph.Connections)
        {
            if (Ends(c) is not var (from, to))
            {
                continue;
            }

            var (c1, c2) = Controls(from, to);
            var previous = from;
            for (var i = 1; i <= 32; i++)
            {
                var next = Bezier(from, c1, c2, to, i / 32.0);
                if (DistanceToSegment(world, previous, next) <= reach)
                {
                    return c;
                }

                previous = next;
            }
        }

        return null;
    }

    private (Point From, Point To)? Ends(EditorConnection c)
    {
        var source = _graph?.Find(c.FromNode);
        var target = _graph?.Find(c.ToNode);
        var from = source is null ? null : FindPort(source, c.FromPort, true);
        var to = target is null ? null : FindPort(target, c.ToPort, false);
        return from is null || to is null ? null : (from.Center, to.Center);
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double DistanceToSegment(Point p, Point a, Point b)
    {
        var ab = b - a;
        var length = ab.X * ab.X + ab.Y * ab.Y;
        var t = length == 0 ? 0 : Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / length, 0, 1);
        return Distance(p, a + ab * t);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var point = e.GetCurrentPoint(this);
        _pressScreen = point.Position;
        _pointer = ScreenToWorld(point.Position);
        _moved = false;
        var additive = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)
            || e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (point.Properties.IsMiddleButtonPressed || point.Properties.IsRightButtonPressed)
        {
            BeginPan();
        }
        else if (HitPort(_pointer) is { } port)
        {
            _mode = Mode.Connect;
            _connectFrom = port;
        }
        else if (HitNode(_pointer) is { } node)
        {
            if (additive)
            {
                if (!_selectedNodes.Remove(node.Id))
                {
                    _selectedNodes.Add(node.Id);
                }
            }
            else if (!_selectedNodes.Contains(node.Id))
            {
                _selectedNodes.Clear();
                _selectedConnections.Clear();
                _selectedNodes.Add(node.Id);
            }

            _mode = Mode.Move;
            _moveStart = _selectedNodes.Select(id => _graph!.Find(id)).OfType<EditorNode>().ToDictionary(n => n.Id, n => n.Position);
            SelectionChanged?.Invoke();
        }
        else if (HitConnection(_pointer) is { } connection)
        {
            if (!additive)
            {
                _selectedNodes.Clear();
                _selectedConnections.Clear();
            }

            _selectedConnections.Add(connection.Id);
            SelectionChanged?.Invoke();
        }
        else
        {
            if (!additive && (_selectedNodes.Count > 0 || _selectedConnections.Count > 0))
            {
                _selectedNodes.Clear();
                _selectedConnections.Clear();
                SelectionChanged?.Invoke();
            }

            BeginPan();
        }

        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    private void BeginPan()
    {
        _mode = Mode.Pan;
        _panAtPress = _pan;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var screen = e.GetPosition(this);
        _pointer = ScreenToWorld(screen);
        var delta = screen - _pressScreen;

        switch (_mode)
        {
            case Mode.Pan:
                _pan = _panAtPress + delta;
                break;

            case Mode.Move when _graph is not null:
                if (!_moved && Math.Abs(delta.X) + Math.Abs(delta.Y) < 3)
                {
                    break;
                }

                _moved = true;
                foreach (var (id, start) in _moveStart)
                {
                    if (_graph.Find(id) is { } node)
                    {
                        node.Position = SnapPoint(start + delta / _zoom);
                    }
                }

                break;
        }

        var hover = _mode is Mode.None or Mode.Connect ? HitPort(_pointer) : null;
        if (hover != _hoverPort)
        {
            _hoverPort = hover;
        }

        SetHoverText(_mode == Mode.None ? Describe(_pointer) : null);
        if (_mode != Mode.None || hover is not null)
        {
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_mode == Mode.Connect && _connectFrom is { } from && _graph is not null)
        {
            var world = ScreenToWorld(e.GetPosition(this));
            var target = HitPort(world) is { } port && port.IsOutput != from.IsOutput
                ? port
                : HitNode(world) is { } node && node != from.Node ? FirstCompatiblePort(from, node) : null;

            if (target is not null)
            {
                var (output, input) = from.IsOutput ? (from, target) : (target, from);
                _graph.Connect(output.Node.Id, output.Port.Name, input.Node.Id, input.Port.Name);
            }
        }
        else if (_mode == Mode.Move && _moved)
        {
            _graph?.RaiseChanged();
        }

        _mode = Mode.None;
        _connectFrom = null;
        e.Pointer.Capture(null);
        InvalidateVisual();
    }

    private PortHit? FirstCompatiblePort(PortHit from, EditorNode node) =>
        Ports(node).FirstOrDefault(p => p.IsOutput != from.IsOutput && CanLink(from, p));

    private bool CanLink(PortHit a, PortHit b)
    {
        if (_graph is null || a.IsOutput == b.IsOutput)
        {
            return false;
        }

        var (output, input) = a.IsOutput ? (a, b) : (b, a);
        return _graph.CanConnect(output.Node.Id, output.Port.Name, input.Node.Id, input.Port.Name);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var screen = e.GetPosition(this);
        var zoom = Math.Clamp(_zoom * Math.Pow(1.15, e.Delta.Y), MinZoom, MaxZoom);
        var world = ScreenToWorld(screen);
        _zoom = zoom;
        _pan = new Vector(screen.X - world.X * zoom, screen.Y - world.Y * zoom);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var command = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        switch (e.Key)
        {
            case Key.Delete or Key.Back:
                DeleteSelection();
                break;
            case Key.A when command && _graph is not null:
                _selectedNodes.UnionWith(_graph.Nodes.Select(n => n.Id));
                SelectionChanged?.Invoke();
                break;
            case Key.Escape:
                _selectedNodes.Clear();
                _selectedConnections.Clear();
                SelectionChanged?.Invoke();
                break;
            case Key.F when !command:
                FitView();
                break;
            default:
                return;
        }

        e.Handled = true;
        InvalidateVisual();
    }

    private void SetHoverText(string? text)
    {
        if (text != _hoverText)
        {
            _hoverText = text;
            HoverTextChanged?.Invoke(text);
        }
    }

    private string? Describe(Point world)
    {
        if (HitPort(world) is { } port)
        {
            var p = port.Port;
            var parts = new List<string> { $"{p.DisplayName}: {Describe(p.Type)}{(p.Cardinality == PortCardinality.Many ? " (all items)" : "")}" };
            if (p.Required)
            {
                parts.Add("required");
            }

            if (p.Description is { Length: > 0 } description)
            {
                parts.Add(description);
            }

            return string.Join(" · ", parts);
        }

        if (HitNode(world) is { } node && IssuesByNode.TryGetValue(node.Id, out var issues) && issues.Count > 0)
        {
            return string.Join(" · ", issues.Select(i => i.Message));
        }

        return null;
    }

    public static string Describe(PortType type) => type.Kind switch
    {
        PortKind.List => $"list of {Describe(type.Element ?? PortType.Any)}",
        PortKind.Object => type.SchemaRef?.Split('.').Last() ?? "object",
        PortKind.Named => type.Id ?? "named",
        PortKind.DateTime => "date/time",
        _ => type.Kind.ToString().ToLowerInvariant(),
    };

    public override void Render(DrawingContext context)
    {
        var theme = ActualThemeVariant == ThemeVariant.Dark ? CanvasTheme.Dark : CanvasTheme.Light;
        var view = new Rect(Bounds.Size);
        context.FillRectangle(theme.Canvas, view);
        DrawGrid(context, theme, view);

        if (_graph is null)
        {
            return;
        }

        using (context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_pan.X, _pan.Y)))
        {
            foreach (var c in _graph.Connections)
            {
                DrawConnection(context, theme, c);
            }

            if (_mode == Mode.Connect && _connectFrom is { } from)
            {
                var end = _hoverPort is { } hover && CanLink(from, hover) ? hover.Center : _pointer;
                var (a, b) = from.IsOutput ? (from.Center, end) : (end, from.Center);
                DrawWire(context, new Pen(theme.Accent, 2, new DashStyle([5, 4], 0)), a, b);
            }

            foreach (var node in _graph.Nodes)
            {
                DrawNode(context, theme, node);
            }
        }
    }

    private void DrawGrid(DrawingContext context, CanvasTheme theme, Rect view)
    {
        var step = GridSize * _zoom;
        while (step < 12)
        {
            step *= 2; // keep the dots from turning into a solid fill when zoomed out
        }

        var size = Math.Max(1, 1.4 * Math.Min(_zoom, 1.2));
        var startX = _pan.X % step;
        var startY = _pan.Y % step;
        for (var x = startX; x < view.Width; x += step)
        {
            for (var y = startY; y < view.Height; y += step)
            {
                context.FillRectangle(theme.Dot, new Rect(x - size / 2, y - size / 2, size, size));
            }
        }
    }

    private void DrawConnection(DrawingContext context, CanvasTheme theme, EditorConnection c)
    {
        if (Ends(c) is not var (from, to))
        {
            return;
        }

        // In the run on the canvas, wires show how many items flowed through them.
        var source = _run?.Nodes.GetValueOrDefault(c.FromNode);
        int? count = source?.Status == NodeRunStatus.Succeeded ? source.OutputCounts?.GetValueOrDefault(c.FromPort) ?? 0 : null;

        var selected = _selectedConnections.Contains(c.Id)
            || _selectedNodes.Contains(c.FromNode) || _selectedNodes.Contains(c.ToNode);
        var brush = c.Compatibility switch
        {
            ConnectionCompatibility.Incompatible => theme.Danger,
            _ when selected => theme.Accent,
            ConnectionCompatibility.Warning => theme.Warn,
            _ when count > 0 => theme.Ok,
            _ => theme.BorderStrong,
        };
        var dashed = c.Compatibility is ConnectionCompatibility.Converted or ConnectionCompatibility.RuntimeChecked or ConnectionCompatibility.Warning;
        var pen = new Pen(brush, selected ? 2.5 : 2, dashed ? new DashStyle([6, 4], 0) : null);
        using (count == 0 ? context.PushOpacity(0.45) : default(DrawingContext.PushedState?))
        {
            DrawWire(context, pen, from, to);
        }

        var label = count > 0
            ? $"{count} item{(count == 1 ? "" : "s")}"
            : c.Field ?? c.Compatibility switch
            {
                ConnectionCompatibility.Converted => "converts",
                ConnectionCompatibility.RuntimeChecked => "checked at run time",
                ConnectionCompatibility.Warning => "shape differs",
                _ => null,
            };
        if (label is null)
        {
            return;
        }

        var (c1, c2) = Controls(from, to);
        var middle = Bezier(from, c1, c2, to, 0.5);
        var text = Text(label, 10.5, count > 0 ? theme.Ok : theme.Muted, count > 0 ? Bold : Regular);
        var box = new Rect(middle.X - text.Width / 2 - 5, middle.Y - text.Height / 2 - 2, text.Width + 10, text.Height + 4);
        context.DrawRectangle(theme.Panel, null, box, 4, 4);
        context.DrawText(text, new Point(box.X + 5, box.Y + 2));
    }

    private static void DrawWire(DrawingContext context, IPen pen, Point from, Point to)
    {
        var (c1, c2) = Controls(from, to);
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(from, isFilled: false);
            g.CubicBezierTo(c1, c2, to);
            g.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, pen, geometry);
    }

    /// <summary>A rounded rectangle; triggers get the web editor's large top-left corner.</summary>
    private static Geometry CardShape(Rect r, bool trigger)
    {
        var (tl, rest) = (trigger ? 22.0 : 10.0, 10.0);
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(r.X + tl, r.Y), isFilled: true);
        ctx.LineTo(new Point(r.Right - rest, r.Y));
        ctx.ArcTo(new Point(r.Right, r.Y + rest), new Size(rest, rest), 0, false, SweepDirection.Clockwise);
        ctx.LineTo(new Point(r.Right, r.Bottom - rest));
        ctx.ArcTo(new Point(r.Right - rest, r.Bottom), new Size(rest, rest), 0, false, SweepDirection.Clockwise);
        ctx.LineTo(new Point(r.X + rest, r.Bottom));
        ctx.ArcTo(new Point(r.X, r.Bottom - rest), new Size(rest, rest), 0, false, SweepDirection.Clockwise);
        ctx.LineTo(new Point(r.X, r.Y + tl));
        ctx.ArcTo(new Point(r.X + tl, r.Y), new Size(tl, tl), 0, false, SweepDirection.Clockwise);
        ctx.EndFigure(isClosed: true);
        return g;
    }

    private void DrawNode(DrawingContext context, CanvasTheme theme, EditorNode node)
    {
        var rect = NodeRect(node);
        var selected = _selectedNodes.Contains(node.Id);
        var issues = IssuesByNode.GetValueOrDefault(node.Id);
        var hasError = node.Descriptor is null || issues?.Any(i => i.Severity == IssueSeverity.Error) == true;
        var run = _run?.Nodes.GetValueOrDefault(node.Id);
        var shape = CardShape(rect, node.IsTrigger);

        // Same precedence as the web editor: selection, then the run, then problems.
        var border = selected ? theme.Accent
            : run?.Status == NodeRunStatus.Failed ? theme.Danger
            : run?.Status == NodeRunStatus.Running ? theme.Accent
            : hasError ? theme.Danger
            : issues?.Count > 0 ? theme.Warn
            : run?.Status == NodeRunStatus.Succeeded ? theme.Ok
            : theme.BorderStrong;
        var glow = selected ? theme.AccentSoft : run?.Status == NodeRunStatus.Failed ? theme.DangerSoft : null;

        var faded = node.Config.Disabled || run?.Status == NodeRunStatus.Skipped;
        using (faded ? context.PushOpacity(node.Config.Disabled ? 0.5 : 0.65) : default(DrawingContext.PushedState?))
        {
            if (glow is not null)
            {
                context.DrawGeometry(null, new Pen(glow, 7), shape); // a 3px ring outside the border
            }

            using (context.PushTransform(Matrix.CreateTranslation(0, 3)))
            {
                context.DrawGeometry(new SolidColorBrush(Color.FromArgb(18, 20, 22, 40)), null, shape);
            }

            context.DrawGeometry(theme.Panel, new Pen(border, 1), shape);

            // Header: icon chip, name (and type when renamed), the Σ badge for whole-batch nodes, and the run badge.
            var chip = new Rect(rect.X + 10, rect.Y + 8, 28, 28);
            context.DrawRectangle(node.IsTrigger ? theme.TriggerSoft : theme.AccentSoft, null, chip, node.IsTrigger ? 14 : 7, node.IsTrigger ? 14 : 7);
            Icons.Draw(context, Icons.ForNode(node.Descriptor?.Icon), chip, 16, node.IsTrigger ? theme.Trigger : theme.Accent);

            var right = rect.Right - 10;
            if (run is not null)
            {
                var badge = new Rect(right - 20, rect.Y + (HeaderHeight - 20) / 2, 20, 20);
                var (fill, icon) = run.Status switch
                {
                    NodeRunStatus.Succeeded => (theme.Ok, "check"),
                    NodeRunStatus.Failed => (theme.Danger, "x"),
                    NodeRunStatus.Running => (theme.Accent, "loader-circle"),
                    _ => (theme.BorderStrong, "skip-forward"),
                };
                context.DrawEllipse(fill, null, badge.Center, 10, 10);
                Icons.Draw(context, icon, badge, 12, run.Status == NodeRunStatus.Skipped ? theme.Text : Brushes.White, 2.6);
                right = badge.X - 6;
            }

            if (IsSummary(node))
            {
                var sigma = Text("Σ", 12, theme.Muted, Regular);
                var box = new Rect(right - sigma.Width - 8, rect.Y + (HeaderHeight - 18) / 2, sigma.Width + 8, 18);
                context.DrawRectangle(null, new Pen(theme.Border), box, 4, 4);
                context.DrawText(sigma, new Point(box.X + 4, box.Y + (18 - sigma.Height) / 2));
                right = box.X - 6;
            }

            var titleX = rect.X + 46;
            var titleWidth = Math.Max(20, right - titleX);
            var subtitle = node.Descriptor is null
                ? $"Missing: {node.Config.Type} v{node.Config.TypeVersion}"
                : node.Config.Name != node.Descriptor.DisplayName ? node.Descriptor.DisplayName : null;
            var name = Text(node.Config.Name, 13, theme.Text, Bold, titleWidth);
            if (subtitle is null)
            {
                context.DrawText(name, new Point(titleX, rect.Y + (HeaderHeight - name.Height) / 2));
            }
            else
            {
                context.DrawText(name, new Point(titleX, rect.Y + 5));
                context.DrawText(Text(subtitle, 11, node.Descriptor is null ? theme.Danger : theme.Muted, Regular, titleWidth),
                    new Point(titleX, rect.Y + 23));
            }

            if (Rows(node) > 0)
            {
                context.DrawLine(new Pen(theme.Border), new Point(rect.X, rect.Y + HeaderHeight), new Point(rect.Right, rect.Y + HeaderHeight));
            }

            foreach (var port in Ports(node))
            {
                DrawPort(context, theme, node, port, run);
            }
        }
    }

    private static bool IsSummary(EditorNode node) =>
        node.Descriptor is { RunsPer: RunsPer.Execution, Kind: NodeKind.Action };

    private void DrawPort(DrawingContext context, CanvasTheme theme, EditorNode node, PortHit port, NodeRunRecord? run)
    {
        // While wiring, ports that can't take the link fade out.
        var dim = _mode == Mode.Connect && _connectFrom is { } from && port != from && !CanLink(from, port);
        using (dim ? context.PushOpacity(0.3) : default(DrawingContext.PushedState?))
        {
            var p = port.Port;
            var hovered = _hoverPort == port;
            if (hovered)
            {
                context.DrawEllipse(theme.AccentSoft, null, port.Center, 9, 9);
            }

            var color = theme.Port(p.Type);
            var ring = new Pen(theme.Panel, 2);
            if (p.Cardinality == PortCardinality.Many)
            {
                context.DrawRectangle(color, ring, new Rect(port.Center.X - 5.5, port.Center.Y - 5.5, 11, 11), 2, 2);
            }
            else
            {
                context.DrawEllipse(color, ring, port.Center, PortRadius, PortRadius);
            }

            // Label, then the web editor's markers: a red * for required inputs, an accent = for inline values,
            // and the item count from the last run on outputs.
            var label = Text(p.DisplayName, 11.5, p.Implicit ? theme.Muted : theme.Text, p.Implicit ? Italic : Regular, NodeWidth / 2 - 28);
            var marks = new List<(FormattedText Text, double Gap)>();
            if (!port.IsOutput && p.Required)
            {
                marks.Add((Text("*", 11.5, theme.Danger, Regular), 2));
            }

            if (!port.IsOutput && node.Config.Inputs.ContainsKey(p.Name))
            {
                marks.Add((Text("=", 11.5, theme.Accent, Bold), 4));
            }

            var y = port.Center.Y - label.Height / 2;
            if (!port.IsOutput)
            {
                var x = port.Center.X + 12;
                context.DrawText(label, new Point(x, y));
                x += label.Width;
                foreach (var (text, gap) in marks)
                {
                    context.DrawText(text, new Point(x + gap, y));
                    x += gap + text.Width;
                }

                return;
            }

            var end = port.Center.X - 12;
            if (run?.Status == NodeRunStatus.Succeeded)
            {
                var count = run.OutputCounts?.GetValueOrDefault(p.Name) ?? 0;
                var countText = Text(count.ToString(), 10, count > 0 ? theme.Ok : theme.Muted, Bold);
                var pill = new Rect(end - Math.Max(16, countText.Width + 8), port.Center.Y - 7.5, Math.Max(16, countText.Width + 8), 15);
                context.DrawRectangle(count > 0 ? theme.OkSoft : theme.Panel2, null, pill, 7.5, 7.5);
                context.DrawText(countText, new Point(pill.Center.X - countText.Width / 2, pill.Center.Y - countText.Height / 2));
                end = pill.X - 5;
            }

            context.DrawText(label, new Point(end - label.Width, y));
        }
    }

    private static FormattedText Text(string text, double size, IBrush brush, Typeface typeface, double maxWidth = 0)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, brush);
        if (maxWidth > 0)
        {
            formatted.MaxTextWidth = maxWidth;
            formatted.MaxLineCount = 1;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
        }

        return formatted;
    }
}
