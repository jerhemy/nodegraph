using System.Text.Json.Nodes;

namespace Nodecraft.Engine.Expressions;

/// <summary>What an expression can see: the current item, other nodes' output, and run metadata.</summary>
public interface IExpressionScope
{
    /// <summary><c>$json</c>: the current input item's JSON.</summary>
    JsonNode? Json { get; }

    /// <summary><c>$itemIndex</c>: index of the current item in the input.</summary>
    int ItemIndex { get; }

    /// <summary><c>$input.all()</c>: every item's JSON on the input that drives this node.</summary>
    IReadOnlyList<JsonNode?> InputItems { get; }

    /// <summary><c>$('Name').item</c>: the item of that node that the current item was derived from.</summary>
    JsonNode? PairedItem(string nodeName);

    /// <summary><c>$('Name').all()</c>: that node's output items.</summary>
    IReadOnlyList<JsonNode?> NodeItems(string nodeName);

    /// <summary><c>$workflow</c>: <c>{ id, name }</c>.</summary>
    JsonObject Workflow { get; }

    /// <summary><c>$execution</c>: <c>{ id, mode }</c>.</summary>
    JsonObject Execution { get; }

    /// <summary><c>$inputs</c>: the values the run was given for the workflow's inputs.</summary>
    JsonObject Inputs { get; }

    DateTimeOffset Now { get; }
}

/// <summary>An expression failed to parse or evaluate.</summary>
public sealed class ExpressionException(string message) : Exception(message);

/// <summary>A scope with fixed values, for tests and for evaluating outside a run.</summary>
public sealed class StaticExpressionScope : IExpressionScope
{
    public JsonNode? Json { get; init; }

    public int ItemIndex { get; init; }

    public IReadOnlyList<JsonNode?> InputItems { get; init; } = [];

    public Dictionary<string, IReadOnlyList<JsonNode?>> Nodes { get; init; } = [];

    public JsonObject Workflow { get; init; } = new() { ["id"] = "wf_static", ["name"] = "Static" };

    public JsonObject Execution { get; init; } = new() { ["id"] = "run_static", ["mode"] = "manual" };

    public JsonObject Inputs { get; init; } = [];

    public DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;

    public JsonNode? PairedItem(string nodeName) =>
        NodeItems(nodeName) is { Count: > 0 } items ? items[Math.Min(ItemIndex, items.Count - 1)] : null;

    public IReadOnlyList<JsonNode?> NodeItems(string nodeName) =>
        Nodes.TryGetValue(nodeName, out var items)
            ? items
            : throw new ExpressionException($"No node named '{nodeName}' has run.");
}
