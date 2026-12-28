using System.Collections.Concurrent;
using System.Text.Json;
using NodeGraph.Engine.Runs;

namespace NodeGraph.Runtime.Storage;

/// <summary>
/// Stores each run as <c>runs/{workflowId}/{runId}.json</c>. Run summaries are cached per workflow, so listing
/// history (the dashboard polls it) doesn't re-read run files, which can hold hundreds of items.
/// </summary>
public sealed class FileRunStore : IRunStore
{
    private readonly string _directory;
    private readonly JsonSerializerOptions _json;
    private readonly ConcurrentDictionary<string, SortedList<string, RunSummary>> _summaries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lock = new(1, 1);

    public FileRunStore(string directory, JsonSerializerOptions json)
    {
        _directory = directory;
        _json = json;
        Directory.CreateDirectory(_directory);
    }

    public async Task SaveAsync(RunRecord run, CancellationToken cancellationToken)
    {
        if (!IsValidRunId(run.Id))
        {
            throw new ArgumentException($"Invalid run id '{run.Id}'.", nameof(run));
        }

        var folder = FolderFor(run.WorkflowId);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, run.Id + ".json");
        var temp = path + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, run, _json, cancellationToken);
        }

        File.Move(temp, path, overwrite: true);

        var summaries = await SummariesAsync(KeyFor(run.WorkflowId), cancellationToken);
        lock (summaries)
        {
            summaries[run.Id] = RunSummary.Of(run);
        }
    }

    public async Task<RunRecord?> GetAsync(string runId, CancellationToken cancellationToken)
    {
        if (!IsValidRunId(runId))
        {
            return null;
        }

        var path = Directory.EnumerateFiles(_directory, runId + ".json", SearchOption.AllDirectories).FirstOrDefault();
        return path is null ? null : await ReadAsync(path, cancellationToken);
    }

    public async Task<IReadOnlyList<RunSummary>> ListAsync(string workflowId, int limit, CancellationToken cancellationToken)
    {
        var summaries = await SummariesAsync(KeyFor(workflowId), cancellationToken);
        lock (summaries)
        {
            // Run ids are version 7 GUIDs, so reverse key order is newest first.
            return summaries.Values.Reverse().Take(limit).ToList();
        }
    }

    public async Task PruneAsync(string workflowId, int keep, CancellationToken cancellationToken)
    {
        var key = KeyFor(workflowId);
        var summaries = await SummariesAsync(key, cancellationToken);
        List<string> remove;
        lock (summaries)
        {
            remove = summaries.Keys.Reverse().Skip(keep).ToList();
            foreach (var id in remove)
            {
                summaries.Remove(id);
            }
        }

        var folder = Path.Combine(_directory, key);
        foreach (var id in remove)
        {
            File.Delete(Path.Combine(folder, id + ".json"));
        }

        if (keep == 0 && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
            _summaries.TryRemove(key, out _);
        }
    }

    private async Task<SortedList<string, RunSummary>> SummariesAsync(string key, CancellationToken cancellationToken)
    {
        if (_summaries.TryGetValue(key, out var cached))
        {
            return cached;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_summaries.TryGetValue(key, out cached))
            {
                return cached;
            }

            var summaries = new SortedList<string, RunSummary>(StringComparer.Ordinal);
            var folder = Path.Combine(_directory, key);
            if (Directory.Exists(folder))
            {
                foreach (var path in Directory.EnumerateFiles(folder, "run_*.json"))
                {
                    if (await ReadAsync(path, cancellationToken) is { } run)
                    {
                        summaries[run.Id] = RunSummary.Of(run);
                    }
                }
            }

            _summaries[key] = summaries;
            return summaries;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<RunRecord?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<RunRecord>(stream, _json, cancellationToken);
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return null;
        }
    }

    private string FolderFor(string workflowId) => Path.Combine(_directory, KeyFor(workflowId));

    // Workflow ids come from requests: anything unexpected (including unsaved workflows) goes to one folder.
    private static string KeyFor(string workflowId) => IsSafeName(workflowId, "wf_") ? workflowId : "_other";

    private static bool IsValidRunId(string id) => IsSafeName(id, "run_");

    private static bool IsSafeName(string id, string prefix) =>
        id.Length > prefix.Length && id.Length <= 64 && id.StartsWith(prefix, StringComparison.Ordinal)
        && id[prefix.Length..].All(char.IsAsciiLetterOrDigit);
}
