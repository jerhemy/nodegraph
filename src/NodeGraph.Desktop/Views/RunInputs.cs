using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using NodeGraph.Workflows;

namespace NodeGraph.Desktop.Views;

/// <summary>Asks for a workflow's inputs before a manual run.</summary>
public static partial class RunInputs
{
    // What was entered last, per workflow, so the next run starts from it.
    private static readonly Dictionary<string, JsonObject> Remembered = new(StringComparer.Ordinal);

    /// <summary>The values to run with, or null when the user cancels.</summary>
    public static async Task<JsonObject?> AskAsync(Window owner, string workflowId, string title, IReadOnlyList<WorkflowInput> inputs)
    {
        var remembered = Remembered.GetValueOrDefault(workflowId);
        var values = new JsonObject();
        foreach (var input in inputs)
        {
            values[input.Name] = (remembered?[input.Name] ?? input.Default)?.DeepClone();
        }

        JsonObject? result = null;
        var dialog = new Window
        {
            Title = $"Run {title}",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var fields = new StackPanel();
        var errors = new Dictionary<string, TextBlock>();
        var readers = new Dictionary<string, Func<JsonNode?>>();
        Control? first = null;
        foreach (var input in inputs)
        {
            var (control, read) = Control(input, values[input.Name], placeholder: null);
            readers[input.Name] = read;
            first ??= control;
            var error = new TextBlock { Text = "Fill this in to run.", Classes = { "error", "small" }, IsVisible = false };
            errors[input.Name] = error;
            var field = (StackPanel)Ui.Field(input.Required ? input.DisplayName + " *" : input.DisplayName, control, input.Description);
            field.Children.Add(error);
            fields.Children.Add(field);
        }

        var run = new Button { Content = Icons.Label("play", "Run", 14), Classes = { "primary" }, IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        cancel.Click += (_, _) => dialog.Close();
        run.Click += (_, _) =>
        {
            foreach (var (name, read) in readers)
            {
                values[name] = read();
            }

            var missing = inputs.Where(i => i.Required && IsEmpty(values[i.Name])).Select(i => i.Name).ToHashSet();
            foreach (var (name, error) in errors)
            {
                error.IsVisible = missing.Contains(name);
            }

            if (missing.Count > 0)
            {
                return;
            }

            Remembered[workflowId] = (JsonObject)values.DeepClone();
            result = new JsonObject(values.Where(p => p.Value is not null).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
            dialog.Close();
        };

        dialog.Content = new Border
        {
            Classes = { "panel" },
            Child = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = $"Run {title}", FontSize = 15, FontWeight = FontWeight.SemiBold },
                    fields,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, run },
                    },
                },
            },
        };
        dialog.Opened += (_, _) => first?.Focus();

        await dialog.ShowDialog(owner);
        return result;
    }

    /// <summary>
    /// The control that asks for one input's value, and how to read its value (null when empty). Toggles and lists
    /// call <paramref name="changed"/> when picked; text boxes are read when needed.
    /// </summary>
    internal static (Control Control, Func<JsonNode?> Read) Control(WorkflowInput input, JsonNode? value, string? placeholder, Action? changed = null)
    {
        switch (input.Type)
        {
            case WorkflowInputType.Boolean:
            {
                var toggle = new ToggleSwitch { IsChecked = value is JsonValue v && v.TryGetValue<bool>(out var b) && b, OnContent = "Yes", OffContent = "No" };
                toggle.IsCheckedChanged += (_, _) => changed?.Invoke();
                return (toggle, () => toggle.IsChecked == true);
            }

            case WorkflowInputType.Select:
            {
                var options = new List<string> { placeholder ?? "Choose…" };
                options.AddRange(input.Options);
                var current = Text(value);
                var combo = new ComboBox
                {
                    ItemsSource = options,
                    SelectedIndex = Math.Max(0, options.FindIndex(1, o => o == current)),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                combo.SelectionChanged += (_, _) => changed?.Invoke();
                return (combo, () => combo.SelectedIndex > 0 ? JsonValue.Create(options[combo.SelectedIndex]) : null);
            }

            case WorkflowInputType.Number:
            {
                var box = new TextBox { Text = Text(value), PlaceholderText = placeholder };
                box.TextChanged += (_, _) =>
                {
                    var text = box.Text?.Trim();
                    box.Classes.Set("invalid", !string.IsNullOrEmpty(text) && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
                };
                return (box, () =>
                {
                    // Not a number: passed on as text, and the run refuses it with a message.
                    var text = box.Text?.Trim();
                    return string.IsNullOrEmpty(text) ? null
                        : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? JsonValue.Create(number)
                        : JsonValue.Create(text);
                });
            }

            default:
            {
                var multiline = input.Type == WorkflowInputType.Multiline;
                var box = new TextBox
                {
                    Text = Text(value),
                    PlaceholderText = placeholder,
                    AcceptsReturn = multiline,
                    TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    MinHeight = multiline ? 70 : 0,
                };
                return (box, () => string.IsNullOrEmpty(box.Text) ? null : JsonValue.Create(box.Text));
            }
        }
    }

    internal static string? Text(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => value.ToJsonString(),
    };

    private static bool IsEmpty(JsonNode? value) => value is null || (value is JsonValue v && v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s));

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    internal static partial Regex NamePattern();
}

/// <summary>The inspector's editor for an Input Form's <c>inputs</c> parameter: one block per input.</summary>
public sealed class InputsEditor : StackPanel
{
    private static readonly (WorkflowInputType Type, string Label)[] Types =
    [
        (WorkflowInputType.Text, "Text"), (WorkflowInputType.Multiline, "Multiline"), (WorkflowInputType.Number, "Number"),
        (WorkflowInputType.Boolean, "Yes / no"), (WorkflowInputType.Select, "Choice"),
    ];

    private readonly Action<JsonNode?> _commit;
    private readonly List<JsonObject> _inputs;
    private string _saved;

    public InputsEditor(JsonNode? value, Action<JsonNode?> commit)
    {
        _commit = commit;
        _inputs = value is JsonArray array ? array.OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList() : [];
        _saved = _inputs.Count == 0 ? "" : new JsonArray(_inputs.Select(i => (JsonNode?)i.DeepClone()).ToArray()).ToJsonString();
        Spacing = 8;
        Render();
    }

    private void Render()
    {
        Children.Clear();
        for (var i = 0; i < _inputs.Count; i++)
        {
            Children.Add(Block(i));
        }

        var add = new Button { Classes = { "link" }, Content = Icons.Label("plus", "Add input", 13), HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += (_, _) =>
        {
            var names = _inputs.Select(i => RunInputs.Text(i["name"])).ToHashSet();
            var n = _inputs.Count + 1;
            while (names.Contains($"input{n}"))
            {
                n++;
            }

            _inputs.Add(new JsonObject { ["name"] = _inputs.Count == 0 ? "url" : $"input{n}", ["type"] = "text" });
            Save(rerender: true);
        };
        Children.Add(add);
    }

    private Border Block(int index)
    {
        var input = _inputs[index];
        var parsed = Parse(input);

        var name = new TextBox { Text = parsed.Name, PlaceholderText = "name", Classes = { "mono" } };
        var nameError = new TextBlock { Classes = { "error", "small" }, IsVisible = false };
        void CheckName()
        {
            var text = name.Text ?? "";
            var problem = !RunInputs.NamePattern().IsMatch(text) ? "Letters, digits and _ only."
                : _inputs.Where((other, j) => j != index && string.Equals(RunInputs.Text(other["name"]), text, StringComparison.OrdinalIgnoreCase)).Any() ? "Used twice."
                : null;
            nameError.Text = problem;
            nameError.IsVisible = problem is not null;
            name.Classes.Set("invalid", problem is not null);
            ToolTip.SetTip(name, problem ?? $"Use it as {{{{ $inputs.{text} }}}}");
        }

        CheckName();
        name.TextChanged += (_, _) => CheckName();
        name.LostFocus += (_, _) =>
        {
            input["name"] = (name.Text ?? "").Trim().Replace(' ', '_');
            CheckName();
            Save();
        };

        var up = IconButton("arrow-up", "Move up", index > 0, () => Move(index, -1));
        var down = IconButton("arrow-down", "Move down", index < _inputs.Count - 1, () => Move(index, 1));
        var remove = IconButton("x", "Remove input", true, () =>
        {
            _inputs.RemoveAt(index);
            Save(rerender: true);
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { up, down, remove } };
        DockPanel.SetDock(buttons, Dock.Right);
        var nameRow = new DockPanel { Children = { buttons, name } };

        var type = new ComboBox
        {
            ItemsSource = Types.Select(t => t.Label).ToList(),
            SelectedIndex = Array.FindIndex(Types, t => t.Type == parsed.Type),
            Width = 112,
        };
        type.SelectionChanged += (_, _) =>
        {
            if (type.SelectedIndex >= 0 && Types[type.SelectedIndex].Type != parsed.Type)
            {
                input["type"] = Types[type.SelectedIndex].Type.ToString().ToLowerInvariant();
                input.Remove("default");
                Save(rerender: true);
            }
        };
        var label = TextField(input, "label", $"Label ({parsed.Name})");
        DockPanel.SetDock(type, Dock.Left);
        var typeRow = new DockPanel { Children = { type, label } };
        label.Margin = new Thickness(6, 0, 0, 0);

        var block = new StackPanel { Spacing = 6, Children = { nameRow, nameError, typeRow } };
        if (parsed.Type == WorkflowInputType.Select)
        {
            var options = new TextBox { Text = string.Join(", ", parsed.Options), PlaceholderText = "Choices, comma-separated" };
            options.LostFocus += (_, _) =>
            {
                var list = (options.Text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                input["options"] = new JsonArray(list.Select(o => (JsonNode?)JsonValue.Create(o)).ToArray());
                Save(rerender: true);
            };
            block.Children.Add(options);
        }

        Func<JsonNode?> readDefault = () => null;
        void SaveDefault()
        {
            if (readDefault() is { } value)
            {
                input["default"] = value;
            }
            else
            {
                input.Remove("default");
            }

            Save();
        }

        (var defaultControl, readDefault) = RunInputs.Control(parsed, parsed.Default,
            parsed.Type == WorkflowInputType.Select ? "No default" : "Default (optional)", SaveDefault);
        defaultControl.LostFocus += (_, _) => SaveDefault();
        var required = new CheckBox { Content = "Required", IsChecked = parsed.Required, Margin = new Thickness(8, 0, 0, 0) };
        required.IsCheckedChanged += (_, _) =>
        {
            if (required.IsChecked == true)
            {
                input["required"] = true;
            }
            else
            {
                input.Remove("required");
            }

            Save();
        };
        DockPanel.SetDock(required, Dock.Right);
        block.Children.Add(new DockPanel { Children = { required, defaultControl } });
        block.Children.Add(TextField(input, "description", "Help text (optional)"));

        return new Border { Classes = { "card" }, Padding = new Thickness(8), Child = block };
    }

    private TextBox TextField(JsonObject input, string key, string watermark)
    {
        var box = new TextBox { Text = RunInputs.Text(input[key]), PlaceholderText = watermark };
        box.LostFocus += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(box.Text))
            {
                input.Remove(key);
            }
            else
            {
                input[key] = box.Text.Trim();
            }

            Save();
        };
        return box;
    }

    private static Button IconButton(string icon, string tip, bool enabled, Action click)
    {
        var button = new Button { Classes = { "icon", "ghost" }, Content = new IconView { Icon = icon, Size = 13 }, IsEnabled = enabled, Padding = new Thickness(4) };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    private void Move(int index, int by)
    {
        (_inputs[index], _inputs[index + by]) = (_inputs[index + by], _inputs[index]);
        Save(rerender: true);
    }

    // Commits only real changes, so focus moving around doesn't mark the workflow as edited.
    private void Save(bool rerender = false)
    {
        var value = _inputs.Count == 0 ? null : new JsonArray(_inputs.Select(i => (JsonNode?)i.DeepClone()).ToArray());
        var json = value?.ToJsonString() ?? "";
        if (json != _saved)
        {
            _saved = json;
            _commit(value);
        }

        if (rerender)
        {
            Render();
        }
    }

    private static WorkflowInput Parse(JsonObject input) =>
        WorkflowInputs.Of(new WorkflowNode { Parameters = { [WorkflowInputs.Parameter] = new JsonArray(input.DeepClone()) } }) is [var parsed]
            ? parsed
            : new WorkflowInput(RunInputs.Text(input["name"]) ?? "", Enum.TryParse<WorkflowInputType>(RunInputs.Text(input["type"]), true, out var t) ? t : WorkflowInputType.Text)
            {
                Required = input["required"] is JsonValue r && r.TryGetValue<bool>(out var b) && b,
                Default = input["default"]?.DeepClone(),
                Options = input["options"] is JsonArray o ? o.Select(RunInputs.Text).OfType<string>().ToList() : [],
            };
}
