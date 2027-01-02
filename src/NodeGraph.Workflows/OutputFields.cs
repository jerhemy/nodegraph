using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NodeGraph.Abstractions;

namespace NodeGraph.Workflows;

/// <summary>Works out which fields an output's items have, from the class the node returns.</summary>
internal static class OutputFields
{
    private const int MaxDepth = 3;

    // A webhook's item is built by the host, so no class describes it. 'body', 'query' and 'headers' depend on the caller.
    private const string WebhookType = "core.webhook";
    private static readonly IReadOnlyList<PortField> WebhookFields =
    [
        new("body", PortType.Json), new("query", PortType.ObjectOf()), new("headers", PortType.ObjectOf()),
        new("method", PortType.String), new("path", PortType.String),
    ];

    /// <summary>Whether items of this type can hold fields at all; text and numbers can't.</summary>
    public static bool CanHaveFields(PortType type) =>
        type.Kind is PortKind.Any or PortKind.Json or PortKind.Object or PortKind.List or PortKind.Named;

    /// <summary>The descriptor with <see cref="PortDescriptor.Fields"/> filled in on the outputs that can be described.</summary>
    public static NodeDescriptor Describe(NodeDescriptor descriptor, Type nodeType)
    {
        if (descriptor.Outputs.All(o => o.Fields is not null))
        {
            return descriptor;
        }

        var outputs = descriptor.Outputs.Select(o => o.Fields is not null ? o : o with
        {
            Fields = descriptor.Type == WebhookType ? WebhookFields : FieldsOf(o, nodeType),
        });
        return descriptor with { Outputs = outputs.ToList() };
    }

    private static IReadOnlyList<PortField>? FieldsOf(PortDescriptor output, Type nodeType)
    {
        if (output.Type is not { Kind: PortKind.Object, SchemaRef: not null })
        {
            return null;
        }

        var property = nodeType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(p => string.Equals(p.Name, output.Name, StringComparison.OrdinalIgnoreCase));
        if (property is null)
        {
            return null;
        }

        var type = property.PropertyType;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Items<>))
        {
            type = type.GetGenericArguments()[0];
        }

        var fields = new List<PortField>();
        Add(type, "", 1, fields);
        return fields.Count > 0 ? fields : null;
    }

    private static void Add(Type type, string prefix, int depth, List<PortField> fields)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetMethod is not { IsPublic: true } || property.GetIndexParameters().Length > 0
                || property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always })
            {
                continue;
            }

            var path = prefix + (property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name));
            var value = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var kind = TypeOf(value);
            fields.Add(new PortField(path, kind));
            if (kind.Kind == PortKind.Object && depth < MaxDepth && !typeof(JsonNode).IsAssignableFrom(value) && !typeof(IEnumerable).IsAssignableFrom(value))
            {
                Add(value, path + ".", depth + 1, fields);
            }
        }
    }

    private static PortType TypeOf(Type type) => type switch
    {
        _ when type == typeof(string) || type == typeof(Guid) || type == typeof(Uri) || type == typeof(char) || type.IsEnum => PortType.String,
        _ when type == typeof(bool) => PortType.Boolean,
        _ when type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
            || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte) => PortType.Integer,
        _ when type == typeof(double) || type == typeof(float) || type == typeof(decimal) => PortType.Number,
        _ when type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) => PortType.DateTime,
        _ when type == typeof(TimeSpan) => PortType.Duration,
        _ when type == typeof(JsonObject) => PortType.ObjectOf(),
        _ when typeof(JsonNode).IsAssignableFrom(type) || type == typeof(JsonElement) || type == typeof(object) => PortType.Json,
        _ when typeof(IDictionary).IsAssignableFrom(type) || type.GetInterfaces().Append(type).Any(i => i.IsGenericType
            && i.GetGenericTypeDefinition() is var g && (g == typeof(IReadOnlyDictionary<,>) || g == typeof(IDictionary<,>))) => PortType.ObjectOf(),
        _ when typeof(IEnumerable).IsAssignableFrom(type) => PortType.ListOf(ElementOf(type)),
        _ => PortType.ObjectOf(),
    };

    private static PortType ElementOf(Type type)
    {
        var element = type.IsArray ? type.GetElementType()
            : type.GetInterfaces().Append(type).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
        return element is null || element == type ? PortType.Any : TypeOf(Nullable.GetUnderlyingType(element) ?? element);
    }
}
