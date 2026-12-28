using System.IO.Compression;
using System.Text.Json;
using NodeGraph.Runtime.Plugins;
using NodeGraph.Runtime.Storage;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime;

/// <summary>A node type a workflow file needs that isn't installed here, and the nodes that use it.</summary>
public sealed record MissingNodeType(string Type, int TypeVersion, string? Plugin, string? PluginVersion, IReadOnlyList<string> Nodes);

/// <summary>A credential one of the file's nodes wants picked.</summary>
/// <param name="Label">The name it had where the file was exported, if it had one picked there.</param>
/// <param name="Suggested">A credential here of the same type and name, when there is exactly one.</param>
public sealed record ImportCredential(string Node, string NodeName, string Slot, string Type, string? Label, bool Required, string? Suggested);

/// <summary>What importing a file would do, found without saving anything.</summary>
public sealed record ImportCheck(
    string Name,
    int NodeCount,
    bool CanImport,
    string? Error,
    IReadOnlyList<MissingNodeType> Missing,
    IReadOnlyList<ImportCredential> Credentials,
    IReadOnlyList<ValidationIssue> Issues);

/// <summary>Who hands a workflow over; a plain import says nothing.</summary>
public sealed record ImportOriginRequest(WorkflowOriginKind Kind = WorkflowOriginKind.Import, string? By = null, string? Note = null);

public sealed record ImportRequest
{
    public WorkflowFile? File { get; init; }

    /// <summary>The credentials picked for it: node id, then slot, then one of this server's credential ids.</summary>
    public Dictionary<string, Dictionary<string, string>>? Credentials { get; init; }

    /// <summary>A name to use in place of the file's.</summary>
    public string? Name { get; init; }

    public ImportOriginRequest? Origin { get; init; }
}

/// <summary>One file found in a zip of workflow files: the file, or why it couldn't be read.</summary>
public sealed record UnpackedWorkflowFile(string FileName, WorkflowFile? File, string? Error);

/// <summary>The file can't be imported: it isn't a workflow file, needs node types that aren't installed, or names a credential that doesn't fit.</summary>
public sealed class WorkflowImportException(string message, IReadOnlyList<MissingNodeType>? missing = null) : Exception(message)
{
    public IReadOnlyList<MissingNodeType> Missing { get; } = missing ?? [];
}

/// <summary>
/// Workflows out of this NodeGraph as files and into it from files. A file carries the graph and what it needs; no
/// credential id or secret leaves, and none in a file is trusted. An imported workflow is always new, never active, and
/// says where it came from (<see cref="WorkflowDefinition.Origin"/>).
/// </summary>
public sealed class WorkflowTransfer(
    IWorkflowStore workflows,
    NodeTypeRegistry registry,
    WorkflowValidator validator,
    EncryptedCredentialStore credentials,
    FileCredentialProvider fileCredentials,
    PluginManager plugins,
    TimeProvider time,
    JsonSerializerOptions json)
{
    /// <summary>The most nodes a file may hold.</summary>
    public const int MaxNodes = 2000;

    /// <summary>The most files read from one zip, and the most bytes of each once unpacked.</summary>
    public const int MaxZipEntries = 200;

    public const int MaxZipEntryBytes = 5 * 1024 * 1024;

    private const string PluginSourcePrefix = "plugin ";

    /// <summary>The saved workflow as a file; null when there is no such workflow.</summary>
    public async Task<WorkflowFile?> ExportAsync(string id, CancellationToken ct = default)
    {
        if (await workflows.GetAsync(id, ct) is not { } workflow)
        {
            return null;
        }

        var stored = (await credentials.ListAsync(ct)).ToDictionary(c => c.Id, StringComparer.Ordinal);
        var filed = fileCredentials.List().ToDictionary(c => c.Id, c => c.Type, StringComparer.Ordinal);
        var versions = plugins.Statuses.ToDictionary(s => s.Name, s => s.LoadedVersion ?? s.Version, StringComparer.Ordinal);

        var picked = new List<WorkflowFileCredential>();
        foreach (var node in workflow.Nodes)
        {
            var slots = registry.Find(node.Type, node.TypeVersion)?.Credentials ?? [];
            foreach (var (slot, credentialId) in node.Credentials.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(credentialId))
                {
                    continue;
                }

                var known = stored.GetValueOrDefault(credentialId);
                var type = slots.FirstOrDefault(s => s.Slot == slot)?.CredentialType ?? known?.Type ?? filed.GetValueOrDefault(credentialId) ?? "";
                // A credential from credentials.json has no name but its id, which the owner chose: it is the label.
                picked.Add(new WorkflowFileCredential(node.Id, slot, type, known?.Name ?? (filed.ContainsKey(credentialId) ? credentialId : null)));
            }
        }

        var requires = workflow.Nodes
            .Select(n => (n.Type, n.TypeVersion))
            .Distinct()
            .OrderBy(n => n.Type, StringComparer.Ordinal).ThenBy(n => n.TypeVersion)
            .Select(n =>
            {
                var plugin = PluginOf(registry.SourceOf(n.Type, n.TypeVersion));
                return new WorkflowFileNodeType(n.Type, n.TypeVersion, plugin, plugin is null ? null : versions.GetValueOrDefault(plugin));
            })
            .ToList();

        return new WorkflowFile
        {
            Format = WorkflowFile.FormatName,
            FormatVersion = WorkflowFile.CurrentVersion,
            ExportedAt = time.GetUtcNow(),
            Workflow = new WorkflowFileBody
            {
                Name = workflow.Name,
                // The error workflow is another workflow's id on this server: it means nothing anywhere else.
                Settings = workflow.Settings with { ErrorWorkflowId = null },
                Nodes = workflow.Nodes.Select(n => n with { Credentials = [] }).ToList(),
                Connections = workflow.Connections,
            },
            Requires = requires,
            Credentials = picked,
        };
    }

    /// <summary>A file name for the workflow's export: its name, made safe.</summary>
    public static string FileNameFor(string workflowName)
    {
        var safe = new string(workflowName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).Trim('-', '.');
        while (safe.Contains("--", StringComparison.Ordinal))
        {
            safe = safe.Replace("--", "-", StringComparison.Ordinal);
        }

        if (safe.Length > 80)
        {
            safe = safe[..80].TrimEnd('-', '.');
        }

        return (safe.Length == 0 ? "workflow" : safe) + ".workflow.json";
    }

    /// <summary>Several workflows as a zip of their files. Ids that don't exist are left out.</summary>
    public async Task<byte[]> ExportZipAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids.Distinct(StringComparer.Ordinal))
            {
                if (await ExportAsync(id, ct) is not { Workflow: { } body } file)
                {
                    continue;
                }

                var name = FileNameFor(body.Name);
                for (var n = 2; !used.Add(name); n++)
                {
                    name = FileNameFor($"{body.Name} {n}");
                }

                await using var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                await JsonSerializer.SerializeAsync(entry, file, json, ct);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>Reads the workflow files in a zip (as <see cref="ExportZipAsync"/> makes). Nothing is saved.</summary>
    /// <exception cref="WorkflowImportException">It isn't a zip, or it holds too many files.</exception>
    public async Task<IReadOnlyList<UnpackedWorkflowFile>> UnpackAsync(Stream zipped, CancellationToken ct = default)
    {
        // ZipArchive needs to seek; the request's stream can't.
        using var buffer = new MemoryStream();
        await zipped.CopyToAsync(buffer, ct);
        buffer.Position = 0;

        ZipArchive zip;
        try
        {
            zip = new ZipArchive(buffer, ZipArchiveMode.Read);
        }
        catch (InvalidDataException)
        {
            throw new WorkflowImportException("That isn't a zip file.");
        }

        using (zip)
        {
            var entries = zip.Entries.Where(e => e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).ToList();
            if (entries.Count > MaxZipEntries)
            {
                throw new WorkflowImportException($"The zip holds {entries.Count} files; at most {MaxZipEntries} are read at once.");
            }

            var found = new List<UnpackedWorkflowFile>();
            foreach (var entry in entries)
            {
                // The length in the zip's own table can lie, so the read itself is capped.
                var bytes = new byte[MaxZipEntryBytes + 1];
                var read = 0;
                await using (var stream = entry.Open())
                {
                    int got;
                    while (read < bytes.Length && (got = await stream.ReadAsync(bytes.AsMemory(read), ct)) > 0)
                    {
                        read += got;
                    }
                }

                if (read > MaxZipEntryBytes)
                {
                    found.Add(new(entry.Name, null, "The file is too big to be a workflow."));
                    continue;
                }

                try
                {
                    var file = JsonSerializer.Deserialize<WorkflowFile>(bytes.AsSpan(0, read), json);
                    found.Add(file is null ? new(entry.Name, null, "The file is empty.") : new(entry.Name, file, null));
                }
                catch (JsonException)
                {
                    found.Add(new(entry.Name, null, "The file isn't readable JSON."));
                }
            }

            return found;
        }
    }

    /// <summary>What importing the file would do: what is missing, which credentials to pick, its problems. Saves nothing.</summary>
    public async Task<ImportCheck> CheckAsync(WorkflowFile? file, CancellationToken ct = default)
    {
        if (Refusal(file) is { } refusal)
        {
            return new ImportCheck(file?.Workflow?.Name ?? "", file?.Workflow?.Nodes.Count ?? 0, false, refusal, [], [], []);
        }

        var body = file!.Workflow!;
        var missing = Missing(file);
        var wanted = await WantedCredentialsAsync(file, ct);
        var issues = validator.Validate(ToDefinition(body, body.Name, origin: null, picked: null));
        return new ImportCheck(
            body.Name,
            body.Nodes.Count,
            missing.Count == 0,
            missing.Count == 0 ? null : MissingMessage(missing),
            missing,
            wanted,
            // Each missing node type is said once, above; credentials are picked on the way in.
            issues.Where(i => i.Code is not "unknown-node-type").ToList());
    }

    /// <summary>
    /// Saves the file as a new workflow: never over an existing one, never active, with only the credentials picked in
    /// the request, and marked with where it came from.
    /// </summary>
    /// <exception cref="WorkflowImportException">It isn't a workflow file, a node type isn't installed, or a picked credential doesn't fit.</exception>
    public async Task<SaveWorkflowResult> ImportAsync(ImportRequest request, CancellationToken ct = default)
    {
        var file = request.File;
        if (Refusal(file) is { } refusal)
        {
            throw new WorkflowImportException(refusal);
        }

        var missing = Missing(file!);
        if (missing.Count > 0)
        {
            throw new WorkflowImportException(MissingMessage(missing), missing);
        }

        var body = file!.Workflow!;
        var picked = await PickedAsync(body, request.Credentials, ct);
        var name = await FreeNameAsync(string.IsNullOrWhiteSpace(request.Name) ? body.Name : request.Name.Trim(), ct);
        var origin = new WorkflowOrigin
        {
            Kind = request.Origin?.Kind ?? WorkflowOriginKind.Import,
            By = Cut(request.Origin?.By, 80),
            Note = Cut(request.Origin?.Note, 500),
            At = time.GetUtcNow(),
        };

        var saved = await workflows.CreateAsync(ToDefinition(body, name, origin, picked), ct);
        return new SaveWorkflowResult(saved, validator.Validate(saved));
    }

    private static string? Refusal(WorkflowFile? file)
    {
        if (file is null || file.Format is not (WorkflowFile.FormatName or WorkflowFile.LegacyFormatName) || file.Workflow is null)
        {
            return "That isn't a NodeGraph workflow file.";
        }

        if (file.FormatVersion > WorkflowFile.CurrentVersion)
        {
            return $"The file was made by a newer NodeGraph (file format {file.FormatVersion}; this one reads up to {WorkflowFile.CurrentVersion}).";
        }

        if (file.FormatVersion < 1)
        {
            return "That isn't a NodeGraph workflow file.";
        }

        return file.Workflow.Nodes.Count > MaxNodes
            ? $"The file holds {file.Workflow.Nodes.Count} nodes; at most {MaxNodes} are imported."
            : null;
    }

    private List<MissingNodeType> Missing(WorkflowFile file) =>
        file.Workflow!.Nodes
            .Where(n => registry.Find(n.Type, n.TypeVersion) is null)
            .GroupBy(n => (n.Type, n.TypeVersion))
            .OrderBy(g => g.Key.Type, StringComparer.Ordinal).ThenBy(g => g.Key.TypeVersion)
            .Select(g =>
            {
                var from = file.Requires.FirstOrDefault(r => r.Type == g.Key.Type && r.TypeVersion == g.Key.TypeVersion);
                return new MissingNodeType(g.Key.Type, g.Key.TypeVersion, from?.Plugin, from?.PluginVersion, g.Select(n => n.Name).ToList());
            })
            .ToList();

    private static string MissingMessage(IReadOnlyList<MissingNodeType> missing)
    {
        var names = missing.Select(m => m.Plugin is null
            ? $"{m.Type} v{m.TypeVersion}"
            : $"{m.Type} v{m.TypeVersion} (plugin {m.Plugin}{(m.PluginVersion is null ? "" : " " + m.PluginVersion)})");
        return $"Install what the workflow needs first: {string.Join(", ", names)}.";
    }

    private async Task<IReadOnlyList<ImportCredential>> WantedCredentialsAsync(WorkflowFile file, CancellationToken ct)
    {
        var here = await CredentialsHereAsync(ct);
        var wanted = new List<ImportCredential>();
        foreach (var node in file.Workflow!.Nodes)
        {
            foreach (var slot in registry.Find(node.Type, node.TypeVersion)?.Credentials ?? [])
            {
                var had = file.Credentials.FirstOrDefault(c => c.Node == node.Id && c.Slot == slot.Slot);
                if (had is null && !slot.Required)
                {
                    continue;
                }

                var same = had?.Label is null
                    ? []
                    : here.Where(c => c.Name == had.Label && (c.Type is null || c.Type == slot.CredentialType)).ToList();
                wanted.Add(new ImportCredential(node.Id, node.Name, slot.Slot, slot.CredentialType, had?.Label, slot.Required,
                    same.Count == 1 ? same[0].Id : null));
            }
        }

        return wanted;
    }

    // The request's picks, checked: a node and slot the file has, and a credential here of the slot's type.
    private async Task<Dictionary<string, Dictionary<string, string>>> PickedAsync(
        WorkflowFileBody body, Dictionary<string, Dictionary<string, string>>? request, CancellationToken ct)
    {
        var picked = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (request is null || request.Count == 0)
        {
            return picked;
        }

        var here = (await CredentialsHereAsync(ct)).ToDictionary(c => c.Id, StringComparer.Ordinal);
        foreach (var (nodeId, slots) in request)
        {
            var node = body.Nodes.FirstOrDefault(n => n.Id == nodeId)
                ?? throw new WorkflowImportException($"The file has no node '{nodeId}' to pick a credential for.");
            var descriptor = registry.Find(node.Type, node.TypeVersion);
            foreach (var (slot, credentialId) in slots)
            {
                if (string.IsNullOrWhiteSpace(credentialId))
                {
                    continue;
                }

                var wants = descriptor?.Credentials.FirstOrDefault(c => c.Slot == slot)
                    ?? throw new WorkflowImportException($"'{node.Name}' has no credential '{slot}'.");
                if (!here.TryGetValue(credentialId, out var credential))
                {
                    throw new WorkflowImportException($"The credential picked for '{node.Name}' ({slot}) doesn't exist here.");
                }

                if (credential.Type is not null && credential.Type != wants.CredentialType)
                {
                    throw new WorkflowImportException(
                        $"'{node.Name}' ({slot}) needs a {wants.CredentialType} credential; '{credential.Name}' is a {credential.Type}.");
                }

                if (!picked.TryGetValue(nodeId, out var forNode))
                {
                    picked[nodeId] = forNode = new Dictionary<string, string>(StringComparer.Ordinal);
                }

                forNode[slot] = credentialId;
            }
        }

        return picked;
    }

    private async Task<List<(string Id, string Name, string? Type)>> CredentialsHereAsync(CancellationToken ct) =>
        (await credentials.ListAsync(ct)).Select(c => (c.Id, c.Name, (string?)c.Type))
            .Concat(fileCredentials.List().Select(f => (f.Id, f.Id, f.Type)))
            .ToList();

    // Whatever credential ids the file's nodes carry are dropped: only the request's checked picks go in.
    private static WorkflowDefinition ToDefinition(
        WorkflowFileBody body, string name, WorkflowOrigin? origin, Dictionary<string, Dictionary<string, string>>? picked) =>
        new()
        {
            Name = name,
            Active = false,
            Origin = origin,
            Settings = body.Settings with { ErrorWorkflowId = null },
            Nodes = body.Nodes
                .Select(n => n with { Credentials = picked?.GetValueOrDefault(n.Id) is { } p ? new Dictionary<string, string>(p) : [] })
                .ToList(),
            Connections = body.Connections,
        };

    private async Task<string> FreeNameAsync(string name, CancellationToken ct)
    {
        var taken = (await workflows.ListAsync(ct)).Select(w => w.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(name))
        {
            return name;
        }

        var candidate = $"{name} (imported)";
        for (var n = 2; taken.Contains(candidate); n++)
        {
            candidate = $"{name} (imported {n})";
        }

        return candidate;
    }

    // "plugin ssh.cs" (a single file) or "plugin name/" (a folder): the plugin's name; null for a built-in node.
    private static string? PluginOf(string? source)
    {
        if (source is null || !source.StartsWith(PluginSourcePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var name = source[PluginSourcePrefix.Length..].TrimEnd('/');
        return name.EndsWith(".cs", StringComparison.Ordinal) ? name[..^3] : name;
    }

    private static string? Cut(string? text, int most)
    {
        var trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length <= most ? trimmed : trimmed[..most];
    }
}
