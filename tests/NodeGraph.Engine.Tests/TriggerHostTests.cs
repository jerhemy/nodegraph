using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Engine.Scheduling;
using NodeGraph.Workflows;
using Microsoft.Extensions.DependencyInjection;
using static NodeGraph.Engine.Tests.Flow;

namespace NodeGraph.Engine.Tests;

public sealed class TriggerHostTests
{
    [Fact]
    public async Task Active_workflows_run_their_trigger_and_its_items_start_runs()
    {
        using var host = new TestHost();
        var probe = Probe.New();
        var (triggers, source) = Create(host, Workflow(probe.Key) with { Active = true });

        await triggers.ReloadAsync(CancellationToken.None);
        await probe.Started.WaitAsync(Timeout);
        Assert.Equal("test.events", Assert.Single(triggers.Running).Type);

        var runId = await probe.FireAsync(new JsonObject { ["text"] = "hello" });
        var run = await host.Runs.WaitAsync(runId, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(RunMode.Trigger, run!.Mode);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        var output = Assert.Single(run.Output("set", "result"));
        Assert.Equal("hello", output!["text"]!.GetValue<string>());
        Assert.True(output["seen"]!.GetValue<bool>());
        Assert.Equal("wf_test", probe.WorkflowId);
    }

    [Fact]
    public async Task Inactive_workflows_and_engine_hosted_triggers_get_no_instance()
    {
        using var host = new TestHost();
        var probe = Probe.New();
        var scheduled = new Flow().Node("schedule", "core.schedule", parameters: Params(("cron", "0 * * * *"))).Build() with { Id = "wf_s", Active = true };
        var (triggers, _) = Create(host, Workflow(probe.Key), scheduled);

        await triggers.ReloadAsync(CancellationToken.None);

        Assert.Empty(triggers.Running);
        Assert.Equal(0, probe.Starts);
    }

    [Fact]
    public async Task Deactivating_stops_the_trigger_and_unchanged_workflows_keep_it_running()
    {
        using var host = new TestHost();
        var probe = Probe.New();
        var workflow = Workflow(probe.Key) with { Active = true };
        var (triggers, source) = Create(host, workflow);
        await triggers.ReloadAsync(CancellationToken.None);
        await probe.Started.WaitAsync(Timeout);

        // A save that doesn't touch the trigger keeps the same instance (and connection).
        source.Workflows = [workflow with { Name = "Renamed", Revision = 2 }];
        await triggers.ReloadAsync(CancellationToken.None);
        Assert.Equal(1, probe.Starts);

        source.Workflows = [workflow with { Active = false }];
        await triggers.ReloadAsync(CancellationToken.None);

        Assert.Empty(triggers.Running);
        Assert.Equal(1, probe.Stops);
    }

    [Fact]
    public async Task Changing_the_trigger_settings_restarts_it()
    {
        using var host = new TestHost();
        var probe = Probe.New();
        var workflow = Workflow(probe.Key) with { Active = true };
        var (triggers, source) = Create(host, workflow);
        await triggers.ReloadAsync(CancellationToken.None);
        await probe.Started.WaitAsync(Timeout);

        var changed = workflow.Nodes.Select(n => n.Id == "trigger"
            ? n with { Parameters = new Dictionary<string, JsonNode?>(n.Parameters) { ["label"] = "other" } }
            : n).ToList();
        source.Workflows = [workflow with { Nodes = changed }];
        await triggers.ReloadAsync(CancellationToken.None);

        await WaitUntil(() => probe.Starts == 2);
        Assert.Equal(1, probe.Stops);
        Assert.Equal("other", probe.Label);
    }

    [Fact]
    public async Task A_failing_trigger_is_restarted()
    {
        using var host = new TestHost();
        var probe = Probe.New();
        probe.FailFirstStart = true;
        var (triggers, _) = Create(host, Workflow(probe.Key) with { Active = true });

        await triggers.ReloadAsync(CancellationToken.None);

        await WaitUntil(() => probe.Starts == 2);
        var running = Assert.Single(triggers.Running);
        Assert.Equal(1, running.Failures);
        Assert.Equal("boom", running.LastError);
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static (TriggerHost Host, MutableSource Source) Create(TestHost host, params WorkflowDefinition[] workflows)
    {
        if (host.Registry.Find("test.events", 1) is null)
        {
            foreach (var registration in NodeCatalogs.Discover(typeof(TestEventsTrigger).Assembly))
            {
                host.Registry.Add(registration);
            }
        }

        var source = new MutableSource { Workflows = workflows };
        var triggers = new TriggerHost(source, host.Runs, host.Registry,
            host.Services.GetRequiredService<ICredentialProvider>(), host.Services.GetRequiredService<INodeStateStore>(),
            host.Services, TimeProvider.System, host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>())
        {
            RestartDelay = TimeSpan.FromMilliseconds(10),
        };
        return (triggers, source);
    }

    private static WorkflowDefinition Workflow(string key) =>
        new Flow()
            .Node("trigger", "test.events", parameters: Params(("key", key), ("label", "first")))
            .Node("set", "items.set-field", parameters: Params(("field", "seen")), inputs: new() { ["value"] = Value(true) })
            .Link("trigger", "fired", "set", "item")
            .Build();

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the trigger.");
            await Task.Delay(10);
        }
    }

    private sealed class MutableSource : IWorkflowSource
    {
        public IReadOnlyList<WorkflowDefinition> Workflows { get; set; } = [];

        public Task<IReadOnlyList<WorkflowDefinition>> ListActiveAsync(CancellationToken cancellationToken) => Task.FromResult(Workflows);
    }
}

/// <summary>What a test trigger did, shared with the test through its Key parameter.</summary>
internal sealed class Probe
{
    private static readonly ConcurrentDictionary<string, Probe> All = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _starts;
    private int _stops;

    public string Key { get; } = Guid.NewGuid().ToString("N");

    public Task Started => _started.Task;

    public int Starts => Volatile.Read(ref _starts);

    public int Stops => Volatile.Read(ref _stops);

    public bool FailFirstStart { get; set; }

    public string? Label { get; private set; }

    public string? WorkflowId { get; private set; }

    public ITriggerContext? Context { get; private set; }

    public static Probe New()
    {
        var probe = new Probe();
        All[probe.Key] = probe;
        return probe;
    }

    public static Probe Get(string key) => All[key];

    public async Task<string> FireAsync(JsonObject json) =>
        (await Context!.FireAsync([new Item(json)], CancellationToken.None)).RunId;

    public async Task RunAsync(ITriggerContext context, string? label, CancellationToken cancellationToken)
    {
        var start = Interlocked.Increment(ref _starts);
        Label = label;
        WorkflowId = context.WorkflowId;
        Context = context;
        if (FailFirstStart && start == 1)
        {
            throw new InvalidOperationException("boom");
        }

        _started.TrySetResult();
        try
        {
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
        }
        finally
        {
            Interlocked.Increment(ref _stops);
        }
    }
}

[Node("test.events", "Test Events", Category = "Triggers")]
public sealed partial class TestEventsTrigger : TriggerBase
{
    [Parameter("Key")]
    public string Key { get; set; } = "";

    [Parameter("Label")]
    public string? Label { get; set; }

    public override Task RunAsync(ITriggerContext context, CancellationToken cancellationToken) =>
        Probe.Get(Key).RunAsync(context, Label, cancellationToken);
}
