using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Dispatch;
using NodeGraph.Engine.Listening;
using NodeGraph.Engine.Runs;
using NodeGraph.Nodes.Core;
using NodeGraph.Workflows;
using static NodeGraph.Engine.Tests.Flow;

namespace NodeGraph.Engine.Tests;

/// <summary>Run listeners are told of finished runs, and can never hold one up or change it.</summary>
public sealed class RunListenerTests
{
    private static readonly WorkflowDefinition WithResult = Manual(new { n = 1 })
        .Node("out", "core.output")
        .Link("trigger", "fired", "out", "value")
        .Build();

    [Fact]
    public async Task A_listener_hears_a_finished_run_with_its_result()
    {
        await using var harness = await Harness.StartAsync(On("test.record"), Listener<Recording>("test.record"));

        var run = await harness.RunAsync(WithResult);
        await harness.DrainAsync();

        var (listener, heard) = Assert.Single(harness.Recorder.Heard);
        Assert.Equal("record", listener);
        Assert.Equal(run.Id, heard.RunId);
        Assert.Equal("wf_test", heard.WorkflowId);
        Assert.Equal("Test", heard.WorkflowName);
        Assert.Equal(FinishedRunStatus.Succeeded, heard.Status);
        Assert.Equal("manual", heard.StartedBy);
        Assert.Equal("""{"n":1}""", heard.Result!.ToJsonString());
        Assert.Null(heard.Error);
        Assert.True(heard.FinishedAt >= heard.StartedAt);

        var status = Assert.Single(harness.Host.Statuses());
        Assert.True(status is { Type: "test.record", Enabled: true, Source: "test", Told: 1, Failed: 0, LastError: null }, status.ToString());
    }

    [Fact]
    public async Task A_run_without_a_workflow_output_is_told_without_a_result()
    {
        await using var harness = await Harness.StartAsync(On("test.record"), Listener<Recording>("test.record"));

        await harness.RunAsync(Manual().Build());
        await harness.DrainAsync();

        var (_, heard) = Assert.Single(harness.Recorder.Heard);
        Assert.Equal(FinishedRunStatus.Succeeded, heard.Status);
        Assert.Null(heard.Result);
    }

    [Fact]
    public async Task A_failed_run_is_told_with_its_error()
    {
        await using var harness = await Harness.StartAsync(On("test.record"), [Listener<Recording>("test.record")],
            services => services.AddSingleton<INodeDispatcher, ThrowingDispatcher>());

        var run = await harness.RunAsync(WithResult);
        await harness.DrainAsync();

        Assert.Equal(RunStatus.Failed, run.Status);
        var (_, heard) = Assert.Single(harness.Recorder.Heard);
        Assert.Equal(FinishedRunStatus.Failed, heard.Status);
        Assert.Contains("boom", heard.Error);
        Assert.Null(heard.Result);
    }

    [Fact]
    public async Task A_listener_that_is_off_hears_nothing()
    {
        // Off is the default: one with no settings, and one whose settings don't switch it on.
        var options = new RunListenerOptions();
        options.Listeners["test.other"] = new RunListenerSettings { Enabled = false };
        await using var harness = await Harness.StartAsync(options, Listener<Recording>("test.record"), Listener<Recording>("test.other"));

        await harness.RunAsync(WithResult);
        await harness.DrainAsync();

        Assert.Empty(harness.Recorder.Heard);
        Assert.Equal(0, harness.Host.Pending);
        Assert.All(harness.Host.Statuses(), s => Assert.True(s is { Enabled: false, Told: 0 }));
    }

    [Fact]
    public async Task A_slow_listener_holds_no_run_up()
    {
        await using var harness = await Harness.StartAsync(On("test.gated"), Listener<Gated>("test.gated"));

        // Both runs finish while the listener is still busy with the first.
        var first = await harness.RunAsync(WithResult);
        await harness.Recorder.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var second = await harness.RunAsync(WithResult);
        Assert.Equal(RunStatus.Succeeded, first.Status);
        Assert.Equal(RunStatus.Succeeded, second.Status);
        Assert.Empty(harness.Recorder.Heard);

        harness.Recorder.Gate.SetResult();
        await harness.DrainAsync();

        // Told of both, in the order they finished.
        Assert.Equal([first.Id, second.Id], harness.Recorder.Heard.Select(h => h.Run.RunId));
    }

    [Fact]
    public async Task A_listener_that_throws_is_counted_and_the_next_one_still_hears()
    {
        await using var harness = await Harness.StartAsync(On("test.a-throws", "test.b-record"),
            Listener<Throwing>("test.a-throws"), Listener<Recording>("test.b-record"));

        var run = await harness.RunAsync(WithResult);
        await harness.DrainAsync();

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(run.Id, Assert.Single(harness.Recorder.Heard).Run.RunId);
        var statuses = harness.Host.Statuses();
        Assert.True(statuses[0] is { Type: "test.a-throws", Told: 1, Failed: 1, LastError: "no good" }, statuses[0].ToString());
        Assert.True(statuses[1] is { Type: "test.b-record", Told: 1, Failed: 0 }, statuses[1].ToString());
    }

    [Fact]
    public async Task A_listener_over_its_time_limit_is_left_behind()
    {
        var options = On("test.a-stuck", "test.b-record");
        options.Listeners["test.a-stuck"].TimeoutSeconds = 1;
        await using var harness = await Harness.StartAsync(options, Listener<Stuck>("test.a-stuck"), Listener<Recording>("test.b-record"));

        await harness.RunAsync(WithResult);
        await harness.RunAsync(WithResult);
        await harness.DrainAsync();

        Assert.Equal(2, harness.Recorder.Heard.Count);
        var stuck = harness.Host.Statuses()[0];
        Assert.True(stuck is { Told: 2, Failed: 2, LastError: "Took longer than 1 s." }, stuck.ToString());
    }

    [Fact]
    public async Task Parameters_credentials_and_state_come_from_the_settings()
    {
        var options = On("test.configured");
        options.Listeners["test.configured"].Parameters["Workflows"] = "wf_test";
        options.Listeners["test.configured"].Credentials["device"] = "cred_1";
        await using var harness = await Harness.StartAsync(options, [Listener<Configured>("test.configured")],
            services => services.AddSingleton<ICredentialProvider>(new InMemoryCredentialProvider().Add("cred_1", new Device { Address = "http://there" })));

        await harness.RunAsync(WithResult);
        await harness.RunAsync(WithResult);
        await harness.DrainAsync();

        // Names ignore case; a slot the settings don't name has no credential; state carries from run to run.
        Assert.Equal(
            ["test.configured wf_test http://there none 1", "test.configured wf_test http://there none 2"],
            harness.Recorder.Notes);
    }

    [Fact]
    public async Task A_missing_credential_is_the_listeners_error_not_the_runs()
    {
        var options = On("test.configured");
        options.Listeners["test.configured"].Credentials["device"] = "gone";
        await using var harness = await Harness.StartAsync(options, Listener<Configured>("test.configured"));

        var run = await harness.RunAsync(WithResult);
        await harness.DrainAsync();

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Contains("'gone'", Assert.Single(harness.Host.Statuses()).LastError);
    }

    [Fact]
    public async Task Each_listener_gets_its_own_copy_of_the_result()
    {
        await using var harness = await Harness.StartAsync(On("test.a-mutates", "test.b-record"),
            Listener<Mutating>("test.a-mutates"), Listener<Recording>("test.b-record"));

        await harness.RunAsync(WithResult);
        await harness.DrainAsync();

        Assert.Equal("""{"n":1}""", Assert.Single(harness.Recorder.Heard).Run.Result!.ToJsonString());
    }

    [Fact]
    public async Task A_removed_plugins_listener_is_no_longer_told_and_a_replaced_one_takes_over()
    {
        await using var harness = await Harness.StartAsync(On("test.record"), Listener<Recording>("test.record"));
        await harness.RunAsync(WithResult);
        await harness.DrainAsync();
        Assert.Equal("record", Assert.Single(harness.Recorder.Heard).Listener);

        // The same source now provides another class under the same id (a reloaded plugin).
        harness.Registry.Listeners.ReplaceSource("test", [Listener<Throwing>("test.record")]);
        await harness.RunAsync(WithResult);
        await harness.DrainAsync();
        Assert.Single(harness.Recorder.Heard);
        Assert.Equal(1, Assert.Single(harness.Host.Statuses()).Failed);

        harness.Registry.Listeners.RemoveSource("test");
        await harness.RunAsync(WithResult);
        await harness.DrainAsync();
        Assert.Single(harness.Recorder.Heard);
        Assert.Null(Assert.Single(harness.Host.Statuses()).Source); // still named in the settings, provided by nothing
    }

    [Fact]
    public void A_listener_id_belongs_to_the_first_source_that_provides_it()
    {
        var registry = new RunListenerRegistry();
        Assert.Empty(registry.ReplaceSource("plugin a.cs", [Listener<Recording>("test.record")]));

        var conflict = Assert.Single(registry.ReplaceSource("plugin b.cs", [Listener<Throwing>("test.record")]));

        Assert.Equal("listener test.record is already provided by plugin a.cs", conflict);
        Assert.Equal(typeof(Recording), registry.Find("test.record")!.Registration.ListenerType);
    }

    [Fact]
    public async Task When_the_queue_is_full_the_oldest_run_is_dropped()
    {
        var options = On("test.gated");
        options.QueueSize = 1;
        await using var harness = await Harness.StartAsync(options, Listener<Gated>("test.gated"));

        var first = await harness.RunAsync(WithResult);
        await harness.Recorder.Entered.WaitAsync(TimeSpan.FromSeconds(10)); // the first is being told; the queue is empty
        await harness.RunAsync(WithResult); // waits in the queue
        var third = await harness.RunAsync(WithResult); // pushes the second out
        harness.Recorder.Gate.SetResult();
        await harness.DrainAsync();

        Assert.Equal([first.Id, third.Id], harness.Recorder.Heard.Select(h => h.Run.RunId));
        Assert.Equal(1, harness.Host.Dropped);
    }

    private static RunListenerOptions On(params string[] types)
    {
        var options = new RunListenerOptions();
        foreach (var type in types)
        {
            options.Listeners[type] = new RunListenerSettings { Enabled = true };
        }

        return options;
    }

    private static RunListenerRegistration Listener<T>(string type)
        where T : IRunListener =>
        new(new RunListenerDescriptor(type, type), typeof(T));

    public sealed class Recorder
    {
        public ConcurrentQueue<(string Listener, FinishedRun Run)> Heard { get; } = new();

        public ConcurrentQueue<string> Notes { get; } = new();

        public SemaphoreSlim Entered { get; } = new(0);

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class Device
    {
        public string? Address { get; init; }
    }

    private sealed class Recording(Recorder recorder) : IRunListener
    {
        public ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken)
        {
            recorder.Heard.Enqueue(("record", run));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Throwing : IRunListener
    {
        public ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no good");
    }

    private sealed class Gated(Recorder recorder) : IRunListener
    {
        public async ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken)
        {
            recorder.Entered.Release();
            await recorder.Gate.Task.WaitAsync(cancellationToken);
            recorder.Heard.Enqueue(("gated", run));
        }
    }

    // Ignores its cancellation, as a badly written listener might.
    private sealed class Stuck : IRunListener
    {
        public async ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken) =>
            await new TaskCompletionSource().Task;
    }

    private sealed class Configured(Recorder recorder) : IRunListener
    {
        public async ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken)
        {
            var device = await context.GetCredentialAsync<Device>("Device", cancellationToken);
            var other = await context.GetCredentialAsync<Device>("other", cancellationToken);
            var count = ((await context.State.GetAsync("count", cancellationToken))?.GetValue<int>() ?? 0) + 1;
            await context.State.SetAsync("count", JsonValue.Create(count), cancellationToken);
            recorder.Notes.Enqueue($"{context.ListenerType} {context.Parameters["workflows"]} {device?.Address} {(other is null ? "none" : "some")} {count}");
        }
    }

    private sealed class Mutating : IRunListener
    {
        public ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken)
        {
            ((JsonObject)run.Result!)["changed"] = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingDispatcher : INodeDispatcher
    {
        public ValueTask<NodeJobResult> DispatchAsync(NodeJob job, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("boom");
    }

    /// <summary>The engine with the listener host started, as a server runs it.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        // A run's waiters are released just before RunCompleted is raised, so wait for that too: only then has the
        // listener host (subscribed first) queued the run.
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _raised = new();

        private Harness(ServiceProvider services) => _services = services;

        private TaskCompletionSource Raised(string runId) =>
            _raised.GetOrAdd(runId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public RunListenerHost Host => _services.GetRequiredService<RunListenerHost>();

        public Recorder Recorder => _services.GetRequiredService<Recorder>();

        public NodeTypeRegistry Registry => _services.GetRequiredService<NodeTypeRegistry>();

        public static Task<Harness> StartAsync(RunListenerOptions options, params RunListenerRegistration[] listeners) =>
            StartAsync(options, listeners, null);

        public static async Task<Harness> StartAsync(RunListenerOptions options, RunListenerRegistration[] listeners, Action<IServiceCollection>? configure)
        {
            var registry = new NodeTypeRegistry([typeof(IfNode).Assembly]);
            Assert.Empty(registry.Listeners.ReplaceSource("test", listeners));
            var services = new ServiceCollection();
            services.AddSingleton(registry);
            services.AddSingleton<Recorder>();
            configure?.Invoke(services);
            services.AddNodeGraphEngine();
            services.AddNodeGraphRunListeners(_ => options);
            var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<RunListenerHost>().StartAsync(CancellationToken.None);
            var harness = new Harness(provider);
            provider.GetRequiredService<RunService>().RunCompleted += run => harness.Raised(run.Id).TrySetResult();
            return harness;
        }

        public async Task<RunRecord> RunAsync(WorkflowDefinition workflow)
        {
            var runs = _services.GetRequiredService<RunService>();
            var started = await runs.StartAsync(workflow, new RunRequest(), CancellationToken.None);
            Assert.True(started.Status == StartRunStatus.Started, started.Message);
            var run = await runs.WaitAsync(started.RunId!, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await Raised(started.RunId!).Task.WaitAsync(TimeSpan.FromSeconds(10));
            return run!;
        }

        public async Task DrainAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await Host.DrainAsync(timeout.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync(CancellationToken.None);
            await _services.DisposeAsync();
        }
    }
}
