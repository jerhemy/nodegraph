using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using NodeGraph.Workflows;

namespace NodeGraph.Desktop.Views;

/// <summary>Small building blocks shared by the panels; their look comes from the style classes in App.axaml.</summary>
public static class Ui
{
    public static TextBlock Text(string text, params string[] classes)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.Classes.AddRange(classes);
        return block;
    }

    public static TextBlock H4(string text) => Text(text.ToUpperInvariant(), "h4");

    public static TextBlock Hint(string text) => Text(text, "hint");

    public static Border Chip(string icon, bool trigger, double size = 28, double iconSize = 16)
    {
        var chip = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(trigger ? size / 2 : size / 4),
            Child = new IconView { Icon = icon, Size = iconSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        chip.Classes.Add("chip");
        if (trigger)
        {
            chip.Classes.Add("trigger");
        }

        return chip;
    }

    public static Border CountChip(int count) => new()
    {
        Classes = { "count-chip" },
        Child = new TextBlock { Text = count.ToString() },
    };

    /// <summary>A small rounded label, optionally with an icon; <paramref name="tone"/> is ok, warn, accent, danger or null.</summary>
    public static Border Tag(string text, string? tone = null, string? icon = null, string? tip = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (icon is not null)
        {
            content.Children.Add(new IconView { Icon = icon, Size = 11, VerticalAlignment = VerticalAlignment.Center });
        }

        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var tag = new Border { Classes = { "tag" }, Child = content };
        if (tone is not null)
        {
            tag.Classes.Add(tone);
        }

        if (tip is not null)
        {
            ToolTip.SetTip(tag, tip);
        }

        return tag;
    }

    /// <summary>Tags that wrap onto more lines when they don't fit.</summary>
    public static WrapPanel Tags(IEnumerable<Control> tags)
    {
        var panel = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        panel.Children.AddRange(tags);
        return panel;
    }

    public static Ellipse Dot(string state) => new() { Classes = { "dot", state }, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>A labelled field: label (with an optional type on the right), the editor, then a hint.</summary>
    public static Control Field(string label, Control editor, string? hint = null, string? type = null)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        if (type is not null)
        {
            var chip = Text(type, "muted", "small");
            chip.TextWrapping = TextWrapping.NoWrap;
            DockPanel.SetDock(chip, Dock.Right);
            header.Children.Add(chip);
        }

        var name = Text(label, "label");
        name.Margin = default;
        header.Children.Add(name);

        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12), Children = { header, editor } };
        if (hint is { Length: > 0 })
        {
            panel.Children.Add(Hint(hint));
        }

        return panel;
    }

    public static Border Issue(ValidationIssue issue, Action? onClick = null)
    {
        Control content = Text(issue.Message, "small");
        if (onClick is not null)
        {
            var button = new Button { Classes = { "link" }, Content = content, HorizontalAlignment = HorizontalAlignment.Left };
            button.Click += (_, _) => onClick();
            content = button;
        }

        return new Border
        {
            Classes = { "issue", issue.Severity == IssueSeverity.Error ? "issue-error" : "issue-warning" },
            Child = content,
        };
    }

    /// <summary>A collapsible section like HTML's details/summary: a chevron header that shows or hides its content.</summary>
    public static StackPanel Collapsible(Control header, Func<Control> content, bool open)
    {
        var chevron = new IconView { Icon = "chevron-right", Size = 14, VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = RelativePoint.Center };
        var toggle = new Button
        {
            Classes = { "row", "summary" },
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { chevron, header } },
        };
        var panel = new StackPanel { Margin = new Thickness(0, 4), Children = { toggle } };
        Control? body = null;

        void Set(bool expanded)
        {
            chevron.RenderTransform = expanded ? new RotateTransform(90) : null;
            if (expanded && body is null)
            {
                body = content(); // built on first open: item lists can be large
                panel.Children.Add(body);
            }

            if (body is not null)
            {
                body.IsVisible = expanded;
            }
        }

        var expanded = open;
        toggle.Click += (_, _) => Set(expanded = !expanded);
        Set(open);
        return panel;
    }
}
