using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Engine;

public enum StartRunStatus
{
    Started,

    /// <summary>The workflow has validation errors; see <see cref="StartRunResult.Issues"/>.</summary>
    Invalid,

    /// <summary>Skipped by the workflow's concurrency policy.</summary>
    Skipped,
}

public sealed record StartRunResult(StartRunStatus Status, string? RunId, IReadOnlyList<ValidationIssue> Issues, string? Message = null);

/// <summary>
/// Starts runs in the background, tracks the ones in flight (for live status and cancellation) and saves
/// each finished run to the <see cref="IRunStore"/>.
/// </summary>
public sealed class RunService(
    WorkflowExecutor executor,
    IRunStore store,
    WorkflowValidator validator,
    NodeTypeRegistry registry,
    TimeProvider time,
    EngineOptions options,
    ILogger<RunService> logger) : IDisposable
{
    private readonly ConcurrentDictionary<string, ActiveRun> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Max, SemaphoreSlim Slots)> _slots = new(StringComparer.Ordinal);

    /// <summary>Raised when a run finishes, after it is saved.</summary>
    public event Action<RunRecord>? RunCompleted;

    public async Task<StartRunResult> StartAsync(WorkflowDefinition workflow, RunRequest request, CancellationToken cancellationToken)
    {
        var issues = validator.Validate(workflow);
        var errors = issues.Where(i => i.Severity == IssueSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            return new StartRunResult(StartRunStatus.Invalid, null, errors, "Fix the workflow's problems before running it.");
        }

        var trigger = PickTrigger(workflow, request);
        if (trigger is null)
        {
            var issue = new ValidationIssue(IssueSeverity.Error, "no-trigger",
                request.TriggerNodeId is null ? "Add a trigger to run this workflow." : $"'{request.TriggerNodeId}' isn't a trigger in this workflow.");
            return new StartRunResult(StartRunStatus.Invalid, null, [issue], issue.Message);
        }

        // The run's inputs, asked for by its Input Form nodes: on a manual run, what the run was given (its payload);
        // when another trigger (a schedule, a webhook) fired it, their defaults.
        var triggerItems = request.Items is { Count: > 0 } given
            ? given.Select(i => i with { Json = i.Json?.DeepClone() }).ToArray()
            : null;
        JsonObject inputValues;
        var inputs = WorkflowInputs.ForManualRun(workflow);
        if (inputs.Count > 0 && triggerItems is null && trigger.Type == "core.manual-trigger")
        {
            if (WorkflowInputs.Bind(inputs, request.Payload, out var problems) is not { } bound)
            {
                var form = WorkflowInputs.Forms(workflow).First();
                var inputIssues = problems
                    .Select(p => new ValidationIssue(IssueSeverity.Error, "input", p) { NodeId = form.Id, Port = WorkflowInputs.Parameter })
                    .ToList();
                return new StartRunResult(StartRunStatus.Invalid, null, inputIssues, string.Join(" ", problems));
            }

            inputValues = bound;
            triggerItems = [new Item(bound.DeepClone())];
        }
        else
        {
            inputValues = WorkflowInputs.Defaults(inputs);
        }

        // Concurrency limits apply to automatic runs; manual runs from the editor always start.
        SemaphoreSlim? slots = null;
        if (request.Mode != RunMode.Manual && workflow.Settings.OnConcurrentRun != ConcurrentRunPolicy.Allow)
        {
            slots = SlotsFor(workflow);
            if (workflow.Settings.OnConcurrentRun == ConcurrentRunPolicy.Skip && !await slots.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return new StartRunResult(StartRunStatus.Skipped, null, [], "A run of this workflow is already in progress.");
            }
        }

        var acquired = slots is not null && workflow.Settings.OnConcurrentRun == ConcurrentRunPolicy.Skip;
        var runId = "run_" + Guid.CreateVersion7().ToString("N");
        var now = time.GetUtcNow();
        var run = new ActiveRun(new RunRecord
        {
            Id = runId,
            WorkflowId = workflow.Id,
            WorkflowName = workflow.Name,
            WorkflowRevision = workflow.Revision,
            TriggerNodeId = trigger.Id,
            Mode = request.Mode,
            Status = slots is not null && !acquired ? RunStatus.Queued : RunStatus.Running,
            StartedAt = now,
        });

        _active[runId] = run;
        var context = new RunContext
        {
            RunId = runId,
            Workflow = workflow,
            TriggerNodeId = trigger.Id,
            TriggerItems = triggerItems ?? TriggerItems(trigger, request.Payload),
            Inputs = inputValues,
            Mode = request.Mode,
            TargetNodeId = request.TargetNodeId,
            OnNodeUpdated = run.Update,
        };

        run.Task = Task.Run(() => ExecuteAsync(run, context, slots, acquired), CancellationToken.None);
        return new StartRunResult(StartRunStatus.Started, runId, issues);
    }

    /// <summary>The live record of a run in flight, or the saved record.</summary>
    public async Task<RunRecord?> GetAsync(string runId, CancellationToken cancellationToken) =>
        _active.TryGetValue(runId, out var run) ? run.Current : await store.GetAsync(runId, cancellationToken).ConfigureAwait(false);

    public IReadOnlyList<RunSummary> ActiveRuns(string workflowId) =>
        _active.Values.Select(r => r.Current).Where(r => r.WorkflowId == workflowId).Select(RunSummary.Of).ToList();

    public async Task<IReadOnlyList<RunSummary>> ListAsync(string workflowId, int limit, CancellationToken cancellationToken)
    {
        // The runs in flight first: a run is saved before it stops being in flight, so one that finishes while this
        // reads is in one list or both, never in neither.
        var active = ActiveRuns(workflowId);
        var saved = await store.ListAsync(workflowId, limit, cancellationToken).ConfigureAwait(false);
        return active
            .Concat(saved.Where(s => active.All(a => a.Id != s.Id)))
            .OrderByDescending(s => s.Id, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    /// <summary>Waits for a run to finish and returns its final record.</summary>
    public async Task<RunRecord?> WaitAsync(string runId, CancellationToken cancellationToken)
    {
        if (_active.TryGetValue(runId, out var run))
        {
            return await run.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await store.GetAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    public bool Cancel(string runId)
    {
        if (!_active.TryGetValue(runId, out var run))
        {
            return false;
        }

        run.Cancellation.Cancel();
        return true;
    }

    public void Dispose()
    {
        foreach (var run in _active.Values)
        {
            run.Cancellation.Cancel();
        }
    }

    private async Task ExecuteAsync(ActiveRun run, RunContext context, SemaphoreSlim? slots, bool acquired)
    {
        RunOutcome outcome;
        try
        {
            if (slots is not null && !acquired)
            {
                await slots.WaitAsync(run.Cancellation.Token).ConfigureAwait(false);
                acquired = true;
                run.SetStatus(RunStatus.Running);
            }

            outcome = await executor.ExecuteAsync(context, run.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            outcome = new RunOutcome(RunStatus.Cancelled, new RunError("The run was cancelled."));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Run {RunId} crashed.", context.RunId);
            outcome = new RunOutcome(RunStatus.Failed, new RunError($"The engine failed: {e.Message}") { Type = e.GetType().Name });
        }
        finally
        {
            if (acquired)
            {
                slots?.Release();
            }
        }

        var finished = time.GetUtcNow();
        var final = run.Finish(outcome, finished);
        try
        {
            await store.SaveAsync(Trim(final, context), CancellationToken.None).ConfigureAwait(false);
            await store.PruneAsync(final.WorkflowId, options.RunHistoryPerWorkflow, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Couldn't save run {RunId}.", final.Id);
        }

        _active.TryRemove(final.Id, out _);
        run.Completion.TrySetResult(final);
        logger.LogInformation("Run {RunId} of {WorkflowId} {Status} in {Duration:0} ms.", final.Id, final.WorkflowId, final.Status, final.DurationMs);

        try
        {
            RunCompleted?.Invoke(final);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "A RunCompleted handler failed.");
        }
    }

    // Honour the workflow's "save execution data" setting. Manual runs keep everything for the editor.
    private static RunRecord Trim(RunRecord run, RunContext context)
    {
        var setting = context.Workflow.Settings.SaveExecutionData;
        var keep = context.Mode == RunMode.Manual
            || setting == SaveExecutionData.All
            || (setting == SaveExecutionData.ErrorsOnly && run.Status != RunStatus.Succeeded);
        return keep
            ? run
            : run with { Nodes = run.Nodes.ToDictionary(p => p.Key, p => p.Value with { Inputs = null, Outputs = null }) };
    }

    private SemaphoreSlim SlotsFor(WorkflowDefinition workflow)
    {
        var max = Math.Max(1, workflow.Settings.MaxConcurrentRuns);
        return _slots.AddOrUpdate(
            workflow.Id,
            _ => (max, new SemaphoreSlim(max, max)),
            (_, existing) => existing.Max == max ? existing : (max, new SemaphoreSlim(max, max))).Slots;
    }

    private WorkflowNode? PickTrigger(WorkflowDefinition workflow, RunRequest request)
    {
        bool IsTrigger(WorkflowNode n) => registry.Find(n.Type, n.TypeVersion)?.Kind == NodeKind.Trigger;

        if (request.TriggerNodeId is { } id)
        {
            return workflow.Nodes.FirstOrDefault(n => n.Id == id && IsTrigger(n));
        }

        var triggers = workflow.Nodes.Where(n => !n.Disabled && IsTrigger(n)).ToList();
        return triggers.FirstOrDefault(n => n.Type == "core.manual-trigger") ?? triggers.FirstOrDefault();
    }

    private static IReadOnlyList<Item> TriggerItems(WorkflowNode trigger, JsonNode? payload)
    {
        payload ??= trigger.Parameters.GetValueOrDefault("testPayload");
        return payload switch
        {
            null => [new Item(new JsonObject())],
            JsonArray array => array.Count == 0 ? [new Item(new JsonObject())] : array.Select(e => new Item(e?.DeepClone())).ToArray(),
            _ => [new Item(payload.DeepClone())],
        };
    }

    private sealed class ActiveRun(RunRecord initial)
    {
        private readonly Lock _lock = new();
        private RunRecord _current = initial;

        public CancellationTokenSource Cancellation { get; } = new();

        public TaskCompletionSource<RunRecord> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task? Task { get; set; }

        public RunRecord Current
        {
            get
            {
                lock (_lock)
                {
                    return _current;
                }
            }
        }

        public void Update(NodeRunRecord node)
        {
            lock (_lock)
            {
                _current = _current with { Nodes = new Dictionary<string, NodeRunRecord>(_current.Nodes) { [node.NodeId] = node } };
            }
        }

        public void SetStatus(RunStatus status)
        {
            lock (_lock)
            {
                _current = _current with { Status = status };
            }
        }

        public RunRecord Finish(RunOutcome outcome, DateTimeOffset finished)
        {
            lock (_lock)
            {
                _current = _current with
                {
                    Status = outcome.Status,
                    Error = outcome.Error,
                    Result = outcome.Result,
                    FinishedAt = finished,
                    DurationMs = (finished - _current.StartedAt).TotalMilliseconds,
                };
                return _current;
            }
        }
    }
}
