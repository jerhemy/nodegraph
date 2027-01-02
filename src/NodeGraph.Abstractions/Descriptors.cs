using System.Text.Json.Nodes;

namespace NodeGraph.Abstractions;

public enum NodeKind
{
    Action,
    Trigger,
}

/// <summary>How many times a node's code runs per node execution, derived from its primary input.</summary>
public enum RunsPer
{
    /// <summary>Once per item of a Single primary input.</summary>
    Item,

    /// <summary>Once, with Many inputs holding the whole array (or when the node has no inputs).</summary>
    Execution,
}

public enum PortCardinality
{
    /// <summary>The node sees one item's value at a time.</summary>
    Single,

    /// <summary>The node sees the whole item array.</summary>
    Many,
}

public enum EditorKind
{
    Auto,
    Text,
    Multiline,
    Number,
    Toggle,
    Select,
    KeyValue,
    Json,
    Code,
    DateTime,

    /// <summary>A list of input fields (name, label, type, required, default), as an Input Form's run form.</summary>
    Fields,
}

/// <summary>Everything the editor needs to render a node type and validate its connections.</summary>
public sealed record NodeDescriptor(
    string Type,
    int Version,
    string DisplayName,
    NodeKind Kind,
    RunsPer RunsPer,
    IReadOnlyList<PortDescriptor> Inputs,
    IReadOnlyList<PortDescriptor> Outputs,
    IReadOnlyList<ParameterDescriptor> Parameters,
    IReadOnlyList<CredentialDescriptor> Credentials)
{
    public string? Category { get; init; }

    public string? Icon { get; init; }

    public string? Description { get; init; }

    public bool Idempotent { get; init; } = true;

    /// <summary>Ports depend on parameters; resolve them through <see cref="IDynamicPorts"/>.</summary>
    public bool DynamicPorts { get; init; }
}

public sealed record PortDescriptor(string Name, string DisplayName, PortType Type, PortCardinality Cardinality)
{
    public string? Description { get; init; }

    public bool Required { get; init; }

    public bool Primary { get; init; }

    public bool RunOnEmpty { get; init; }

    /// <summary>Added by the host rather than declared by the node (e.g. the <c>trigger</c> ordering input).</summary>
    public bool Implicit { get; init; }

    public EditorHint? Editor { get; init; }

    public ShowWhenCondition? ShowWhen { get; init; }

    /// <summary>
    /// On an output: the fields its items are known to have, filled in by the host, so the editor can offer them
    /// before the node has run. Null when nothing is known (the output is plain JSON).
    /// </summary>
    public IReadOnlyList<PortField>? Fields { get; init; }

    /// <summary>
    /// The ordering input every action node has. Connect any output to it to run this node after that one.
    /// When no data input is connected, its items drive per-item execution (with <c>$json</c> = each item).
    /// </summary>
    public static PortDescriptor TriggerInput { get; } = new("trigger", "Trigger", PortType.Any, PortCardinality.Many)
    {
        Implicit = true,
        Description = "Run after the connected node. Its items drive iteration when no data input is connected.",
    };
}

/// <summary>A field of an output's items: its path (<c>body.host</c>) and type.</summary>
public sealed record PortField(string Path, PortType Type);

public sealed record ParameterDescriptor(string Name, string DisplayName, PortType Type)
{
    public string? Description { get; init; }

    public bool Required { get; init; }

    public JsonNode? Default { get; init; }

    public EditorHint? Editor { get; init; }

    public ShowWhenCondition? ShowWhen { get; init; }
}

public sealed record CredentialDescriptor(string Slot, string CredentialType, bool Required);

/// <summary>A kind of credential and the fields its form has.</summary>
public sealed record CredentialTypeDescriptor(string Type, string DisplayName, IReadOnlyList<CredentialFieldDescriptor> Fields)
{
    public string? Description { get; init; }

    /// <summary>
    /// Builds a descriptor from a credential class: its public settable properties are the fields.
    /// Fields named like password, token, secret, passphrase or private key are secret unless marked otherwise.
    /// </summary>
    public static CredentialTypeDescriptor From(Type credentialClass, string typeId)
    {
        var info = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<CredentialTypeAttribute>(credentialClass);
        var fields = credentialClass.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0)
            .Select(p =>
            {
                var field = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<CredentialFieldAttribute>(p);
                var name = System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(p.Name);
                var looksSecret = SecretNames.Any(s => p.Name.Contains(s, StringComparison.OrdinalIgnoreCase));
                return new CredentialFieldDescriptor(name, field?.DisplayName ?? Humanize(p.Name))
                {
                    Description = field?.Description,
                    Secret = field?.Secret ?? looksSecret,
                    Multiline = field?.Multiline ?? false,
                    Required = field?.Required ?? false,
                };
            })
            .ToList();

        return new CredentialTypeDescriptor(info?.Id ?? typeId, info?.DisplayName ?? Humanize(credentialClass.Name), fields)
        {
            Description = info?.Description,
        };
    }

    private static readonly string[] SecretNames = ["password", "token", "secret", "passphrase", "privatekey", "apikey"];

    private static string Humanize(string name)
    {
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]))
            {
                builder.Append(' ');
                builder.Append(char.ToLowerInvariant(name[i]));
            }
            else
            {
                builder.Append(name[i]);
            }
        }

        return builder.ToString();
    }
}

public sealed record CredentialFieldDescriptor(string Name, string DisplayName)
{
    public string? Description { get; init; }

    public bool Secret { get; init; }

    public bool Multiline { get; init; }

    public bool Required { get; init; }
}

public sealed record EditorHint(EditorKind Kind)
{
    public string? Language { get; init; }

    /// <summary>Choices for <see cref="EditorKind.Select"/>.</summary>
    public IReadOnlyList<string>? Options { get; init; }
}

/// <summary>Show the port/parameter only when <see cref="Parameter"/> has one of the values in <see cref="In"/>.</summary>
public sealed record ShowWhenCondition(string Parameter, IReadOnlyList<string> In);
