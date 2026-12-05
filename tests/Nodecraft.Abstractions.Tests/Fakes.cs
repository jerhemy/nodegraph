using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nodecraft.Abstractions.Tests;

/// <summary>
/// Minimal stand-in for the engine's execution: connected inputs, inline values, pairing rules
/// (broadcast / zip by index) and captured outputs.
/// </summary>
internal sealed class FakeExecution : INodeExecution
{
    private readonly string? _primaryPort;

    public FakeExecution(string? primaryPort = null) => _primaryPort = primaryPort;

    public Dictionary<string, List<Item>> Connected { get; } = [];

    public Dictionary<string, JsonNode?> Inline { get; } = [];

    public Dictionary<string, object> Credentials { get; } = [];

    public Dictionary<string, JsonNode?> ParameterValues { get; } = [];

    public Dictionary<string, List<Item>> Emitted { get; } = [];

    public INodeContext Context { get; } = new FakeContext();

    public IReadOnlyDictionary<string, JsonNode?> Parameters => ParameterValues;

    public FakeExecution Connect(string port, params object?[] values)
    {
        Connected[port] = values.Select(v => new Item(NodeValueConverter.ToJson(v))).ToList();
        return this;
    }

    public FakeExecution Set(string port, object? value)
    {
        Inline[port] = NodeValueConverter.ToJson(value);
        return this;
    }

    public List<Item> Output(string port) => Emitted.TryGetValue(port, out var items) ? items : [];

    public bool TryGetInput(string port, out IReadOnlyList<Item> items)
    {
        if (Connected.TryGetValue(port, out var list))
        {
            items = list;
            return true;
        }

        items = [];
        return false;
    }

    public bool TryResolveInput(string port, int primaryItemIndex, out JsonNode? value)
    {
        if (Connected.TryGetValue(port, out var items))
        {
            var primaryCount = _primaryPort is not null && Connected.TryGetValue(_primaryPort, out var p) ? p.Count : 1;
            if (items.Count == 0)
            {
                value = null;
                return false;
            }

            if (items.Count == 1)
            {
                value = items[0].Json;
                return true;
            }

            if (items.Count == primaryCount)
            {
                value = items[primaryItemIndex].Json;
                return true;
            }

            throw new NodeExecutionException($"Inputs can't be paired: '{port}' has {items.Count} items, primary has {primaryCount}.");
        }

        return Inline.TryGetValue(port, out value);
    }

    public void Emit(string port, Item item)
    {
        if (!Emitted.TryGetValue(port, out var list))
        {
            Emitted[port] = list = [];
        }

        list.Add(item);
    }

    public ValueTask<TCredential?> GetCredentialAsync<TCredential>(string slot, CancellationToken cancellationToken)
        where TCredential : class =>
        ValueTask.FromResult(Credentials.TryGetValue(slot, out var c) ? (TCredential)c : null);
}

internal sealed class FakeContext : INodeContext
{
    public string RunId => "run_test";

    public string WorkflowId => "wf_test";

    public string NodeId => "n_test";

    public ILogger Logger => NullLogger.Instance;

    public INodeState State => throw new NotSupportedException();

    public IBlobStore Blobs => throw new NotSupportedException();

    public IServiceProvider Services => throw new NotSupportedException();
}

internal sealed class FakeTriggerContext : ITriggerContext
{
    public string WorkflowId => "wf_test";

    public string NodeId => "n_trigger";

    public Dictionary<string, JsonNode?> ParameterValues { get; } = [];

    public IReadOnlyDictionary<string, JsonNode?> Parameters => ParameterValues;

    public INodeState State => throw new NotSupportedException();

    public ILogger Logger => NullLogger.Instance;

    public List<IReadOnlyList<Item>> Fired { get; } = [];

    public ValueTask<TCredential?> GetCredentialAsync<TCredential>(string slot, CancellationToken cancellationToken)
        where TCredential : class => ValueTask.FromResult<TCredential?>(null);

    public ValueTask<RunHandle> FireAsync(IReadOnlyList<Item> items, CancellationToken cancellationToken)
    {
        Fired.Add(items);
        return ValueTask.FromResult(new RunHandle($"run_{Fired.Count}"));
    }
}
