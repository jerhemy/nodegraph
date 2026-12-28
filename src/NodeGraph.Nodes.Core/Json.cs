using System.Text.Json;
using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Nodes.Core;

[Node("json.parse", "Parse JSON", Category = "Data/JSON", Icon = "braces",
      Description = "Turns JSON text into data. Data that is already parsed passes through.")]
public sealed partial class ParseJsonNode : NodeBase
{
    [Input("Text", Required = true, Description = "JSON text, e.g. a file's contents or an HTTP body. {{ $json }} uses the whole item.")]
    public partial JsonNode? Text { get; set; }

    [Parameter("Fail on invalid JSON", Description = "When off, text that isn't JSON goes to the Invalid output.")]
    public bool FailOnError { get; set; } = true;

    [Output("Data")]
    public partial JsonNode? Data { get; set; }

    [Output("Invalid")]
    public partial string Invalid { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        if (Text is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            Data = Text?.DeepClone();
            return ValueTask.CompletedTask;
        }

        var text = value.GetValue<string>().TrimStart('﻿');
        try
        {
            Data = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException e)
        {
            if (FailOnError)
            {
                throw new NodeExecutionException($"The text isn't valid JSON: {e.Message}", e) { Port = "text" };
            }

            context.Logger.LogWarning("Not valid JSON: {Reason}", e.Message);
            Invalid = text;
        }

        return ValueTask.CompletedTask;
    }
}

[Node("json.stringify", "To JSON Text", Category = "Data/JSON", Icon = "file-json",
      Description = "Turns data into JSON text.")]
public sealed partial class StringifyJsonNode : NodeBase
{
    [Input("Data", Description = "What to convert. {{ $json }} uses the whole item.")]
    public partial JsonNode? Data { get; set; }

    [Parameter("Indented", Description = "Pretty-print with line breaks and indentation.")]
    public bool Indented { get; set; } = true;

    [Output("Text")]
    public partial string Text { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        Text = Data?.ToJsonString(new JsonSerializerOptions { WriteIndented = Indented }) ?? "null";
        return ValueTask.CompletedTask;
    }
}

public enum FieldSelectionMode
{
    /// <summary>Keep only the listed fields.</summary>
    Keep,

    /// <summary>Keep everything except the listed fields.</summary>
    Remove,
}

[Node("json.fields", "Keep / Remove Fields", Category = "Data/JSON", Icon = "list-filter",
      Description = "Trims data down to the fields you list, or removes them.")]
public sealed partial class SelectFieldsNode : NodeBase
{
    [Input("Data", Description = "The object or list to trim. {{ $json }} uses the whole item.")]
    public partial JsonNode? Data { get; set; }

    [Parameter("Mode")]
    public FieldSelectionMode Mode { get; set; } = FieldSelectionMode.Keep;

    [Parameter("Fields", Required = true,
               Description = "One path per line (or comma-separated): 'name', 'address.city', 'items[*].id', 'items[0]', 'meta.*'."),
     Editor(EditorKind.Multiline)]
    public string Fields { get; set; } = "";

    [Output("Data")]
    public partial JsonNode? Result { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        var paths = JsonPaths.SplitList(Fields);
        if (paths.Count == 0)
        {
            throw new NodeExecutionException("List at least one field.");
        }

        Result = Mode == FieldSelectionMode.Keep ? JsonPaths.Keep(Data, paths) : JsonPaths.Remove(Data, paths);
        return ValueTask.CompletedTask;
    }
}

public enum MatchHandling
{
    /// <summary>The first match.</summary>
    First,

    /// <summary>A list of every match.</summary>
    List,

    /// <summary>One output item per match.</summary>
    SplitIntoItems,
}

[Node("json.get", "Get Value", Category = "Data/JSON", Icon = "search",
      Description = "Pulls one value (or every match) out of data by path.")]
public sealed partial class GetValueNode : NodeBase
{
    [Input("Data", Description = "Where to look. {{ $json }} uses the whole item.")]
    public partial JsonNode? Data { get; set; }

    [Input("Path", Required = true, Description = "e.g. 'result.leases', 'items[0].name' or 'items[*].id'.")]
    public partial string Path { get; set; }

    [Parameter("Matches", Description = "What to output when the path has a wildcard and matches several values.")]
    public MatchHandling Matches { get; set; } = MatchHandling.First;

    [Parameter("Fail if missing", Description = "When off, a path that matches nothing goes to the Missing output.")]
    public bool FailIfMissing { get; set; }

    [Output("Value")]
    public partial JsonNode? Value { get; set; }

    [Output("Missing")]
    public partial JsonNode? Missing { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        var matches = JsonPaths.Select(Data, Path).ToList();
        if (matches.Count == 0)
        {
            if (FailIfMissing)
            {
                throw new NodeExecutionException($"Nothing at '{Path}'.") { Port = "path" };
            }

            Missing = Data?.DeepClone();
            return ValueTask.CompletedTask;
        }

        switch (Matches)
        {
            case MatchHandling.List:
                Value = new JsonArray(matches.Select(m => m?.DeepClone()).ToArray());
                break;
            case MatchHandling.SplitIntoItems:
                foreach (var match in matches)
                {
                    Emit(nameof(Value), match?.DeepClone());
                }

                break;
            default:
                Value = matches[0]?.DeepClone();
                break;
        }

        return ValueTask.CompletedTask;
    }
}
