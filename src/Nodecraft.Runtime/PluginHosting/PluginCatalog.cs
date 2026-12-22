using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nodecraft.Runtime.Plugins;

/// <summary>A plugin offered by a plugin repository, and whether this Nodecraft has it.</summary>
public sealed record CatalogPlugin
{
    /// <summary>The repository, as <c>owner/name</c>.</summary>
    public required string Repository { get; init; }

    /// <summary>The plugin's name: its <c>.cs</c> file's name, which it is installed as.</summary>
    public required string Name { get; init; }

    public string? Version { get; init; }

    /// <summary>The readable name from <c>#:property Title=…</c>, if it has one.</summary>
    public string? Title { get; init; }

    public string? Description { get; init; }

    /// <summary>The README's first paragraph (or the description), for the list.</summary>
    public string? Summary { get; init; }

    /// <summary>The README, as Markdown.</summary>
    public string? Readme { get; init; }

    public IReadOnlyList<string> Packages { get; init; } = [];

    /// <summary>The programs it downloads (name and version), each once whatever its platforms.</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>Tools with no download for this server's platform: the plugin won't load here.</summary>
    public IReadOnlyList<string> UnavailableTools { get; init; } = [];

    /// <summary>The plugin's folder on GitHub.</summary>
    public required string Url { get; init; }

    /// <summary>The installed plugin's version, if a plugin of this name is installed.</summary>
    public string? InstalledVersion { get; init; }

    public bool Installed { get; init; }

    /// <summary>
    /// Installed, and the repository has a newer version (or, when either has no version, a different file). A
    /// repository version that is the same as, or older than, the installed one isn't an update.
    /// </summary>
    public bool UpdateAvailable { get; init; }
}

/// <summary>A configured repository, and why it couldn't be read, if it couldn't.</summary>
public sealed record CatalogRepository(string Name, string Url, string? Commit, string? Error);

public sealed record PluginCatalogResult(IReadOnlyList<CatalogRepository> Repositories, IReadOnlyList<CatalogPlugin> Plugins, DateTimeOffset FetchedAt);

/// <summary>Installing from a repository failed: it, or the plugin, is unknown or couldn't be read.</summary>
public sealed class PluginCatalogException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>
/// Plugins to search and install from GitHub repositories. Each top-level folder of a repository is a plugin: one
/// <c>.cs</c> file (its name is the plugin's) and a <c>README.md</c>. Installing writes the file into the plugins folder,
/// where it is approved and built like any other. Repositories are read at one commit, through two GitHub API calls,
/// and cached for a few minutes; files come from raw.githubusercontent.com.
/// </summary>
public sealed partial class PluginCatalog
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);
    private const int MaxFileBytes = 1 << 20;

    private static readonly Lazy<HttpClient> SharedHttp = new(() =>
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Nodecraft-plugin-catalog");
        return client;
    });

    private readonly PluginManager _plugins;
    private readonly HttpClient? _http;
    private readonly string? _token;
    private readonly SemaphoreSlim _fetching = new(1, 1);
    private Snapshot? _snapshot;

    /// <param name="repositories"><c>owner/name</c>, <c>owner/name@branch</c>, a github.com URL, or a folder on this computer (a checkout, to try changes before pushing them).</param>
    /// <param name="token">A GitHub token, for private repositories or a higher API rate limit. Optional.</param>
    public PluginCatalog(IEnumerable<string> repositories, PluginManager plugins, string? token = null, HttpClient? http = null)
    {
        _plugins = plugins;
        _http = http;
        _token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        var sources = new List<RepositorySource>();
        foreach (var repository in repositories)
        {
            if (RepositorySource.TryParse(repository, out var source))
            {
                if (!sources.Any(s => s.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    sources.Add(source);
                }
            }
            else if (!string.IsNullOrWhiteSpace(repository))
            {
                Invalid.Add(repository.Trim());
            }
        }

        Sources = sources;
    }

    /// <summary>The repositories read, as <c>owner/name</c>.</summary>
    public IReadOnlyList<string> Repositories => Sources.Select(s => s.Name).ToList();

    private IReadOnlyList<RepositorySource> Sources { get; }

    private List<string> Invalid { get; } = [];

    private HttpClient Http => _http ?? SharedHttp.Value;

    /// <summary>Every repository's plugins, marked with what's installed here. Cached unless <paramref name="refresh"/>.</summary>
    public async Task<PluginCatalogResult> ListAsync(bool refresh = false, CancellationToken cancellationToken = default)
    {
        var snapshot = await SnapshotAsync(refresh, cancellationToken).ConfigureAwait(false);
        return new PluginCatalogResult(snapshot.Repositories, snapshot.Plugins.Select(p => Mark(p.Plugin, p.Text)).ToList(), snapshot.FetchedAt);
    }

    /// <summary>
    /// Writes the plugin into the plugins folder; it then needs approval (if it downloads anything) and builds.
    /// Refuses to replace an installed plugin of the same name unless <paramref name="replace"/>.
    /// </summary>
    public async Task<PluginStatus?> InstallAsync(string repository, string name, bool replace, CancellationToken cancellationToken = default)
    {
        var snapshot = await SnapshotAsync(false, cancellationToken).ConfigureAwait(false);
        var found = snapshot.Plugins.FirstOrDefault(p =>
            p.Plugin.Repository.Equals(repository, StringComparison.OrdinalIgnoreCase) && p.Plugin.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            throw new PluginCatalogException($"{repository} has no plugin called {name}.");
        }

        if (!replace && _plugins.ReadSource(found.Plugin.Name) is not null)
        {
            throw new PluginCatalogException($"A plugin called {found.Plugin.Name} is already installed.");
        }

        return _plugins.SaveSource(found.Plugin.Name, found.Text);
    }

    /// <summary>Whether the plugin's name, title, description or README has every word of the query.</summary>
    public static bool Matches(CatalogPlugin plugin, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var haystack = string.Join('\n', plugin.Name, plugin.Title, plugin.Description, plugin.Readme, plugin.Repository,
            string.Join(' ', plugin.Packages), string.Join(' ', plugin.Tools));
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(word => haystack.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private CatalogPlugin Mark(CatalogPlugin plugin, string text)
    {
        var installed = _plugins.ReadSource(plugin.Name);
        if (installed is null)
        {
            return plugin;
        }

        var installedVersion = PluginSource.Parse(plugin.Name, "", installed).Version;
        return plugin with
        {
            Installed = true,
            InstalledVersion = installedVersion,
            UpdateAvailable = IsUpdate(installedVersion, installed, plugin.Version, text),
        };
    }

    /// <summary>
    /// Whether the repository's file is an update of the installed one: a higher version. When either has no version
    /// that can be compared, whether the files differ.
    /// </summary>
    internal static bool IsUpdate(string? installedVersion, string installedText, string? offeredVersion, string offeredText) =>
        CompareVersions(offeredVersion, installedVersion) is { } order ? order > 0 : Normalize(installedText) != Normalize(offeredText);

    /// <summary>
    /// Compares versions like 1.2.3 or 1.2.3-beta.1: numbers part by part (missing parts are 0), and a pre-release
    /// before its release. Null when either isn't a version.
    /// </summary>
    internal static int? CompareVersions(string? a, string? b)
    {
        if (Parse(a) is not { } left || Parse(b) is not { } right)
        {
            return null;
        }

        for (var i = 0; i < Math.Max(left.Numbers.Length, right.Numbers.Length); i++)
        {
            var order = (i < left.Numbers.Length ? left.Numbers[i] : 0).CompareTo(i < right.Numbers.Length ? right.Numbers[i] : 0);
            if (order != 0)
            {
                return order;
            }
        }

        return (left.Pre, right.Pre) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            var (l, r) => ComparePre(l, r),
        };

        static (long[] Numbers, string? Pre)? Parse(string? version)
        {
            var text = version?.Trim().TrimStart('v', 'V').Split('+')[0];
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            var dash = text.IndexOf('-');
            var numbers = new List<long>();
            foreach (var part in (dash < 0 ? text : text[..dash]).Split('.'))
            {
                if (!long.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
                {
                    return null;
                }

                numbers.Add(number);
            }

            return ([.. numbers], dash < 0 ? null : text[(dash + 1)..]);
        }

        // Pre-release identifiers, dot by dot: numbers numerically and before words, words in ordinal order.
        static int ComparePre(string l, string r)
        {
            var left = l.Split('.');
            var right = r.Split('.');
            for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
            {
                var ln = long.TryParse(left[i], out var x);
                var rn = long.TryParse(right[i], out var y);
                var order = (ln, rn) switch
                {
                    (true, true) => x.CompareTo(y),
                    (true, false) => -1,
                    (false, true) => 1,
                    _ => string.CompareOrdinal(left[i], right[i]),
                };
                if (order != 0)
                {
                    return Math.Sign(order);
                }
            }

            return left.Length.CompareTo(right.Length);
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").TrimEnd();

    private async Task<Snapshot> SnapshotAsync(bool refresh, CancellationToken cancellationToken)
    {
        if (!refresh && _snapshot is { } cached && DateTimeOffset.UtcNow - cached.FetchedAt < CacheFor)
        {
            return cached;
        }

        await _fetching.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!refresh && _snapshot is { } fresh && DateTimeOffset.UtcNow - fresh.FetchedAt < CacheFor)
            {
                return fresh;
            }

            var repositories = new List<CatalogRepository>();
            var plugins = new List<FetchedPlugin>();
            foreach (var source in Sources)
            {
                try
                {
                    var (commit, found) = await FetchAsync(source, cancellationToken).ConfigureAwait(false);
                    repositories.Add(new CatalogRepository(source.Name, source.Url, commit, null));
                    plugins.AddRange(found);
                }
                catch (Exception e) when (e is HttpRequestException or PluginCatalogException or JsonException or TaskCanceledException
                                              && !cancellationToken.IsCancellationRequested)
                {
                    repositories.Add(new CatalogRepository(source.Name, source.Url, null, e is TaskCanceledException ? "GitHub didn't answer in time." : e.Message));
                }
            }

            repositories.AddRange(Invalid.Select(r => new CatalogRepository(r, "", null, $"'{r}' isn't a repository: use owner/name, a github.com URL or a folder on this computer.")));
            _snapshot = new Snapshot(repositories, plugins.OrderBy(p => p.Plugin.Name, StringComparer.OrdinalIgnoreCase).ToList(), DateTimeOffset.UtcNow);
            return _snapshot;
        }
        finally
        {
            _fetching.Release();
        }
    }

    private async Task<(string? Commit, List<FetchedPlugin> Plugins)> FetchAsync(RepositorySource source, CancellationToken cancellationToken)
    {
        if (source.LocalPath is { } local)
        {
            return (null, await ReadFolderAsync(source, local, cancellationToken).ConfigureAwait(false));
        }

        // The commit first, so the tree and every file come from the same one.
        var commit = await GetCommitAsync(source, cancellationToken).ConfigureAwait(false);
        if (commit is null)
        {
            return (null, []); // an empty repository
        }

        using var tree = await GetJsonAsync($"https://api.github.com/repos/{source.Name}/git/trees/{commit}?recursive=1", source, cancellationToken).ConfigureAwait(false);
        var files = tree.RootElement.GetProperty("tree").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "blob")
            .Select(e => e.GetProperty("path").GetString()!)
            .Select(path => path.Split('/'))
            .Where(parts => parts.Length == 2 && !parts[0].StartsWith('.'))
            .GroupBy(parts => parts[0], parts => parts[1], StringComparer.Ordinal);

        var plugins = new List<FetchedPlugin>();
        using var throttle = new SemaphoreSlim(6);
        var tasks = new List<Task<FetchedPlugin?>>();
        foreach (var folder in files)
        {
            if (PluginFiles(folder.Key, folder) is not var (file, readme))
            {
                continue;
            }

            tasks.Add(Task.Run(async () =>
            {
                await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return await FetchPluginAsync(source, commit, folder.Key, file, readme, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    throttle.Release();
                }
            }, cancellationToken));
        }

        foreach (var plugin in await Task.WhenAll(tasks).ConfigureAwait(false))
        {
            if (plugin is not null)
            {
                plugins.Add(plugin);
            }
        }

        return (commit, plugins);
    }

    private async Task<FetchedPlugin?> FetchPluginAsync(RepositorySource source, string commit, string folder, string file, string? readme, CancellationToken cancellationToken)
    {
        var text = await GetRawAsync(source, commit, $"{folder}/{file}", cancellationToken).ConfigureAwait(false);
        if (text is null)
        {
            return null;
        }

        var readmeText = readme is null ? null : await GetRawAsync(source, commit, $"{folder}/{readme}", cancellationToken).ConfigureAwait(false);
        return Describe(source, Path.GetFileNameWithoutExtension(file), text, readmeText, $"https://github.com/{source.Name}/tree/{commit}/{Uri.EscapeDataString(folder)}");
    }

    // A folder of a repository on this computer, read as it is on disk (for trying a plugin repository before pushing it).
    private async Task<List<FetchedPlugin>> ReadFolderAsync(RepositorySource source, string root, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
        {
            throw new PluginCatalogException($"There's no folder {root}.");
        }

        var plugins = new List<FetchedPlugin>();
        foreach (var folder in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var key = Path.GetFileName(folder);
            if (key.StartsWith('.') || PluginFiles(key, Directory.EnumerateFiles(folder).Select(Path.GetFileName).OfType<string>()) is not var (file, readme))
            {
                continue;
            }

            var text = await ReadLocalAsync(Path.Combine(folder, file), cancellationToken).ConfigureAwait(false);
            if (text is not null)
            {
                var readmeText = readme is null ? null : await ReadLocalAsync(Path.Combine(folder, readme), cancellationToken).ConfigureAwait(false);
                plugins.Add(Describe(source, Path.GetFileNameWithoutExtension(file), text, readmeText, folder));
            }
        }

        return plugins;
    }

    private static async Task<string?> ReadLocalAsync(string path, CancellationToken cancellationToken) =>
        new FileInfo(path).Length > MaxFileBytes ? null : (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)).TrimStart('\uFEFF');

    // A folder is a plugin when it has one .cs file, or one named after the folder; its README.md is optional.
    private static (string File, string? Readme)? PluginFiles(string folder, IEnumerable<string> files)
    {
        var names = files.ToList();
        var sources = names.Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToList();
        var file = sources.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(folder, StringComparison.OrdinalIgnoreCase))
                   ?? (sources.Count == 1 ? sources[0] : null);
        return file is null || !PluginSource.IsValidName(Path.GetFileNameWithoutExtension(file))
            ? null
            : (file, names.FirstOrDefault(f => f.Equals("README.md", StringComparison.OrdinalIgnoreCase)));
    }

    private FetchedPlugin Describe(RepositorySource source, string name, string text, string? readmeText, string url)
    {
        var parsed = PluginSource.Parse(name, "", text);
        var available = parsed.ToolsFor(_plugins.Platform).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new FetchedPlugin(new CatalogPlugin
        {
            Repository = source.Name,
            Name = name,
            Version = parsed.Version,
            Title = parsed.Title,
            Description = parsed.Description,
            Summary = FirstParagraph(readmeText) ?? parsed.Description,
            Readme = readmeText,
            Packages = parsed.Packages.Select(p => $"{p.Id} {p.Version}").ToList(),
            Tools = parsed.Tools.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Key} {g.First().Version}").ToList(),
            UnavailableTools = parsed.Tools.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Where(t => !available.Contains(t)).ToList(),
            Url = url,
        }, text);
    }

    // Null for an empty repository.
    private async Task<string?> GetCommitAsync(RepositorySource source, CancellationToken cancellationToken)
    {
        using var request = Request($"https://api.github.com/repos/{source.Name}/commits/{Uri.EscapeDataString(source.Branch ?? "HEAD")}", source);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.sha"));
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return null; // "Git Repository is empty."
        }

        await EnsureSuccessAsync(response, source, cancellationToken).ConfigureAwait(false);
        var sha = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
        return CommitSha().IsMatch(sha) ? sha : throw new PluginCatalogException($"GitHub sent an unexpected answer for {source.Name}'s latest commit.");
    }

    private async Task<JsonDocument> GetJsonAsync(string url, RepositorySource source, CancellationToken cancellationToken)
    {
        using var request = Request(url, source);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, source, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> GetRawAsync(RepositorySource source, string commit, string path, CancellationToken cancellationToken)
    {
        var escaped = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        using var request = Request($"https://raw.githubusercontent.com/{source.Name}/{commit}/{escaped}", source);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxFileBytes)
        {
            return null;
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return text.Length > MaxFileBytes ? null : text.TrimStart('﻿');
    }

    private HttpRequestMessage Request(string url, RepositorySource source)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (_token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }

        return request;
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, RepositorySource source, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            && response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0")
        {
            throw new PluginCatalogException("GitHub's rate limit for this address is used up; try again later"
                + (_token is null ? ", or set Nodecraft:Plugins:GitHubToken." : "."));
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new PluginCatalogException($"GitHub has no repository {source.Name}" + (source.Branch is null ? "" : $" with a branch {source.Branch}")
                + (_token is null ? " (or it's private: set Nodecraft:Plugins:GitHubToken)." : "."));
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        throw new PluginCatalogException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase} for {source.Name}: {body[..Math.Min(body.Length, 200)]}");
    }

    // The first paragraph of prose: not a heading, badge, list, quote, code or HTML.
    internal static string? FirstParagraph(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return null;
        }

        var paragraph = new List<string>();
        var inCode = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                if (paragraph.Count > 0)
                {
                    break;
                }

                continue;
            }

            if (inCode)
            {
                continue;
            }

            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('!') || line.StartsWith('<') || line.StartsWith('>')
                || line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal) || line.StartsWith('|'))
            {
                if (paragraph.Count > 0)
                {
                    break;
                }

                continue;
            }

            paragraph.Add(line);
        }

        if (paragraph.Count == 0)
        {
            return null;
        }

        var text = MarkdownLink().Replace(string.Join(' ', paragraph), "$1").Replace("**", "").Replace("`", "");
        return text.Length > 280 ? text[..277].TrimEnd() + "…" : text;
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex CommitSha();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex MarkdownLink();

    private sealed record FetchedPlugin(CatalogPlugin Plugin, string Text);

    private sealed record Snapshot(IReadOnlyList<CatalogRepository> Repositories, IReadOnlyList<FetchedPlugin> Plugins, DateTimeOffset FetchedAt);

    private sealed partial record RepositorySource(string Name, string? Branch, string? LocalPath = null)
    {
        public string Url => LocalPath ?? $"https://github.com/{Name}" + (Branch is null ? "" : $"/tree/{Branch}");

        public static bool TryParse(string value, out RepositorySource source)
        {
            source = null!;
            var text = value.Trim();
            if (Path.IsPathFullyQualified(text))
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
                source = new RepositorySource(path, null, path);
                return true;
            }

            if (text.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                text = text["https://github.com/".Length..].TrimEnd('/');
                if (text.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                {
                    text = text[..^4];
                }

                var parts = text.Split('/');
                text = parts.Length >= 4 && parts[2] == "tree" ? $"{parts[0]}/{parts[1]}@{string.Join('/', parts[3..])}"
                    : parts.Length == 2 ? text
                    : "";
            }

            var at = text.IndexOf('@');
            var name = at < 0 ? text : text[..at];
            var branch = at < 0 ? null : text[(at + 1)..];
            if (!RepositoryName().IsMatch(name) || branch is { Length: 0 })
            {
                return false;
            }

            source = new RepositorySource(name, branch);
            return true;
        }

        [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$")]
        private static partial Regex RepositoryName();
    }
}
