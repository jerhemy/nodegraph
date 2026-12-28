using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;

namespace NodeGraph.Engine.Listening;

/// <summary>One listener's settings: whether it is on, its time limit, and the parameters and credentials it is given.</summary>
public sealed class RunListenerSettings
{
    /// <summary>Listeners are off until this is set.</summary>
    public bool Enabled { get; set; }

    /// <summary>How long the listener may take for one run before NodeGraph moves on.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Its parameters (name → text), as <see cref="IRunListenerContext.Parameters"/> gives them.</summary>
    public Dictionary<string, string?> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Its credentials: slot → the id of a stored credential.</summary>
    public Dictionary<string, string?> Credentials { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Which run listeners are switched on (<c>NodeGraph:Listeners:&lt;id&gt;</c> in the server's settings).</summary>
public sealed class RunListenerOptions
{
    /// <summary>Settings by listener id (ids ignore case here).</summary>
    public Dictionary<string, RunListenerSettings> Listeners { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Finished runs waiting to be told to the listeners; when full, the oldest is dropped.</summary>
    public int QueueSize { get; set; } = 1000;

    public RunListenerSettings? For(string type) =>
        Listeners.TryGetValue(type, out var settings)
            ? settings
            : Listeners.FirstOrDefault(p => string.Equals(p.Key, type, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>A listener as the API shows it: where it comes from, whether it is on, and how its calls went.</summary>
public sealed record RunListenerStatus
{
    public required string Type { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    /// <summary>The plugin that provides it; null when the settings name a listener no loaded plugin has.</summary>
    public string? Source { get; init; }

    public bool Enabled { get; init; }

    public int TimeoutSeconds { get; init; }

    /// <summary>Runs it was told of since NodeGraph started.</summary>
    public long Told { get; init; }

    /// <summary>Of those, the calls that failed or ran out of time.</summary>
    public long Failed { get; init; }

    public DateTimeOffset? LastToldAt { get; init; }

    public string? LastError { get; init; }

    public DateTimeOffset? LastErrorAt { get; init; }
}

/// <summary>
/// Tells the switched-on run listeners (<see cref="IRunListener"/>) of every finished run. A finished run is only put
/// in a queue, so a listener never holds up the run that finished or the next one; a worker then calls each listener in
/// turn, in the order the runs finished, with a time limit. A listener that throws or takes too long is logged and
/// counted, nothing more: it can't change a run.
/// </summary>
public sealed class RunListenerHost : BackgroundService
{
    /// <summary>The state scope listeners share, apart from every workflow's (whose ids never start with '$').</summary>
    private const string StateScope = "$listeners";

    private readonly RunService _runs;
    private readonly RunListenerRegistry _listeners;
    private readonly ICredentialProvider _credentials;
    private readonly INodeStateStore _state;
    private readonly IServiceProvider _services;
    private readonly RunListenerOptions _options;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<RunListenerHost> _logger;
    private readonly Channel<FinishedRun> _queue;
    private readonly ConcurrentDictionary<string, Counters> _counters = new(StringComparer.Ordinal);
    private long _dropped;
    private long _pending;

    public RunListenerHost(
        RunService runs,
        NodeTypeRegistry registry,
        ICredentialProvider credentials,
        INodeStateStore state,
        IServiceProvider services,
        RunListenerOptions options,
        TimeProvider time,
        ILoggerFactory loggers)
    {
        _runs = runs;
        _listeners = registry.Listeners;
        _credentials = credentials;
        _state = state;
        _services = services;
        _options = options;
        _time = time;
        _loggers = loggers;
        _logger = loggers.CreateLogger<RunListenerHost>();
        _queue = Channel.CreateBounded<FinishedRun>(
            new BoundedChannelOptions(Math.Max(1, options.QueueSize)) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            dropped =>
            {
                Interlocked.Decrement(ref _pending);
                if (Interlocked.Increment(ref _dropped) is 1 or 100 or 1000)
                {
                    _logger.LogWarning("The run listeners are behind: run {RunId} was dropped unheard ({Dropped} so far).", dropped.RunId, Interlocked.Read(ref _dropped));
                }
            });
    }

    /// <summary>Finished runs dropped unheard because the queue was full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Finished runs queued or being told right now.</summary>
    public long Pending => Interlocked.Read(ref _pending);

    /// <summary>Every listener a plugin provides, and every one the settings name, with how its calls went.</summary>
    public IReadOnlyList<RunListenerStatus> Statuses()
    {
        var provided = _listeners.All;
        var statuses = provided.Select(e => Status(e.Registration.Descriptor.Type, e)).ToList();
        statuses.AddRange(_options.Listeners.Keys
            .Where(type => !provided.Any(e => string.Equals(e.Registration.Descriptor.Type, type, StringComparison.OrdinalIgnoreCase)))
            .Select(type => Status(type, null)));
        return [.. statuses.OrderBy(s => s.Type, StringComparer.Ordinal)];
    }

    /// <summary>Waits until every run finished so far has been told to the listeners (for tests and shutdown).</summary>
    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        while (Pending > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _runs.RunCompleted += OnRunCompleted;
        foreach (var status in Statuses().Where(s => s.Enabled))
        {
            if (status.Source is null)
            {
                _logger.LogWarning("Run listener {Listener} is switched on, but no loaded plugin provides it.", status.Type);
            }
            else
            {
                _logger.LogInformation("Run listener {Listener} ({Source}) is on.", status.Type, status.Source);
            }
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _runs.RunCompleted -= OnRunCompleted;
        _queue.Writer.TryComplete();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    // Called on the thread that finished the run: only queue it.
    private void OnRunCompleted(RunRecord run)
    {
        if (!_listeners.All.Any(e => _options.For(e.Registration.Descriptor.Type) is { Enabled: true }))
        {
            return;
        }

        Interlocked.Increment(ref _pending);
        if (!_queue.Writer.TryWrite(ToFinished(run)))
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var run in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await TellAllAsync(run, stoppingToken).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Its own method on purpose: nothing of a plugin (its listener type or instance) stays referenced by the worker
    // loop between runs, so an unloaded plugin can be freed.
    private async Task TellAllAsync(FinishedRun run, CancellationToken stoppingToken)
    {
        foreach (var entry in _listeners.All)
        {
            var type = entry.Registration.Descriptor.Type;
            if (_options.For(type) is not { Enabled: true } settings)
            {
                continue;
            }

            await TellAsync(entry, settings, run, stoppingToken).ConfigureAwait(false);
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task TellAsync(RunListenerEntry entry, RunListenerSettings settings, FinishedRun run, CancellationToken stoppingToken)
    {
        var type = entry.Registration.Descriptor.Type;
        var counters = _counters.GetOrAdd(type, _ => new Counters());
        var limit = TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cancel.CancelAfter(limit);
        object? instance = null;
        Task? call = null;
        try
        {
            instance = ActivatorUtilities.CreateInstance(_services, entry.Registration.ListenerType);
            var listener = instance as IRunListener
                ?? throw new InvalidOperationException($"{entry.Registration.ListenerType} doesn't implement IRunListener.");
            var context = new Context(type, settings, _loggers.CreateLogger($"NodeGraph.Listener.{type}"), _state.For(StateScope, type), _credentials);

            // Every listener gets its own copy of the result, so one can't change what the next one sees.
            call = listener.RunFinishedAsync(run with { Result = run.Result?.DeepClone() }, context, cancel.Token).AsTask();
            await call.WaitAsync(cancel.Token).ConfigureAwait(false);
            counters.Succeeded(_time.GetUtcNow());
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            counters.Failure(_time.GetUtcNow(), $"Took longer than {limit.TotalSeconds:0} s.");
            _logger.LogWarning("Run listener {Listener} took longer than {Limit:0} s for run {RunId}; moving on.", type, limit.TotalSeconds, run.RunId);
        }
        catch (Exception e)
        {
            counters.Failure(_time.GetUtcNow(), e.Message);
            _logger.LogWarning(e, "Run listener {Listener} failed for run {RunId}.", type, run.RunId);
        }

        // A call that was left behind (it ignored its cancellation) still owns the instance: let it finish, unobserved.
        if (call is { IsCompleted: false })
        {
            _ = call.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return;
        }

        try
        {
            switch (instance)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Run listener {Listener} failed while being disposed.", type);
        }
    }

    private RunListenerStatus Status(string type, RunListenerEntry? entry)
    {
        var settings = _options.For(type);
        _counters.TryGetValue(entry?.Registration.Descriptor.Type ?? type, out var counters);
        var (told, failed, lastToldAt, lastError, lastErrorAt) = counters?.Read() ?? default;
        return new RunListenerStatus
        {
            Type = type,
            DisplayName = entry?.Registration.Descriptor.DisplayName,
            Description = entry?.Registration.Descriptor.Description,
            Source = entry?.Source,
            Enabled = settings?.Enabled ?? false,
            TimeoutSeconds = settings?.TimeoutSeconds ?? new RunListenerSettings().TimeoutSeconds,
            Told = told,
            Failed = failed,
            LastToldAt = lastToldAt,
            LastError = lastError,
            LastErrorAt = lastErrorAt,
        };
    }

    private FinishedRun ToFinished(RunRecord run) => new()
    {
        RunId = run.Id,
        WorkflowId = run.WorkflowId,
        WorkflowName = run.WorkflowName,
        Status = run.Status switch
        {
            RunStatus.Succeeded => FinishedRunStatus.Succeeded,
            RunStatus.Cancelled => FinishedRunStatus.Cancelled,
            _ => FinishedRunStatus.Failed,
        },
        StartedBy = run.Mode.ToString().ToLowerInvariant(),
        StartedAt = run.StartedAt,
        FinishedAt = run.FinishedAt ?? _time.GetUtcNow(),
        Result = run.Result?.DeepClone(),
        Error = run.Error?.Message,
    };

    private sealed class Counters
    {
        private readonly Lock _lock = new();
        private long _told;
        private long _failed;
        private DateTimeOffset? _lastToldAt;
        private string? _lastError;
        private DateTimeOffset? _lastErrorAt;

        public void Succeeded(DateTimeOffset at)
        {
            lock (_lock)
            {
                _told++;
                _lastToldAt = at;
            }
        }

        public void Failure(DateTimeOffset at, string error)
        {
            lock (_lock)
            {
                _told++;
                _failed++;
                _lastToldAt = at;
                _lastError = error;
                _lastErrorAt = at;
            }
        }

        public (long Told, long Failed, DateTimeOffset? LastToldAt, string? LastError, DateTimeOffset? LastErrorAt) Read()
        {
            lock (_lock)
            {
                return (_told, _failed, _lastToldAt, _lastError, _lastErrorAt);
            }
        }
    }

    private sealed class Context(string type, RunListenerSettings settings, ILogger logger, INodeState state, ICredentialProvider credentials)
        : IRunListenerContext
    {
        public string ListenerType => type;

        public ILogger Logger => logger;

        public IReadOnlyDictionary<string, string?> Parameters { get; } =
            new Dictionary<string, string?>(settings.Parameters, StringComparer.OrdinalIgnoreCase);

        public INodeState State => state;

        public async ValueTask<TCredential?> GetCredentialAsync<TCredential>(string slot, CancellationToken cancellationToken)
            where TCredential : class
        {
            var id = settings.Credentials.FirstOrDefault(p => string.Equals(p.Key, slot, StringComparison.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return await credentials.GetAsync<TCredential>(id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Credential '{id}' (slot '{slot}' of listener {type}) doesn't exist.");
        }
    }
}
