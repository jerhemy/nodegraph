using System.Collections.Immutable;
using System.Reflection;
using NodeGraph.Abstractions;

namespace NodeGraph.Workflows;

/// <summary>
/// The node types available to workflows, keyed by (type, version). Action descriptors are augmented with the
/// implicit <c>trigger</c> input so the editor and validator see the same ports.
/// </summary>
/// <remarks>
/// Plugins can be added, updated and removed while the server runs. Every registration belongs to a source (a
/// plugin, or <see cref="BuiltInSource"/>), and <see cref="ReplaceSource"/> swaps a source's node types in one
/// step. Readers always see a consistent, immutable snapshot.
/// </remarks>
public sealed class NodeTypeRegistry
{
    public const string BuiltInSource = "built-in";

    private readonly Lock _lock = new();
    private volatile Snapshot _current = Snapshot.Empty;

    public NodeTypeRegistry(IEnumerable<Assembly> assemblies)
    {
        var builtIn = assemblies.ToList();
        ReplaceSource(BuiltInSource, builtIn.SelectMany(NodeCatalogs.Discover).ToList());
        Listeners.ReplaceSource(BuiltInSource, builtIn.SelectMany(NodeCatalogs.DiscoverListeners).ToList());
    }

    /// <summary>The run listeners the same sources provide (see <see cref="RunListenerRegistry"/>).</summary>
    public RunListenerRegistry Listeners { get; } = new();

    /// <summary>Increases whenever node types change.</summary>
    public long Version => _current.Version;

    /// <summary>Raised after node types change (on the thread that changed them).</summary>
    public event Action<long>? Changed;

    public IEnumerable<NodeRegistration> All =>
        _current.Nodes.Values.Select(e => e.Registration).OrderBy(n => n.Descriptor.Category).ThenBy(n => n.Descriptor.DisplayName);

    /// <summary>Every credential type a node slot uses.</summary>
    public IEnumerable<CredentialTypeDescriptor> CredentialTypes => _current.CredentialTypes.Values.OrderBy(t => t.DisplayName);

    public CredentialTypeDescriptor? FindCredentialType(string type) => _current.CredentialTypes.GetValueOrDefault(type);

    public NodeDescriptor? Find(string type, int version) => FindRegistration(type, version)?.Descriptor;

    public NodeRegistration? FindRegistration(string type, int version) =>
        _current.Nodes.TryGetValue((type, version), out var entry) ? entry.Registration : null;

    /// <summary>Which source (plugin) provides a node type, or null.</summary>
    public string? SourceOf(string type, int version) =>
        _current.Nodes.TryGetValue((type, version), out var entry) ? entry.Source : null;

    /// <summary>Registers one node type as built in.</summary>
    public void Add(NodeRegistration registration) =>
        ReplaceSource(BuiltInSource, [.. _current.Nodes.Values.Where(e => e.Source == BuiltInSource).Select(e => e.Registration), registration]);

    /// <summary>
    /// Makes <paramref name="registrations"/> the complete set of node types from <paramref name="source"/>:
    /// new ones are added, changed ones replaced, and ones no longer listed removed. A node type that another
    /// source already provides is skipped and returned as a conflict.
    /// </summary>
    public IReadOnlyList<string> ReplaceSource(string source, IReadOnlyList<NodeRegistration> registrations)
    {
        var conflicts = new List<string>();
        long version;
        lock (_lock)
        {
            var nodes = _current.Nodes.Where(p => p.Value.Source != source).ToImmutableDictionary();
            foreach (var registration in registrations)
            {
                var prepared = Prepare(registration);
                var key = (prepared.Descriptor.Type, prepared.Descriptor.Version);
                if (nodes.TryGetValue(key, out var owner) && owner.Source != source)
                {
                    conflicts.Add($"{key.Type}@{key.Version} is already provided by {owner.Source}");
                    continue;
                }

                nodes = nodes.SetItem(key, new Entry(prepared, source));
            }

            version = _current.Version + 1;
            _current = new Snapshot(nodes, CredentialTypesOf(nodes), version);
        }

        Changed?.Invoke(version);
        return conflicts;
    }

    public void RemoveSource(string source) => ReplaceSource(source, []);

    private static NodeRegistration Prepare(NodeRegistration registration)
    {
        registration = registration with { Descriptor = OutputFields.Describe(registration.Descriptor, registration.NodeType) };
        var descriptor = registration.Descriptor;
        return descriptor.Kind == NodeKind.Action && descriptor.Inputs.All(i => i.Name != PortDescriptor.TriggerInput.Name)
            ? registration with { Descriptor = descriptor with { Inputs = [PortDescriptor.TriggerInput, .. descriptor.Inputs] } }
            : registration;
    }

    // Credential types come from the classes of the nodes' [Credential] properties. Built-in nodes win ties.
    private static ImmutableDictionary<string, CredentialTypeDescriptor> CredentialTypesOf(ImmutableDictionary<(string, int), Entry> nodes)
    {
        var types = ImmutableDictionary.CreateBuilder<string, CredentialTypeDescriptor>(StringComparer.Ordinal);
        foreach (var entry in nodes.Values.OrderBy(e => e.Source == BuiltInSource ? 0 : 1).ThenBy(e => e.Source, StringComparer.Ordinal))
        {
            foreach (var property in entry.Registration.NodeType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetCustomAttribute<CredentialAttribute>() is { } credential && !types.ContainsKey(credential.CredentialType))
                {
                    var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                    types[credential.CredentialType] = CredentialTypeDescriptor.From(type, credential.CredentialType) with
                    {
                        Type = credential.CredentialType,
                    };
                }
            }
        }

        return types.ToImmutable();
    }

    private sealed record Entry(NodeRegistration Registration, string Source);

    private sealed record Snapshot(
        ImmutableDictionary<(string Type, int Version), Entry> Nodes,
        ImmutableDictionary<string, CredentialTypeDescriptor> CredentialTypes,
        long Version)
    {
        public static Snapshot Empty { get; } = new(
            ImmutableDictionary<(string, int), Entry>.Empty,
            ImmutableDictionary<string, CredentialTypeDescriptor>.Empty.WithComparers(StringComparer.Ordinal),
            0);
    }
}
