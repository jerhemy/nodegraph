using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Workflows;

namespace NodeGraph.Engine.Runs;

public enum RunStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public enum NodeRunStatus
{
    Running,
    Succeeded,
    Failed,
    Skipped,
}

/// <summary>What started a run.</summary>
public enum RunMode
{
    Manual,
    Schedule,
    Webhook,
    Trigger,
}

/// <summary>A request to run a workflow.</summary>
public sealed record RunRequest
{
    /// <summary>The trigger to fire. Defaults to the first manual trigger, then the first trigger.</summary>
    public string? TriggerNodeId { get; init; }

    /// <summary>Items for the trigger's output. An array emits one item per element. Defaults to the trigger's test payload.</summary>
    public JsonNode? Payload { get; init; }

    /// <summary>The trigger's output items, as a trigger fired them. Takes precedence over <see cref="Payload"/>.</summary>
    public IReadOnlyList<Item>? Items { get; init; }

    public RunMode Mode { get; init; } = RunMode.Manual;

    /// <summary>When set, only this node and the nodes it depends on run.</summary>
    public string? TargetNodeId { get; init; }
}

public sealed record RunError(string Message)
{
    public string? NodeId { get; init; }

    public string? Port { get; init; }

    /// <summary>The primary input item that failed, when the node runs per item.</summary>
    public int? ItemIndex { get; init; }

    public string? Type { get; init; }

    /// <summary>Exception type and stack trace for unexpected failures (bugs, network errors).</summary>
    public string? Details { get; init; }
}

/// <summary>
/// One log line of a node execution. <paramref name="Level"/> is trace, debug, information, warning, error or
/// critical. <paramref name="Source"/> is "engine" for lines the engine writes about the node, or "node" for
/// lines the node's own code logged.
/// </summary>
public sealed record NodeLogEntry(DateTimeOffset At, string Level, string Message, string Source = "node");

/// <summary>What happened to one node in a run.</summary>
public sealed record NodeRunRecord
{
    public required string NodeId { get; init; }

    public required string Name { get; init; }

    public required string Type { get; init; }

    public NodeRunStatus Status { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public double? DurationMs { get; init; }

    public int Attempts { get; init; }

    public string? SkipReason { get; init; }

    public RunError? Error { get; init; }

    /// <summary>Items per input port (connected inputs only), capped at <see cref="RunLimits.MaxRecordedItems"/>.</summary>
    public Dictionary<string, List<Item>>? Inputs { get; init; }

    /// <summary>Items per output port, capped at <see cref="RunLimits.MaxRecordedItems"/>.</summary>
    public Dictionary<string, List<Item>>? Outputs { get; init; }

    /// <summary>Full item counts per output port (the recorded lists may be truncated).</summary>
    public Dictionary<string, int>? OutputCounts { get; init; }

    public List<NodeLogEntry>? Logs { get; init; }
}

/// <summary>One run of a workflow.</summary>
public sealed record RunRecord
{
    public required string Id { get; init; }

    public required string WorkflowId { get; init; }

    public string WorkflowName { get; init; } = "";

    public int WorkflowRevision { get; init; }

    public string? TriggerNodeId { get; init; }

    public RunMode Mode { get; init; }

    public RunStatus Status { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public double? DurationMs { get; init; }

    public RunError? Error { get; init; }

    /// <summary>
    /// What the run returned: the items its Workflow Output nodes received (one item as itself, several as a list).
    /// Null while it runs, when it didn't succeed, or when no Workflow Output node ran.
    /// </summary>
    public JsonNode? Result { get; init; }

    /// <summary>Validation problems that stopped the run before it started.</summary>
    public IReadOnlyList<ValidationIssue>? Issues { get; init; }

    public Dictionary<string, NodeRunRecord> Nodes { get; init; } = [];
}

/// <summary>A row in the run history.</summary>
public sealed record RunSummary(
    string Id,
    string WorkflowId,
    RunMode Mode,
    RunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    double? DurationMs,
    string? Error)
{
    public static RunSummary Of(RunRecord run) =>
        new(run.Id, run.WorkflowId, run.Mode, run.Status, run.StartedAt, run.FinishedAt, run.DurationMs, run.Error?.Message);
}

public static class RunLimits
{
    /// <summary>Items kept per port in a run record; the rest are counted but not stored.</summary>
    public const int MaxRecordedItems = 200;

    /// <summary>Log lines kept per node.</summary>
    public const int MaxLogEntries = 200;
}
