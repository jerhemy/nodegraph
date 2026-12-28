using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Engine.Scheduling;

/// <summary>
/// Runs the long-lived triggers of active workflows: every trigger node that isn't hosted by the engine itself
/// (Manual, Schedule, Webhook), such as a plugin's chat, queue or file-watcher trigger. Each one gets its own
/// instance and its <see cref="ITriggerNode.RunAsync"/> runs until the workflow is deactivated, edited, deleted,
/// or the node type is replaced (a plugin update). A trigger that fails is restarted after a delay that grows
/// with each failure.
/// </summary>
public sealed class TriggerHost(
    IWorkflowSource source,
    RunService runs,
    NodeTypeRegistry registry,
    ICredentialProvider credentials,
    INodeStateStore state,
    IServiceProvider services,
    TimeProvider time,
    ILoggerFactory loggers) : BackgroundService
{
    /// <summary>Trigger types the engine or the server fires themselves, so they need no running instance.</summary>
    public static readonly IReadOnlySet<string> EngineHosted = new HashSet<string>(StringComparer.Ordinal)
    {
        "core.manual-trigger",
        WorkflowScheduler.ScheduleType,
        "core.webhook",
    };

    private static readonly TimeSpan ReloadInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = loggers.CreateLogger<TriggerHost>();
    private readonly ILoggerFactory _loggers = loggers;
    private readonly RunService _runs = runs;
    private readonly ICredentialProvider _credentials = credentials;
    private readonly INodeStateStore _state = state;
    private readonly IServiceProvider _services = services;
    private readonly TimeProvider _time = time;
    private readonly Dictionary<string, Hosted> _hosted = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reloading = new(1, 1);
    private TaskCompletionSource _refresh = NewSignal();

    /// <summary>Delay before restarting a trigger that failed, doubling up to <see cref="MaxRestartDelay"/>.</summary>
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxRestartDelay { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The triggers currently running, for diagnostics: "workflowId/nodeId".</summary>
    public IReadOnlyList<HostedTrigger> Running
    {
        get
        {
            lock (_hosted)
            {
                return _hosted.Values.Select(h => new HostedTrigger(h.Workflow.Id, h.NodeId, h.Type, h.Failures, h.LastError)).ToList();
            }
        }
    }

    /// <summary>Reload workflows now (after a workflow is saved, activated or deleted).</summary>
    public void Refresh() => _refresh.TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A plugin added, updated or removed: restart the triggers whose node type changed.
        void OnChanged(long _) => Refresh();
        registry.Changed += OnChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _refresh, NewSignal());
                try
                {
                    await ReloadAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Couldn't load workflows for their triggers.");
                }

                try
                {
                    await Task.WhenAny(Task.Delay(ReloadInterval, _time, stoppingToken), _refresh.Task).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            registry.Changed -= OnChanged;
            await StopAllAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Starts, restarts and stops triggers to match the active workflows.</summary>
    internal async Task ReloadAsync(CancellationToken cancellationToken)
    {
        await _reloading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var workflows = await source.ListActiveAsync(cancellationToken).ConfigureAwait(false);
            var wanted = new Dictionary<string, (WorkflowDefinition Workflow, WorkflowNode Node, NodeRegistration Registration)>(StringComparer.Ordinal);
            foreach (var workflow in workflows.Where(w => w.Active))
            {
                foreach (var node in workflow.Nodes.Where(n => !n.Disabled && !EngineHosted.Contains(n.Type)))
                {
                    if (registry.FindRegistration(node.Type, node.TypeVersion) is { Descriptor.Kind: NodeKind.Trigger } registration)
                    {
                        wanted[Key(workflow.Id, node.Id)] = (workflow, node, registration);
                    }
                }
            }

            var stopping = new List<Hosted>();
            var starting = new List<Hosted>();
            lock (_hosted)
            {
                foreach (var (key, hosted) in _hosted.ToList())
                {
                    if (wanted.TryGetValue(key, out var want) && hosted.Matches(want.Node, want.Registration))
                    {
                        // Same trigger, same settings: keep it connected, but fire runs of the latest saved workflow.
                        hosted.Workflow = want.Workflow;
                        wanted.Remove(key);
                        continue;
                    }

                    _hosted.Remove(key);
                    stopping.Add(hosted);
                }

                foreach (var (key, want) in wanted)
                {
                    var hosted = new Hosted(this, want.Workflow, want.Node, want.Registration);
                    _hosted[key] = hosted;
                    starting.Add(hosted);
                }
            }

            await Task.WhenAll(stopping.Select(h => h.StopAsync())).ConfigureAwait(false);
            foreach (var hosted in starting)
            {
                hosted.Start();
            }
        }
        finally
        {
            _reloading.Release();
        }
    }

    private async Task StopAllAsync()
    {
        List<Hosted> all;
        lock (_hosted)
        {
            all = _hosted.Values.ToList();
            _hosted.Clear();
        }

        await Task.WhenAll(all.Select(h => h.StopAsync())).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        base.Dispose();
        _reloading.Dispose();
    }

    private static string Key(string workflowId, string nodeId) => $"{workflowId}/{nodeId}";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One running trigger node of one active workflow.</summary>
    private sealed class Hosted(TriggerHost host, WorkflowDefinition workflow, WorkflowNode node, NodeRegistration registration)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly string _signature = Signature(node);
        private Task _task = Task.CompletedTask;
        private volatile WorkflowDefinition _workflow = workflow;

        public string NodeId => node.Id;

        public WorkflowNode NodeDefinition => node;

        public TriggerHost Host => host;

        public string Type => node.Type;

        public int Failures { get; private set; }

        public string? LastError { get; private set; }

        public WorkflowDefinition Workflow
        {
            get => _workflow;
            set => _workflow = value;
        }

        // The registration is compared by reference: a plugin update registers new types, which restarts the trigger.
        public bool Matches(WorkflowNode other, NodeRegistration otherRegistration) =>
            ReferenceEquals(registration, otherRegistration) && Signature(other) == _signature;

        public void Start() => _task = Task.Run(() => LoopAsync(_stop.Token), CancellationToken.None);

        public async Task StopAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await _task.WaitAsync(StopTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                host._logger.LogWarning("Trigger '{Node}' in workflow {WorkflowId} didn't stop within {Seconds} seconds.",
                    node.Name, Workflow.Id, StopTimeout.TotalSeconds);
            }
            catch (Exception)
            {
                // Failures are logged by the loop.
            }

            _stop.Dispose();
        }

        private async Task LoopAsync(CancellationToken cancellationToken)
        {
            var logger = host._loggers.CreateLogger($"NodeGraph.Trigger.{node.Type}");
            var delay = host.RestartDelay;
            while (!cancellationToken.IsCancellationRequested)
            {
                var startedAt = host._time.GetUtcNow();
                try
                {
                    var trigger = ActivatorUtilities.CreateInstance(host._services, registration.NodeType) as ITriggerNode
                        ?? throw new InvalidOperationException($"{registration.NodeType} doesn't implement ITriggerNode.");
                    try
                    {
                        host._logger.LogInformation("Starting trigger '{Node}' ({Type}) of workflow {WorkflowId}.", node.Name, node.Type, Workflow.Id);
                        await trigger.RunAsync(new Context(this, logger), cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        switch (trigger)
                        {
                            case IAsyncDisposable asyncDisposable:
                                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                                break;
                            case IDisposable disposable:
                                disposable.Dispose();
                                break;
                        }
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    LastError = "The trigger stopped by itself.";
                    host._logger.LogWarning("Trigger '{Node}' of workflow {WorkflowId} returned before it was stopped; restarting it.", node.Name, Workflow.Id);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    LastError = e.Message;
                    host._logger.LogError(e, "Trigger '{Node}' of workflow {WorkflowId} failed.", node.Name, Workflow.Id);
                }

                Failures++;

                // A trigger that ran for a while before failing starts again quickly; one that keeps failing backs off.
                if (host._time.GetUtcNow() - startedAt > host.MaxRestartDelay)
                {
                    delay = host.RestartDelay;
                }

                try
                {
                    await Task.Delay(delay, host._time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, host.MaxRestartDelay.Ticks));
            }
        }

        private static string Signature(WorkflowNode node) =>
            new JsonObject
            {
                ["type"] = node.Type,
                ["version"] = node.TypeVersion,
                ["parameters"] = new JsonObject(node.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))),
                ["credentials"] = new JsonObject(node.Credentials.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))),
            }.ToJsonString();

        private sealed class Context(Hosted hosted, ILogger logger) : ITriggerContext
        {
            public string WorkflowId => hosted.Workflow.Id;

            public string NodeId => hosted.NodeId;

            public IReadOnlyDictionary<string, JsonNode?> Parameters { get; } =
                hosted.NodeDefinition.Parameters.ToDictionary(p => p.Key, p => p.Value?.DeepClone());

            public INodeState State { get; } = hosted.Host._state.For(hosted.Workflow.Id, hosted.NodeId);

            public ILogger Logger => logger;

            public async ValueTask<TCredential?> GetCredentialAsync<TCredential>(string slot, CancellationToken cancellationToken)
                where TCredential : class
            {
                if (!hosted.NodeDefinition.Credentials.TryGetValue(slot, out var id) || string.IsNullOrWhiteSpace(id))
                {
                    return null;
                }

                return await hosted.Host._credentials.GetAsync<TCredential>(id, cancellationToken).ConfigureAwait(false)
                    ?? throw new NodeExecutionException($"Credential '{id}' doesn't exist.") { Port = slot };
            }

            public async ValueTask<RunHandle> FireAsync(IReadOnlyList<Item> items, CancellationToken cancellationToken)
            {
                var workflow = hosted.Workflow;
                var result = await hosted.Host._runs.StartAsync(workflow, new RunRequest
                {
                    TriggerNodeId = hosted.NodeId,
                    Mode = RunMode.Trigger,
                    Items = items,
                }, cancellationToken).ConfigureAwait(false);

                return result.Status == StartRunStatus.Started
                    ? new RunHandle(result.RunId!)
                    : throw new TriggerFireException(result.Message ?? string.Join("; ", result.Issues.Select(i => i.Message)),
                        skipped: result.Status == StartRunStatus.Skipped);
            }
        }
    }
}

/// <summary>A trigger the <see cref="TriggerHost"/> is running.</summary>
public sealed record HostedTrigger(string WorkflowId, string NodeId, string Type, int Failures, string? LastError);
