using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace NodeGraph.Desktop.Views;

public static class Dialogs
{
    /// <summary>
    /// A question with two answers. Returns <paramref name="first"/> or <paramref name="second"/> (the default
    /// button), or null when the dialog is closed without an answer.
    /// </summary>
    public static async Task<string?> ChooseAsync(Window owner, string title, string message, string first, string second)
    {
        string? result = null;
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var a = new Button { Content = first };
        var b = new Button { Content = second, Classes = { "primary" }, IsDefault = true };
        a.Click += (_, _) => { result = first; dialog.Close(); };
        b.Click += (_, _) => { result = second; dialog.Close(); };

        dialog.Content = new Border
        {
            Classes = { "panel" },
            Child = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Margin = new Thickness(0, 6, 0, 0),
                        Children = { a, b },
                    },
                },
            },
        };

        await dialog.ShowDialog(owner);
        return result;
    }

    /// <summary>A small modal question; true when the user picks <paramref name="confirm"/>.</summary>
    public static async Task<bool> ConfirmAsync(Window owner, string title, string message, string confirm, string cancel = "Cancel", bool danger = false)
    {
        var result = false;
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var yes = new Button { Content = confirm, Classes = { danger ? "danger-solid" : "primary" }, IsDefault = true };
        var no = new Button { Content = cancel, IsCancel = true };
        yes.Click += (_, _) => { result = true; dialog.Close(); };
        no.Click += (_, _) => dialog.Close();

        dialog.Content = new Border
        {
            Classes = { "panel" },
            Child = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Margin = new Thickness(0, 6, 0, 0),
                        Children = { no, yes },
                    },
                },
            },
        };

        await dialog.ShowDialog(owner);
        return result;
    }
}
