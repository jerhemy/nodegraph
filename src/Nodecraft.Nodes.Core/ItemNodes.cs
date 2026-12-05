using System.Text.Json.Nodes;
using Nodecraft.Abstractions;

namespace Nodecraft.Nodes.Core;

[Node("items.set-field", "Set Field", Category = "Items", Icon = "pencil",
      Description = "Sets a field on each item.")]
public sealed partial class SetFieldNode : NodeBase
{
    [Parameter("Field", Required = true, Description = "Dot path, e.g. 'customer.name'.")]
    public string Field { get; set; } = "field";

    [Input("Item")]
    public partial JsonObject? Item { get; set; }

    [Input("Value")]
    public partial JsonNode? Value { get; set; }

    [Output("Item")]
    public partial JsonObject Result { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        var result = (JsonObject?)Item?.DeepClone() ?? [];
        var segments = Field.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var target = result;
        foreach (var segment in segments[..^1])
        {
            if (target[segment] is not JsonObject child)
            {
                target[segment] = child = [];
            }

            target = child;
        }

        target[segments[^1]] = Value?.DeepClone();
        Result = result;
        return ValueTask.CompletedTask;
    }
}

[Node("items.split-out", "Split Out", Category = "Items", Icon = "list",
      Description = "Turns one item holding an array into one item per element.")]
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

[Node("items.aggregate", "Aggregate", Category = "Items", Icon = "layers",
      Description = "Collects all items into one item holding a list.")]
public sealed partial class AggregateNode : NodeBase
{
    [Input("Items", RunOnEmpty = true)]
    public partial Items<JsonNode?> Items { get; set; }

    [Output("List")]
    public partial JsonArray List { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        List = new JsonArray(Items.Select(i => i?.DeepClone()).ToArray());
        return ValueTask.CompletedTask;
    }
}

[Node("items.filter", "Filter", Category = "Items", Icon = "filter",
      Description = "Keeps only the items that match a condition.")]
public sealed partial class FilterNode : NodeBase
{
    [Input("Value")]
    public partial JsonNode? Value { get; set; }

    [Input("Keep", Required = true, Description = "Usually an expression, e.g. {{ $json.active }}.")]
    public partial bool Keep { get; set; }

    [Output("Kept")]
    public partial JsonNode? Kept { get; set; }

    [Output("Discarded")]
    public partial JsonNode? Discarded { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        if (Keep)
        {
            Kept = Value;
        }
        else
        {
            Discarded = Value;
        }

        return ValueTask.CompletedTask;
    }
}

public enum SortDirection
{
    Ascending,
    Descending,
}

[Node("items.sort", "Sort", Category = "Items", Icon = "sort",
      Description = "Orders items by a field.")]
public sealed partial class SortNode : NodeBase
{
    [Parameter("Field", Description = "Path to sort by, e.g. 'price' or 'customer.name'. Empty sorts by the whole value.")]
    public string? Field { get; set; }

    [Parameter("Direction")]
    public SortDirection Direction { get; set; } = SortDirection.Ascending;

    [Input("Items")]
    public partial Items<JsonNode?> Items { get; set; }

    [Output("Items")]
    public partial Items<JsonNode?> Sorted { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        JsonNode? Key(JsonNode? item) => string.IsNullOrWhiteSpace(Field) ? item : JsonPaths.First(item, Field, out _);

        // OrderBy is stable, so equal keys keep their incoming order.
        var keyed = Items.Select(i => (Item: i, Key: Key(i)));
        var sorted = Direction == SortDirection.Descending
            ? keyed.OrderByDescending(p => p.Key, JsonValueComparer.Instance)
            : keyed.OrderBy(p => p.Key, JsonValueComparer.Instance);
        Sorted = sorted.Select(p => p.Item?.DeepClone()).ToArray();
        return ValueTask.CompletedTask;
    }
}

[Node("items.dedupe", "Remove Duplicates", Category = "Items", Icon = "dedupe",
      Description = "Drops items that repeat an earlier one.")]
public sealed partial class RemoveDuplicatesNode : NodeBase
{
    [Parameter("Compare fields", Description = "Paths that make an item unique, one per line or comma-separated. Empty compares whole items.")]
    public string? Fields { get; set; }

    [Input("Items")]
    public partial Items<JsonNode?> Items { get; set; }

    [Output("Unique")]
    public partial Items<JsonNode?> Unique { get; set; }

    [Output("Duplicates")]
    public partial Items<JsonNode?> Duplicates { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        var paths = JsonPaths.SplitList(Fields);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<JsonNode?>();
        var duplicates = new List<JsonNode?>();
        foreach (var item in Items)
        {
            var key = paths.Count == 0
                ? item?.ToJsonString() ?? "null"
                : string.Join('\u001f', paths.Select(p => JsonPaths.First(item, p, out _)?.ToJsonString() ?? "null"));
            (seen.Add(key) ? unique : duplicates).Add(item?.DeepClone());
        }

        Unique = unique;
        Duplicates = duplicates;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Orders JSON values: null first, then booleans, numbers, strings (case-insensitive), then anything else as JSON text.</summary>
internal sealed class JsonValueComparer : IComparer<JsonNode?>
{
    public static JsonValueComparer Instance { get; } = new();

    public int Compare(JsonNode? x, JsonNode? y)
    {
        var (rx, ry) = (Rank(x), Rank(y));
        if (rx != ry)
        {
            return rx.CompareTo(ry);
        }

        return rx switch
        {
            0 => 0,
            1 => x!.GetValue<bool>().CompareTo(y!.GetValue<bool>()),
            2 => x!.GetValue<double>().CompareTo(y!.GetValue<double>()),
            3 => StringComparer.OrdinalIgnoreCase.Compare(x!.GetValue<string>(), y!.GetValue<string>()),
            _ => string.CompareOrdinal(x!.ToJsonString(), y!.ToJsonString()),
        };
    }

    private static int Rank(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.Null => 0,
            System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => 1,
            System.Text.Json.JsonValueKind.Number => 2,
            System.Text.Json.JsonValueKind.String => 3,
            _ => 4,
        }
        : node is null ? 0 : 4;
}

[Node("items.limit", "Limit", Category = "Items", Icon = "scissors",
      Description = "Keeps the first N items.")]
public sealed partial class LimitNode : NodeBase
{
    [Parameter("Max items")]
    public int Max { get; set; } = 10;

    [Input("Items")]
    public partial Items<JsonNode?> Items { get; set; }

    [Output("Items")]
    public partial Items<JsonNode?> Kept { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        Kept = Items.Take(Max).ToArray();
        return ValueTask.CompletedTask;
    }
}
