using System.Text.Json.Nodes;

namespace NodeGraph.Workflows;

/// <summary>
/// What a workflow returns: the items that reach its Workflow Output nodes. The engine collects them into the run's
/// result, which the run API and "when finished" webhooks return.
/// </summary>
public static class WorkflowOutputs
{
    public const string OutputType = "core.output";

    /// <summary>The node parameter that makes the result a list even for one item or none.</summary>
    public const string AlwaysListParameter = "alwaysList";

    /// <summary>Whether the workflow has a Workflow Output node that is turned on.</summary>
    public static bool Declares(WorkflowDefinition workflow) =>
        workflow.Nodes.Any(n => !n.Disabled && n.Type == OutputType);

    public static bool AlwaysList(WorkflowNode node) =>
        node.Parameters.GetValueOrDefault(AlwaysListParameter) is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    /// <summary>
    /// The result from the items the Workflow Output nodes received: one item as itself, several as a list, none as
    /// null. <paramref name="alwaysList"/> makes it a list in every case.
    /// </summary>
    public static JsonNode? Shape(IReadOnlyList<JsonNode?> items, bool alwaysList) =>
        !alwaysList && items.Count <= 1
            ? items.FirstOrDefault()?.DeepClone()
            : new JsonArray(items.Select(i => i?.DeepClone()).ToArray());
}
