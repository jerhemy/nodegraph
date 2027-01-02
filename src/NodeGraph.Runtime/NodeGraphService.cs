using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine;
using NodeGraph.Engine.Runs;
using NodeGraph.Engine.Scheduling;
using NodeGraph.Runtime.Plugins;
using NodeGraph.Runtime.Storage;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime;

/// <summary>A saved workflow and the problems it still has.</summary>
public sealed record SaveWorkflowResult(WorkflowDefinition Workflow, IReadOnlyList<ValidationIssue> Issues);

/// <summary>A trigger in a workflow, with what it listens to (cron or webhook path).</summary>
public sealed record DashboardTrigger(string NodeId, string Name, string Type, string? Detail, bool Disabled);

public sealed record DashboardWorkflow(
    string Id,
    string Name,
    int Revision,
    bool Active,
    DateTimeOffset? UpdatedAt,
    int NodeCount,
    int ErrorCount,
    IReadOnlyList<DashboardTrigger> Triggers,
    RunSummary? LastRun,
    IReadOnlyList<RunSummary> RecentRuns,
    int RunningCount,
    int RunsLast24h,
    int FailedLast24h,
    DateTimeOffset? NextRunAt)
{
    /// <summary>Where it came from when it wasn't made here (an import, a draft).</summary>
    public WorkflowOrigin? Origin { get; init; }
}

public sealed record DashboardTotals(int Workflows, int Active, int Running, int Failing, int RunsLast24h, int FailedLast24h);

public sealed record Dashboard(DashboardTotals Totals, IReadOnlyList<DashboardWorkflow> Workflows);

/// <summary>The workflow was saved by someone else (another window, or activation) since it was loaded.</summary>
public sealed class WorkflowConflictException(string message, int currentRevision) : Exception(message)
{
    public int CurrentRevision { get; } = currentRevision;
}

/// <summary>A run or activation that was refused: validation errors, or the workflow's concurrency policy.</summary>
public sealed class RunRefusedException(string message, IReadOnlyList<ValidationIssue> issues) : Exception(message)
{
    public IReadOnlyList<ValidationIssue> Issues { get; } = issues;
}

/// <summary>
/// Everything the editor does with NodeGraph: workflows, runs, activation, the dashboard, credentials and plugins.
/// The desktop app calls it directly; the web server's REST API is a thin layer over it.
/// </summary>
public sealed class NodeGraphService(
    IWorkflowStore workflows,
    IRunStore runStore,
    RunService runs,
    WorkflowValidator validator,
    WorkflowScheduler scheduler,
    TriggerHost triggers,
    NodeTypeRegistry registry,
    EncryptedCredentialStore credentials,
    FileCredentialProvider fileCredentials,
    PluginManager plugins,
    PluginCatalog catalog,
    TimeProvider time)
{
    private const int RecentRuns = 12;

    // Enough history to count the last 24 hours for a workflow that runs every few minutes.
    private const int DashboardHistory = 100;

    public NodeTypeRegistry Registry => registry;

    /// <summary>The long-lived (plugin) triggers running for active workflows.</summary>
    public IReadOnlyList<HostedTrigger> RunningTriggers() => triggers.Running;

    // Schedules and long-lived triggers follow the saved, active workflows.
    private void RefreshTriggers()
    {
        scheduler.Refresh();
        triggers.Refresh();
    }

    public PluginManager Plugins => plugins;

    /// <summary>Plugins to browse and install from the configured repositories.</summary>
    public PluginCatalog Catalog => catalog;

    public IReadOnlyList<NodeDescriptor> NodeTypes() => registry.All.Select(r => r.Descriptor).ToList();

    /// <summary>The credential forms: one per credential type that an installed node (or plugin) uses.</summary>
    public IReadOnlyList<CredentialTypeDescriptor> CredentialTypes() => registry.CredentialTypes.ToList();

    public Task<IReadOnlyList<WorkflowSummary>> ListWorkflowsAsync(CancellationToken ct = default) => workflows.ListAsync(ct);

    public Task<WorkflowDefinition?> GetWorkflowAsync(string id, CancellationToken ct = default) => workflows.GetAsync(id, ct);

    public IReadOnlyList<ValidationIssue> Validate(WorkflowDefinition workflow) => validator.Validate(workflow);

    /// <summary>
    /// Creates the workflow (no id) or updates it (its revision must match the stored one), then reloads schedules.
    /// </summary>
    /// <exception cref="WorkflowConflictException">The stored revision is newer.</exception>
    /// <exception cref="KeyNotFoundException">The workflow was deleted.</exception>
    public async Task<SaveWorkflowResult> SaveWorkflowAsync(WorkflowDefinition workflow, CancellationToken ct = default)
    {
        WorkflowDefinition saved;
        if (string.IsNullOrEmpty(workflow.Id))
        {
            // Made here: only an import (WorkflowTransfer) says a workflow came from somewhere else.
            saved = await workflows.CreateAsync(workflow with { Origin = null }, ct);
        }
        else
        {
            var result = await workflows.UpdateAsync(workflow, ct);
            saved = result.Status switch
            {
                SaveStatus.Saved => result.Workflow!,
                SaveStatus.Conflict => throw new WorkflowConflictException(
                    "The workflow was changed since you loaded it.", result.CurrentRevision ?? 0),
                _ => throw new KeyNotFoundException("That workflow no longer exists."),
            };
        }

        RefreshTriggers();
        return new SaveWorkflowResult(saved, validator.Validate(saved));
    }

    /// <summary>Deletes the workflow and its run history; false when there was no such workflow.</summary>
    public async Task<bool> DeleteWorkflowAsync(string id, CancellationToken ct = default)
    {
        if (!await workflows.DeleteAsync(id, ct))
        {
            return false;
        }

        RefreshTriggers();
        await runStore.PruneAsync(id, keep: 0, ct);
        return true;
    }

    /// <summary>Turns the saved workflow's schedules, webhooks and plugin triggers on or off. A workflow with errors can't be activated.</summary>
    /// <exception cref="RunRefusedException">Activating a workflow that has errors.</exception>
    /// <exception cref="WorkflowConflictException">The workflow changed while activating it.</exception>
    /// <exception cref="KeyNotFoundException">There is no such workflow.</exception>
    public async Task<SaveWorkflowResult> SetActiveAsync(string id, bool active, CancellationToken ct = default)
    {
        var workflow = await workflows.GetAsync(id, ct) ?? throw new KeyNotFoundException("That workflow no longer exists.");
        if (workflow.Active == active)
        {
            return new SaveWorkflowResult(workflow, validator.Validate(workflow));
        }

        var updated = workflow with { Active = active };
        var issues = validator.Validate(updated);
        if (active && issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            throw new RunRefusedException("Fix the workflow's problems before activating it.",
                issues.Where(i => i.Severity == IssueSeverity.Error).ToList());
        }

        var result = await workflows.UpdateAsync(updated, ct);
        if (result.Status != SaveStatus.Saved)
        {
            throw result.Status == SaveStatus.Conflict
                ? new WorkflowConflictException("The workflow changed while activating it. Try again.", result.CurrentRevision ?? 0)
                : new KeyNotFoundException("That workflow no longer exists.");
        }

        RefreshTriggers();
        return new SaveWorkflowResult(result.Workflow!, issues);
    }

    /// <summary>Runs the workflow as given (the editor's current state, saved or not) and returns the run's id.</summary>
    /// <exception cref="RunRefusedException">The workflow has errors, or its concurrency policy skipped the run.</exception>
    public async Task<string> StartRunAsync(WorkflowDefinition workflow, RunRequest? request = null, CancellationToken ct = default)
    {
        var result = await runs.StartAsync(workflow, request ?? new RunRequest(), ct);
        return result.Status == StartRunStatus.Started
            ? result.RunId!
            : throw new RunRefusedException(result.Message ?? "The workflow can't run.", result.Issues);
    }

    public Task<RunRecord?> GetRunAsync(string runId, CancellationToken ct = default) => runs.GetAsync(runId, ct);

    public Task<RunRecord?> WaitForRunAsync(string runId, CancellationToken ct = default) => runs.WaitAsync(runId, ct);

    public Task<IReadOnlyList<RunSummary>> ListRunsAsync(string workflowId, int limit = 20, CancellationToken ct = default) =>
        runs.ListAsync(workflowId, Math.Clamp(limit, 1, 200), ct);

    /// <summary>Asks a running run to stop; false when it isn't running.</summary>
    public bool CancelRun(string runId) => runs.Cancel(runId);

    /// <summary>Every workflow with its triggers, recent runs, last-24-hour counts and next scheduled run.</summary>
    public async Task<Dashboard> DashboardAsync(CancellationToken ct = default)
    {
        var since = time.GetUtcNow().AddHours(-24);
        var schedules = scheduler.Entries;
        var rows = new List<DashboardWorkflow>();

        foreach (var summary in await workflows.ListAsync(ct))
        {
            if (await workflows.GetAsync(summary.Id, ct) is not { } workflow)
            {
                continue;
            }

            var history = await runs.ListAsync(workflow.Id, DashboardHistory, ct);
            var lastDay = history.Where(r => r.StartedAt >= since).ToList();
            var next = schedules.Where(s => s.Workflow.Id == workflow.Id && s.Next is not null).Min(s => s.Next);

            rows.Add(new DashboardWorkflow(
                workflow.Id,
                workflow.Name,
                workflow.Revision,
                workflow.Active,
                workflow.UpdatedAt,
                workflow.Nodes.Count,
                validator.Validate(workflow).Count(i => i.Severity == IssueSeverity.Error),
                Triggers(workflow),
                history.FirstOrDefault(r => r.Status is not (RunStatus.Running or RunStatus.Queued)),
                history.Take(RecentRuns).ToList(),
                history.Count(r => r.Status is RunStatus.Running or RunStatus.Queued),
                lastDay.Count,
                lastDay.Count(r => r.Status == RunStatus.Failed),
                workflow.Active ? next : null) { Origin = workflow.Origin });
        }

        var totals = new DashboardTotals(
            rows.Count,
            rows.Count(r => r.Active),
            rows.Sum(r => r.RunningCount),
            rows.Count(r => r.LastRun?.Status == RunStatus.Failed),
            rows.Sum(r => r.RunsLast24h),
            rows.Sum(r => r.FailedLast24h));
        return new Dashboard(totals, rows);
    }

    private List<DashboardTrigger> Triggers(WorkflowDefinition workflow) =>
        workflow.Nodes
            .Where(n => registry.Find(n.Type, n.TypeVersion)?.Kind == NodeKind.Trigger)
            .Select(n => new DashboardTrigger(n.Id, n.Name, n.Type, n.Type switch
            {
                WorkflowScheduler.ScheduleType => Text(n, "cron") ?? "0 * * * *",
                "core.webhook" => $"{(Text(n, "method") ?? "post").ToUpperInvariant()} /hooks/{workflow.Id}/{(Text(n, "path") ?? "my-hook").Trim('/')}",
                _ => null,
            }, n.Disabled))
            .ToList();

    private static string? Text(WorkflowNode node, string parameter) =>
        node.Parameters.GetValueOrDefault(parameter) is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    /// <summary>
    /// Saved credentials (secret values are never included) and the read-only ones from data/credentials.json,
    /// each with the names of the workflows that use it.
    /// </summary>
    public async Task<IReadOnlyList<CredentialSummary>> ListCredentialsAsync(CancellationToken ct = default)
    {
        var usage = await CredentialUsageAsync(ct);
        var stored = (await credentials.ListAsync(ct)).Select(c => Summary(c) with { UsedBy = usage.GetValueOrDefault(c.Id, []) });
        var legacy = fileCredentials.List().Select(f => new CredentialSummary(f.Id, f.Id, f.Type ?? "", "file", null, null,
            new Dictionary<string, string>(), []) { UsedBy = usage.GetValueOrDefault(f.Id, []) });
        return stored.Concat(legacy).ToList();
    }

    public async Task<CredentialSummary?> GetCredentialAsync(string id, CancellationToken ct = default) =>
        await credentials.GetAsync(id, ct) is { } credential ? Summary(credential) : null;

    /// <exception cref="CredentialValidationException">A required field is empty, or the type or a field is unknown.</exception>
    public async Task<CredentialSummary> CreateCredentialAsync(SaveCredentialRequest request, CancellationToken ct = default) =>
        Summary(await credentials.CreateAsync(request, ct));

    /// <summary>Secret fields: leave out to keep, "" to clear, a value to replace. Null when there's no such credential.</summary>
    /// <exception cref="CredentialValidationException">As for <see cref="CreateCredentialAsync"/>, or the type was changed.</exception>
    public async Task<CredentialSummary?> UpdateCredentialAsync(string id, SaveCredentialRequest request, CancellationToken ct = default) =>
        await credentials.UpdateAsync(id, request, ct) is { } updated ? Summary(updated) : null;

    /// <summary>
    /// A saved credential's secret values, decrypted, by field name: what "Show" in the editor displays. Null when
    /// there's no such credential (those from data/credentials.json aren't shown here).
    /// </summary>
    /// <exception cref="NodeExecutionException">The keys that encrypted them are missing or belong to another install.</exception>
    public Task<IReadOnlyDictionary<string, string>?> RevealCredentialSecretsAsync(string id, CancellationToken ct = default) =>
        credentials.RevealAsync(id, ct);

    public Task<bool> DeleteCredentialAsync(string id, CancellationToken ct = default) => credentials.DeleteAsync(id, ct);

    private static CredentialSummary Summary(StoredCredential c) =>
        new(c.Id, c.Name, c.Type, "store", c.CreatedAt, c.UpdatedAt, c.Fields, c.SecretFields);

    // Which workflows refer to each credential id, by name.
    private async Task<Dictionary<string, IReadOnlyList<string>>> CredentialUsageAsync(CancellationToken ct)
    {
        var usage = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var summary in await workflows.ListAsync(ct))
        {
            if (await workflows.GetAsync(summary.Id, ct) is not { } workflow)
            {
                continue;
            }

            foreach (var id in workflow.Nodes.SelectMany(n => n.Credentials.Values).Distinct())
            {
                if (!usage.TryGetValue(id, out var names))
                {
                    usage[id] = names = [];
                }

                names.Add(workflow.Name);
            }
        }

        return usage.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value);
    }
}
