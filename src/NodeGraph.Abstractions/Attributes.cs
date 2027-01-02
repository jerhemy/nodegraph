namespace NodeGraph.Abstractions;

/// <summary>
/// Marks a class as a NodeGraph node type. The class must be <c>partial</c> and derive from
/// <see cref="NodeBase"/> (actions) or <see cref="TriggerBase"/> (triggers). The source generator
/// emits its <see cref="NodeDescriptor"/> and the binding code that maps items to properties.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class NodeAttribute(string type, string displayName) : Attribute
{
    /// <summary>Stable node type id, e.g. <c>http.request</c>. Lowercase, dot-separated.</summary>
    public string Type { get; } = type;

    public string DisplayName { get; } = displayName;

    /// <summary>Bump when the node's ports or parameters change incompatibly.</summary>
    public int Version { get; set; } = 1;

    public string? Category { get; set; }

    public string? Icon { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// False for nodes with external side effects that must not repeat (e.g. "send email").
    /// Non-idempotent nodes are not retried automatically after a lost agent lease.
    /// </summary>
    public bool Idempotent { get; set; } = true;
}

/// <summary>
/// Declares an input port. The property must be <c>partial</c>.
/// A property of type <c>T</c> is a Single port (one item's value at a time); a property of type
/// <see cref="Items{T}"/> is a Many port (the whole item array).
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class InputAttribute(string? displayName = null) : Attribute
{
    public string? DisplayName { get; } = displayName;

    /// <summary>Port name override. Defaults to the camelCased property name.</summary>
    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>The input must be connected or have an inline value/expression.</summary>
    public bool Required { get; set; }

    /// <summary>
    /// The input that decides how many times the node runs. Defaults to the first declared input.
    /// </summary>
    public bool Primary { get; set; }

    /// <summary>For a Many primary input: run the node even when zero items arrive.</summary>
    public bool RunOnEmpty { get; set; }
}

/// <summary>Declares an output port. The property must be <c>partial</c>.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class OutputAttribute(string? displayName = null) : Attribute
{
    public string? DisplayName { get; } = displayName;

    public string? Name { get; set; }

    public string? Description { get; set; }
}

/// <summary>Declares a parameter: static configuration edited in the side panel, not linkable.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class ParameterAttribute(string? displayName = null) : Attribute
{
    public string? DisplayName { get; } = displayName;

    public string? Name { get; set; }

    public string? Description { get; set; }

    public bool Required { get; set; }
}

/// <summary>Declares a credential slot of the given credential type, resolved by the engine.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class CredentialAttribute(string credentialType) : Attribute
{
    public string CredentialType { get; } = credentialType;

    public string? Name { get; set; }

    public bool Required { get; set; }
}

/// <summary>
/// Names a credential class (the type of a <see cref="CredentialAttribute"/> property) for the credentials screen.
/// Optional: without it the type id from the slot and a humanized class name are used.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class CredentialTypeAttribute(string id, string displayName) : Attribute
{
    public string Id { get; } = id;

    public string DisplayName { get; } = displayName;

    public string? Description { get; set; }
}

/// <summary>Describes a field of a credential class. Secret fields are encrypted at rest and masked in the editor until asked for.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class CredentialFieldAttribute(string? displayName = null) : Attribute
{
    public string? DisplayName { get; } = displayName;

    public string? Description { get; set; }

    public bool Secret { get; set; }

    /// <summary>Edited as multi-line text (e.g. a private key).</summary>
    public bool Multiline { get; set; }

    public bool Required { get; set; }
}

/// <summary>Only show this port or parameter in the editor when a parameter has one of the given values.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class ShowWhenAttribute(string parameter, params object[] values) : Attribute
{
    /// <summary>The parameter's property name (use <c>nameof</c>) or port-style name.</summary>
    public string Parameter { get; } = parameter;

    public object[] Values { get; } = values;
}

/// <summary>Overrides the editor widget used for an input or parameter.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class EditorAttribute(EditorKind kind) : Attribute
{
    public EditorKind Kind { get; } = kind;

    /// <summary>Language for <see cref="EditorKind.Code"/> editors, e.g. <c>csharp</c>.</summary>
    public string? Language { get; set; }
}

/// <summary>Registers a CLR type as a named port type (e.g. <c>ai.chat-message</c>).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum, Inherited = false)]
public sealed class PortTypeAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}
