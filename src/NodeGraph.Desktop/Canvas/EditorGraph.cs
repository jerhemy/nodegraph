using System.Text.Json.Nodes;
using Avalonia;
using NodeGraph.Abstractions;
using NodeGraph.Workflows;

namespace NodeGraph.Desktop.Canvas;

/// <summary>Node types the server knows, looked up by type and version.</summary>
public sealed class NodeRegistry(IEnumerable<NodeDescriptor> descriptors)
{
    private readonly Dictionary<string, NodeDescriptor> _byKey =
        descriptors.ToDictionary(d => Key(d.Type, d.Version));

    public IReadOnlyCollection<NodeDescriptor> All => _byKey.Values;

    public NodeDescriptor? Find(string type, int version) => _byKey.GetValueOrDefault(Key(type, version));

    private static string Key(string type, int version) => $"{type}@{version}";
}

public sealed class EditorNode(WorkflowNode config, NodeDescriptor? descriptor)
{
    public WorkflowNode Config { get; set; } = config;

    public NodeDescriptor? Descriptor { get; } = descriptor;

    public Point Position { get; set; } = new(config.Position.ElementAtOrDefault(0), config.Position.ElementAtOrDefault(1));

    public string Id => Config.Id;

    public bool IsTrigger => Descriptor?.Kind == NodeKind.Trigger;

    public IReadOnlyList<PortDescriptor> Inputs => Visible(Descriptor?.Inputs);

    public IReadOnlyList<PortDescriptor> Outputs => Visible(Descriptor?.Outputs);

    private List<PortDescriptor> Visible(IReadOnlyList<PortDescriptor>? ports) =>
        ports is null || Descriptor is null ? [] : ports.Where(p => EditorGraph.IsShown(p.ShowWhen, Config, Descriptor)).ToList();
}

public sealed class EditorConnection(string id, string fromNode, string fromPort, string toNode, string toPort)
{
    public string Id { get; } = id;
    public string FromNode { get; } = fromNode;
    public string FromPort { get; } = fromPort;
    public string ToNode { get; } = toNode;
    public string ToPort { get; } = toPort;

    /// <summary>The one field the connection passes on, or null for the whole item. Chosen in the web editor; kept here.</summary>
    public string? Field { get; init; }

    public ConnectionCompatibility Compatibility { get; set; } = ConnectionCompatibility.Compatible;
}

/// <summary>The workflow being edited: nodes with canvas positions, and the connections between their ports.</summary>
public sealed class EditorGraph
{
    private EditorGraph(WorkflowDefinition meta, NodeRegistry registry)
    {
        Meta = meta;
        Registry = registry;
    }

    /// <summary>Everything about the workflow except its nodes and connections (id, name, revision, settings).</summary>
    public WorkflowDefinition Meta { get; set; }

    public NodeRegistry Registry { get; }

    public List<EditorNode> Nodes { get; } = [];

    public List<EditorConnection> Connections { get; } = [];

    /// <summary>Raised after any edit, so the window can mark the workflow unsaved and the canvas can redraw.</summary>
    public event Action? Changed;

    public static EditorGraph Load(WorkflowDefinition workflow, NodeRegistry registry)
    {
        var graph = new EditorGraph(workflow with { Nodes = [], Connections = [] }, registry);
        foreach (var node in workflow.Nodes)
        {
            graph.Nodes.Add(new EditorNode(node, registry.Find(node.Type, node.TypeVersion)));
        }

        foreach (var c in workflow.Connections)
        {
            var connection = new EditorConnection(c.Id, c.From.Node, c.From.Port, c.To.Node, c.To.Port) { Field = c.Field };
            connection.Compatibility = c.Field is null
                ? graph.Compatibility(c.From.Node, c.From.Port, c.To.Node, c.To.Port)
                : ConnectionCompatibility.RuntimeChecked;
            graph.Connections.Add(connection);
        }

        return graph;
    }

    public static EditorGraph Empty(NodeRegistry registry) => Load(new WorkflowDefinition(), registry);

    public WorkflowDefinition ToDefinition() => Meta with
    {
        Nodes = Nodes.Select(n => n.Config with { Position = [Math.Round(n.Position.X), Math.Round(n.Position.Y)] }).ToList(),
        Connections = Connections
            .Select(c => new WorkflowConnection(c.Id, new PortRef(c.FromNode, c.FromPort), new PortRef(c.ToNode, c.ToPort)) { Field = c.Field })
            .ToList(),
    };

    public EditorNode? Find(string id) => Nodes.FirstOrDefault(n => n.Id == id);

    public EditorNode AddNode(NodeDescriptor descriptor, Point position)
    {
        var names = Nodes.Select(n => n.Config.Name).ToHashSet();
        var name = descriptor.DisplayName;
        for (var i = 2; names.Contains(name); i++)
        {
            name = $"{descriptor.DisplayName} {i}";
        }

        var node = new EditorNode(new WorkflowNode
        {
            Id = NewId("n"),
            Type = descriptor.Type,
            TypeVersion = descriptor.Version,
            Name = name,
        }, descriptor) { Position = position };

        Nodes.Add(node);
        RaiseChanged();
        return node;
    }

    public void Remove(IReadOnlyCollection<string> nodeIds, IReadOnlyCollection<string> connectionIds)
    {
        if (nodeIds.Count == 0 && connectionIds.Count == 0)
        {
            return;
        }

        Nodes.RemoveAll(n => nodeIds.Contains(n.Id));
        Connections.RemoveAll(c => connectionIds.Contains(c.Id) || nodeIds.Contains(c.FromNode) || nodeIds.Contains(c.ToNode));
        RaiseChanged();
    }

    /// <summary>How a link from an output to an input would be treated; Incompatible links are refused.</summary>
    public ConnectionCompatibility Compatibility(string fromNode, string fromPort, string toNode, string toPort)
    {
        if (fromNode == toNode)
        {
            return ConnectionCompatibility.Incompatible;
        }

        var output = Find(fromNode)?.Descriptor?.Outputs.FirstOrDefault(p => p.Name == fromPort);
        var input = Find(toNode)?.Descriptor?.Inputs.FirstOrDefault(p => p.Name == toPort);
        return output is null || input is null ? ConnectionCompatibility.Incompatible : PortType.Check(output.Type, input.Type);
    }

    public bool CanConnect(string fromNode, string fromPort, string toNode, string toPort) =>
        Compatibility(fromNode, fromPort, toNode, toPort) != ConnectionCompatibility.Incompatible &&
        !Connections.Any(c => c.FromNode == fromNode && c.FromPort == fromPort && c.ToNode == toNode && c.ToPort == toPort);

    public EditorConnection? Connect(string fromNode, string fromPort, string toNode, string toPort)
    {
        if (!CanConnect(fromNode, fromPort, toNode, toPort))
        {
            return null;
        }

        var connection = new EditorConnection(NewId("c"), fromNode, fromPort, toNode, toPort)
        {
            Compatibility = Compatibility(fromNode, fromPort, toNode, toPort),
        };
        Connections.Add(connection);

        // A connected input no longer uses its inline value.
        if (Find(toNode) is { } target && target.Config.Inputs.ContainsKey(toPort))
        {
            var inputs = new Dictionary<string, InputValue>(target.Config.Inputs);
            inputs.Remove(toPort);
            target.Config = target.Config with { Inputs = inputs };
        }

        RaiseChanged();
        return connection;
    }

    /// <summary>Replaces a node's configuration (from the inspector) and re-checks its connections, since ports can change.</summary>
    public void Update(EditorNode node, WorkflowNode config)
    {
        node.Config = config;
        foreach (var c in Connections.Where(c => c.FromNode == node.Id || c.ToNode == node.Id))
        {
            c.Compatibility = Compatibility(c.FromNode, c.FromPort, c.ToNode, c.ToPort);
        }

        RaiseChanged();
    }

    public void RaiseChanged() => Changed?.Invoke();

    /// <summary>A parameter's value: the configured one, else the descriptor's default.</summary>
    public static JsonNode? ParameterValue(WorkflowNode config, ParameterDescriptor parameter) =>
        config.Parameters.TryGetValue(parameter.Name, out var value) ? value : parameter.Default;

    /// <summary>Whether a port or parameter's show-when condition is met (same rule as the web editor).</summary>
    public static bool IsShown(ShowWhenCondition? showWhen, WorkflowNode config, NodeDescriptor descriptor)
    {
        if (showWhen is null)
        {
            return true;
        }

        var parameter = descriptor.Parameters.FirstOrDefault(p => p.Name == showWhen.Parameter);
        var value = config.Parameters.TryGetValue(showWhen.Parameter, out var configured) ? configured : parameter?.Default;
        return showWhen.In.Contains(Text(value));
    }

    /// <summary>A JSON value as the web editor's String(value) would show it.</summary>
    public static string Text(JsonNode? value) => value switch
    {
        null => "undefined",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => value.ToJsonString(),
    };

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid().ToString("N")[..8]}";
}
