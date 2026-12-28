using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NodeGraph.Runtime.Plugins;

/// <summary>A tool a plugin asks for on this platform, and how far along it is.</summary>
public sealed record ToolStatus(string Name, string Version, string Platform, string Url, string Sha256, bool Approved, bool Downloaded);

/// <summary>A tool couldn't be downloaded or unpacked.</summary>
public sealed class PluginToolException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>
/// The programs plugins declare with <c>#:tool</c>. Each plugin's tools live in their own folder
/// (<c>data/plugin-tools/&lt;plugin&gt;/&lt;tool&gt;/&lt;version&gt;-&lt;hash&gt;</c>), never on the PATH, and are deleted
/// with the plugin. A download is kept only if its SHA-256 matches the one the plugin pinned.
/// </summary>
public sealed class PluginToolStore(string directory, HttpClient? http = null)
{
    /// <summary>Downloads larger than this are refused.</summary>
    public const long MaxBytes = 2L << 30;

    private const int DownloadAttempts = 3;

    /// <summary>A download that sends nothing for this long is dropped and tried again.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The wait before the second try; the third waits twice as long.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    private static readonly Lazy<HttpClient> SharedHttp = new(() =>
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NodeGraph-plugin-tools");
        return client;
    });

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>This server's platform, as <c>#:tool</c> lines name it (e.g. <c>linux-x64</c>).</summary>
    public static string CurrentPlatform { get; } = DetectPlatform();

    private HttpClient Http => http ?? SharedHttp.Value;

    /// <summary>Where the tool is once downloaded: its program, or its folder when the download is an archive with no program named.</summary>
    public string? Installed(string plugin, ToolRequest tool)
    {
        var folder = Folder(plugin, tool);
        if (!System.IO.Directory.Exists(folder))
        {
            return null;
        }

        var target = Target(folder, tool);
        return File.Exists(target) || System.IO.Directory.Exists(target) ? target : null;
    }

    /// <summary>Downloads any of the tools that aren't here yet, and returns where each one is, by name.</summary>
    public async Task<IReadOnlyDictionary<string, string>> EnsureAsync(string plugin, IReadOnlyList<ToolRequest> tools,
        Action<string>? progress, CancellationToken cancellationToken)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in tools)
        {
            paths[tool.Name] = Installed(plugin, tool) ?? await InstallAsync(plugin, tool, progress, cancellationToken).ConfigureAwait(false);
        }

        return paths;
    }

    /// <summary>Deletes the plugin's tool versions and tools it no longer uses. Ones still in use are left for later.</summary>
    public void Clean(string plugin, IReadOnlyList<ToolRequest> keep)
    {
        var root = Path.Combine(Directory, plugin);
        if (!System.IO.Directory.Exists(root))
        {
            return;
        }

        var current = keep.Select(t => Path.GetFullPath(Folder(plugin, t))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var toolFolder in System.IO.Directory.EnumerateDirectories(root))
        {
            foreach (var version in System.IO.Directory.EnumerateDirectories(toolFolder))
            {
                if (!current.Contains(Path.GetFullPath(version)))
                {
                    TryDelete(version);
                }
            }

            if (!System.IO.Directory.EnumerateFileSystemEntries(toolFolder).Any())
            {
                TryDelete(toolFolder);
            }
        }

        if (!System.IO.Directory.EnumerateFileSystemEntries(root).Any())
        {
            TryDelete(root);
        }
    }

    /// <summary>Deletes all of a removed plugin's tools. Returns false if some were still in use (they go on the next start).</summary>
    public bool Remove(string plugin) => TryDelete(Path.Combine(Directory, plugin));

    /// <summary>Deletes the tools of plugins that no longer exist (say, removed while their tools were running).</summary>
    public void RemoveOrphans(IEnumerable<string> plugins)
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return;
        }

        var known = plugins.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in System.IO.Directory.EnumerateDirectories(Directory))
        {
            if (!known.Contains(Path.GetFileName(folder)))
            {
                TryDelete(folder);
            }
        }
    }

    private string Folder(string plugin, ToolRequest tool) =>
        Path.Combine(Directory, plugin, tool.Name, $"{tool.Version}-{tool.Sha256[..12]}");

    private static string Target(string folder, ToolRequest tool) =>
        tool.Executable is { } executable ? Path.Combine(folder, executable.Replace('/', Path.DirectorySeparatorChar))
        : Kind(tool.Url) == ArchiveKind.None ? Path.Combine(folder, FileName(tool))
        : folder;

    private async Task<string> InstallAsync(string plugin, ToolRequest tool, Action<string>? progress, CancellationToken cancellationToken)
    {
        var folder = Folder(plugin, tool);
        var staging = folder + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        var download = staging + ".download";
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        try
        {
            await DownloadAsync(tool, download, progress, cancellationToken).ConfigureAwait(false);

            progress?.Invoke($"Unpacking {tool.Name} {tool.Version}…");
            System.IO.Directory.CreateDirectory(staging);
            await UnpackAsync(tool, download, staging, cancellationToken).ConfigureAwait(false);

            var target = Target(staging, tool);
            if (!File.Exists(target) && !System.IO.Directory.Exists(target))
            {
                throw new PluginToolException($"{tool.Name} {tool.Version} has no '{tool.Executable}' inside {FileName(tool)}. Check the path at the end of its #:tool line.");
            }

            if (File.Exists(target) && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(target, File.GetUnixFileMode(target)
                    | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            if (System.IO.Directory.Exists(folder))
            {
                TryDelete(folder);
            }

            System.IO.Directory.Move(staging, folder);
            return Target(folder, tool);
        }
        finally
        {
            TryDeleteFile(download);
            if (System.IO.Directory.Exists(staging))
            {
                TryDelete(staging);
            }
        }
    }

    // Dropped connections and stalls are worth another try; a wrong hash or a 404 isn't.
    private async Task DownloadAsync(ToolRequest tool, string path, Action<string>? progress, CancellationToken cancellationToken)
    {
        var label = $"{tool.Name} {tool.Version}";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadOnceAsync(tool, label, path, progress, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (TransientDownloadException e) when (attempt < DownloadAttempts)
            {
                progress?.Invoke($"Downloading {label} failed ({e.Message}); trying again ({attempt + 1} of {DownloadAttempts})…");
                await Task.Delay(RetryDelay * attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (TransientDownloadException e)
            {
                throw new PluginToolException($"Couldn't download {label} from {tool.Url} ({DownloadAttempts} tries): {e.Message}", e.InnerException);
            }
        }
    }

    private async Task DownloadOnceAsync(ToolRequest tool, string label, string path, Action<string>? progress, CancellationToken cancellationToken)
    {
        progress?.Invoke($"Downloading {label}…");
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        HttpResponseMessage response;
        try
        {
            response = await Http.GetAsync(tool.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (IsTransient(e, cancellationToken))
        {
            throw Transient(e);
        }

        using (response)
        {
            if ((int)response.StatusCode >= 500)
            {
                throw new TransientDownloadException($"{tool.Url} answered {(int)response.StatusCode} {response.ReasonPhrase}", null);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new PluginToolException($"Couldn't download {label}: {tool.Url} answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            var total = response.Content.Headers.ContentLength;
            if (total > MaxBytes)
            {
                throw new PluginToolException($"{label} is {total / (1 << 20)} MB; NodeGraph won't download tools over {MaxBytes / (1 << 20)} MB.");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                await ReadBodyAsync(response, label, total, path, hash, progress, stall, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (IsTransient(e, cancellationToken))
            {
                throw Transient(e);
            }

            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!string.Equals(actual, tool.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginToolException(
                    $"{label} from {tool.Url} isn't the file the plugin pinned: its sha256 is {actual}, not {tool.Sha256}. It was deleted. "
                    + "If the plugin should use this file, update its #:tool line (and approve it again).");
            }
        }

        TransientDownloadException Transient(Exception e) =>
            new(e is OperationCanceledException ? $"no data for {StallTimeout.TotalSeconds:0} s" : e.Message, e);
    }

    // A network error, or our stall timer (not a shutdown).
    private static bool IsTransient(Exception e, CancellationToken cancellationToken) =>
        e is HttpRequestException or IOException
        || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private async Task ReadBodyAsync(HttpResponseMessage response, string label, long? total, string path, IncrementalHash hash,
        Action<string>? progress, CancellationTokenSource stall, CancellationToken cancellationToken)
    {
            await using (var input = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            await using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                var reported = Stopwatch.StartNew();
                int read;
                while ((read = await input.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                {
                    stall.CancelAfter(StallTimeout);
                    done += read;
                    if (done > MaxBytes)
                    {
                        throw new PluginToolException($"{label} is larger than {MaxBytes / (1 << 20)} MB; NodeGraph won't download it.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (reported.ElapsedMilliseconds > 500)
                    {
                        reported.Restart();
                        progress?.Invoke(total is > 0
                            ? $"Downloading {label}: {done * 100 / total.Value}% of {total.Value / (1 << 20)} MB…"
                            : $"Downloading {label}: {done / (1 << 20)} MB…");
                    }
                }
            }
    }

    private sealed class TransientDownloadException(string message, Exception? innerException) : Exception(message, innerException);

    private static async Task UnpackAsync(ToolRequest tool, string download, string folder, CancellationToken cancellationToken)
    {
        try
        {
            switch (Kind(tool.Url))
            {
                case ArchiveKind.Zip:
                    await ZipFile.ExtractToDirectoryAsync(download, folder, cancellationToken).ConfigureAwait(false);
                    break;

                case ArchiveKind.TarGz:
                {
                    await using var file = File.OpenRead(download);
                    await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                    await TarFile.ExtractToDirectoryAsync(gzip, folder, overwriteFiles: false, cancellationToken).ConfigureAwait(false);
                    break;
                }

                case ArchiveKind.Tar:
                    await TarFile.ExtractToDirectoryAsync(download, folder, overwriteFiles: false, cancellationToken).ConfigureAwait(false);
                    break;

                case ArchiveKind.TarXz:
                    // .NET has no xz decoder; the system tar does (GNU tar on Linux, bsdtar on Windows and macOS).
                    await RunTarAsync(download, folder, cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    File.Copy(download, Path.Combine(folder, FileName(tool)));
                    break;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new PluginToolException($"Couldn't unpack {tool.Name} {tool.Version}: {e.Message}", e);
        }
    }

    private static async Task RunTarAsync(string archive, string folder, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("tar")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in (string[])["-xf", archive, "-C", folder])
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new PluginToolException("Couldn't start tar.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new PluginToolException($"Unpacking a .tar.xz download needs the 'tar' program on the server: {e.Message}", e);
        }

        using (process)
        {
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            _ = process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new PluginToolException($"tar couldn't unpack it (exit code {process.ExitCode}): {(await errors.ConfigureAwait(false)).Trim()}");
            }
        }
    }

    private enum ArchiveKind
    {
        None,
        Zip,
        Tar,
        TarGz,
        TarXz,
    }

    private static ArchiveKind Kind(string url)
    {
        var path = new Uri(url).AbsolutePath.ToLowerInvariant();
        return path.EndsWith(".zip", StringComparison.Ordinal) ? ArchiveKind.Zip
            : path.EndsWith(".tar.gz", StringComparison.Ordinal) || path.EndsWith(".tgz", StringComparison.Ordinal) ? ArchiveKind.TarGz
            : path.EndsWith(".tar.xz", StringComparison.Ordinal) || path.EndsWith(".txz", StringComparison.Ordinal) ? ArchiveKind.TarXz
            : path.EndsWith(".tar", StringComparison.Ordinal) ? ArchiveKind.Tar
            : ArchiveKind.None;
    }

    /// <summary>The downloaded file's name, from the URL (a single-file tool keeps it, e.g. yt-dlp.exe).</summary>
    private static string FileName(ToolRequest tool)
    {
        var name = Uri.UnescapeDataString(new Uri(tool.Url).Segments[^1]).Trim('/');
        var safe = string.Concat(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        return safe.Length == 0 || safe is "." or ".." ? tool.Name : safe;
    }

    private static string DetectPlatform()
    {
        var os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : RuntimeInformation.RuntimeIdentifier.StartsWith("linux-musl", StringComparison.Ordinal) ? "linux-musl"
            : "linux";
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            var other => other.ToString().ToLowerInvariant(),
        };
        return $"{os}-{arch}";
    }

    private static bool TryDelete(string folder)
    {
        try
        {
            if (System.IO.Directory.Exists(folder))
            {
                System.IO.Directory.Delete(folder, recursive: true);
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
