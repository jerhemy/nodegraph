using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Nodecraft.Abstractions;

/// <summary>
/// Base class for attributed action nodes. Declare ports as <c>partial</c> properties with
/// <see cref="InputAttribute"/> / <see cref="OutputAttribute"/>, and implement
/// <see cref="ExecuteAsync(INodeContext, CancellationToken)"/> against them. The generator handles items.
/// A new instance is created for every node execution.
/// </summary>
public abstract class NodeBase
{
    private INodeExecution? _execution;
    private ItemLineage? _lineage;

    /// <summary>Your node logic. Read inputs from properties, assign outputs to emit.</summary>
    public abstract ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken);

    /// <summary>The current execution. Only available while the node is executing.</summary>
    protected INodeExecution Execution =>
        _execution ?? throw new InvalidOperationException("The node is not executing.");

    /// <summary>
    /// Emits an extra item on an output, paired to the current input item. Use this to emit more than one
    /// item per call (e.g. Split Out). Accepts the port name or the output property name (<c>nameof</c>).
    /// </summary>
    protected void Emit<T>(string port, T value) =>
        EmitItem(port, new Item(NodeValueConverter.ToJson(value)));

    /// <summary>
    /// Where a program this plugin declares with a <c>#:tool</c> line is: its executable, or its folder for an archive
    /// whose line names no program. Null when there's no download of it for this server's platform.
    /// </summary>
    protected string? ToolPath(string name) => PluginTools.Find(GetType().Assembly, name);

    /// <summary>Emits a raw item (e.g. with binary attachments), paired to the current input item if unpaired.</summary>
    protected void EmitItem(string port, Item item)
    {
        var resolved = ResolveOutputPort(port);
        Execution.Emit(resolved, item.PairedItem is null && _lineage is not null ? item with { PairedItem = _lineage } : item);
    }

    /// <summary>Generated: binds the current execution and lineage before each call.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected void BindExecution(INodeExecution? execution, ItemLineage? lineage)
    {
        _execution = execution;
        _lineage = lineage;
    }

    /// <summary>Generated: maps an output property name or port name to the port name.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected virtual string ResolveOutputPort(string nameOrProperty) => nameOrProperty;
}

/// <summary>
/// Base class for attributed trigger nodes. Properties declared with <see cref="ParameterAttribute"/> and
/// <see cref="CredentialAttribute"/> are bound before <see cref="RunAsync"/> is called.
/// Triggers emit on their implicit <c>fired</c> output.
/// </summary>
public abstract class TriggerBase : ITriggerNode
{
    async Task ITriggerNode.RunAsync(ITriggerContext context, CancellationToken cancellationToken)
    {
        await BindAsync(context, cancellationToken).ConfigureAwait(false);
        await RunAsync(context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Long-running: fire runs via <see cref="ITriggerContext.FireAsync"/> until cancelled.</summary>
    public abstract Task RunAsync(ITriggerContext context, CancellationToken cancellationToken);

    /// <summary>Generated: binds parameters and credentials to properties.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected virtual ValueTask BindAsync(ITriggerContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}

/// <summary>A node that starts runs. Called when its workflow is activated.</summary>
public interface ITriggerNode
{
    /// <summary>Return only when <paramref name="cancellationToken"/> is cancelled.</summary>
    Task RunAsync(ITriggerContext context, CancellationToken cancellationToken);
}

public interface ITriggerContext
{
    string WorkflowId { get; }

    string NodeId { get; }

    IReadOnlyDictionary<string, JsonNode?> Parameters { get; }

    INodeState State { get; }

    ILogger Logger { get; }

    /// <summary>Resolves the credential configured for a slot, or null when none is configured.</summary>
    ValueTask<TCredential?> GetCredentialAsync<TCredential>(string slot, CancellationToken cancellationToken)
        where TCredential : class;

    /// <summary>Starts a new run whose trigger output is <paramref name="items"/>.</summary>
    /// <exception cref="TriggerFireException">
    /// The run didn't start: the workflow has problems, or its concurrency policy skipped it. The trigger keeps running.
    /// </exception>
    ValueTask<RunHandle> FireAsync(IReadOnlyList<Item> items, CancellationToken cancellationToken);
}

public sealed record RunHandle(string RunId);

/// <summary>Thrown by <see cref="ITriggerContext.FireAsync"/> when the host refused to start a run.</summary>
public sealed class TriggerFireException(string message, bool skipped) : Exception(message)
{
    /// <summary>True when the workflow's concurrency policy skipped the run because another one is in progress.</summary>
    public bool Skipped { get; } = skipped;
}
