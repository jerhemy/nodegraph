using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using NodeGraph.Engine;
using NodeGraph.Engine.Listening;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime.Plugins;
using NodeGraph.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace NodeGraph.Runtime.Tests;

/// <summary>A plugin's run listener: built from a single file, told of runs, swapped on reload, freed on removal.</summary>
public sealed class RunListenerPluginTests
{
    // A plugin with a listener and no node: it needs SDK 0.1.1.
    private const string Plugin = """
        #:package NodeGraph.Abstractions@0.1.1
        #:property Version=VERSION

        using NodeGraph.Abstractions;

        namespace Listening;

        [RunListener("listening.notes", "Notes", Description = "Writes each finished run to a file.")]
        public sealed class NotesListener : IRunListener
        {
            public async ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken) =>
                await System.IO.File.AppendAllTextAsync(context.Parameters["file"]!,
                    $"MARK {run.WorkflowId} {run.Status} {run.Result?.ToJsonString()}\n", cancellationToken);
        }
        """;

    [Fact]
    public async Task A_plugins_listener_hears_runs_is_replaced_on_reload_and_freed_on_removal()
    {
        using var workspace = new SamplePlugins.Workspace();
        var path = workspace.Write("notes", Source("1.0.0", "v1"));
        var notes = Path.Combine(workspace.Root, "notes.txt");
        var registry = new NodeTypeRegistry([typeof(NodeGraph.Nodes.Core.IfNode).Assembly]);
        using var manager = workspace.Manager(registry);
        manager.LoadAll();
        manager.StartWatching(NullLogger.Instance);

        var status = manager.Get("notes")!;
        Assert.True(status.State == "loaded", status.Message);
        Assert.Equal(["listening.notes"], status.Listeners);
        Assert.Empty(status.NodeTypes);

        await using var engine = await EngineAsync(registry, notes);
        var host = engine.GetRequiredService<RunListenerHost>();
        var listed = Assert.Single(host.Statuses());
        Assert.True(listed is { Type: "listening.notes", DisplayName: "Notes", Description: "Writes each finished run to a file.", Enabled: true, Source: "plugin notes.cs" }, listed.ToString());

        await RunAsync(engine);
        Assert.Equal(["v1 wf_listen Succeeded {\"n\":1}"], File.ReadAllLines(notes));
        var v1 = WeakContext(registry);

        // Update: v2 hears the next run, and v1 is freed.
        File.WriteAllText(path, Source("1.1.0", "v2"));
        await PluginBuildTests.WaitFor(manager, "notes", s => s is { State: "loaded", Version: "1.1.0" });
        await RunAsync(engine);
        Assert.Equal("v2 wf_listen Succeeded {\"n\":1}", File.ReadAllLines(notes)[^1]);
        await FreedAsync(manager, v1);

        // Remove: nothing hears the next run, v2 is freed, and the settings still name a listener nothing provides.
        var v2 = WeakContext(registry);
        File.Delete(path);
        await PluginBuildTests.WaitUntil(() => manager.Get("notes") is null);
        await RunAsync(engine);
        Assert.Equal(2, File.ReadAllLines(notes).Length);
        await FreedAsync(manager, v2);
        Assert.Null(Assert.Single(host.Statuses()).Source);
    }

    [Fact]
    public void Listener_settings_are_read_from_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NodeGraph:ListenerQueueSize"] = "50",
            ["NodeGraph:Listeners:cortex.results:Enabled"] = "true",
            ["NodeGraph:Listeners:cortex.results:TimeoutSeconds"] = "45",
            ["NodeGraph:Listeners:cortex.results:Parameters:Workflows"] = "wf_a,wf_b",
            ["NodeGraph:Listeners:cortex.results:Credentials:device"] = "cred_1",
            ["NodeGraph:Listeners:other.listener:TimeoutSeconds"] = "5",
        }).Build();

        var options = NodeGraphHost.ListenerOptions(configuration);

        Assert.Equal(50, options.QueueSize);
        var cortex = options.For("Cortex.Results")!; // ids ignore case, as configuration keys do
        Assert.True(cortex is { Enabled: true, TimeoutSeconds: 45 });
        Assert.Equal("wf_a,wf_b", cortex.Parameters["workflows"]);
        Assert.Equal("cred_1", cortex.Credentials["Device"]);
        Assert.True(options.For("other.listener") is { Enabled: false, TimeoutSeconds: 5 }); // named, but not switched on
        Assert.Null(options.For("unknown.listener"));
        Assert.Equal(1000, NodeGraphHost.ListenerOptions(new ConfigurationBuilder().Build()).QueueSize);
    }

    private static string Source(string version, string mark) => Plugin.Replace("VERSION", version).Replace("MARK", mark);

    private static async Task<ServiceProvider> EngineAsync(NodeTypeRegistry registry, string notes)
    {
        var options = new RunListenerOptions();
        options.Listeners["listening.notes"] = new RunListenerSettings { Enabled = true, Parameters = { ["file"] = notes } };
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddNodeGraphEngine();
        services.AddNodeGraphRunListeners(_ => options);
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<RunListenerHost>().StartAsync(CancellationToken.None);
        return provider;
    }

    // Runs manual trigger → Workflow Output and waits until the listeners have been told of it.
    private static async Task RunAsync(ServiceProvider engine)
    {
        var workflow = new WorkflowDefinition
        {
            Id = "wf_listen",
            Nodes =
            [
                new WorkflowNode
                {
                    Id = "t",
                    Type = "core.manual-trigger",
                    Name = "Start",
                    Parameters = new() { ["testPayload"] = new System.Text.Json.Nodes.JsonObject { ["n"] = 1 } },
                },
                new WorkflowNode { Id = "o", Type = "core.output", Name = "Output" },
            ],
            Connections = [new WorkflowConnection("c", new PortRef("t", "fired"), new PortRef("o", "value"))],
        };

        var runs = engine.GetRequiredService<RunService>();
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(RunRecord run) => raised.TrySetResult();
        runs.RunCompleted += OnCompleted; // after the listener host's own handler, so the run is queued by then
        try
        {
            var started = await runs.StartAsync(workflow, new RunRequest(), CancellationToken.None);
            Assert.True(started.RunId is not null, started.Message + string.Join("; ", started.Issues.Select(i => i.Message)));
            var run = await runs.WaitAsync(started.RunId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(RunStatus.Succeeded, run!.Status);
            await raised.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            runs.RunCompleted -= OnCompleted;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await engine.GetRequiredService<RunListenerHost>().DrainAsync(timeout.Token);
    }

    // Kept out of the async test methods: locals there live in the state machine for the whole test.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WeakContext(NodeTypeRegistry registry) =>
        new(AssemblyLoadContext.GetLoadContext(registry.Listeners.Find("listening.notes")!.Registration.ListenerType.Assembly));

    private static async Task FreedAsync(PluginManager manager, WeakReference context)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (context.IsAlive || manager.RetiringCount > 0)
        {
            Assert.True(DateTime.UtcNow < deadline,
                $"Still in memory after 30 s: {string.Join(", ", manager.Retiring.Select(r => $"{r.Name} {r.Version}"))}");
            manager.CollectRetired();
            await Task.Delay(200);
        }
    }
}
