using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Nodes.Core;

[Node("flow.if", "If", Category = "Flow", Icon = "split",
      Description = "Routes each item to True or False.")]
public sealed partial class IfNode : NodeBase
{
    [Input("Value", Description = "The item to route.")]
    public partial JsonNode? Value { get; set; }

    [Input("Condition", Required = true, Description = "Usually an expression, e.g. {{ $json.price > 100 }}.")]
    public partial bool Condition { get; set; }

    [Output("True")]
    public partial JsonNode? True { get; set; }

    [Output("False")]
    public partial JsonNode? False { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        if (Condition)
        {
            True = Value;
        }
        else
        {
            False = Value;
        }

        return ValueTask.CompletedTask;
    }
}

public enum MergeMode
{
    Append,
    CombineByPosition,
}

[Node("flow.merge", "Merge", Category = "Flow", Icon = "merge",
      Description = "Joins two branches back together.")]
public sealed partial class MergeNode : NodeBase
{
    [Parameter("Mode")]
    public MergeMode Mode { get; set; } = MergeMode.Append;

    [Input("A", RunOnEmpty = true)]
    public partial Items<JsonNode?> A { get; set; }

    [Input("B")]
    public partial Items<JsonNode?> B { get; set; }

    [Output("Merged")]
    public partial Items<JsonNode?> Merged { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        Merged = Mode switch
        {
            MergeMode.CombineByPosition => A.Zip(B, Combine).ToArray(),
            _ => A.Concat(B).Select(n => n?.DeepClone()).ToArray(),
        };
        return ValueTask.CompletedTask;
    }

    private static JsonNode? Combine(JsonNode? a, JsonNode? b)
    {
        if (a is not JsonObject left || b is not JsonObject right)
        {
            return new JsonArray(a?.DeepClone(), b?.DeepClone());
        }

        var combined = (JsonObject)left.DeepClone();
        foreach (var (key, value) in right)
        {
            combined[key] = value?.DeepClone();
        }

        return combined;
    }
}

[Node("flow.stop", "Stop and Error", Category = "Flow", Icon = "stop",
      Description = "Fails the run with your message, e.g. on a branch that should never happen.")]
public sealed partial class StopAndErrorNode : NodeBase
{
    [Input("Value", Description = "The item that reached this node.")]
    public partial JsonNode? Value { get; set; }

    [Input("Message", Required = true, Description = "Shown as the error. Expressions work, e.g. Order {{ $json.id }} has no customer.")]
    public partial string Message { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken) =>
        throw new NodeExecutionException(string.IsNullOrWhiteSpace(Message) ? "Stopped by Stop and Error." : Message);
}

[Node("flow.wait", "Wait", Category = "Flow", Icon = "hourglass",
      Description = "Pauses before passing items on.")]
public sealed partial class WaitNode : NodeBase
{
    [Parameter("Duration (ms)")]
    public int DurationMs { get; set; } = 1000;

    [Input("Value")]
    public partial JsonNode? Value { get; set; }

    [Output("Value")]
    public partial JsonNode? Output { get; set; }

    public override async ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        context.Logger.LogDebug("Waiting {Duration} ms", DurationMs);
        await Task.Delay(DurationMs, cancellationToken);
        Output = Value;
    }
}
