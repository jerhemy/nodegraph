using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Engine.Dispatch;

/// <summary>Executes node jobs in this process. Each job gets a new node instance created through DI.</summary>
public sealed class LocalNodeDispatcher(
    NodeTypeRegistry registry,
    IServiceProvider services,
    ICredentialProvider credentials,
    INodeStateStore state,
    IBlobStore blobs,
    TimeProvider time,
    ILoggerFactory loggers) : INodeDispatcher
{
    public async ValueTask<NodeJobResult> DispatchAsync(NodeJob job, CancellationToken cancellationToken)
    {
        var registration = job.Registration
            ?? registry.FindRegistration(job.NodeType, job.TypeVersion)
            ?? throw new NodeJobException($"Node type {job.NodeType} v{job.TypeVersion} isn't installed.", null, []);

        var logger = new CapturingLogger(loggers.CreateLogger($"NodeGraph.Node.{job.NodeType}"), time, job.NodeId);
        var execution = new JobExecution(job, credentials, new Context(job, logger, state.For(job.WorkflowId, job.NodeId), blobs, services));

        INode node;
        try
        {
            node = ActivatorUtilities.CreateInstance(services, registration.NodeType) as INode
                ?? throw new InvalidOperationException($"{registration.NodeType} doesn't implement INode.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new NodeJobException($"Couldn't create the node: {e.Message}", e, logger.Entries);
        }

        try
        {
            await node.ExecuteAsync(execution, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NodeExecutionException e)
        {
            throw new NodeJobException(e.Message, e, logger.Entries)
            {
                Port = e.Port,
                Retryable = e.Retryable,
                ItemIndex = execution.CurrentItem,
            };
        }
        catch (Exception e)
        {
            // Unexpected exceptions (network failures, bugs) are worth retrying when a policy allows it.
            throw new NodeJobException(e.Message, e, logger.Entries)
            {
                Retryable = e is not (ArgumentException or InvalidOperationException or NotSupportedException or FormatException or System.Text.Json.JsonException),
                ItemIndex = execution.CurrentItem,
            };
        }
        finally
        {
            (node as IDisposable)?.Dispose();
        }

        return new NodeJobResult(execution.Outputs, logger.Entries);
    }

    private sealed class JobExecution(NodeJob job, ICredentialProvider credentials, INodeContext context) : INodeExecution
    {
        private readonly Dictionary<string, List<Item>> _outputs = [];

        public INodeContext Context { get; } = context;

        public IReadOnlyDictionary<string, JsonNode?> Parameters => job.Parameters;

        public int? CurrentItem { get; private set; }

        public IReadOnlyDictionary<string, IReadOnlyList<Item>> Outputs =>
            _outputs.ToDictionary(p => p.Key, p => (IReadOnlyList<Item>)p.Value);

        public bool TryGetInput(string port, out IReadOnlyList<Item> items)
        {
            if (job.Inputs.TryGetValue(port, out var found))
            {
                // Copies, so a node that mutates its input can't change upstream results.
                items = found.Select(i => i with { Json = i.Json?.DeepClone() }).ToArray();
                return true;
            }

            items = [];
            return false;
        }

        public bool TryResolveInput(string port, int primaryItemIndex, out JsonNode? value)
        {
            CurrentItem = primaryItemIndex;
            if (job.Values.TryGetValue(port, out var values) && values.Count > 0)
            {
                // Values are owned by the job; hand out copies so a node can't change another item's input.
                value = (values.Count == 1 ? values[0] : values[Math.Min(primaryItemIndex, values.Count - 1)])?.DeepClone();
                return true;
            }

            value = null;
            return false;
        }

        public void Emit(string port, Item item)
        {
            if (!_outputs.TryGetValue(port, out var list))
            {
                _outputs[port] = list = [];
            }

            list.Add(item);
        }

        public async ValueTask<TCredential?> GetCredentialAsync<TCredential>(string slot, CancellationToken cancellationToken)
            where TCredential : class
        {
            if (!job.Credentials.TryGetValue(slot, out var id) || string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return await credentials.GetAsync<TCredential>(id, cancellationToken).ConfigureAwait(false)
                ?? throw new NodeExecutionException($"Credential '{id}' doesn't exist.") { Port = slot };
        }
    }

    private sealed record Context(NodeJob Job, ILogger Logger, INodeState State, IBlobStore Blobs, IServiceProvider Services) : INodeContext
    {
        public string RunId => Job.RunId;

        public string WorkflowId => Job.WorkflowId;

        public string NodeId => Job.NodeId;

        public JsonObject RunInputs => (JsonObject)Job.RunInputs.DeepClone();
    }
}

/// <summary>Forwards to the host logger and keeps the lines for the run record.</summary>
internal sealed class CapturingLogger(ILogger inner, TimeProvider time, string nodeId) : ILogger
{
    private readonly List<NodeLogEntry> _entries = [];

    public IReadOnlyList<NodeLogEntry> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.ToArray();
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    // Debug and above go into the run record whatever the host's log level, so node authors can log detail.
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug || inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (inner.IsEnabled(logLevel))
        {
            inner.Log(logLevel, eventId, state, exception, (s, e) => $"[{nodeId}] {formatter(s, e)}");
        }

        if (logLevel < LogLevel.Debug || logLevel == LogLevel.None)
        {
            return;
        }

        var message = formatter(state, exception);
        if (exception is not null)
        {
            message += Environment.NewLine + exception;
        }

        lock (_entries)
        {
            if (_entries.Count < RunLimits.MaxLogEntries)
            {
                _entries.Add(new NodeLogEntry(time.GetUtcNow(), logLevel.ToString().ToLowerInvariant(), message));
            }
        }
    }
}
