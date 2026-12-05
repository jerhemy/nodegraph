using System.Text.Json.Nodes;
using Nodecraft.Abstractions;
using Nodecraft.Engine.Dispatch;
using Nodecraft.Engine.Runs;
using Nodecraft.Nodes.Core;
using Nodecraft.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Nodecraft.Engine.Tests;

/// <summary>Engine wired up with the core nodes and in-memory stores.</summary>
internal sealed class TestHost : IDisposable
{
    private readonly ServiceProvider _services;

    public TestHost(Func<IServiceProvider, INodeDispatcher, INodeDispatcher>? decorate = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new NodeTypeRegistry([typeof(IfNode).Assembly]));
        services.AddNodecraftEngine();
        if (decorate is not null)
        {
            services.AddSingleton<LocalNodeDispatcher>();
            services.AddSingleton<INodeDispatcher>(sp => decorate(sp, sp.GetRequiredService<LocalNodeDispatcher>()));
        }

        _services = services.BuildServiceProvider();
    }

    public IServiceProvider Services => _services;

    public RunService Runs => _services.GetRequiredService<RunService>();

    public IRunStore Store => _services.GetRequiredService<IRunStore>();

    public NodeTypeRegistry Registry => _services.GetRequiredService<NodeTypeRegistry>();

    public async Task<RunRecord> RunAsync(WorkflowDefinition workflow, RunRequest? request = null)
    {
        var started = await Runs.StartAsync(workflow, request ?? new RunRequest(), CancellationToken.None);
        Assert.True(started.Status == StartRunStatus.Started,
            $"Run didn't start: {started.Message} {string.Join("; ", started.Issues.Select(i => i.Code + ": " + i.Message))}");
        var run = await Runs.WaitAsync(started.RunId!, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        return run!;
    }

    public void Dispose() => _services.Dispose();
}

/// <summary>Fluent workflow builder for tests.</summary>
internal sealed class Flow
{
    private readonly List<WorkflowNode> _nodes = [];
    private readonly List<WorkflowConnection> _connections = [];

    public static Flow Manual(object? payload = null, string name = "Manual")
    {
        var flow = new Flow();
        flow.Node("trigger", "core.manual-trigger", name, payload is null ? null : new() { ["testPayload"] = NodeValueConverter.ToJson(payload) });
        return flow;
    }

    public Flow Node(string id, string type, string? name = null, Dictionary<string, JsonNode?>? parameters = null,
        Dictionary<string, InputValue>? inputs = null, NodePolicy? policy = null, NodeSettings? settings = null, bool disabled = false)
    {
        _nodes.Add(new WorkflowNode
        {
            Id = id,
            Type = type,
            Name = name ?? id,
            Parameters = parameters ?? [],
            Inputs = inputs ?? [],
            Policy = policy,
            Settings = settings ?? new(),
            Disabled = disabled,
        });
        return this;
    }

    public Flow Link(string from, string fromPort, string to, string toPort)
    {
        _connections.Add(new WorkflowConnection($"c{_connections.Count}", new PortRef(from, fromPort), new PortRef(to, toPort)));
        return this;
    }

    public WorkflowDefinition Build() => new()
    {
        Id = "wf_test",
        Name = "Test",
        Nodes = _nodes.ToList(),
        Connections = _connections.ToList(),
    };

    public static InputValue Expr(string expression) => new() { Expression = expression };

    public static InputValue Value(object? value) => new() { Value = NodeValueConverter.ToJson(value) };

    public static Dictionary<string, JsonNode?> Params(params (string Key, object? Value)[] values) =>
        values.ToDictionary(v => v.Key, v => NodeValueConverter.ToJson(v.Value));
}

internal static class RunAssertions
{
    public static List<JsonNode?> Output(this RunRecord run, string nodeId, string port)
    {
        Assert.True(run.Nodes.ContainsKey(nodeId), $"Node {nodeId} didn't run. Ran: {string.Join(", ", run.Nodes.Keys)}");
        var node = run.Nodes[nodeId];
        Assert.True(node.Status == NodeRunStatus.Succeeded, $"Node {nodeId} is {node.Status}: {node.Error?.Message} {node.SkipReason}");
        return node.Outputs!.TryGetValue(port, out var items) ? items.Select(i => i.Json).ToList() : [];
    }

    public static string Json(this IEnumerable<JsonNode?> nodes) =>
        new JsonArray(nodes.Select(n => n?.DeepClone()).ToArray()).ToJsonString();
}
