using Avalonia.Media;
using Avalonia.Media.Immutable;
using Nodecraft.Abstractions;

namespace Nodecraft.Desktop.Canvas;

/// <summary>The web editor's colours, in light and dark variants.</summary>
public sealed class CanvasTheme
{
    public required IBrush Canvas { get; init; }
    public required IBrush Dot { get; init; }
    public required IBrush Panel { get; init; }
    public required IBrush Border { get; init; }
    public required IBrush BorderStrong { get; init; }
    public required IBrush Text { get; init; }
    public required IBrush Muted { get; init; }
    public required IBrush Accent { get; init; }
    public required IBrush AccentSoft { get; init; }
    public required IBrush Danger { get; init; }
    public required IBrush Warn { get; init; }
    public required IBrush Trigger { get; init; }
    public required IBrush TriggerSoft { get; init; }
    public required IBrush Ok { get; init; }
    public required IBrush OkSoft { get; init; }
    public required IBrush DangerSoft { get; init; }
    public required IBrush Panel2 { get; init; }
    public required IReadOnlyDictionary<PortKind, IBrush> Ports { get; init; }

    public IBrush Port(PortType type)
    {
        var kind = type.Kind == PortKind.List ? type.Element?.Kind ?? PortKind.Any : type.Kind;
        return Ports.GetValueOrDefault(kind, Muted);
    }

    private static IBrush B(string hex) => new ImmutableSolidColorBrush(Color.Parse(hex));

    public static CanvasTheme Light { get; } = new()
    {
        Canvas = B("#f0f1f5"), Dot = B("#c9ccd8"), Panel = B("#ffffff"), Border = B("#e2e3ea"), BorderStrong = B("#c9cbd6"),
        Text = B("#1d1f27"), Muted = B("#6b6f80"), Accent = B("#6d5dfc"), AccentSoft = B("#ecebff"),
        Danger = B("#d6384b"), Warn = B("#b7791f"), Trigger = B("#f06a3b"), TriggerSoft = B("#fde9e1"),
        Ok = B("#2f9e6b"), OkSoft = B("#e5f5ee"), DangerSoft = B("#fdecee"), Panel2 = B("#f7f7fa"),
        Ports = new Dictionary<PortKind, IBrush>
        {
            [PortKind.Any] = B("#9aa0b4"), [PortKind.Json] = B("#9aa0b4"), [PortKind.String] = B("#2f9e6b"),
            [PortKind.Integer] = B("#2b7fd8"), [PortKind.Number] = B("#2b7fd8"), [PortKind.Boolean] = B("#c2410c"),
            [PortKind.DateTime] = B("#a855f7"), [PortKind.Duration] = B("#a855f7"), [PortKind.Object] = B("#6d5dfc"),
            [PortKind.List] = B("#0e9aa7"), [PortKind.Binary] = B("#be185d"), [PortKind.Named] = B("#ca8a04"),
        },
    };

    public static CanvasTheme Dark { get; } = new()
    {
        Canvas = B("#14151c"), Dot = B("#2c2f3c"), Panel = B("#181a22"), Border = B("#2a2d39"), BorderStrong = B("#3a3e4d"),
        Text = B("#e6e7ee"), Muted = B("#9095a8"), Accent = B("#8b7dff"), AccentSoft = B("#2a2550"),
        Danger = B("#f2667a"), Warn = B("#e0a842"), Trigger = B("#f37a50"), TriggerSoft = B("#3a2219"),
        Ok = B("#43c38a"), OkSoft = B("#173226"), DangerSoft = B("#3a1d24"), Panel2 = B("#1e2029"),
        Ports = new Dictionary<PortKind, IBrush>
        {
            [PortKind.Any] = B("#8a90a6"), [PortKind.Json] = B("#8a90a6"), [PortKind.String] = B("#43c38a"),
            [PortKind.Integer] = B("#5aa6ff"), [PortKind.Number] = B("#5aa6ff"), [PortKind.Boolean] = B("#fb8c4b"),
            [PortKind.DateTime] = B("#c084fc"), [PortKind.Duration] = B("#c084fc"), [PortKind.Object] = B("#9d90ff"),
            [PortKind.List] = B("#22c3cf"), [PortKind.Binary] = B("#ec4899"), [PortKind.Named] = B("#eab308"),
        },
    };
}
