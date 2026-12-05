using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Nodecraft.Abstractions;

/// <summary>Implemented by generated node classes.</summary>
public interface IHasNodeDescriptor
{
    static abstract NodeDescriptor Descriptor { get; }
}

public sealed record NodeRegistration(NodeDescriptor Descriptor, Type NodeType);

/// <summary>The generated list of node types in an assembly.</summary>
public interface INodeCatalog
{
    IReadOnlyList<NodeRegistration> Nodes { get; }
}

/// <summary>Emitted by the generator so hosts can find an assembly's nodes without scanning types.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class NodeCatalogAttribute(
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type catalogType)
    : Attribute
{
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    public Type CatalogType { get; } = catalogType;
}

public static class NodeCatalogs
{
    /// <summary>Returns the node types declared in <paramref name="assembly"/>, or none if it has no catalog.</summary>
    public static IReadOnlyList<NodeRegistration> Discover(Assembly assembly)
    {
        var attribute = assembly.GetCustomAttribute<NodeCatalogAttribute>();
        if (attribute is null)
        {
            return [];
        }

        var catalog = (INodeCatalog)Activator.CreateInstance(attribute.CatalogType)!;
        return catalog.Nodes;
    }
}
