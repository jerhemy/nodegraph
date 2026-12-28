using System.Text.Json.Nodes;
using NodeGraph.Abstractions;

namespace NodeGraph.Nodes.Core;

/// <summary>
/// Asks for values when the workflow runs. Run (in the editor, on the dashboard) shows a form with the fields of every
/// Input Form in the workflow; the run API takes them as its payload. The engine binds the values when the run starts,
/// and this node passes on its own fields' values as one item.
/// </summary>
[Node("core.input-form", "Input Form", Category = "Flow", Icon = "form",
      Description = "Asks for values, such as a URL, when you run the workflow, and passes them on as one item.")]
public sealed partial class InputFormNode : NodeBase
{
    [Parameter("Inputs", Description = "The fields to ask for. Use a value as {{ $json.name }} in the next node, or "
        + "{{ $inputs.name }} anywhere in the workflow. The run API takes them as its payload: { \"url\": \"…\" }."),
     Editor(EditorKind.Fields)]
    public JsonNode? Inputs { get; set; }

    [Output("Values")]
    public partial JsonObject Values { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        var given = context.RunInputs;
        var values = new JsonObject();
        foreach (var field in (Inputs as JsonArray ?? []).OfType<JsonObject>())
        {
            if (field["name"] is JsonValue name && name.TryGetValue<string>(out var key) && !string.IsNullOrWhiteSpace(key))
            {
                key = key.Trim();
                values[key] = given[key]?.DeepClone();
            }
        }

        Values = values;
        return ValueTask.CompletedTask;
    }
}
