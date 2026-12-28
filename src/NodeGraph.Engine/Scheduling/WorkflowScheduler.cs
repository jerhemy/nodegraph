using System.Text.Json.Nodes;
using Cronos;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Engine.Scheduling;

/// <summary>Where the scheduler finds active workflows.</summary>
public interface IWorkflowSource
{
    Task<IReadOnlyList<WorkflowDefinition>> ListActiveAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Fires <c>core.schedule</c> triggers of active workflows. Reloads workflows every minute, or straight away
/// when <see cref="Refresh"/> is called (after a save).
/// </summary>
public sealed class WorkflowScheduler(
    IWorkflowSource source,
    RunService runs,
    TimeProvider time,
    ILogger<WorkflowScheduler> logger) : BackgroundService
{
    public const string ScheduleType = "core.schedule";

    private static readonly TimeSpan ReloadInterval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, ScheduleEntry> _entries = new(StringComparer.Ordinal);
    private TaskCompletionSource _refresh = NewSignal();

    /// <summary>The schedules currently loaded, for diagnostics.</summary>
    public IReadOnlyList<ScheduleEntry> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.Values.ToList();
            }
        }
    }

    /// <summary>Reload workflows now (call after a workflow is saved, activated or deleted).</summary>
    public void Refresh() => _refresh.TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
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
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Couldn't load workflows for scheduling.");
            }

            var reloadAt = time.GetUtcNow() + ReloadInterval;
            while (!stoppingToken.IsCancellationRequested && !_refresh.Task.IsCompleted)
            {
                var now = time.GetUtcNow();
                try
                {
                    await FireDueAsync(now, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                var next = Entries.Select(e => e.Next).Where(n => n is not null).Min() ?? reloadAt;
                var wakeAt = next < reloadAt ? next : reloadAt;
                if (now >= reloadAt)
                {
                    break;
                }

                var delay = wakeAt - time.GetUtcNow();
                if (delay > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.WhenAny(Task.Delay(delay, time, stoppingToken), _refresh.Task).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }
    }

    internal async Task ReloadAsync(CancellationToken cancellationToken)
    {
        var workflows = await source.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var loaded = new Dictionary<string, ScheduleEntry>(StringComparer.Ordinal);
        foreach (var workflow in workflows.Where(w => w.Active))
        {
            foreach (var node in workflow.Nodes.Where(n => n.Type == ScheduleType && !n.Disabled))
            {
                if (!ScheduleEntry.TryCreate(workflow, node, out var entry, out var problem))
                {
                    logger.LogWarning("Schedule '{Node}' in workflow {WorkflowId} can't run: {Problem}", node.Name, workflow.Id, problem);
                    continue;
                }

                lock (_entries)
                {
                    // Keep the pending fire time of an unchanged schedule so a reload never skips a due run.
                    entry = _entries.TryGetValue(entry.Key, out var existing) && existing.Signature == entry.Signature
                        ? existing with { Workflow = workflow }
                        : entry with { Next = entry.NextAfter(now) };
                }

                loaded[entry.Key] = entry;
            }
        }

        lock (_entries)
        {
            _entries.Clear();
            foreach (var (key, entry) in loaded)
            {
                _entries[key] = entry;
            }
        }
    }

    internal async Task FireDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<ScheduleEntry> due;
        lock (_entries)
        {
            due = _entries.Values.Where(e => e.Next <= now).ToList();
            foreach (var entry in due)
            {
                _entries[entry.Key] = entry with { Next = entry.NextAfter(now) };
            }
        }

        foreach (var entry in due)
        {
            var payload = new JsonObject
            {
                ["timestamp"] = now.ToString("o"),
                ["scheduledFor"] = entry.Next!.Value.ToString("o"),
                ["cron"] = entry.Cron,
                ["timezone"] = entry.TimeZone.Id,
            };

            try
            {
                var result = await runs.StartAsync(entry.Workflow, new RunRequest
                {
                    TriggerNodeId = entry.NodeId,
                    Mode = RunMode.Schedule,
                    Payload = payload,
                }, cancellationToken).ConfigureAwait(false);

                if (result.Status != StartRunStatus.Started)
                {
                    logger.LogWarning("Scheduled run of {WorkflowId} didn't start: {Message}", entry.Workflow.Id,
                        result.Message ?? string.Join("; ", result.Issues.Select(i => i.Message)));
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Scheduled run of {WorkflowId} failed to start.", entry.Workflow.Id);
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>One schedule trigger of one workflow.</summary>
public sealed record ScheduleEntry(WorkflowDefinition Workflow, string NodeId, string Cron, CronExpression Expression, TimeZoneInfo TimeZone)
{
    public string Key => $"{Workflow.Id}/{NodeId}";

    /// <summary>Changes when the schedule itself changes.</summary>
    public string Signature => $"{Cron}|{TimeZone.Id}";

    public DateTimeOffset? Next { get; init; }

    public DateTimeOffset? NextAfter(DateTimeOffset instant) => Expression.GetNextOccurrence(instant, TimeZone);

    public static bool TryCreate(WorkflowDefinition workflow, WorkflowNode node, out ScheduleEntry entry, out string? problem)
    {
        entry = null!;
        problem = null;
        var cron = node.Parameters.GetValueOrDefault("cron")?.GetValue<string>()?.Trim();
        if (string.IsNullOrEmpty(cron))
        {
            cron = "0 * * * *";
        }

        CronExpression expression;
        try
        {
            var fields = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            expression = CronExpression.Parse(cron, fields == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
        }
        catch (CronFormatException e)
        {
            problem = $"invalid cron expression '{cron}': {e.Message}";
            return false;
        }

        var zoneId = node.Parameters.GetValueOrDefault("timezone")?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(zoneId))
        {
            zoneId = workflow.Settings.Timezone;
        }

        var zone = TimeZoneInfo.Local;
        if (!string.IsNullOrWhiteSpace(zoneId) && !TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out zone))
        {
            problem = $"unknown timezone '{zoneId}'";
            return false;
        }

        entry = new ScheduleEntry(workflow, node.Id, cron, expression, zone!);
        return true;
    }
}
