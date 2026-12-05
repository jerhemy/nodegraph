using System.Collections.Concurrent;

namespace Nodecraft.Engine.Runs;

/// <summary>Run history.</summary>
public interface IRunStore
{
    Task SaveAsync(RunRecord run, CancellationToken cancellationToken);

    Task<RunRecord?> GetAsync(string runId, CancellationToken cancellationToken);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<RunSummary>> ListAsync(string workflowId, int limit, CancellationToken cancellationToken);

    /// <summary>Deletes all but the newest <paramref name="keep"/> runs of the workflow.</summary>
    Task PruneAsync(string workflowId, int keep, CancellationToken cancellationToken);
}

public sealed class InMemoryRunStore : IRunStore
{
    private readonly ConcurrentDictionary<string, RunRecord> _runs = new(StringComparer.Ordinal);

    public Task SaveAsync(RunRecord run, CancellationToken cancellationToken)
    {
        _runs[run.Id] = run;
        return Task.CompletedTask;
    }

    public Task<RunRecord?> GetAsync(string runId, CancellationToken cancellationToken) =>
        Task.FromResult(_runs.TryGetValue(runId, out var run) ? run : null);

    public Task<IReadOnlyList<RunSummary>> ListAsync(string workflowId, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RunSummary>>(Newest(workflowId).Take(limit).Select(RunSummary.Of).ToList());

    public Task PruneAsync(string workflowId, int keep, CancellationToken cancellationToken)
    {
        foreach (var run in Newest(workflowId).Skip(keep))
        {
            _runs.TryRemove(run.Id, out _);
        }

        return Task.CompletedTask;
    }

    // Run ids are version 7 GUIDs, so ordinal order is start order.
    private IEnumerable<RunRecord> Newest(string workflowId) =>
        _runs.Values.Where(r => r.WorkflowId == workflowId).OrderByDescending(r => r.Id, StringComparer.Ordinal);
}
