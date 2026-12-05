using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Nodecraft.Abstractions;

/// <summary>
/// The low-level node contract. Attributed nodes get this implementation from the source generator;
/// out-of-process and remote nodes implement it over the worker protocol.
/// </summary>
public interface INode
{
    ValueTask ExecuteAsync(INodeExecution execution, CancellationToken cancellationToken);
}

/// <summary>One execution of a node within a run, as provided by the engine.</summary>
public interface INodeExecution
{
    INodeContext Context { get; }

    /// <summary>
    /// Items that arrived on an input port (possibly empty). Returns false if the port is not connected.
    /// </summary>
    bool TryGetInput(string port, out IReadOnlyList<Item> items);

    /// <summary>
    /// Resolves a Single input for one item of the primary input: the paired connected value, or the inline
    /// literal/expression evaluated with <c>$json</c> = that item. Returns false when the input has no value.
    /// </summary>
    bool TryResolveInput(string port, int primaryItemIndex, out JsonNode? value);

    /// <summary>Appends one item to an output port.</summary>
    void Emit(string port, Item item);

    IReadOnlyDictionary<string, JsonNode?> Parameters { get; }

    /// <summary>Resolves the credential configured for a slot, or null when none is configured.</summary>
    ValueTask<TCredential?> GetCredentialAsync<TCredential>(string slot, CancellationToken cancellationToken)
        where TCredential : class;
}

/// <summary>Ambient services and identity for a node execution.</summary>
public interface INodeContext
{
    string RunId { get; }

    string WorkflowId { get; }

    string NodeId { get; }

    ILogger Logger { get; }

    /// <summary>Key/value state scoped to (workflow, node) that survives across runs.</summary>
    INodeState State { get; }

    IBlobStore Blobs { get; }

    IServiceProvider Services { get; }

    /// <summary>
    /// The values the run was given for the workflow's Input Form fields (name → value), the same as
    /// <c>{{ $inputs }}</c>. Empty when the workflow asks for none.
    /// </summary>
    JsonObject RunInputs => [];
}

public interface INodeState
{
    ValueTask<JsonNode?> GetAsync(string key, CancellationToken cancellationToken = default);

    ValueTask SetAsync(string key, JsonNode? value, CancellationToken cancellationToken = default);

    ValueTask DeleteAsync(string key, CancellationToken cancellationToken = default);
}

public interface IBlobStore
{
    ValueTask<BlobRef> PutAsync(Stream content, string mimeType, string? fileName = null,
        CancellationToken cancellationToken = default);

    ValueTask<Stream> OpenReadAsync(BlobRef blob, CancellationToken cancellationToken = default);
}

/// <summary>Nodes whose ports depend on their parameters (Switch, Code, MCP tools).</summary>
public interface IDynamicPorts
{
    ValueTask<PortSet> ResolvePortsAsync(IReadOnlyDictionary<string, JsonNode?> parameters,
        CancellationToken cancellationToken);
}

public sealed record PortSet(IReadOnlyList<PortDescriptor> Inputs, IReadOnlyList<PortDescriptor> Outputs);

/// <summary>A node failed in a way the engine should report (and route per the node's error policy).</summary>
public class NodeExecutionException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    /// <summary>The port involved, if any.</summary>
    public string? Port { get; init; }

    /// <summary>Whether retrying may succeed.</summary>
    public bool Retryable { get; init; }
}
