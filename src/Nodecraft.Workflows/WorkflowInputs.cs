using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nodecraft.Workflows;

/// <summary>What kind of value a workflow input takes, and so which control asks for it.</summary>
public enum WorkflowInputType
{
    Text,
    Multiline,
    Number,
    Boolean,
    Select,
}

/// <summary>
/// A value a workflow asks for when it runs, declared on an Input Form node, e.g. the URL of a video to download.
/// Stored in the node's <c>inputs</c> parameter as <c>{ name, label, type, required, default, description, options }</c>.
/// </summary>
public sealed record WorkflowInput(string Name, WorkflowInputType Type = WorkflowInputType.Text)
{
    public string? Label { get; init; }

    public bool Required { get; init; }

    public JsonNode? Default { get; init; }

    public string? Description { get; init; }

    /// <summary>The choices of a <see cref="WorkflowInputType.Select"/> input.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Name : Label;
}

/// <summary>Reads the inputs Input Form nodes declare, and turns what a run was given into the values its nodes see.</summary>
public static partial class WorkflowInputs
{
    /// <summary>The node type that declares inputs: Input Form.</summary>
    public const string FormType = "core.input-form";

    /// <summary>The Input Form parameter that holds the inputs.</summary>
    public const string Parameter = "inputs";

    /// <summary>The trigger a manual run fires: the first enabled Manual Trigger.</summary>
    public static WorkflowNode? ManualTrigger(WorkflowDefinition workflow) =>
        workflow.Nodes.FirstOrDefault(n => !n.Disabled && n.Type == "core.manual-trigger");

    /// <summary>The workflow's enabled Input Form nodes.</summary>
    public static IEnumerable<WorkflowNode> Forms(WorkflowDefinition workflow) =>
        workflow.Nodes.Where(n => !n.Disabled && n.Type == FormType);

    /// <summary>
    /// The inputs a run of <paramref name="workflow"/> asks for: those of all its Input Form nodes, in order. When two
    /// forms declare the same name, the first one's input is used (the validator reports it).
    /// </summary>
    public static IReadOnlyList<WorkflowInput> ForManualRun(WorkflowDefinition workflow)
    {
        var inputs = new List<WorkflowInput>();
        foreach (var input in Forms(workflow).SelectMany(Of))
        {
            if (!inputs.Any(i => string.Equals(i.Name, input.Name, StringComparison.OrdinalIgnoreCase)))
            {
                inputs.Add(input);
            }
        }

        return inputs;
    }

    /// <summary>The inputs declared on <paramref name="form"/>; empty when it has none.</summary>
    public static IReadOnlyList<WorkflowInput> Of(WorkflowNode form) => Parse(form, out _);

    /// <summary>The inputs declared on <paramref name="form"/>, and what is wrong with the declaration.</summary>
    public static IReadOnlyList<WorkflowInput> Parse(WorkflowNode form, out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        problems = found;
        if (!form.Parameters.TryGetValue(Parameter, out var value) || value is null)
        {
            return [];
        }

        if (value is not JsonArray array)
        {
            found.Add("Inputs must be a list.");
            return [];
        }

        var inputs = new List<WorkflowInput>();
        foreach (var element in array)
        {
            if (element is not JsonObject field || Text(field["name"]) is not { } name)
            {
                found.Add("Every input needs a name.");
                continue;
            }

            if (!NamePattern().IsMatch(name))
            {
                found.Add($"Input name '{name}' can only have letters, digits and '_', and can't start with a digit.");
                continue;
            }

            if (inputs.Any(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                found.Add($"There is more than one input named '{name}'.");
                continue;
            }

            var type = Text(field["type"]) is { } typeName
                && Enum.TryParse<WorkflowInputType>(typeName, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                    ? parsed
                    : WorkflowInputType.Text;
            var options = field["options"] is JsonArray choices
                ? choices.Select(Text).OfType<string>().Distinct(StringComparer.Ordinal).ToList()
                : [];
            if (type == WorkflowInputType.Select && options.Count == 0)
            {
                found.Add($"Input '{name}' is a choice but has no options.");
            }

            inputs.Add(new WorkflowInput(name, type)
            {
                Label = Text(field["label"]),
                Required = field["required"] is JsonValue r && r.TryGetValue<bool>(out var required) && required,
                Default = field["default"]?.DeepClone(),
                Description = Text(field["description"]),
                Options = options,
            });
        }

        return inputs;
    }

    /// <summary>
    /// The values for a run: <paramref name="given"/> (an object of name → value, e.g. from the run form or the run API)
    /// converted to each input's type, with defaults for what wasn't given. Other properties of <paramref name="given"/> are
    /// kept. Returns null and the problems when a required input is missing or a value doesn't fit its input.
    /// </summary>
    public static JsonObject? Bind(IReadOnlyList<WorkflowInput> inputs, JsonNode? given, out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        problems = found;
        if (given is not (null or JsonObject))
        {
            found.Add("Give the inputs as a JSON object of name → value, e.g. { \"url\": \"https://…\" }.");
            return null;
        }

        var values = (JsonObject?)given?.DeepClone() ?? [];
        foreach (var input in inputs)
        {
            var key = values.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, input.Name, StringComparison.OrdinalIgnoreCase));
            var value = key is null ? null : values[key];
            if (key is not null && key != input.Name)
            {
                values.Remove(key);
            }

            if (IsEmpty(value))
            {
                value = input.Default?.DeepClone();
            }

            if (IsEmpty(value))
            {
                if (input.Required)
                {
                    found.Add($"Fill in '{input.DisplayName}'.");
                }

                values[input.Name] = input.Type == WorkflowInputType.Boolean ? false : null;
                continue;
            }

            values[input.Name] = Convert(input, value!, found);
        }

        return found.Count > 0 ? null : values;
    }

    /// <summary>The values a run fired by another trigger (a schedule, a webhook) sees: each input's default.</summary>
    public static JsonObject Defaults(IReadOnlyList<WorkflowInput> inputs)
    {
        var values = new JsonObject();
        foreach (var input in inputs)
        {
            values[input.Name] = input.Default?.DeepClone() ?? (input.Type == WorkflowInputType.Boolean ? false : null);
        }

        return values;
    }

    private static JsonNode? Convert(WorkflowInput input, JsonNode value, List<string> problems)
    {
        var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;
        switch (input.Type)
        {
            case WorkflowInputType.Number:
                if (value is JsonValue n && n.TryGetValue<double>(out var number))
                {
                    return JsonValue.Create(number);
                }

                if (text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                {
                    return number == Math.Floor(number) && Math.Abs(number) < 1e15 ? JsonValue.Create((long)number) : JsonValue.Create(number);
                }

                problems.Add($"'{input.DisplayName}' must be a number.");
                return null;

            case WorkflowInputType.Boolean:
                if (value is JsonValue b && b.TryGetValue<bool>(out var flag))
                {
                    return flag;
                }

                if (text is not null && bool.TryParse(text, out flag))
                {
                    return flag;
                }

                problems.Add($"'{input.DisplayName}' must be true or false.");
                return null;

            case WorkflowInputType.Select:
                var choice = text ?? Text(value);
                if (choice is not null && input.Options.FirstOrDefault(o => string.Equals(o, choice, StringComparison.OrdinalIgnoreCase)) is { } option)
                {
                    return option;
                }

                problems.Add($"'{input.DisplayName}' must be one of: {string.Join(", ", input.Options)}.");
                return null;

            default:
                return value is JsonValue ? JsonValue.Create(text ?? Text(value)) : value.DeepClone();
        }
    }

    private static bool IsEmpty(JsonNode? value) =>
        value is null || (value is JsonValue v && v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s));

    private static string? Text(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim(),
        JsonValue v => v.ToJsonString(),
        _ => null,
    };

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex NamePattern();
}
