using System.Text.Json;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime.Storage;

public sealed record WorkflowSummary(string Id, string Name, int Revision, bool Active, DateTimeOffset? UpdatedAt, int NodeCount)
{
    /// <summary>Where it came from when it wasn't made here.</summary>
    public WorkflowOrigin? Origin { get; init; }
}

public enum SaveStatus
{
    Saved,
    NotFound,
    Conflict,
}

public sealed record SaveResult(SaveStatus Status, WorkflowDefinition? Workflow, int? CurrentRevision = null);

public interface IWorkflowStore
{
    Task<IReadOnlyList<WorkflowSummary>> ListAsync(CancellationToken ct);

    Task<WorkflowDefinition?> GetAsync(string id, CancellationToken ct);

    Task<WorkflowDefinition> CreateAsync(WorkflowDefinition workflow, CancellationToken ct);

    /// <summary>Saves if <see cref="WorkflowDefinition.Revision"/> matches the stored revision.</summary>
    Task<SaveResult> UpdateAsync(WorkflowDefinition workflow, CancellationToken ct);

    Task<bool> DeleteAsync(string id, CancellationToken ct);
}

/// <summary>
/// Stores each workflow as a JSON file. Good enough for a single control plane; SQLite/Postgres comes with runs.
/// </summary>
public sealed class FileWorkflowStore : IWorkflowStore
{
    private readonly string _directory;
    private readonly JsonSerializerOptions _json;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public FileWorkflowStore(string directory, JsonSerializerOptions json, TimeProvider time)
    {
        _directory = directory;
        _json = new JsonSerializerOptions(json) { WriteIndented = true };
        _time = time;
        Directory.CreateDirectory(_directory);
    }

    public async Task<IReadOnlyList<WorkflowSummary>> ListAsync(CancellationToken ct)
    {
        var summaries = new List<WorkflowSummary>();
        await _lock.WaitAsync(ct);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
            {
                var workflow = await ReadAsync(file, ct);
                if (workflow is not null)
                {
                    summaries.Add(new(workflow.Id, workflow.Name, workflow.Revision, workflow.Active, workflow.UpdatedAt, workflow.Nodes.Count)
                    {
                        Origin = workflow.Origin,
                    });
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        return summaries.OrderByDescending(s => s.UpdatedAt).ToList();
    }

    public async Task<WorkflowDefinition?> GetAsync(string id, CancellationToken ct)
    {
        if (!IsValidId(id))
        {
            return null;
        }

        await _lock.WaitAsync(ct);
        try
        {
            return await ReadAsync(PathFor(id), ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<WorkflowDefinition> CreateAsync(WorkflowDefinition workflow, CancellationToken ct)
    {
        var created = workflow with
        {
            Id = "wf_" + Guid.CreateVersion7().ToString("N"),
            Revision = 1,
            UpdatedAt = _time.GetUtcNow(),
        };

        await _lock.WaitAsync(ct);
        try
        {
            await WriteAsync(created, ct);
        }
        finally
        {
            _lock.Release();
        }

        return created;
    }

    public async Task<SaveResult> UpdateAsync(WorkflowDefinition workflow, CancellationToken ct)
    {
        if (!IsValidId(workflow.Id))
        {
            return new(SaveStatus.NotFound, null);
        }

        await _lock.WaitAsync(ct);
        try
        {
            var current = await ReadAsync(PathFor(workflow.Id), ct);
            if (current is null)
            {
                return new(SaveStatus.NotFound, null);
            }

            if (current.Revision != workflow.Revision)
            {
                return new(SaveStatus.Conflict, current, current.Revision);
            }

            // Where a workflow came from is set when it is created and can't be changed or dropped by a save.
            var saved = workflow with { Revision = current.Revision + 1, UpdatedAt = _time.GetUtcNow(), Origin = current.Origin };
            await WriteAsync(saved, ct);
            return new(SaveStatus.Saved, saved);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct)
    {
        if (!IsValidId(id))
        {
            return false;
        }

        await _lock.WaitAsync(ct);
        try
        {
            var path = PathFor(id);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    // Called with the lock held: a file that is open for reading can't be saved over or deleted (the scheduler lists
    // the workflows in the background after every save).
    private async Task<WorkflowDefinition?> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<WorkflowDefinition>(stream, _json, ct);
    }

    private async Task WriteAsync(WorkflowDefinition workflow, CancellationToken ct)
    {
        // Write to a temp file then move, so a crash never leaves a half-written workflow.
        var path = PathFor(workflow.Id);
        var temp = path + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, workflow, _json, ct);
        }

        File.Move(temp, path, overwrite: true);
    }

    private string PathFor(string id) => Path.Combine(_directory, id + ".json");

    // Ids are generated by us; reject anything else so ids can't escape the directory.
    private static bool IsValidId(string id) =>
        id.Length is > 3 and <= 64 && id.StartsWith("wf_", StringComparison.Ordinal) && id[3..].All(char.IsAsciiLetterOrDigit);
}
