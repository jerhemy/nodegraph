using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Nodecraft.Abstractions;

/// <summary>
/// Marks a class as a run listener: Nodecraft calls it after a run of <b>any</b> workflow finishes, so a plugin can pass
/// results on without a node in each workflow. The class must implement <see cref="IRunListener"/>, be public, and
/// not be nested, generic or abstract. A listener is off until Nodecraft's settings switch it on.
/// </summary>
/// <remarks>
/// A listener only hears of a run: it can't change it, and a listener that fails or is slow never holds a run up.
/// One instance is made for each run it is told of (constructor parameters such as <c>HttpClient</c> are supplied, as
/// for nodes), so keep nothing in fields between runs: use <see cref="IRunListenerContext.State"/>.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class RunListenerAttribute(string type, string displayName) : Attribute
{
    /// <summary>Stable id, e.g. <c>cortex.results</c>. Lowercase, dot-separated, as node type ids are.</summary>
    public string Type { get; } = type;

    public string DisplayName { get; } = displayName;

    public string? Description { get; set; }
}

/// <summary>Told of every finished run while its listener is switched on.</summary>
public interface IRunListener
{
    /// <summary>
    /// Called once for each finished run, in the order the runs finished, after the run is saved.
    /// <paramref name="cancellationToken"/> is cancelled when the listener's time limit passes or Nodecraft stops.
    /// </summary>
    ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken);
}

/// <summary>How a finished run ended.</summary>
public enum FinishedRunStatus
{
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>A run that has finished, as a listener sees it: what ran, how it ended and what it returned.</summary>
public sealed record FinishedRun
{
    public required string RunId { get; init; }

    public required string WorkflowId { get; init; }

    public string WorkflowName { get; init; } = "";

    public FinishedRunStatus Status { get; init; }

    /// <summary>What started it: <c>manual</c>, <c>schedule</c>, <c>webhook</c> or <c>trigger</c>.</summary>
    public string StartedBy { get; init; } = "manual";

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset FinishedAt { get; init; }

    /// <summary>
    /// What the run returned: the items its Workflow Output nodes received (one item as itself, several as a list).
    /// Null when it didn't succeed or no Workflow Output node ran.
    /// </summary>
    public JsonNode? Result { get; init; }

    /// <summary>Why it failed or was cancelled; null when it succeeded.</summary>
    public string? Error { get; init; }
}

/// <summary>What Nodecraft gives a listener for one run.</summary>
public interface IRunListenerContext
{
    /// <summary>The listener's id (<see cref="RunListenerAttribute.Type"/>).</summary>
    string ListenerType { get; }

    ILogger Logger { get; }

    /// <summary>The listener's parameters as Nodecraft's settings give them (name → text). Names ignore case.</summary>
    IReadOnlyDictionary<string, string?> Parameters { get; }

    /// <summary>Key/value state of this listener that survives from run to run.</summary>
    INodeState State { get; }

    /// <summary>
    /// Resolves the credential Nodecraft's settings name for a slot, or null when none is named.
    /// </summary>
    ValueTask<TCredential?> GetCredentialAsync<TCredential>(string slot, CancellationToken cancellationToken)
        where TCredential : class;
}

/// <summary>A listener's id, name and description, for the settings and the Plugins page.</summary>
public sealed record RunListenerDescriptor(string Type, string DisplayName)
{
    public string? Description { get; init; }
}

public sealed record RunListenerRegistration(RunListenerDescriptor Descriptor, Type ListenerType);
