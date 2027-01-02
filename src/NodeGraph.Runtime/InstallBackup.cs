using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NodeGraph.Runtime;

/// <summary>How many of each thing an install or a backup holds.</summary>
public sealed record BackupContents(int Workflows, int Credentials, int Runs, int Plugins);

/// <summary>The backup.json at the top of a backup: what made it, when, and what it holds.</summary>
public sealed record BackupManifest
{
    public const string FormatName = "nodegraph.backup";

    public const int CurrentVersion = 1;

    public string? Format { get; init; }

    public int FormatVersion { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The NodeGraph that made it.</summary>
    public string? Version { get; init; }

    /// <summary>
    /// How the keys in data/keys are protected: "none" (plain, usable anywhere) or "dpapi" (Windows: only the user who
    /// made the backup, on that computer, can use them).
    /// </summary>
    public string KeysProtection { get; init; } = "none";

    /// <summary>Whether run history is in it; a restore leaves the history that is here when it isn't.</summary>
    public bool Runs { get; init; }

    /// <summary>Whether the files folder (NodeGraph:FilesPath) is in it.</summary>
    public bool Files { get; init; }

    public BackupContents Contents { get; init; } = new(0, 0, 0, 0);
}

public sealed record BackupOptions(bool Runs = true, bool Files = false);

/// <summary>A backup that was uploaded and unpacked, waiting to replace what is here when NodeGraph next starts.</summary>
/// <param name="Backup">What the backup says of itself; its counts are of what was actually unpacked.</param>
/// <param name="Current">What is here now, and would be replaced.</param>
/// <param name="Applying">The restore was confirmed: the next start applies it.</param>
public sealed record StagedRestore(BackupManifest Backup, BackupContents Current, IReadOnlyList<string> Warnings, bool Applying);

/// <summary>The file isn't a backup this NodeGraph can restore, or there is nothing to do what was asked with.</summary>
public sealed class BackupException(string message) : Exception(message);

/// <summary>
/// A backup of the whole install as one zip, and its restore. Unlike a workflow file, a backup carries everything that
/// brings the same install back: workflows with their ids, credentials together with the keys that decrypt them, run
/// history, plugin approvals and plugin sources. What can be rebuilt or downloaded again (plugin builds, tools, NuGet
/// packages) is left out. <b>The zip holds secrets</b>: the keys and the credentials they open travel together.
/// </summary>
/// <remarks>
/// A restore replaces, never merges, and happens in two steps. The upload is checked and unpacked beside the live data
/// (<c>data/restore-pending</c>); nothing live is touched. Once confirmed, NodeGraph restarts and
/// <see cref="ApplyPending"/> swaps the unpacked data in before anything has been opened: keys, plugins, run history
/// and triggers are all read fresh. What was there before is kept in <c>data/replaced-by-restore-…</c>.
/// </remarks>
public sealed class InstallBackup(string dataPath, string pluginsPath, string? filesPath, TimeProvider time)
{
    /// <summary>The most bytes read of an uploaded backup, and the most it may unpack to.</summary>
    public const long MaxArchiveBytes = 4L * 1024 * 1024 * 1024;

    public const long MaxUnpackedBytes = 16L * 1024 * 1024 * 1024;

    public const int MaxEntries = 500_000;

    private const string ManifestName = "backup.json";
    private const string PendingFolder = "restore-pending";
    private const string ApplyMarker = "apply.json";
    private const string StagedList = "staged.json";
    private const string ReplacedPrefix = "replaced-by-restore-";

    // The folders and files of the data folder that make up an install. Everything else there can be rebuilt.
    private static readonly string[] DataFolders = ["workflows", "credentials", "keys"];
    private static readonly string[] DataFiles = ["credentials.json", "plugin-approvals.json"];
    private const string RunsFolder = "runs";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly SemaphoreSlim _gate = new(1, 1);

    private string Pending => Path.Combine(dataPath, PendingFolder);

    /// <summary>A file name for a backup made now.</summary>
    public string FileName() => $"nodegraph-backup-{time.GetLocalNow():yyyyMMdd-HHmm}.zip";

    /// <summary>
    /// Writes the backup as a zip. NodeGraph keeps running: every file is whole (they are saved by replacing), but a
    /// run or a save that happens meanwhile may or may not be in it.
    /// </summary>
    public void Write(Stream output, BackupOptions options)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var folder in DataFolders)
        {
            AddFolder(zip, Path.Combine(dataPath, folder), $"data/{folder}");
        }

        foreach (var file in DataFiles)
        {
            AddFile(zip, Path.Combine(dataPath, file), $"data/{file}");
        }

        if (options.Runs)
        {
            AddFolder(zip, Path.Combine(dataPath, RunsFolder), $"data/{RunsFolder}");
        }

        foreach (var entry in PluginEntries(pluginsPath))
        {
            var name = $"plugins/{Path.GetFileName(entry)}";
            if (Directory.Exists(entry))
            {
                AddFolder(zip, entry, name);
            }
            else
            {
                AddFile(zip, entry, name);
            }
        }

        var files = options.Files && filesPath is not null && Directory.Exists(filesPath);
        if (files)
        {
            AddFolder(zip, filesPath!, "files");
        }

        var counted = Count(dataPath, pluginsPath);
        var manifest = new BackupManifest
        {
            Format = BackupManifest.FormatName,
            FormatVersion = BackupManifest.CurrentVersion,
            CreatedAt = time.GetUtcNow(),
            Version = typeof(InstallBackup).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0],
            KeysProtection = OperatingSystem.IsWindows() ? "dpapi" : "none",
            Runs = options.Runs,
            Files = files,
            Contents = options.Runs ? counted : counted with { Runs = 0 },
        };
        using var stream = zip.CreateEntry(ManifestName, CompressionLevel.Optimal).Open();
        JsonSerializer.Serialize(stream, manifest, Json);
    }

    /// <summary>
    /// Checks an uploaded backup and unpacks it beside the live data, replacing an earlier upload. Nothing live changes.
    /// </summary>
    /// <exception cref="BackupException">It isn't a backup, is from a newer NodeGraph, or holds a path that leads outside it.</exception>
    public async Task<StagedRestore> StageAsync(Stream zipped, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (File.Exists(Path.Combine(Pending, ApplyMarker)))
            {
                throw new BackupException("A restore is already waiting for NodeGraph to restart. Restart it, or cancel that restore first.");
            }

            Directory.CreateDirectory(dataPath);
            var upload = Path.Combine(dataPath, PendingFolder + ".upload");
            var unpacking = Pending + ".tmp";
            try
            {
                // ZipArchive needs to seek; the request's stream can't. A backup can be large, so it goes to disk.
                await using var file = new FileStream(upload, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
                var buffer = new byte[81920];
                int got;
                while ((got = await zipped.ReadAsync(buffer, ct)) > 0)
                {
                    if (file.Length + got > MaxArchiveBytes)
                    {
                        throw new BackupException("The file is too big to be a NodeGraph backup.");
                    }

                    await file.WriteAsync(buffer.AsMemory(0, got), ct);
                }

                file.Position = 0;
                DeleteFolder(unpacking);
                await Task.Run(() => Unpack(file, unpacking, ct), ct);
                DeleteFolder(Pending);
                Directory.Move(unpacking, Pending);
            }
            finally
            {
                DeleteFolder(unpacking);
            }

            return Read()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The backup waiting to be restored, if one was uploaded.</summary>
    public StagedRestore? Staged()
    {
        _gate.Wait();
        try
        {
            return Read();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Throws the uploaded backup away, confirmed or not; false when there was none.</summary>
    public bool Cancel()
    {
        _gate.Wait();
        try
        {
            if (!Directory.Exists(Pending))
            {
                return false;
            }

            DeleteFolder(Pending);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Confirms the uploaded backup: the next start of NodeGraph replaces what is here with it.
    /// </summary>
    /// <param name="inactive">Restore every workflow switched off (for a copy that runs beside the original).</param>
    /// <exception cref="BackupException">No backup was uploaded.</exception>
    public StagedRestore Confirm(bool inactive)
    {
        _gate.Wait();
        try
        {
            if (Read() is null)
            {
                throw new BackupException("Upload a backup first.");
            }

            File.WriteAllText(Path.Combine(Pending, ApplyMarker), JsonSerializer.Serialize(new ApplyOptions(inactive, null), Json));
            return Read()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Replaces the install's data with a confirmed restore. Call when NodeGraph starts, before its stores, keys and
    /// plugins are opened. An upload that was never confirmed is thrown away. Safe to run again after a crash midway.
    /// </summary>
    /// <returns>What happened, to log once a logger exists.</returns>
    public static IReadOnlyList<(LogLevel Level, string Message)> ApplyPending(string dataPath, string pluginsPath, string? filesPath, TimeProvider time)
    {
        var log = new List<(LogLevel, string)>();
        var pending = Path.Combine(dataPath, PendingFolder);
        if (!Directory.Exists(dataPath))
        {
            return log;
        }

        DeleteFolder(pending + ".tmp");
        File.Delete(pending + ".upload");
        if (!Directory.Exists(pending))
        {
            return log;
        }

        var marker = Path.Combine(pending, ApplyMarker);
        BackupManifest? manifest;
        ApplyOptions? options;
        StagedFiles? staged;
        try
        {
            manifest = ReadJson<BackupManifest>(Path.Combine(pending, ManifestName));
            options = ReadJson<ApplyOptions>(marker);
            staged = ReadJson<StagedFiles>(Path.Combine(pending, StagedList));
        }
        catch (JsonException)
        {
            manifest = null;
            options = null;
            staged = null;
        }

        if (manifest is null || options is null || staged is null)
        {
            DeleteFolder(pending);
            log.Add((LogLevel.Information, "A backup that was uploaded but not confirmed for restore was discarded."));
            return log;
        }

        // The folder for what is replaced is chosen once, so a second attempt after a crash carries on with the same one.
        if (options.Replaced is null)
        {
            foreach (var old in Directory.EnumerateDirectories(dataPath, ReplacedPrefix + "*"))
            {
                DeleteFolder(old);
            }

            options = options with { Replaced = ReplacedPrefix + time.GetLocalNow().ToString("yyyyMMdd-HHmmss") };
            File.WriteAllText(marker, JsonSerializer.Serialize(options, Json));
        }

        var replaced = Path.Combine(dataPath, options.Replaced);
        foreach (var folder in manifest.Runs ? [.. DataFolders, RunsFolder] : DataFolders)
        {
            // A staged folder that is gone was already moved in by an earlier attempt.
            var from = Path.Combine(pending, "data", folder);
            if (Directory.Exists(from))
            {
                var live = Path.Combine(dataPath, folder);
                if (Directory.Exists(live))
                {
                    Move(live, Path.Combine(replaced, "data", folder));
                }

                Move(from, live);
            }
        }

        foreach (var file in DataFiles)
        {
            var from = Path.Combine(pending, "data", file);
            var live = Path.Combine(dataPath, file);
            var inBackup = staged.DataFiles.Contains(file, StringComparer.Ordinal);
            if (inBackup ? File.Exists(from) : File.Exists(live))
            {
                if (File.Exists(live))
                {
                    Move(live, Path.Combine(replaced, "data", file));
                }

                if (inBackup)
                {
                    Move(from, live);
                }
            }
        }

        // The plugins and files folders may be mounted volumes: their contents are replaced, not the folders.
        ReplaceContents(pending, "plugins", pluginsPath, replaced, PluginEntries);
        if (manifest.Files)
        {
            if (filesPath is null)
            {
                log.Add((LogLevel.Warning, "The backup's files weren't restored: no files folder is set (NodeGraph:FilesPath)."));
            }
            else
            {
                ReplaceContents(pending, "files", filesPath, replaced, Directory.EnumerateFileSystemEntries);
            }
        }

        if (options.Inactive)
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(dataPath, "workflows"), "*.json"))
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject workflow && workflow["active"]?.GetValue<bool>() == true)
                {
                    workflow["active"] = false;
                    File.WriteAllText(file, workflow.ToJsonString(Json));
                }
            }
        }

        DeleteFolder(pending);
        log.Add((LogLevel.Warning,
            $"Restored the backup made {manifest.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}{(options.Inactive ? ", with every workflow inactive" : "")}. What was here before is in {replaced}."));
        return log;
    }

    // Moves what is in the live folder aside, then what was staged in. The marker separates the two halves, so
    // trying again never takes what was just restored for something to move aside.
    private static void ReplaceContents(string pending, string name, string live, string replaced, Func<string, IEnumerable<string>> entries)
    {
        var from = Path.Combine(pending, name);
        if (!Directory.Exists(from))
        {
            return;
        }

        Directory.CreateDirectory(live);
        var cleared = Path.Combine(pending, name + ".cleared");
        if (!File.Exists(cleared))
        {
            foreach (var entry in entries(live).ToList())
            {
                Move(entry, Path.Combine(replaced, name, Path.GetFileName(entry)));
            }

            File.WriteAllText(cleared, "");
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(from).ToList())
        {
            Move(entry, Path.Combine(live, Path.GetFileName(entry)));
        }

        Directory.Delete(from, recursive: true);
    }

    private StagedRestore? Read()
    {
        BackupManifest? manifest;
        try
        {
            manifest = ReadJson<BackupManifest>(Path.Combine(Pending, ManifestName));
        }
        catch (JsonException)
        {
            manifest = null;
        }

        if (manifest is null)
        {
            return null;
        }

        var warnings = new List<string>();
        if (manifest.KeysProtection == "dpapi")
        {
            warnings.Add("The backup was made on Windows, where the keys are protected for the Windows user who made it. "
                + "Its credentials can only be decrypted by that user on that computer; anywhere else, their secrets have to be entered again.");
        }

        var held = Count(Path.Combine(Pending, "data"), Path.Combine(Pending, "plugins"));
        if (held.Credentials > 0 && !Directory.EnumerateFiles(Path.Combine(Pending, "data", "keys")).Any())
        {
            warnings.Add("The backup holds credentials but no keys: their secrets can't be decrypted and have to be entered again.");
        }

        if (!manifest.Runs)
        {
            warnings.Add("The backup was made without run history: the run history that is here stays.");
        }

        if (manifest.Files && filesPath is null)
        {
            warnings.Add("The backup holds a files folder, but this NodeGraph has none set (NodeGraph:FilesPath): those files won't be restored.");
        }

        return new StagedRestore(manifest with { Contents = held }, Count(dataPath, pluginsPath), warnings,
            File.Exists(Path.Combine(Pending, ApplyMarker)));
    }

    private static void Unpack(Stream file, string target, CancellationToken ct)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException)
        {
            throw new BackupException("That isn't a zip file.");
        }

        using (zip)
        {
            BackupManifest? manifest = null;
            if (zip.GetEntry(ManifestName) is { } described)
            {
                try
                {
                    using var stream = described.Open();
                    manifest = JsonSerializer.Deserialize<BackupManifest>(stream, Json);
                }
                catch (Exception e) when (e is JsonException or InvalidDataException)
                {
                }
            }

            if (manifest is not { Format: BackupManifest.FormatName, FormatVersion: >= 1 })
            {
                throw new BackupException("That isn't a NodeGraph backup. (A zip of workflow files is imported with Import.)");
            }

            if (manifest.FormatVersion > BackupManifest.CurrentVersion)
            {
                throw new BackupException(
                    $"The backup was made by a newer NodeGraph (backup format {manifest.FormatVersion}; this one reads up to {BackupManifest.CurrentVersion}).");
            }

            if (zip.Entries.Count > MaxEntries)
            {
                throw new BackupException($"The backup holds {zip.Entries.Count} files; at most {MaxEntries} are restored.");
            }

            // Every folder a restore replaces is there even when the backup has nothing in it: the restore then
            // empties it, and can tell a folder still to move in from one already moved.
            var root = Path.GetFullPath(target);
            foreach (var folder in manifest.Runs ? [.. DataFolders, RunsFolder] : DataFolders)
            {
                Directory.CreateDirectory(Path.Combine(root, "data", folder));
            }

            Directory.CreateDirectory(Path.Combine(root, "plugins"));
            if (manifest.Files)
            {
                Directory.CreateDirectory(Path.Combine(root, "files"));
            }

            long unpacked = 0;
            var buffer = new byte[81920];
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/') || name == ManifestName)
                {
                    continue;
                }

                var parts = name.Split('/');
                if (name.StartsWith('/') || Path.IsPathRooted(name) || parts.Any(p => p is "" or "." or ".."))
                {
                    throw new BackupException($"The backup holds a file with a path that leads outside it ('{entry.FullName}'). Nothing was restored.");
                }

                if (!Restorable(parts, manifest))
                {
                    continue;
                }

                var path = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new BackupException($"The backup holds a file with a path that leads outside it ('{entry.FullName}'). Nothing was restored.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var from = entry.Open();
                using var to = File.Create(path);
                int got;
                // The length in the zip's own table can lie, so what is actually unpacked is counted.
                while ((got = from.Read(buffer)) > 0)
                {
                    unpacked += got;
                    if (unpacked > MaxUnpackedBytes)
                    {
                        throw new BackupException("The backup unpacks to more than a NodeGraph backup can hold.");
                    }

                    to.Write(buffer, 0, got);
                }
            }

            var files = new StagedFiles(DataFiles.Where(f => File.Exists(Path.Combine(root, "data", f))).ToList());
            File.WriteAllText(Path.Combine(root, StagedList), JsonSerializer.Serialize(files, Json));
            File.WriteAllText(Path.Combine(root, ManifestName), JsonSerializer.Serialize(manifest, Json));
        }
    }

    // Only what a backup is made of is unpacked; anything else in the zip is ignored.
    private static bool Restorable(string[] parts, BackupManifest manifest) => parts[0] switch
    {
        "data" when parts.Length == 2 => DataFiles.Contains(parts[1], StringComparer.Ordinal),
        "data" => DataFolders.Contains(parts[1], StringComparer.Ordinal) || (manifest.Runs && parts[1] == RunsFolder),
        "plugins" => parts.Length > 1 && !parts[1].StartsWith('.'),
        "files" => manifest.Files && parts.Length > 1,
        _ => false,
    };

    // What is in a plugins folder, but for what starts with a dot at the top (.git, .vs, .idea): a backup leaves those
    // out and a restore leaves them where they are.
    private static IEnumerable<string> PluginEntries(string folder) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFileSystemEntries(folder).Where(e => !Path.GetFileName(e).StartsWith('.')).Order(StringComparer.Ordinal)
            : [];

    private static BackupContents Count(string data, string plugins)
    {
        static int Files(string folder, string pattern, SearchOption depth = SearchOption.TopDirectoryOnly) =>
            Directory.Exists(folder) ? Directory.EnumerateFiles(folder, pattern, depth).Count() : 0;

        return new BackupContents(
            Files(Path.Combine(data, "workflows"), "wf_*.json"),
            Files(Path.Combine(data, "credentials"), "cred_*.json"),
            Files(Path.Combine(data, RunsFolder), "run_*.json", SearchOption.AllDirectories),
            PluginEntries(plugins).Count(e => Directory.Exists(e) || e.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)));
    }

    private static void AddFolder(ZipArchive zip, string folder, string name)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            AddFile(zip, file, name + "/" + Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/'));
        }
    }

    private static void AddFile(ZipArchive zip, string file, string name)
    {
        // A save in progress writes name.tmp and renames it.
        if (file.EndsWith(".tmp", StringComparison.Ordinal))
        {
            return;
        }

        FileStream from;
        try
        {
            // Shared, so a save or a delete meanwhile isn't refused (Windows).
            from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return; // deleted since it was listed
        }

        using (from)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = File.GetLastWriteTime(file);
            using var to = entry.Open();
            from.CopyTo(to);
        }
    }

    private static T? ReadJson<T>(string path) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;

    // A file or a folder, also to another volume (the plugins folder is its own volume in Docker).
    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (File.Exists(from))
        {
            File.Move(from, to, overwrite: true);
            return;
        }

        try
        {
            if (!Directory.Exists(to))
            {
                Directory.Move(from, to);
                return;
            }
        }
        catch (IOException)
        {
            // Another volume: copied below.
        }

        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }

        Directory.CreateDirectory(to);
        Directory.Delete(from, recursive: true);
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed record ApplyOptions(bool Inactive, string? Replaced);

    private sealed record StagedFiles(List<string> DataFiles);
}
