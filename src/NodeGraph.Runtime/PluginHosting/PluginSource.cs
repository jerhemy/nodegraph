using System.Text.RegularExpressions;

namespace NodeGraph.Runtime.Plugins;

/// <summary>A NuGet package a plugin asks for with <c>#:package Id@Version</c>.</summary>
public sealed record PackageRequest(string Id, string Version)
{
    public override string ToString() => $"{Id} {Version}";
}

/// <summary>
/// A program a plugin asks for with <c>#:tool Name@Version Platform Url sha256:Hash [PathInArchive]</c>: one line per
/// platform it's available for. The server downloads it into the plugin's own folder, checks its hash, and unpacks it.
/// </summary>
public sealed record ToolRequest(string Name, string Version, string Platform, string Url, string Sha256, string? Executable)
{
    public override string ToString() => $"{Name} {Version} ({Platform})";
}

/// <summary>A problem with a plugin file, tied to a line when there is one.</summary>
public sealed record PluginDiagnostic(string Message)
{
    public int? Line { get; init; }

    public int? Column { get; init; }

    public string? Code { get; init; }

    /// <summary>"error" or "warning".</summary>
    public string Severity { get; init; } = "error";

    public override string ToString() => Line is null ? Message : $"line {Line}{(Column is null ? "" : $", col {Column}")}: {Message}";
}

/// <summary>
/// A single-file plugin (<c>plugins/name.cs</c>), parsed from its <c>#:</c> directives without compiling it.
/// The directives are the plugin's manifest: <c>#:package</c> lines are its NuGet packages, <c>#:tool</c> lines the
/// programs it runs, and <c>#:property Title=…</c>, <c>#:property Version=…</c> and <c>#:property Description=…</c> describe it.
/// </summary>
public sealed partial class PluginSource
{
    /// <summary>The SDK package; the server always provides it, so its directive is only a compatibility statement.</summary>
    public const string SdkPackage = "NodeGraph.Abstractions";

    // Properties the server sets for every plugin build; a plugin can't change them.
    private static readonly HashSet<string> ReservedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "OutputType", "TargetFramework", "TargetFrameworks", "AssemblyName", "EnableDynamicLoading", "PublishAot",
        "PackAsTool", "RestorePackagesWithLockFile", "NuGetLockFilePath", "RestoreLockedMode", "ManagePackageVersionsCentrally",
    };

    private PluginSource(string name, string path, string text)
    {
        Name = name;
        Path = path;
        Text = text;
    }

    public string Name { get; }

    public string Path { get; }

    public string Text { get; }

    /// <summary>NuGet packages to restore (the SDK package excluded).</summary>
    public List<PackageRequest> Packages { get; } = [];

    /// <summary>Programs to download, every platform's line included.</summary>
    public List<ToolRequest> Tools { get; } = [];

    /// <summary>The tools for the platform this server runs on.</summary>
    public IReadOnlyList<ToolRequest> ToolsFor(string platform) =>
        Tools.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(t => t.Platform == platform) ?? g.FirstOrDefault(t => t.Platform == "any"))
            .OfType<ToolRequest>()
            .ToList();

    public Dictionary<string, string> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The SDK version the plugin says it was written for, from <c>#:package NodeGraph.Abstractions@x</c>.</summary>
    public string? SdkVersion { get; private set; }

    /// <summary>Directive problems that stop the plugin from building.</summary>
    public List<PluginDiagnostic> Problems { get; } = [];

    public string? Version => Properties.GetValueOrDefault("Version");

    public string? Description => Properties.GetValueOrDefault("Description");

    /// <summary>A readable name for lists, such as "SSH Command", from <c>#:property Title=…</c>; the file name stays the plugin's name.</summary>
    public string? Title => Properties.GetValueOrDefault("Title") is { Length: > 0 } title ? title.Trim() : null;

    /// <summary>A starting title from a plugin's name: "ssh-command" becomes "Ssh Command".</summary>
    public static string TitleFrom(string name) =>
        string.Join(' ', name.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    /// <summary>The text the server compiles: the SDK package directive is commented out (keeping line numbers).</summary>
    public string BuildText { get; private set; } = "";

    public static bool IsValidName(string name) => ValidName().IsMatch(name);

    public static PluginSource Read(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        return Parse(name, path, File.ReadAllText(path));
    }

    public static PluginSource Parse(string name, string path, string text)
    {
        var source = new PluginSource(name, path, text);
        if (!IsValidName(name))
        {
            source.Problems.Add(new PluginDiagnostic($"'{name}' isn't a valid plugin name: use letters, digits, '.', '-' or '_'."));
        }

        var lines = text.Split('\n');
        var inDirectives = true;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var trimmed = line.Trim();
            if (!inDirectives)
            {
                if (trimmed.StartsWith("#:", StringComparison.Ordinal))
                {
                    source.Problems.Add(new PluginDiagnostic("'#:' directives must come before any code.") { Line = i + 1 });
                }

                continue;
            }

            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal) || (i == 0 && trimmed.StartsWith("#!", StringComparison.Ordinal)))
            {
                continue;
            }

            if (!trimmed.StartsWith("#:", StringComparison.Ordinal))
            {
                inDirectives = false;
                continue;
            }

            var directive = trimmed[2..];
            var space = directive.IndexOfAny([' ', '\t']);
            var kind = space < 0 ? directive : directive[..space];
            var value = space < 0 ? "" : directive[(space + 1)..].Trim();
            switch (kind)
            {
                case "package":
                {
                    var at = value.IndexOf('@');
                    if (at <= 0 || at == value.Length - 1)
                    {
                        source.Problems.Add(new PluginDiagnostic($"'#:package {value}' needs an exact version, e.g. '#:package {value.TrimEnd('@')}@1.2.3'.") { Line = i + 1 });
                        break;
                    }

                    var id = value[..at].Trim();
                    var version = value[(at + 1)..].Trim();
                    if (string.Equals(id, SdkPackage, StringComparison.OrdinalIgnoreCase))
                    {
                        source.SdkVersion = version;
                        lines[i] = "// " + line + "    (provided by the NodeGraph server)";
                    }
                    else
                    {
                        source.Packages.Add(new PackageRequest(id, version));
                    }

                    break;
                }

                case "property":
                {
                    var eq = value.IndexOf('=');
                    if (eq <= 0)
                    {
                        source.Problems.Add(new PluginDiagnostic($"'#:property {value}' should look like '#:property Name=Value'.") { Line = i + 1 });
                        break;
                    }

                    var key = value[..eq].Trim();
                    if (ReservedProperties.Contains(key))
                    {
                        source.Problems.Add(new PluginDiagnostic($"'{key}' is set by the NodeGraph server for every plugin; remove this line.") { Line = i + 1 });
                        break;
                    }

                    source.Properties[key] = value[(eq + 1)..].Trim();
                    break;
                }

                case "tool":
                    if (ParseTool(value, out var error) is { } tool)
                    {
                        if (source.Tools.Any(t => string.Equals(t.Name, tool.Name, StringComparison.OrdinalIgnoreCase) && t.Platform == tool.Platform))
                        {
                            source.Problems.Add(new PluginDiagnostic($"{tool.Name} already has a {tool.Platform} line.") { Line = i + 1 });
                        }
                        else if (source.Tools.FirstOrDefault(t => string.Equals(t.Name, tool.Name, StringComparison.OrdinalIgnoreCase)) is { } other
                                 && other.Version != tool.Version)
                        {
                            source.Problems.Add(new PluginDiagnostic($"Every {tool.Name} line needs the same version ({other.Version}).") { Line = i + 1 });
                        }
                        else
                        {
                            source.Tools.Add(tool);
                        }
                    }
                    else
                    {
                        source.Problems.Add(new PluginDiagnostic(error!) { Line = i + 1 });
                    }

                    // The dotnet CLI doesn't know this directive: the server handles it, so the build doesn't see it.
                    lines[i] = "// " + line;
                    break;

                case "sdk" when value is "Microsoft.NET.Sdk" || value.StartsWith("Microsoft.NET.Sdk@", StringComparison.Ordinal):
                    break;

                case "sdk":
                    source.Problems.Add(new PluginDiagnostic($"Plugins build with Microsoft.NET.Sdk; '#:sdk {value}' isn't supported.") { Line = i + 1 });
                    break;

                case "project":
                    source.Problems.Add(new PluginDiagnostic("'#:project' isn't supported: a single-file plugin can't reference other projects. Build a folder plugin instead.") { Line = i + 1 });
                    break;

                default:
                    source.Problems.Add(new PluginDiagnostic($"Unknown directive '#:{kind}'.") { Line = i + 1 });
                    break;
            }
        }

        source.BuildText = string.Join('\n', lines);
        return source;
    }

    /// <summary>The platforms a <c>#:tool</c> line can name: .NET runtime identifiers, or <c>any</c>.</summary>
    public static readonly IReadOnlyList<string> Platforms =
        ["any", "win-x64", "win-arm64", "linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64", "osx-x64", "osx-arm64"];

    private const string ToolExample = "#:tool ffmpeg@7.1 linux-x64 https://example.com/ffmpeg.tar.xz sha256:<64 hex digits> bin/ffmpeg";

    internal static ToolRequest? ParseTool(string value, out string? error)
    {
        error = null;
        var parts = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 4 or > 5)
        {
            error = $"'#:tool' needs a name@version, a platform, a download URL and its sha256, e.g. '{ToolExample}'.";
            return null;
        }

        var at = parts[0].IndexOf('@');
        var name = at > 0 ? parts[0][..at] : parts[0];
        var version = at > 0 ? parts[0][(at + 1)..] : "";
        if (!ValidName().IsMatch(name) || version.Length == 0 || version.Contains('/') || version.Contains('\\') || version.Contains(".."))
        {
            error = $"'{parts[0]}' should be a tool name and an exact version, e.g. 'ffmpeg@7.1'.";
            return null;
        }

        if (!Platforms.Contains(parts[1]))
        {
            error = $"'{parts[1]}' isn't a platform NodeGraph knows: use one of {string.Join(", ", Platforms)}.";
            return null;
        }

        if (!Uri.TryCreate(parts[2], UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
        {
            error = $"'{parts[2]}' isn't an https:// URL.";
            return null;
        }

        var hash = parts[3].StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? parts[3][7..] : "";
        if (!Sha256Hex().IsMatch(hash))
        {
            error = $"'{parts[3]}' should be the download's hash as 'sha256:' and 64 hex digits, so NodeGraph can check what it downloaded.";
            return null;
        }

        var executable = parts.Length == 5 ? parts[4].Replace('\\', '/') : null;
        if (executable is not null && (executable.StartsWith('/') || executable.Split('/').Any(s => s is ".." or "") || executable.Contains(':')))
        {
            error = $"'{executable}' should be a path inside the download, e.g. 'bin/ffmpeg'.";
            return null;
        }

        return new ToolRequest(name, version, parts[1], url.AbsoluteUri, hash.ToLowerInvariant(), executable);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex ValidName();

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex Sha256Hex();
}
