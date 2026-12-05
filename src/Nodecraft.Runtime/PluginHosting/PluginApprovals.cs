using System.Text.Json;

namespace Nodecraft.Runtime.Plugins;

/// <summary>An approved package: an exact version, a prefix pattern like <c>2026.*</c>, or <c>*</c>.</summary>
public sealed record ApprovedPackage(string Id, string Version);

/// <summary>An approved tool download: exactly this URL with exactly this content.</summary>
public sealed record ApprovedTool(string Name, string Version, string Url, string Sha256);

/// <summary>
/// NuGet packages and tool downloads you have allowed plugins to use, kept in <c>data/plugin-approvals.json</c>.
/// Restoring a package can run code (MSBuild targets inside it), and a tool is a program plugins run, so a plugin
/// only builds once each of its <c>#:package</c> lines, and its <c>#:tool</c> line for this platform, is approved.
/// Edit the file by hand to allow package version patterns.
/// </summary>
public sealed class PluginApprovals(string path)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Lock _lock = new();

    public string Path { get; } = path;

    public IReadOnlyList<ApprovedPackage> All
    {
        get
        {
            lock (_lock)
            {
                return Read().Packages;
            }
        }
    }

    public IReadOnlyList<ApprovedTool> Tools
    {
        get
        {
            lock (_lock)
            {
                return Read().Tools;
            }
        }
    }

    public bool IsApproved(PackageRequest package) => All.Any(a => Matches(a, package));

    public bool IsApproved(ToolRequest tool) => Tools.Any(a => Matches(a, tool));

    public IReadOnlyList<PackageRequest> Unapproved(IEnumerable<PackageRequest> packages)
    {
        var approved = All;
        return packages.Where(p => !approved.Any(a => Matches(a, p))).ToList();
    }

    public IReadOnlyList<ToolRequest> Unapproved(IEnumerable<ToolRequest> tools)
    {
        var approved = Tools;
        return tools.Where(t => !approved.Any(a => Matches(a, t))).ToList();
    }

    public void Approve(IEnumerable<PackageRequest> packages, IEnumerable<ToolRequest>? tools = null)
    {
        lock (_lock)
        {
            var (approvedPackages, approvedTools) = Read();
            foreach (var package in packages)
            {
                if (!approvedPackages.Any(a => Matches(a, package)))
                {
                    approvedPackages.Add(new ApprovedPackage(package.Id, package.Version));
                }
            }

            foreach (var tool in tools ?? [])
            {
                if (!approvedTools.Any(a => Matches(a, tool)))
                {
                    approvedTools.Add(new ApprovedTool(tool.Name, tool.Version, tool.Url, tool.Sha256));
                }
            }

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temp = Path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new
            {
                packages = approvedPackages.OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase),
                tools = approvedTools.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Version),
            }, Json));
            File.Move(temp, Path, overwrite: true);
        }
    }

    private static bool Matches(ApprovedPackage approved, PackageRequest package) =>
        string.Equals(approved.Id, package.Id, StringComparison.OrdinalIgnoreCase)
        && (approved.Version == "*"
            || string.Equals(approved.Version, package.Version, StringComparison.OrdinalIgnoreCase)
            || (approved.Version.EndsWith('*') && package.Version.StartsWith(approved.Version[..^1], StringComparison.OrdinalIgnoreCase)));

    // The content is what matters: a tool is approved for one URL serving one exact file.
    private static bool Matches(ApprovedTool approved, ToolRequest tool) =>
        string.Equals(approved.Url, tool.Url, StringComparison.Ordinal)
        && string.Equals(approved.Sha256, tool.Sha256, StringComparison.OrdinalIgnoreCase);

    private (List<ApprovedPackage> Packages, List<ApprovedTool> Tools) Read()
    {
        if (!File.Exists(Path))
        {
            return ([], []);
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = document.RootElement;
            var packages = root.TryGetProperty("packages", out var p)
                ? p.EnumerateArray()
                    .Select(e => new ApprovedPackage(e.GetProperty("id").GetString() ?? "", e.GetProperty("version").GetString() ?? ""))
                    .Where(a => a.Id.Length > 0 && a.Version.Length > 0)
                    .ToList()
                : [];
            var tools = root.TryGetProperty("tools", out var t)
                ? t.EnumerateArray()
                    .Select(e => new ApprovedTool(
                        e.GetProperty("name").GetString() ?? "",
                        e.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "",
                        e.GetProperty("url").GetString() ?? "",
                        e.GetProperty("sha256").GetString() ?? ""))
                    .Where(a => a.Url.Length > 0 && a.Sha256.Length == 64)
                    .ToList()
                : [];
            return (packages, tools);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException($"{Path} isn't valid: {e.Message}", e);
        }
    }
}
