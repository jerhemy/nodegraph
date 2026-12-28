using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace NodeGraph.Abstractions;

/// <summary>Shared JSON settings for item values and descriptors.</summary>
public static class NodeJson
{
    public static JsonSerializerOptions Options { get; } = Create(resolver: null);

    // One set of options per unloadable plugin, kept only as long as the plugin's load context is alive.
    private static readonly ConditionalWeakTable<AssemblyLoadContext, JsonSerializerOptions> PluginOptions = new();

    /// <summary>
    /// The options to (de)serialize <paramref name="type"/> with. Types from an unloadable plugin get options of their
    /// own: JSON metadata caches hold on to every type they see, so sharing <see cref="Options"/> would keep an
    /// unloaded plugin in memory.
    /// </summary>
    public static JsonSerializerOptions For(Type type) =>
        type.IsCollectible && CollectibleContext(type) is { } context
            ? PluginOptions.GetValue(context, static _ => Create(new DefaultJsonTypeInfoResolver()))
            : Options;

    // A resolver instance of its own also keeps System.Text.Json from sharing one metadata cache between options
    // that are otherwise configured alike.
    private static JsonSerializerOptions Create(IJsonTypeInfoResolver? resolver)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        if (resolver is not null)
        {
            options.TypeInfoResolver = resolver;
        }

        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    // The unloadable context a type (or one of its generic arguments / element type) comes from.
    private static AssemblyLoadContext? CollectibleContext(Type type)
    {
        if (type.Assembly.IsCollectible)
        {
            return AssemblyLoadContext.GetLoadContext(type.Assembly);
        }

        if (type.HasElementType && type.GetElementType() is { } element)
        {
            return CollectibleContext(element);
        }

        return type.IsGenericType
            ? type.GetGenericArguments().Select(CollectibleContext).FirstOrDefault(c => c is not null)
            : null;
    }
}

/// <summary>
/// Converts between item JSON and typed port values. Used by generated code.
/// TODO: have the generator emit a JsonSerializerContext so this works under Native AOT (agents).
/// </summary>
public static class NodeValueConverter
{
    public static T FromJson<T>(JsonNode? node)
    {
        if (node is null)
        {
            return default!;
        }

        if (node is T direct)
        {
            return direct;
        }

        if (typeof(T) == typeof(object))
        {
            return (T)(object)node;
        }

        if (typeof(T) == typeof(string))
        {
            // Implicit primitive → string conversion (connection rule "Converted").
            return (T)(object)(node is JsonValue ? node.ToString() : node.ToJsonString(NodeJson.Options));
        }

        try
        {
            return node.Deserialize<T>(NodeJson.For(typeof(T)))!;
        }
        catch (JsonException ex)
        {
            throw new NodeExecutionException(
                $"Value {Truncate(node.ToJsonString())} can't be converted to {typeof(T).Name}.", ex);
        }
    }

    public static JsonNode? ToJson<T>(T value) => value switch
    {
        null => null,
        JsonNode node => node,

        // Serialize by the runtime type, with that type's options (T may be object or an interface).
        _ => JsonSerializer.SerializeToNode(value, value.GetType(), NodeJson.For(value.GetType())),
    };

    public static Items<T> ToItems<T>(IReadOnlyList<Item> items)
    {
        var values = new T[items.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = FromJson<T>(items[i].Json);
        }

        return new Items<T>(values);
    }

    private static string Truncate(string s) => s.Length <= 80 ? s : s[..77] + "...";
}
