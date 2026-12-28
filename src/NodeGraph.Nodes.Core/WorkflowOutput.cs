using System.Text.Json.Nodes;
using NodeGraph.Abstractions;

namespace NodeGraph.Nodes.Core;

/// <summary>
/// Marks what the workflow returns. The engine saves the items that reach it as the run's result, which the run API
/// (<c>GET /api/runs/{id}/result</c>) and "when finished" webhooks return. One item is returned as itself, several as
/// a list. When several Workflow Output nodes run, their items are joined in the order the nodes finish.
/// </summary>
[Node(TypeName, "Workflow Output", Category = "Flow", Icon = "output",
      Description = "Returns these items as the run's result, to the run API and to webhooks that respond when finished.")]
public sealed partial class WorkflowOutputNode : NodeBase
{
    public const string TypeName = "core.output";

    [Parameter("Always a list", Description = "Return a list even when there's one item (or none), so callers always get the same shape.")]
    public bool AlwaysList { get; set; }

    [Input("Value", RunOnEmpty = true, Description = "The items to return.")]
    public partial Items<JsonNode?> Value { get; set; }

    [Output("Value", Description = "The same items, to carry on after returning them.")]
    public partial Items<JsonNode?> Output { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        Output = Value.Select(v => v?.DeepClone()).ToArray();
        return ValueTask.CompletedTask;
    }
}
