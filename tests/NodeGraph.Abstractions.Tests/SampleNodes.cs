using System.Text.Json.Nodes;

namespace NodeGraph.Abstractions.Tests.Samples;

public enum GreetingStyle
{
    Hello,
    Howdy,
    GoodMorning,
}

/// <summary>Single primary input: runs once per item.</summary>
[Node("test.greet", "Greet", Category = "Test", Icon = "hand", Description = "Greets each name.")]
public sealed partial class GreetNode : NodeBase
{
    [Parameter("Style")]
    public GreetingStyle Style { get; set; } = GreetingStyle.Hello;

    [Input("Name", Required = true)]
    public partial string Name { get; set; }

    [Output("Message")]
    public partial string Message { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        var greeting = Style switch
        {
            GreetingStyle.Howdy => "Howdy",
            GreetingStyle.GoodMorning => "Good morning",
            _ => "Hello",
        };
        Message = $"{greeting}, {Name}!";
        return ValueTask.CompletedTask;
    }
}

/// <summary>Each item goes to exactly one branch.</summary>
[Node("flow.if", "If", Category = "Flow")]
public sealed partial class IfNode : NodeBase
{
    [Input("Value")]
    public partial JsonNode? Value { get; set; }

    [Input("Condition", Required = true)]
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

/// <summary>Many primary input: runs once with the whole array.</summary>
[Node("math.sum", "Sum", Category = "Math")]
public sealed partial class SumNode : NodeBase
{
    [Input("Values", RunOnEmpty = true)]
    public partial Items<double> Values { get; set; }

    [Output("Total")]
    public partial double Total { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        Total = Values.Sum();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Emits one item per array element via Emit().</summary>
[Node("items.split-out", "Split Out", Category = "Items")]
public sealed partial class SplitOutNode : NodeBase
{
    [Input("List", Required = true)]
    public partial JsonArray List { get; set; }

    [Output("Item")]
    public partial JsonNode? Item { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        foreach (var element in List)
        {
            Emit(nameof(Item), element?.DeepClone());
        }

        return ValueTask.CompletedTask;
    }
}

public sealed record Order(string Sku, int Quantity);

public sealed record Product(string Sku, decimal Price);

/// <summary>Mixes a Single primary (per order) with a Many secondary (whole catalog every call).</summary>
[Node("test.price", "Price Order", Category = "Test")]
public sealed partial class PriceNode : NodeBase
{
    [Input("Order", Required = true)]
    public partial Order Order { get; set; }

    [Input("Catalog")]
    public partial Items<Product> Catalog { get; set; }

    [Input("Discount")]
    public partial decimal Discount { get; set; }

    [Output("Total")]
    public partial decimal Total { get; set; }

    [Output("Missing")]
    public partial string Missing { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        var product = Catalog.FirstOrDefault(p => p.Sku == Order.Sku);
        if (product is null)
        {
            Missing = Order.Sku;
        }
        else
        {
            Total = (product.Price * Order.Quantity) - Discount;
        }

        return ValueTask.CompletedTask;
    }
}

public enum HttpVerb
{
    Get,
    Post,
    Put,
}

public sealed class BearerToken
{
    public required string Token { get; init; }
}

/// <summary>Parameters, show-when, editors and credentials.</summary>
[Node("test.request", "Request", Version = 2, Idempotent = false)]
public sealed partial class RequestNode : NodeBase
{
    [Parameter]
    public HttpVerb Method { get; set; } = HttpVerb.Get;

    [Parameter("Timeout (ms)")]
    public int TimeoutMs { get; set; } = 30000;

    [Input("URL", Required = true)]
    public partial string Url { get; set; }

    [Input("Headers")]
    public partial IReadOnlyDictionary<string, string>? Headers { get; set; }

    [Input("Body"), ShowWhen(nameof(Method), HttpVerb.Post, HttpVerb.Put)]
    public partial JsonNode? Body { get; set; }

    [Input("Script"), Editor(EditorKind.Code, Language = "csharp")]
    public partial string? Script { get; set; }

    [Credential("http.bearer", Required = true)]
    public BearerToken? Auth { get; set; }

    [Output("Summary")]
    public partial string Summary { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        Summary = $"{Method.ToString().ToUpperInvariant()} {Url} ({TimeoutMs}ms) as {Auth!.Token}";
        return ValueTask.CompletedTask;
    }
}

/// <summary>A trigger with a parameter: fires once, then waits for cancellation.</summary>
[Node("test.tick", "Tick", Category = "Triggers")]
public sealed partial class TickTrigger : TriggerBase
{
    [Parameter("Count")]
    public int Count { get; set; } = 1;

    public override async Task RunAsync(ITriggerContext context, CancellationToken cancellationToken)
    {
        var items = Enumerable.Range(0, Count).Select(i => Abstractions.Item.From(new { tick = i })).ToArray();
        await context.FireAsync(items, cancellationToken);
    }
}
