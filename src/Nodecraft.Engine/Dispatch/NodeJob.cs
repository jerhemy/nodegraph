using System.Text.Json.Nodes;
using Nodecraft.Abstractions;
using Nodecraft.Engine.Runs;

namespace Nodecraft.Engine.Dispatch;

/// <summary>
/// One node execution, fully resolved: the engine has gathered the input items, paired the Single inputs and
/// evaluated every expression. A job needs nothing else from the run, so it can execute in-process or be sent
/// to an agent on another machine.
/// </summary>
public sealed record NodeJob
{
    public required string RunId { get; init; }

    public required string WorkflowId { get; init; }

    public required string NodeId { get; init; }

    public required string NodeType { get; init; }

    public required int TypeVersion { get; init; }

    public int Attempt { get; init; } = 1;

    public IReadOnlyDictionary<string, JsonNode?> Parameters { get; init; } = new Dictionary<string, JsonNode?>();

    /// <summary>Credential slot → credential id.</summary>
    public IReadOnlyDictionary<string, string> Credentials { get; init; } = new Dictionary<string, string>();

    /// <summary>Items per input port, for every port that is connected (or treated as connected).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Item>> Inputs { get; init; } = new Dictionary<string, IReadOnlyList<Item>>();

    /// <summary>
    /// Resolved values per Single input port: one value (broadcast to every item) or one per primary item.
    /// A port that is absent here has no value.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<JsonNode?>> Values { get; init; } = new Dictionary<string, IReadOnlyList<JsonNode?>>();

    /// <summary>The values the run was given for its Input Form fields (name → value).</summary>
    public JsonObject RunInputs { get; init; } = [];

    /// <summary>
    /// The node implementation the run was planned with, so a plugin updated mid-run doesn't change nodes that haven't
    /// run yet. In-process only: a remote agent resolves <see cref="NodeType"/> itself.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public NodeRegistration? Registration { get; init; }
}

public sealed record NodeJobResult(
    IReadOnlyDictionary<string, IReadOnlyList<Item>> Outputs,
    IReadOnlyList<NodeLogEntry> Logs);

/// <summary>
/// Runs node jobs. The engine only talks to this interface, so in-process execution and Pi agents are
/// interchangeable.
/// </summary>
public interface INodeDispatcher
{
    /// <summary>Executes the job. Failures surface as exceptions (usually <see cref="NodeJobException"/>).</summary>
    ValueTask<NodeJobResult> DispatchAsync(NodeJob job, CancellationToken cancellationToken);
}

/// <summary>A node job failed. Carries the logs written before the failure.</summary>
public sealed class NodeJobException(string message, Exception? innerException, IReadOnlyList<NodeLogEntry> logs)
    : Exception(message, innerException)
{
    public IReadOnlyList<NodeLogEntry> Logs { get; } = logs;

    public string? Port { get; init; }

    public bool Retryable { get; init; }

    public int? ItemIndex { get; init; }
}
