using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Nodecraft.Abstractions;
using Nodecraft.Desktop.Canvas;

namespace Nodecraft.Desktop.Views;

/// <summary>
/// The node types as a folder tree by category ("Data/JSON" sits in Data › JSON), like the web editor's palette.
/// Drag one onto the canvas to place it, or click it to drop it in the middle of the view.
/// </summary>
public sealed class Palette : Border
{
    /// <summary>Top-level categories in this order; anything else follows alphabetically.</summary>
    private static readonly string[] CategoryOrder = ["Triggers", "Flow", "Items", "Data", "Text", "Network", "Files", "AI"];

    private readonly TextBox _search = new() { PlaceholderText = "Search nodes", BorderThickness = default, Background = Brushes.Transparent, Padding = new Thickness(0, 5) };
    private readonly StackPanel _list = new() { Margin = new Thickness(6, 0, 6, 12) };
    private readonly HashSet<string> _collapsed = [];
    private readonly GraphCanvas _canvas;
    private NodeRegistry? _registry;
    private bool _dragging;

    private sealed class Folder(string name, string path)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public List<Folder> Children { get; } = [];
        public List<NodeDescriptor> Nodes { get; } = [];
        public int Count { get; set; }
    }

    public Palette(GraphCanvas canvas)
    {
        _canvas = canvas;
        Classes.Add("panel");
        BorderThickness = new Thickness(0, 0, 1, 0);

        var searchIcon = new IconView { Icon = "search", Size = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } };
        DockPanel.SetDock(searchIcon, Dock.Left);
        var searchBox = new Border
        {
            Classes = { "search" },
            Margin = new Thickness(10),
            Padding = new Thickness(8, 0),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = new DockPanel { Children = { searchIcon, _search } },
        };

        var root = new DockPanel();
        DockPanel.SetDock(searchBox, Dock.Top);
        root.Children.Add(searchBox);
        root.Children.Add(new ScrollViewer { Content = _list });
        Child = root;

        _search.TextChanged += (_, _) => Rebuild();
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Matches().FirstOrDefault() is { } first)
            {
                AddRequested?.Invoke(first, null);
            }
        };
        Rebuild();
    }

    /// <summary>Asks the window to add a node: the descriptor and a world position (null for the middle of the view).</summary>
    public event Action<NodeDescriptor, Point?>? AddRequested;

    public void SetRegistry(NodeRegistry? registry)
    {
        _registry = registry;
        Rebuild();
    }

    private IEnumerable<NodeDescriptor> Matches()
    {
        var query = _search.Text?.Trim() ?? "";
        return (_registry?.All ?? []).Where(d => query.Length == 0
            || d.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || d.Type.Contains(query, StringComparison.OrdinalIgnoreCase)
            || d.Category?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
            || d.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
    }

    private static List<Folder> BuildTree(IEnumerable<NodeDescriptor> descriptors)
    {
        var root = new Folder("", "");
        foreach (var d in descriptors)
        {
            var folder = root;
            var segments = (d.Category ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var segment in segments.Length > 0 ? segments : ["Other"])
            {
                var child = folder.Children.FirstOrDefault(c => c.Name.Equals(segment, StringComparison.OrdinalIgnoreCase));
                if (child is null)
                {
                    child = new Folder(segment, folder.Path.Length == 0 ? segment : $"{folder.Path}/{segment}");
                    folder.Children.Add(child);
                }

                folder = child;
            }

            folder.Nodes.Add(d);
        }

        Sort(root, 0);
        return root.Children;

        static int Sort(Folder folder, int depth)
        {
            int Rank(Folder f) => depth == 0 && Array.IndexOf(CategoryOrder, f.Name) is var i and >= 0 ? i : 99;
            folder.Children.Sort((a, b) => Rank(a) != Rank(b) ? Rank(a) - Rank(b) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            folder.Nodes.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            folder.Count = folder.Nodes.Count + folder.Children.Sum(c => Sort(c, depth + 1));
            return folder.Count;
        }
    }

    private void Rebuild()
    {
        _list.Children.Clear();
        var searching = !string.IsNullOrWhiteSpace(_search.Text);
        foreach (var folder in BuildTree(Matches()))
        {
            _list.Children.Add(FolderView(folder, 0, searching));
        }

        if (_list.Children.Count == 0)
        {
            var empty = Ui.Text(_registry is null ? "Connect to a server to see its nodes." : "No matching nodes.", "muted");
            empty.Margin = new Thickness(6, 12);
            _list.Children.Add(empty);
        }
    }

    private Control FolderView(Folder folder, int depth, bool searching)
    {
        var expanded = searching || !_collapsed.Contains(folder.Path);
        var chevron = new IconView { Icon = expanded ? "chevron-down" : "chevron-right", Size = 13, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        var count = new TextBlock { Text = folder.Count.ToString(), FontSize = 10.5, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock
        {
            Text = depth == 0 ? folder.Name.ToUpperInvariant() : folder.Name,
            FontSize = depth == 0 ? 11 : 12,
            FontWeight = depth == 0 ? FontWeight.SemiBold : FontWeight.Medium,
            LetterSpacing = depth == 0 ? 0.4 : 0,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        DockPanel.SetDock(chevron, Dock.Left);
        DockPanel.SetDock(count, Dock.Right);

        var header = new Button
        {
            Classes = { "row", "folder" },
            Margin = new Thickness(0, depth == 0 ? 8 : 2, 0, 0),
            IsHitTestVisible = !searching,
            Content = new DockPanel { Children = { chevron, count, name } },
        };
        header.Click += (_, _) =>
        {
            if (!_collapsed.Remove(folder.Path))
            {
                _collapsed.Add(folder.Path);
            }

            Rebuild();
        };

        var panel = new StackPanel { Children = { header } };
        if (expanded)
        {
            var body = new StackPanel();
            foreach (var child in folder.Children)
            {
                body.Children.Add(FolderView(child, depth + 1, searching));
            }

            foreach (var node in folder.Nodes)
            {
                body.Children.Add(Item(node));
            }

            panel.Children.Add(depth == 0 ? body : new Border
            {
                Classes = { "tree-line" },
                Margin = new Thickness(10, 0, 0, 0),
                Padding = new Thickness(4, 0, 0, 0),
                BorderThickness = new Thickness(1, 0, 0, 0),
                Child = body,
            });
        }

        return panel;
    }

    private Control Item(NodeDescriptor descriptor)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = descriptor.DisplayName, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
        if (descriptor.Description is { Length: > 0 } description)
        {
            var desc = Ui.Text(description, "muted", "small");
            desc.TextWrapping = TextWrapping.NoWrap;
            desc.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(desc);
        }

        var chip = Ui.Chip(Icons.ForNode(descriptor.Icon), descriptor.Kind == NodeKind.Trigger, 26, 15);
        chip.VerticalAlignment = VerticalAlignment.Top;
        chip.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(chip, Dock.Left);

        var item = new Button { Classes = { "row" }, Content = new DockPanel { Children = { chip, text } }, Cursor = new Cursor(StandardCursorType.Hand) };
        ToolTip.SetTip(item, $"{descriptor.Type} v{descriptor.Version}");

        // Press and drag onto the canvas to place the node there; a click without dragging adds it in the middle.
        item.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(item).Properties.IsLeftButtonPressed)
            {
                _dragging = false;
                e.Pointer.Capture(item);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        item.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (e.Pointer.Captured == item && !_dragging && !new Rect(item.Bounds.Size).Contains(e.GetPosition(item)))
            {
                _dragging = true;
                item.Cursor = new Cursor(StandardCursorType.DragCopy);
            }
        }, RoutingStrategies.Tunnel);
        item.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer.Captured != item)
            {
                return;
            }

            e.Pointer.Capture(null);
            item.Cursor = new Cursor(StandardCursorType.Hand);
            var onCanvas = e.GetPosition(_canvas);
            if (!_dragging)
            {
                AddRequested?.Invoke(descriptor, null);
            }
            else if (new Rect(_canvas.Bounds.Size).Contains(onCanvas))
            {
                var world = _canvas.ScreenToWorld(onCanvas);
                AddRequested?.Invoke(descriptor, GraphCanvas.SnapPoint(new Point(world.X - GraphCanvas.NodeWidth / 2, world.Y - 20)));
            }

            _dragging = false;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        return item;
    }
}
