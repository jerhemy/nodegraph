using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace NodeGraph.Desktop;

public static partial class Icons
{
    private static readonly Dictionary<string, Geometry?> Cache = [];

    /// <summary>Node descriptor icon names (as the web editor maps them) to Lucide icons.</summary>
    private static readonly Dictionary<string, string> NodeIcons = new()
    {
        ["play"] = "play", ["clock"] = "clock", ["webhook"] = "webhook", ["split"] = "split", ["merge"] = "merge",
        ["hourglass"] = "hourglass", ["pencil"] = "pencil", ["list"] = "list", ["layers"] = "layers", ["filter"] = "filter",
        ["scissors"] = "scissors", ["globe"] = "globe", ["text"] = "type", ["terminal"] = "square-terminal",
        ["file"] = "file-down", ["file-read"] = "file-up", ["braces"] = "braces", ["file-json"] = "file-json",
        ["list-filter"] = "list-filter", ["search"] = "scan-search", ["sort"] = "arrow-down-up", ["dedupe"] = "copy-minus",
        ["stop"] = "octagon-x", ["hash"] = "hash", ["bot"] = "bot", ["sparkles"] = "sparkles",
        ["form"] = "text-cursor-input", ["output"] = "log-out",
    };

    /// <summary>The Lucide icon for a node type's icon name; a box when it has none or an unknown one.</summary>
    public static string ForNode(string? icon) => icon is not null && NodeIcons.TryGetValue(icon, out var name) ? name : "box";

    public static Geometry? Get(string name)
    {
        if (!Cache.TryGetValue(name, out var geometry))
        {
            try
            {
                geometry = Paths.TryGetValue(name, out var data) ? Geometry.Parse(data) : null;
            }
            catch (FormatException)
            {
                geometry = null;
            }

            Cache[name] = geometry;
        }

        return geometry;
    }

    /// <summary>Draws an icon centred in <paramref name="box"/> at <paramref name="size"/> pixels.</summary>
    public static void Draw(DrawingContext context, string name, Rect box, double size, IBrush brush, double strokeWidth = 2)
    {
        if ((Get(name) ?? Get("box")) is not { } geometry)
        {
            return;
        }

        var scale = size / 24;
        var origin = new Point(box.Center.X - size / 2, box.Center.Y - size / 2);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(origin.X, origin.Y)))
        {
            context.DrawGeometry(null, new Pen(brush, strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
        }
    }

    /// <summary>An icon followed by a label, for buttons.</summary>
    public static StackPanel Label(string icon, string text, double size = 15) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        Children =
        {
            new IconView { Icon = icon, Size = size, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
        },
    };
}

/// <summary>A Lucide icon drawn in the inherited text colour.</summary>
public sealed class IconView : Control
{
    public static readonly StyledProperty<string> IconProperty = AvaloniaProperty.Register<IconView, string>(nameof(Icon), "box");
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<IconView, double>(nameof(Size), 16);
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<IconView>();

    static IconView()
    {
        AffectsRender<IconView>(IconProperty, SizeProperty, ForegroundProperty);
        AffectsMeasure<IconView>(SizeProperty);
    }

    public string Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }

    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        if (Foreground is { } brush)
        {
            Icons.Draw(context, Icon, new Rect(Bounds.Size), Size, brush, Size <= 14 ? 2.2 : 2);
        }
    }
}
