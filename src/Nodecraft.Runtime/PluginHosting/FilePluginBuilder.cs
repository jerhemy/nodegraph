using System.Diagnostics;
using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nodecraft.Abstractions;

namespace Nodecraft.Runtime.Plugins;

/// <summary>Where the server's SDK lives, so plugins compile against exactly the host's contracts.</summary>
public sealed record PluginSdk(string AbstractionsPath, string GeneratorPath, string SdkVersion, string LoggingVersion, Guid AbstractionsBuildId)
{
    public const string GeneratorFileName = "Nodecraft.Abstractions.Generators.dll";

    /// <summary>The SDK of this server process. The generator ships next to the server in <c>plugin-sdk/</c>.</summary>
    public static PluginSdk FromHost(string? generatorPath = null)
    {
        var abstractions = typeof(INode).Assembly;
        var logging = abstractions.GetReferencedAssemblies().FirstOrDefault(a => a.Name == "Microsoft.Extensions.Logging.Abstractions")?.Version;
        return new PluginSdk(
            abstractions.Location,
            generatorPath ?? Path.Combine(AppContext.BaseDirectory, "plugin-sdk", GeneratorFileName),
            abstractions.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
                ?? abstractions.GetName().Version?.ToString(3) ?? "0.0.0",
            logging is null ? "10.0.0" : $"{logging.Major}.{logging.Minor}.{logging.Build}",
            abstractions.ManifestModule.ModuleVersionId);
    }

    /// <summary>Same major version, and for 0.x the same minor; the plugin can't need a newer SDK than this.</summary>
    public bool IsCompatible(string pluginSdkVersion)
    {
        if (!System.Version.TryParse(pluginSdkVersion.Split('-')[0], out var wanted) || !System.Version.TryParse(SdkVersion.Split('-')[0], out var host))
        {
            return false;
        }

        return wanted.Major == host.Major && (host.Major > 0 || wanted.Minor == host.Minor) && wanted <= host;
    }
}

public sealed record PluginBuilderOptions
{
    /// <summary>Root for work folders, outputs and lock files (one sub-folder per plugin).</summary>
    public required string BuildDirectory { get; init; }

    public required PluginSdk Sdk { get; init; }

    /// <summary>NuGet feeds plugins restore from. Only these: user-level feeds are cleared.</summary>
    public IReadOnlyList<string> PackageSources { get; init; } = ["https://api.nuget.org/v3/index.json"];

    public string DotnetPath { get; init; } = "dotnet";

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>A package in a built plugin's resolved dependency graph (from NuGet's lock file).</summary>
public sealed record ResolvedPackage(string Id, string Version, string Kind);

/// <summary>The outcome of building a single-file plugin, persisted as <c>build.json</c> in its work folder.</summary>
public sealed record PluginBuild
{
    public required string Name { get; init; }

    public required string SourceHash { get; init; }

    public string PackagesKey { get; init; } = "";

    public bool Succeeded { get; init; }

    public DateTimeOffset BuiltAt { get; init; }

    public double DurationMs { get; init; }

    /// <summary>Folder holding the built plugin (unique per build, so a loaded build is never overwritten).</summary>
    public string? OutputPath { get; init; }

    public IReadOnlyList<PackageRequest> Packages { get; init; } = [];

    public IReadOnlyList<ResolvedPackage> Resolved { get; init; } = [];

    public IReadOnlyList<PluginDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>The end of the build output, for problems the diagnostics don't explain.</summary>
    public string? LogTail { get; init; }
}

/// <summary>
/// Compiles single-file plugins with <c>dotnet build</c> (the .NET 10 file-based app support), against the host's
/// Nodecraft SDK and source generator. Each build is isolated from the surrounding folders' MSBuild and NuGet settings,
/// restores only from <see cref="PluginBuilderOptions.PackageSources"/>, and records NuGet's lock file so later
/// builds restore exactly the same packages.
/// </summary>
public sealed partial class FilePluginBuilder(PluginBuilderOptions options)
{
    // Bump when the generated build files change, so cached builds are redone.
    private const int BuilderVersion = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public PluginBuilderOptions Options { get; } = options;

    public string WorkDirectory(string name) => Path.Combine(Options.BuildDirectory, name);

    public string SourceHash(PluginSource source)
    {
        var input = $"{BuilderVersion}|{Options.Sdk.SdkVersion}|{Options.Sdk.AbstractionsBuildId}|{string.Join(';', Options.PackageSources)}|{source.BuildText}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    /// <summary>The last build of this plugin, if any.</summary>
    public PluginBuild? LastBuild(string name)
    {
        var path = Path.Combine(WorkDirectory(name), "build.json");
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<PluginBuild>(File.ReadAllText(path), Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A successful build of exactly this source, if one is on disk.</summary>
    public PluginBuild? Cached(PluginSource source)
    {
        var last = LastBuild(source.Name);
        return last is { Succeeded: true, OutputPath: { } output } && last.SourceHash == SourceHash(source) && Directory.Exists(output)
            ? last
            : null;
    }

    /// <summary>
    /// Builds the plugin. Packages must already be approved; directive problems and SDK mismatches fail fast.
    /// <paramref name="refreshLock"/> re-resolves packages instead of restoring from the lock file.
    /// </summary>
    public async Task<PluginBuild> BuildAsync(PluginSource source, bool refreshLock, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var hash = SourceHash(source);
        var packagesKey = string.Join(';', source.Packages.Select(p => $"{p.Id.ToLowerInvariant()}@{p.Version}").Order()) + $"|logging@{Options.Sdk.LoggingVersion}";
        PluginBuild Result(bool ok, IReadOnlyList<PluginDiagnostic> diagnostics, string? output = null,
            IReadOnlyList<ResolvedPackage>? resolved = null, string? log = null) => new()
        {
            Name = source.Name,
            SourceHash = hash,
            PackagesKey = packagesKey,
            Succeeded = ok,
            BuiltAt = DateTimeOffset.UtcNow,
            DurationMs = Math.Round(clock.Elapsed.TotalMilliseconds),
            OutputPath = output,
            Packages = source.Packages,
            Resolved = resolved ?? [],
            Diagnostics = diagnostics,
            LogTail = log,
        };

        if (source.Problems.Count > 0)
        {
            return Save(Result(false, source.Problems));
        }

        if (source.SdkVersion is { } wanted && !Options.Sdk.IsCompatible(wanted))
        {
            return Save(Result(false, [new PluginDiagnostic(
                $"Written for Nodecraft SDK {wanted}, but this server has SDK {Options.Sdk.SdkVersion}. Update the plugin's '#:package {PluginSource.SdkPackage}' line once it works with this SDK.")]));
        }

        if (!File.Exists(Options.Sdk.GeneratorPath))
        {
            return Save(Result(false, [new PluginDiagnostic($"The Nodecraft source generator isn't next to the server ({Options.Sdk.GeneratorPath}). Rebuild Nodecraft.Runtime.")]));
        }

        var work = WorkDirectory(source.Name);
        Directory.CreateDirectory(work);
        WriteBuildFiles(work, source);

        var lockFile = Path.Combine(work, "packages.lock.json");
        var last = LastBuild(source.Name);
        var locked = !refreshLock && File.Exists(lockFile) && last?.PackagesKey == packagesKey;
        if (!locked)
        {
            File.Delete(lockFile);
        }

        var output = Path.Combine(work, "builds", hash[..16]);
        if (Directory.Exists(output))
        {
            TryDelete(output);
        }

        var arguments = new List<string>
        {
            // File-based builds reject MSBuild switches like -nodeReuse; node reuse is off via MSBUILDDISABLENODEREUSE.
            "build", source.Name + ".cs", "-c", "Release", "-o", output, "-nologo",
            "-p:TargetFramework=net10.0", "-p:OutputType=Library", "-p:EnableDynamicLoading=true",
            "-p:PublishAot=false", "-p:PackAsTool=false", $"-p:AssemblyName=Nodecraft.Plugin.{source.Name}",
            "-p:RestorePackagesWithLockFile=true", $"-p:NuGetLockFilePath={lockFile}",
        };
        if (locked)
        {
            arguments.Add("-p:RestoreLockedMode=true");
        }

        var (exitCode, log) = await RunAsync(work, arguments, cancellationToken).ConfigureAwait(false);
        var diagnostics = Diagnostics(log, source.Name);
        var ok = exitCode == 0 && File.Exists(Path.Combine(output, $"Nodecraft.Plugin.{source.Name}.dll"));
        if (!ok && diagnostics.All(d => d.Severity != "error"))
        {
            diagnostics.Insert(0, new PluginDiagnostic(exitCode == -1
                ? $"The build took longer than {Options.Timeout.TotalMinutes:0} minutes."
                : $"dotnet build failed (exit code {exitCode})."));
        }

        var tail = log.Length <= 4000 ? log : log[^4000..];
        return Save(Result(ok, diagnostics, ok ? output : null, ReadLock(lockFile), ok ? null : tail));
    }

    /// <summary>Removes build outputs other than the current one; ones still loaded (locked) are left for later.</summary>
    public void CleanOldBuilds(string name)
    {
        var current = LastBuild(name)?.OutputPath;
        var builds = Path.Combine(WorkDirectory(name), "builds");
        if (!Directory.Exists(builds))
        {
            return;
        }

        foreach (var folder in Directory.EnumerateDirectories(builds))
        {
            if (current is null || !string.Equals(Path.GetFullPath(folder), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(folder);
            }
        }
    }

    private PluginBuild Save(PluginBuild build)
    {
        var work = WorkDirectory(build.Name);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "build.json"), JsonSerializer.Serialize(build, Json));
        return build;
    }

    private void WriteBuildFiles(string work, PluginSource source)
    {
        static string Xml(string value) => SecurityElement.Escape(value);

        File.WriteAllText(Path.Combine(work, source.Name + ".cs"), source.BuildText);

        // These stop MSBuild from importing the Directory.* files of any folder above (e.g. a repository's
        // central package management), so a plugin builds the same wherever the data folder lives.
        File.WriteAllText(Path.Combine(work, "Directory.Build.props"), "<Project />\n");
        File.WriteAllText(Path.Combine(work, "Directory.Packages.props"),
            "<Project>\n  <PropertyGroup>\n    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n  </PropertyGroup>\n</Project>\n");

        // The host's SDK: referenced, never copied into the plugin (the loader shares the host's copies). The logging
        // contract is a package so NuGet unifies it with older versions that plugin packages bring along.
        File.WriteAllText(Path.Combine(work, "Directory.Build.targets"), $"""
            <Project>
              <ItemGroup>
                <Reference Include="Nodecraft.Abstractions" HintPath="{Xml(Options.Sdk.AbstractionsPath)}" Private="false" />
                <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="{Xml(Options.Sdk.LoggingVersion)}" ExcludeAssets="runtime" PrivateAssets="all" />
                <Analyzer Include="{Xml(Options.Sdk.GeneratorPath)}" />
              </ItemGroup>
            </Project>

            """);

        // Only the configured feeds: <clear /> drops user-level and machine-level sources.
        var sources = string.Join('\n', Options.PackageSources.Select((s, i) => $"    <add key=\"source{i + 1}\" value=\"{Xml(s)}\" />"));
        File.WriteAllText(Path.Combine(work, "NuGet.config"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<configuration>\n  <packageSources>\n    <clear />\n" + sources + "\n  </packageSources>\n</configuration>\n");
    }

    private async Task<(int ExitCode, string Log)> RunAsync(string work, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Options.DotnetPath)
        {
            WorkingDirectory = work,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        using var process = new Process { StartInfo = start };
        var log = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (log)
                {
                    log.AppendLine(e.Data);
                }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (log)
                {
                    log.AppendLine(e.Data);
                }
            }
        };

        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-2, $"error DN9001: Couldn't start '{Options.DotnetPath}': {e.Message}. Single-file plugins need the .NET SDK on the server.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Options.Timeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            cancellationToken.ThrowIfCancellationRequested();
            return (-1, log.ToString());
        }

        lock (log)
        {
            return (process.ExitCode, log.ToString());
        }
    }

    /// <summary>Errors and warnings from the build output, with file positions mapped to the plugin file.</summary>
    internal static List<PluginDiagnostic> Diagnostics(string log, string name)
    {
        var results = new List<PluginDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in log.Split('\n'))
        {
            var line = raw.Trim();
            int? row = null, column = null;
            var match = PositionedMessage().Match(line);
            if (match.Success)
            {
                if (match.Groups["file"].Value.EndsWith(name + ".cs", StringComparison.OrdinalIgnoreCase))
                {
                    row = int.Parse(match.Groups["line"].Value);
                    column = int.Parse(match.Groups["col"].Value);
                }
            }
            else
            {
                match = FileMessage().Match(line);
                if (!match.Success)
                {
                    match = BareMessage().Match(line);
                }
            }

            if (!match.Success)
            {
                continue;
            }

            var severity = match.Groups["sev"].Value;
            var code = match.Groups["code"].Value;

            // MSBuild's own warnings are noise for plugin authors.
            if (severity == "warning" && code.StartsWith("MSB", StringComparison.Ordinal))
            {
                continue;
            }

            var message = match.Groups["msg"].Value.Trim();
            if (seen.Add($"{code}|{row}|{column}|{message}"))
            {
                results.Add(new PluginDiagnostic(message) { Line = row, Column = column, Code = code, Severity = severity });
            }
        }

        // Errors first; warnings are informative.
        return results.OrderBy(d => d.Severity == "error" ? 0 : 1).ToList();
    }

    private static List<ResolvedPackage> ReadLock(string lockFile)
    {
        if (!File.Exists(lockFile))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(lockFile));
            var resolved = new List<ResolvedPackage>();
            foreach (var framework in document.RootElement.GetProperty("dependencies").EnumerateObject())
            {
                foreach (var package in framework.Value.EnumerateObject())
                {
                    var type = package.Value.TryGetProperty("type", out var t) ? t.GetString() : null;
                    // Contracts the host shares with every plugin (the logging package we add, and what it pulls in).
                    var kind = Nodecraft.Workflows.PluginLoader.IsShared(package.Name)
                        ? "host"
                        : type == "Direct" ? "direct" : "dependency";
                    resolved.Add(new ResolvedPackage(package.Name, package.Value.TryGetProperty("resolved", out var v) ? v.GetString() ?? "" : "", kind));
                }
            }

            return resolved.OrderBy(r => r.Kind).ThenBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return [];
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still loaded by this process; cleaned up after a restart.
        }
    }

    // ssh.cs(12,5): error CS1002: ; expected [D:\…\ssh.cs.csproj]
    [GeneratedRegex(@"^(?<file>[^\r\n]*?)\((?<line>\d+),(?<col>\d+)\): (?<sev>error|warning) (?<code>[A-Z]+\d+): (?<msg>.*?)(?: \[[^\]]+\])?$")]
    private static partial Regex PositionedMessage();

    // D:\…\ssh.cs.csproj : error NU1101: Unable to find package X. [D:\…]
    [GeneratedRegex(@"^(?<file>[^\r\n]*?) : (?<sev>error|warning) (?<code>[A-Z]+\d+): (?<msg>.*?)(?: \[[^\]]+\])?$")]
    private static partial Regex FileMessage();

    // error DN9001: …
    [GeneratedRegex(@"^(?<sev>error|warning) (?<code>[A-Z]+\d+): (?<msg>.*)$")]
    private static partial Regex BareMessage();
}
