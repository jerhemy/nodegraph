using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace NodeGraph.Desktop.Views;

/// <summary>The NodeGraph mark: two connected nodes on a violet tile.</summary>
public sealed class Logo : Control
{
    private static readonly IBrush Tile = new SolidColorBrush(Color.Parse("#6d5dfc"));
    private static readonly Geometry Wire = Geometry.Parse("M10 11h4M18 21h4M14 11c4 0 0 10 4 10");

    public Logo()
    {
        Width = 22;
        Height = 22;
    }

    public override void Render(DrawingContext context) => Draw(context, Math.Min(Bounds.Width, Bounds.Height));

    /// <summary>Draws the mark in a <paramref name="size"/>-pixel square at the origin.</summary>
    public static void Draw(DrawingContext context, double size)
    {
        var scale = size / 32;
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            context.DrawRectangle(Tile, null, new Rect(0, 0, 32, 32), 8, 8);
            context.DrawGeometry(null, new Pen(Brushes.White, 2.4, lineCap: PenLineCap.Round), Wire);
            context.DrawEllipse(Brushes.White, null, new Point(9, 11), 2.6, 2.6);
            context.DrawEllipse(Brushes.White, null, new Point(23, 21), 2.6, 2.6);
        }
    }

    /// <summary>The mark as a window and tray icon; null where drawing to a bitmap isn't available.</summary>
    public static WindowIcon? CreateIcon()
    {
        try
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize(64, 64), new Vector(96, 96));
            using (var context = bitmap.CreateDrawingContext())
            {
                Draw(context, 64);
            }

            var png = new MemoryStream();
            bitmap.Save(png, new PngBitmapEncoderOptions());
            png.Position = 0;
            return new WindowIcon(png);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or NotImplementedException)
        {
            return null;
        }
    }
}
