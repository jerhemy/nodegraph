using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Nodecraft.Abstractions;
using Nodecraft.Workflows;

namespace Nodecraft.Runtime.Plugins;

/// <summary>A package a single-file plugin asks for, and whether it's approved.</summary>
public sealed record PackageStatus(string Id, string Version, bool Approved);

/// <summary>Everything the Plugins page shows about one plugin.</summary>
public sealed record PluginStatus
{
    public required string Name { get; init; }

    /// <summary>"file" (a single .cs file the server builds) or "folder" (build output you put there).</summary>
    public required string Kind { get; init; }

    public required string Path { get; init; }

    /// <summary>loaded, needsApproval, building, or failed.</summary>
    public required string State { get; init; }

    /// <summary>Kept for clients: plugins load without a restart, so this is always false.</summary>
    public bool RestartRequired { get; init; }

    public string? Message { get; init; }

    public string? Version { get; init; }

    /// <summary>The version serving nodes right now, when it differs from what's on disk.</summary>
    public string? LoadedVersion { get; init; }

    public DateTimeOffset? LoadedAt { get; init; }

    public string? Description { get; init; }

    /// <summary>The plugin's readable name (<c>#:property Title=…</c>), if it has one.</summary>
    public string? Title { get; init; }

    public string? SdkVersion { get; init; }

    public IReadOnlyList<string> NodeTypes { get; init; } = [];

    /// <summary>The ids of the run listeners it provides (switched on in Nodecraft's settings).</summary>
    public IReadOnlyList<string> Listeners { get; init; } = [];

    public IReadOnlyList<PackageStatus> Packages { get; init; } = [];

    /// <summary>The programs it downloads (its #:tool lines for this server's platform).</summary>
    public IReadOnlyList<ToolStatus> Tools { get; init; } = [];

    /// <summary>Tools it declares that have no download for this server's platform: the plugin has to do without them.</summary>
    public IReadOnlyList<string> UnavailableTools { get; init; } = [];

    public IReadOnlyList<ResolvedPackage> Resolved { get; init; } = [];

    public IReadOnlyList<PluginDiagnostic> Diagnostics { get; init; } = [];

    public string? LogTail { get; init; }

    public DateTimeOffset? BuiltAt { get; init; }

    public double? BuildMs { get; init; }

    /// <summary>Replaced versions still in memory (a run that started on them hasn't finished, or they're being freed).</summary>
    public IReadOnlyList<RetiringVersion> Retiring { get; init; } = [];
}

/// <summary>An old plugin version that has been unloaded but not yet freed by the garbage collector.</summary>
public sealed record RetiringVersion(string Name, string Kind, string? Version, DateTimeOffset Since);

/// <summary>
/// Finds, builds and loads plugins from the plugins folder, and keeps them current while the server runs: a new
/// or changed plugin is built (single <c>.cs</c> files) and loaded, replacing the previous version's node types; a
/// deleted plugin's node types are removed. If a new version fails to build or load, the previous one keeps running.
/// </summary>
/// <remarks>
/// Each version loads into its own unloadable load context. When a version is replaced or removed, its context is
/// unloaded and freed by the GC once nothing references it: runs already in progress keep the versions they started
/// with, so a version is freed when its last run finishes. Its build folder is deleted after that.
/// </remarks>
public sealed partial class PluginManager : IDisposable
{
    /// <summary>How long a replaced version may stay in memory before it's reported as stuck.</summary>
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Timer> _debounce = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Retired> _retired = [];
    private DateTimeOffset _lastCacheClear = DateTimeOffset.MinValue;
    private FileSystemWatcher? _watcher;
    private Timer? _collector;
    private ILogger? _logger;

    public PluginManager(string pluginsDirectory, FilePluginBuilder builder, PluginApprovals approvals, NodeTypeRegistry registry)
    {
        PluginsDirectory = Path.GetFullPath(pluginsDirectory);
        Builder = builder;
        Approvals = approvals;
        Registry = registry;
        _language = new Lazy<PluginLanguageService>(() => new PluginLanguageService(Builder.Options.Sdk, Libraries));
        Tools = new PluginToolStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(builder.Options.BuildDirectory))!, "plugin-tools"));
    }

    public string PluginsDirectory { get; }

    public FilePluginBuilder Builder { get; }

    public PluginApprovals Approvals { get; }

    public NodeTypeRegistry Registry { get; }

    /// <summary>Where plugins' #:tool downloads go: a folder per plugin, deleted with it.</summary>
    public PluginToolStore Tools { get; init; }

    /// <summary>The platform tools are downloaded for.</summary>
    public string Platform { get; init; } = PluginToolStore.CurrentPlatform;

    /// <summary>Folder plugins are loaded from copies here, so their originals stay replaceable.</summary>
    public string ShadowDirectory => Path.Combine(Builder.Options.BuildDirectory, "_folders");

    /// <summary>What happened during <see cref="LoadAll"/>, to log once a logger exists.</summary>
    public List<(LogLevel Level, string Message)> StartupLog { get; } = [];

    /// <summary>Loads every plugin, building single-file plugins as needed. Blocks; call once at startup.</summary>
    public void LoadAll()
    {
        if (!Directory.Exists(PluginsDirectory))
        {
            return;
        }

        if (WriteEditorFiles)
        {
            WriteEditorSupport();
        }

        foreach (var folder in Directory.EnumerateDirectories(PluginsDirectory).Order(StringComparer.OrdinalIgnoreCase))
        {
            ReloadFolder(Path.GetFileName(folder), StartupLog);
        }

        var files = Directory.EnumerateFiles(PluginsDirectory, "*.cs").Order(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var file in files)
        {
            ReloadFileAsync(Path.GetFileNameWithoutExtension(file), refreshLock: false, StartupLog).GetAwaiter().GetResult();
        }

        // Tools of plugins removed while the server was stopped, or while their tools were still running.
        Tools.RemoveOrphans(files.Select(Path.GetFileNameWithoutExtension).OfType<string>());
    }

    public IReadOnlyList<PluginStatus> Statuses =>
        _entries.Values.Select(Status).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Kind).ToList();

    public PluginStatus? Get(string name) =>
        _entries.TryGetValue(FileKey(name), out var file) ? Status(file)
        : _entries.TryGetValue(FolderKey(name), out var folder) ? Status(folder)
        : null;

    /// <summary>Approves the plugin's packages and tools, then builds and loads it in the background.</summary>
    public PluginStatus? Approve(string name)
    {
        if (!_entries.TryGetValue(FileKey(name), out var entry) || entry.Source is null)
        {
            return null;
        }

        Approvals.Approve(entry.Source.Packages, entry.Source.ToolsFor(Platform));
        entry.Pending = true;
        Enqueue(() => ReloadFileAsync(name, refreshLock: false, null));
        return Status(entry);
    }

    /// <summary>Rebuilds a single-file plugin from scratch (re-resolving packages), then loads it.</summary>
    public PluginStatus? Rebuild(string name)
    {
        if (!_entries.TryGetValue(FileKey(name), out var entry))
        {
            return null;
        }

        entry.Pending = true;
        Enqueue(() => ReloadFileAsync(name, refreshLock: true, null));
        return Status(entry);
    }

    /// <summary>Starts the background worker and watches the plugins folder for added, changed and removed plugins.</summary>
    public void StartWatching(ILogger logger)
    {
        _logger = logger;
        if (!JsonMetadataCaches.Supported)
        {
            logger.LogWarning("This runtime's System.Text.Json has no cache-reset handler: replaced plugin versions that serialized data may stay in memory until the server restarts.");
        }

        _ = Task.Run(RunWorkerAsync);
        Directory.CreateDirectory(PluginsDirectory);
        _watcher = new FileSystemWatcher(PluginsDirectory)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size,
            IncludeSubdirectories = true,
        };
        _watcher.Changed += (_, e) => OnPathChanged(e.FullPath);
        _watcher.Created += (_, e) => OnPathChanged(e.FullPath);
        _watcher.Deleted += (_, e) => OnPathChanged(e.FullPath);
        _watcher.Renamed += (_, e) =>
        {
            OnPathChanged(e.OldFullPath);
            OnPathChanged(e.FullPath);
        };
        _watcher.Error += (_, e) =>
        {
            // Errors during shutdown (the folder going away, the logger already disposed) aren't worth reporting,
            // and an exception here would end the process.
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            try
            {
                _logger?.LogWarning(e.GetException(), "Watching the plugins folder failed; rescanning.");
            }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
            {
            }
        };
        _watcher.EnableRaisingEvents = true;

        // While replaced versions are waiting to be freed, check on them every few seconds.
        _collector = new Timer(_ =>
        {
            if (RetiringCount > 0)
            {
                Enqueue(() =>
                {
                    CollectRetired();
                    return Task.CompletedTask;
                });
            }
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
    }

    /// <summary>Old versions unloaded but not yet freed.</summary>
    public int RetiringCount
    {
        get
        {
            lock (_retired)
            {
                return _retired.Count;
            }
        }
    }

    /// <summary>Old versions unloaded but not yet freed, across all plugins (including removed ones).</summary>
    public IReadOnlyList<RetiringVersion> Retiring
    {
        get
        {
            lock (_retired)
            {
                return _retired.Select(r => new RetiringVersion(r.Name, r.Kind, r.Version, r.Since)).ToList();
            }
        }
    }

    /// <summary>Re-reads the whole plugins folder: picks up anything the watcher may have missed.</summary>
    public void Rescan()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(PluginsDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(PluginsDirectory, "*.cs"))
            {
                names.Add(FileKey(Path.GetFileNameWithoutExtension(file)));
            }

            foreach (var folder in Directory.EnumerateDirectories(PluginsDirectory))
            {
                names.Add(FolderKey(Path.GetFileName(folder)));
            }
        }

        foreach (var key in names.Union(_entries.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var name = key[(key.IndexOf(':') + 1)..];
            if (key.StartsWith("file:", StringComparison.Ordinal))
            {
                Enqueue(() => ReloadFileAsync(name, refreshLock: false, null));
            }
            else
            {
                Enqueue(() =>
                {
                    ReloadFolder(name, null);
                    return Task.CompletedTask;
                });
            }
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _work.Writer.TryComplete();
        _watcher?.Dispose();
        _collector?.Dispose();
        foreach (var timer in _debounce.Values)
        {
            timer.Dispose();
        }

        if (_language.IsValueCreated)
        {
            _language.Value.Dispose();
        }
    }

    private void OnPathChanged(string path)
    {
        var relative = Path.GetRelativePath(PluginsDirectory, path);
        if (relative.StartsWith("..", StringComparison.Ordinal) || relative == ".")
        {
            return;
        }

        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Length == 1 && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            Debounce(FileKey(name), TimeSpan.FromMilliseconds(750), () => ReloadFileAsync(name, refreshLock: false, null));
        }
        else if (parts.Length > 1 || Directory.Exists(path) || _entries.ContainsKey(FolderKey(parts[0])))
        {
            // Copying a folder in takes many steps; wait for it to settle.
            var name = parts[0];
            Debounce(FolderKey(name), TimeSpan.FromSeconds(2), () =>
            {
                ReloadFolder(name, null);
                return Task.CompletedTask;
            });
        }
    }

    private void Debounce(string key, TimeSpan delay, Func<Task> work)
    {
        var timer = _debounce.AddOrUpdate(
            key,
            _ => new Timer(_ => Enqueue(work), null, Timeout.Infinite, Timeout.Infinite),
            (_, existing) =>
            {
                existing.Dispose();
                return new Timer(_ => Enqueue(work), null, Timeout.Infinite, Timeout.Infinite);
            });
        timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void Enqueue(Func<Task> work) => _work.Writer.TryWrite(work);

    // One change at a time, in order, so loads and swaps never race.
    private async Task RunWorkerAsync()
    {
        try
        {
            await foreach (var work in _work.Reader.ReadAllAsync(_stopping.Token).ConfigureAwait(false))
            {
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger?.LogError(e, "Updating plugins failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReloadFileAsync(string name, bool refreshLock, List<(LogLevel, string)>? startupLog)
    {
        var key = FileKey(name);
        var path = Path.Combine(PluginsDirectory, name + ".cs");
        var entry = _entries.GetOrAdd(key, _ => new Entry { Name = name, Kind = "file", SourcePath = path });
        try
        {
            if (!File.Exists(path))
            {
                Remove(entry, startupLog);
                return;
            }

            try
            {
                entry.Source = PluginSource.Read(path);
            }
            catch (IOException)
            {
                // Still being written; the next change event reloads it.
                return;
            }

            var source = entry.Source;
            var hash = Builder.SourceHash(source);
            entry.Build = Builder.LastBuild(name) is { } last && last.SourceHash == hash ? last : null;
            if (entry.LoadedHash == hash && !refreshLock)
            {
                return; // already serving this exact source
            }

            var tools = source.ToolsFor(Platform);
            if (source.Problems.Count > 0 || Approvals.Unapproved(source.Packages).Count > 0 || Approvals.Unapproved(tools).Count > 0)
            {
                Report(startupLog, LogLevel.Warning, $"Plugin {name}.cs isn't loaded: {Describe(Status(entry))}");
                return;
            }

            var build = refreshLock ? null : Builder.Cached(source);
            if (build is null)
            {
                entry.Building = true;
                Report(startupLog, LogLevel.Information, $"Building plugin {name}.cs…");
                build = await Builder.BuildAsync(source, refreshLock, _stopping.Token).ConfigureAwait(false);
            }

            entry.Build = build;
            if (!build.Succeeded)
            {
                Report(startupLog, LogLevel.Warning, $"Plugin {name}.cs failed to build" + (entry.LoadedHash is null ? "" : " (the previous version stays loaded)")
                    + ": " + string.Join("; ", build.Diagnostics.Where(d => d.Severity == "error").Take(3)));
                return;
            }

            IReadOnlyDictionary<string, string> toolPaths;
            try
            {
                entry.Building = true;
                toolPaths = await Tools.EnsureAsync(name, tools, activity =>
                {
                    if (entry.Activity is null)
                    {
                        Report(startupLog, LogLevel.Information, $"Plugin {name}.cs: {activity}");
                    }

                    entry.Activity = activity;
                }, _stopping.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (!_stopping.IsCancellationRequested)
            {
                // Any failure here (network, disk, a bad archive) shows on the plugin; Rebuild tries again.
                entry.LoadError = e is PluginToolException ? e.Message : $"Couldn't set up its tools: {e.Message}";
                entry.LoadErrorHash = hash;
                Report(startupLog, LogLevel.Warning, $"Plugin {name}.cs isn't loaded" + (entry.LoadedHash is null ? "" : " (the previous version stays loaded)") + $": {e.Message}");
                return;
            }
            finally
            {
                entry.Activity = null;
            }

            Activate(entry, build.OutputPath!, hash, startupLog, build.DurationMs, toolPaths);
            Builder.CleanOldBuilds(name);
            if (entry.LoadedHash == hash)
            {
                Tools.Clean(name, tools);
            }
        }
        finally
        {
            entry.Building = false;
            entry.Pending = false;
        }
    }

    private void ReloadFolder(string name, List<(LogLevel, string)>? startupLog)
    {
        var key = FolderKey(name);
        var folder = Path.Combine(PluginsDirectory, name);
        var entry = _entries.GetOrAdd(key, _ => new Entry { Name = name, Kind = "folder", SourcePath = folder });
        if (!Directory.Exists(folder))
        {
            Remove(entry, startupLog);
            return;
        }

        string hash, shadow;
        try
        {
            hash = FolderHash(folder);
            if (entry.LoadedHash == hash)
            {
                return;
            }

            // Load from a copy so the original files are never locked and can be replaced at any time.
            shadow = Path.Combine(ShadowDirectory, name, hash[..16]);
            if (!Directory.Exists(shadow))
            {
                var temp = shadow + ".tmp";
                if (Directory.Exists(temp))
                {
                    Directory.Delete(temp, recursive: true);
                }

                CopyDirectory(folder, temp);
                Directory.Move(temp, shadow);
            }
        }
        catch (IOException e)
        {
            // Files are still being copied in; the watcher reports the next change.
            entry.LoadError = $"Couldn't read the plugin folder yet: {e.Message}";
            return;
        }

        Activate(entry, shadow, hash, startupLog, null);
        CleanOldShadows(name, shadow);
    }

    private static string FolderHash(string folder)
    {
        var builder = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            var info = new FileInfo(file);
            builder.Append(Path.GetRelativePath(folder, file)).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private void CleanOldShadows(string name, string current)
    {
        var root = Path.Combine(ShadowDirectory, name);
        foreach (var folder in Directory.Exists(root) ? Directory.EnumerateDirectories(root) : [])
        {
            if (!string.Equals(folder, current, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Still loaded; removed after a restart.
                }
            }
        }
    }

    private void Activate(Entry entry, string folder, string hash, List<(LogLevel, string)>? startupLog, double? buildMs,
        IReadOnlyDictionary<string, string>? tools = null)
    {
        // Hold the new context from here on: if nothing references it, even briefly (node discovery below allocates),
        // the GC can finalize it, which starts unloading it and leaves the plugin unable to load its NuGet packages.
        var (assembly, info, context) = PluginLoader.LoadFolder(entry.Name, folder);
        if (assembly is not null)
        {
            PluginTools.Register(assembly, tools ?? new Dictionary<string, string>());
        }

        var label = entry.Kind == "file" ? $"{entry.Name}.cs" : entry.Name;
        if (assembly is null)
        {
            entry.LoadError = info.Error;
            entry.LoadErrorHash = hash;
            Report(startupLog, LogLevel.Warning, $"Plugin {label} didn't load" + (entry.LoadedHash is null ? "" : " (the previous version stays loaded)") + $": {info.Error}");
            return;
        }

        var conflicts = Registry.ReplaceSource(SourceKey(entry), NodeCatalogs.Discover(assembly)).ToList();
        conflicts.AddRange(Registry.Listeners.ReplaceSource(SourceKey(entry), NodeCatalogs.DiscoverListeners(assembly)));
        var replaced = entry.LoadedHash is not null;
        Retire(entry);
        entry.Context = context;
        entry.LoadedFolder = folder;
        entry.Loaded = info;
        entry.LoadedHash = hash;
        entry.LoadedAt = DateTimeOffset.UtcNow;
        entry.LoadError = conflicts.Count > 0 ? "Some node types or listeners weren't loaded: " + string.Join("; ", conflicts) : null;
        entry.LoadErrorHash = conflicts.Count > 0 ? hash : null;

        var how = buildMs is { } ms ? $"built in {ms / 1000:0.0} s" : entry.Kind == "file" ? "cached build" : "folder";
        Report(startupLog, conflicts.Count > 0 ? LogLevel.Warning : LogLevel.Information,
            $"Plugin {label} {info.Version} {(replaced ? "reloaded" : "loaded")} ({how}): {string.Join(", ", info.NodeTypes.Concat(info.Listeners.Select(l => "listener " + l)))}"
            + (conflicts.Count > 0 ? $". Skipped: {string.Join("; ", conflicts)}" : ""));
    }

    private void Remove(Entry entry, List<(LogLevel, string)>? startupLog)
    {
        Registry.RemoveSource(SourceKey(entry));
        Registry.Listeners.RemoveSource(SourceKey(entry));
        Retire(entry);
        _entries.TryRemove(entry.Kind == "file" ? FileKey(entry.Name) : FolderKey(entry.Name), out _);
        if (entry.LoadedHash is not null)
        {
            Report(startupLog, LogLevel.Information, $"Plugin {(entry.Kind == "file" ? entry.Name + ".cs" : entry.Name)} removed; its node types are gone.");
        }

        // A tool still running (a run that started on the old version) can't be deleted yet: that happens on the next start.
        if (entry.Kind == "file" && !Tools.Remove(entry.Name))
        {
            Report(startupLog, LogLevel.Information, $"Some of {entry.Name}.cs's tools are still in use; they're deleted when Nodecraft next starts.");
        }
    }

    // Unloads the entry's current version (its node types must already be out of the registry). The context stays in
    // memory until nothing references its types; CollectRetired notices when it's gone.
    private void Retire(Entry entry)
    {
        if (entry.Context is not { } context)
        {
            return;
        }

        var retired = new Retired(entry.Name, entry.Kind, entry.Loaded?.Version, new WeakReference(context), entry.LoadedFolder, DateTimeOffset.UtcNow);
        entry.Context = null;
        context.Unload();
        lock (_retired)
        {
            _retired.Add(retired);
        }
    }

    /// <summary>
    /// Runs the GC and checks which unloaded versions are gone; deletes their folders and logs them. Returns how many
    /// are still in memory. Called every few seconds while any are waiting.
    /// </summary>
    public int CollectRetired()
    {
        List<Retired> waiting;
        lock (_retired)
        {
            if (_retired.Count == 0)
            {
                return 0;
            }

            waiting = [.. _retired];
        }

        // System.Text.Json caches accessors for every type it serialized, plugin types included. Clear it right after
        // a version is unloaded, and again now and then while one is still waiting (a run that was still going may
        // have cached its types again).
        var now = DateTimeOffset.UtcNow;
        if (waiting.Any(r => !r.CachesCleared) || now - _lastCacheClear > TimeSpan.FromSeconds(10))
        {
            JsonMetadataCaches.Clear();
            _lastCacheClear = now;
            foreach (var retired in waiting)
            {
                retired.CachesCleared = true;
            }
        }

        for (var i = 0; i < 3 && waiting.Any(r => r.Context.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        var inUse = _entries.Values.Select(e => e.LoadedFolder).Where(f => f is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var retired in waiting)
        {
            var label = $"{(retired.Kind == "file" ? retired.Name + ".cs" : retired.Name)} {retired.Version}";
            if (retired.Context.IsAlive)
            {
                if (!retired.ReportedStuck && DateTimeOffset.UtcNow - retired.Since > StuckAfter)
                {
                    retired.ReportedStuck = true;
                    _logger?.LogWarning("Plugin {Plugin} was replaced {Seconds:0} s ago but is still in memory: a run that started on it may still be going, or something holds a reference to its types.",
                        label, (DateTimeOffset.UtcNow - retired.Since).TotalSeconds);
                }

                continue;
            }

            lock (_retired)
            {
                _retired.Remove(retired);
            }

            // The current version can share a folder with a retired one (e.g. after undoing an edit).
            if (retired.Folder is { } folder && !inUse.Contains(folder))
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Left for the next cleanup.
                }
            }

            _logger?.LogInformation("Plugin {Plugin} unloaded and freed {Seconds:0.0} s after it was replaced.", label, (DateTimeOffset.UtcNow - retired.Since).TotalSeconds);
        }

        lock (_retired)
        {
            return _retired.Count;
        }
    }

    private void Report(List<(LogLevel, string)>? startupLog, LogLevel level, string message)
    {
        if (startupLog is not null)
        {
            startupLog.Add((level, message));
        }
        else
        {
            _logger?.Log(level, "{Message}", message);
        }
    }

    private PluginStatus Status(Entry entry)
    {
        var loaded = entry.Loaded;
        var isLoaded = entry.LoadedHash is not null;
        if (entry.Kind == "folder")
        {
            return new PluginStatus
            {
                Name = entry.Name,
                Kind = "folder",
                Path = entry.SourcePath,
                State = isLoaded && entry.LoadError is null ? "loaded" : entry.LoadError is null ? "building" : "failed",
                Message = entry.LoadError is null ? null : isLoaded && entry.LoadErrorHash != entry.LoadedHash
                    ? $"{entry.LoadError} The previous version stays loaded."
                    : entry.LoadError,
                Version = loaded?.Version,
                LoadedAt = entry.LoadedAt,
                NodeTypes = loaded?.NodeTypes ?? [],
                Listeners = loaded?.Listeners ?? [],
                Retiring = RetiringFor(entry),
            };
        }

        var source = entry.Source;
        var build = entry.Build;
        var currentHash = source is null ? null : Builder.SourceHash(source);
        var packages = source?.Packages.Select(p => new PackageStatus(p.Id, p.Version, Approvals.IsApproved(p))).ToList() ?? [];
        var tools = source?.ToolsFor(Platform)
            .Select(t => new ToolStatus(t.Name, t.Version, t.Platform, t.Url, t.Sha256, Approvals.IsApproved(t), Tools.Installed(entry.Name, t) is not null))
            .ToList() ?? [];
        var unavailable = source?.Tools.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !tools.Any(t => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase)))
            .ToList() ?? [];
        var stale = isLoaded && entry.LoadedHash != currentHash;
        var keepsRunning = stale ? $" Version {loaded?.Version ?? "?"} stays loaded until then." : "";

        string state;
        string? message = null;
        if (entry.Building || entry.Pending)
        {
            state = "building";
            message = entry.Activity ?? (stale ? $"Building the new version. Version {loaded?.Version ?? "?"} stays loaded until it's ready." : null);
        }
        else if (source is { Problems.Count: > 0 })
        {
            state = "failed";
            message = "Fix the directives at the top of the file." + keepsRunning;
        }
        else if (packages.Any(p => !p.Approved) || tools.Any(t => !t.Approved))
        {
            state = "needsApproval";
            var what = packages.Any(p => !p.Approved) ? tools.Any(t => !t.Approved) ? "NuGet packages and tools" : "NuGet packages" : "tools";
            var waiting = packages.Where(p => !p.Approved).Select(p => $"{p.Id} {p.Version}")
                .Concat(tools.Where(t => !t.Approved).Select(t => $"{t.Name} {t.Version} (from {new Uri(t.Url).Host})"));
            message = $"Approve its {what} to build it: " + string.Join(", ", waiting) + "." + keepsRunning;
        }
        else if (build is { Succeeded: false } && build.SourceHash == currentHash)
        {
            state = "failed";
            message = "The build failed." + (stale ? $" Version {loaded?.Version ?? "?"} stays loaded." : "");
        }
        else if (entry.LoadError is not null && entry.LoadErrorHash == currentHash)
        {
            state = "failed";
            message = entry.LoadError + (stale ? $" Version {loaded?.Version ?? "?"} stays loaded." : "");
        }
        else if (isLoaded && !stale)
        {
            state = "loaded";
        }
        else
        {
            state = "building";
            message = "Waiting to build." + keepsRunning;
        }

        IReadOnlyList<PluginDiagnostic> diagnostics;
        if (state != "failed")
        {
            diagnostics = build?.Diagnostics.Where(d => d.Severity == "warning").ToList() ?? [];
        }
        else if (source is { Problems.Count: > 0 })
        {
            diagnostics = source.Problems;
        }
        else
        {
            diagnostics = build?.Diagnostics ?? [];
        }

        return new PluginStatus
        {
            Name = entry.Name,
            Kind = "file",
            Path = entry.SourcePath,
            State = state,
            Message = message,
            Version = source?.Version ?? loaded?.Version,
            LoadedVersion = stale ? loaded?.Version : null,
            LoadedAt = entry.LoadedAt,
            Description = source?.Description,
            Title = source?.Title,
            SdkVersion = source?.SdkVersion,
            NodeTypes = loaded?.NodeTypes ?? [],
            Listeners = loaded?.Listeners ?? [],
            Packages = packages,
            Tools = tools,
            UnavailableTools = unavailable,
            Resolved = build?.Resolved ?? [],
            Diagnostics = diagnostics,
            LogTail = state == "failed" ? build?.LogTail : null,
            BuiltAt = build?.BuiltAt,
            BuildMs = build?.DurationMs,
            Retiring = RetiringFor(entry),
        };
    }

    private List<RetiringVersion> RetiringFor(Entry entry)
    {
        lock (_retired)
        {
            return _retired.Where(r => r.Kind == entry.Kind && string.Equals(r.Name, entry.Name, StringComparison.OrdinalIgnoreCase))
                .Select(r => new RetiringVersion(r.Name, r.Kind, r.Version, r.Since))
                .ToList();
        }
    }

    private static string Describe(PluginStatus status) =>
        status.Message + (status.Diagnostics.Count > 0 ? " " + string.Join("; ", status.Diagnostics.Take(3)) : "");

    private static string FileKey(string name) => $"file:{name}";

    private static string FolderKey(string name) => $"folder:{name}";

    private static string SourceKey(Entry entry) => entry.Kind == "file" ? $"plugin {entry.Name}.cs" : $"plugin {entry.Name}/";

    private sealed class Entry
    {
        public required string Name { get; init; }

        public required string Kind { get; init; }

        public required string SourcePath { get; init; }

        public PluginSource? Source { get; set; }

        public PluginBuild? Build { get; set; }

        /// <summary>The version currently serving node types.</summary>
        public PluginInfo? Loaded { get; set; }

        public string? LoadedHash { get; set; }

        public DateTimeOffset? LoadedAt { get; set; }

        public string? LoadError { get; set; }

        public string? LoadErrorHash { get; set; }

        public volatile bool Building;

        /// <summary>Queued (approve/rebuild) but not started yet.</summary>
        public volatile bool Pending;

        /// <summary>What a build in progress is doing besides compiling (downloading a tool), for the status.</summary>
        public volatile string? Activity;

        /// <summary>The load context serving now; unloaded when replaced or removed.</summary>
        public System.Runtime.Loader.AssemblyLoadContext? Context { get; set; }

        /// <summary>Where the current version was loaded from (a build output or a folder plugin's copy).</summary>
        public string? LoadedFolder { get; set; }
    }

    private sealed class Retired(string name, string kind, string? version, WeakReference context, string? folder, DateTimeOffset since)
    {
        public string Name { get; } = name;

        public string Kind { get; } = kind;

        public string? Version { get; } = version;

        public WeakReference Context { get; } = context;

        public string? Folder { get; } = folder;

        public DateTimeOffset Since { get; } = since;

        public bool ReportedStuck { get; set; }

        public bool CachesCleared { get; set; }
    }
}
