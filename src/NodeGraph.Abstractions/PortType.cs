namespace NodeGraph.Abstractions;

public enum PortKind
{
    Any,
    String,
    Integer,
    Number,
    Boolean,
    DateTime,
    Duration,
    Json,
    Object,
    List,
    Binary,
    Named,
}

/// <summary>Result of checking whether an output can be linked to an input.</summary>
public enum ConnectionCompatibility
{
    /// <summary>The link is rejected.</summary>
    Incompatible,

    /// <summary>Types match (or widen losslessly).</summary>
    Compatible,

    /// <summary>Allowed with an implicit conversion (e.g. number → string, T → List(T)). Shown as a badge.</summary>
    Converted,

    /// <summary>Allowed, but the value is type-checked at run time (Any/Json → specific type).</summary>
    RuntimeChecked,

    /// <summary>Allowed with a warning (e.g. objects with different schemas).</summary>
    Warning,
}

/// <summary>
/// The type of each item's JSON on a port. A port of type Object(Customer) carries zero or more
/// Customer items; List(T) means each item itself contains a list.
/// </summary>
public sealed record PortType(PortKind Kind, PortType? Element = null, string? SchemaRef = null, string? Id = null)
{
    public static PortType Any { get; } = new(PortKind.Any);
    public static PortType String { get; } = new(PortKind.String);
    public static PortType Integer { get; } = new(PortKind.Integer);
    public static PortType Number { get; } = new(PortKind.Number);
    public static PortType Boolean { get; } = new(PortKind.Boolean);
    public static PortType DateTime { get; } = new(PortKind.DateTime);
    public static PortType Duration { get; } = new(PortKind.Duration);
    public static PortType Json { get; } = new(PortKind.Json);
    public static PortType Binary { get; } = new(PortKind.Binary);

    public static PortType ListOf(PortType element) => new(PortKind.List, Element: element);

    public static PortType ObjectOf(string? schemaRef = null) => new(PortKind.Object, SchemaRef: schemaRef);

    public static PortType Named(string id) => new(PortKind.Named, Id: id);

    private bool IsPrimitive => Kind is PortKind.String or PortKind.Integer or PortKind.Number
        or PortKind.Boolean or PortKind.DateTime or PortKind.Duration;

    /// <summary>Connection rules from the contracts design (section 3.2).</summary>
    public static ConnectionCompatibility Check(PortType from, PortType to)
    {
        if (to.Kind is PortKind.Any or PortKind.Json)
        {
            return ConnectionCompatibility.Compatible;
        }

        if (from == to)
        {
            return ConnectionCompatibility.Compatible;
        }

        if (from.Kind is PortKind.Any or PortKind.Json)
        {
            return ConnectionCompatibility.RuntimeChecked;
        }

        if (from.Kind == PortKind.Integer && to.Kind == PortKind.Number)
        {
            return ConnectionCompatibility.Compatible;
        }

        if (from.IsPrimitive && to.Kind == PortKind.String)
        {
            return ConnectionCompatibility.Converted;
        }

        if (from.Kind == PortKind.List && to.Kind == PortKind.List)
        {
            return Check(from.Element ?? Any, to.Element ?? Any);
        }

        if (to.Kind == PortKind.List)
        {
            return Check(from, to.Element ?? Any) == ConnectionCompatibility.Incompatible
                ? ConnectionCompatibility.Incompatible
                : ConnectionCompatibility.Converted;
        }

        if (from.Kind == PortKind.Object && to.Kind == PortKind.Object)
        {
            return from.SchemaRef is null || to.SchemaRef is null || from.SchemaRef == to.SchemaRef
                ? ConnectionCompatibility.Compatible
                : ConnectionCompatibility.Warning;
        }

        return ConnectionCompatibility.Incompatible;
    }
}
