using System.Net;
using System.Text;
using Nodecraft.Runtime.Plugins;

namespace Nodecraft.Runtime.Tests;

public sealed class PluginCatalogTests : IDisposable
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Repo = "someone/nodecraft-plugins";

    private const string Hello = """
        #:package Nodecraft.Abstractions@0.1.0
        #:package Humanizer.Core@2.14.1
        #:tool greeter@1.2 any https://example.com/greeter.txt sha256:0000000000000000000000000000000000000000000000000000000000000000
        #:property Title=Hello World
        #:property Version=1.0.0
        #:property Description=Says hello.
        using Nodecraft.Abstractions;
        """;

    private const string HelloReadme = """
        # Hello

        ![badge](https://example.com/badge.svg)

        Greets people **by name**, see [the docs](https://example.com).
        Works offline.

        ## Nodes
        - hello.greet
        """;

    private readonly SamplePlugins.Workspace _workspace = new();
    private readonly FakeGitHub _github = new();

    public PluginCatalogTests()
    {
        _github.Tree(Repo, Commit,
            "README.md", ".github/workflows/x.cs", "hello/hello.cs", "hello/README.md", "bare/bare.cs",
            "docs/notes.md", "two/one.cs", "two/two.cs", "deep/sub/deep.cs");
        _github.File(Repo, Commit, "hello/hello.cs", Hello);
        _github.File(Repo, Commit, "hello/README.md", HelloReadme);
        _github.File(Repo, Commit, "bare/bare.cs", "#:property Version=0.1.0\nusing System;\n");
    }

    public void Dispose() => _workspace.Dispose();

    private PluginCatalog Catalog(params string[] repositories) =>
        new(repositories.Length == 0 ? [Repo] : repositories, _workspace.Manager(), http: new HttpClient(_github));

    [Fact]
    public async Task Each_folder_with_one_cs_file_is_a_plugin()
    {
        var result = await Catalog().ListAsync();

        var repository = Assert.Single(result.Repositories);
        Assert.Equal(Repo, repository.Name);
        Assert.Equal(Commit, repository.Commit);
        Assert.Null(repository.Error);
        Assert.Equal(["bare", "hello"], result.Plugins.Select(p => p.Name));

        var hello = result.Plugins.Single(p => p.Name == "hello");
        Assert.Equal("1.0.0", hello.Version);
        Assert.Equal("Hello World", hello.Title);
        Assert.Equal("Says hello.", hello.Description);
        Assert.Equal("Greets people by name, see the docs. Works offline.", hello.Summary);
        Assert.Equal(HelloReadme, hello.Readme);
        Assert.Equal(["Humanizer.Core 2.14.1"], hello.Packages);
        Assert.Equal(["greeter 1.2"], hello.Tools);
        Assert.Empty(hello.UnavailableTools);
        Assert.Equal($"https://github.com/{Repo}/tree/{Commit}/hello", hello.Url);
        Assert.False(hello.Installed);

        var bare = result.Plugins.Single(p => p.Name == "bare");
        Assert.Null(bare.Title);
        Assert.Null(bare.Readme);
        Assert.Null(bare.Summary);
    }

    [Fact]
    public async Task Install_writes_the_file_and_marks_it_installed_and_out_of_date()
    {
        var catalog = Catalog();
        await catalog.InstallAsync(Repo, "hello", replace: false);

        var path = Path.Combine(_workspace.Plugins, "hello.cs");
        Assert.Equal(Hello, await File.ReadAllTextAsync(path));
        var installed = (await catalog.ListAsync()).Plugins.Single(p => p.Name == "hello");
        Assert.True(installed.Installed);
        Assert.Equal("1.0.0", installed.InstalledVersion);
        Assert.False(installed.UpdateAvailable);

        var again = await Assert.ThrowsAsync<PluginCatalogException>(() => catalog.InstallAsync(Repo, "hello", replace: false));
        Assert.Contains("already installed", again.Message);

        await File.WriteAllTextAsync(path, Hello.Replace("1.0.0", "0.9.0"));
        var outdated = (await catalog.ListAsync()).Plugins.Single(p => p.Name == "hello");
        Assert.Equal("0.9.0", outdated.InstalledVersion);
        Assert.True(outdated.UpdateAvailable);

        await catalog.InstallAsync(Repo, "hello", replace: true);
        Assert.Equal(Hello, await File.ReadAllTextAsync(path));

        // A newer or same version installed (e.g. edited here) isn't out of date, even though the files differ.
        await File.WriteAllTextAsync(path, Hello.Replace("1.0.0", "1.1.0"));
        var newer = (await catalog.ListAsync()).Plugins.Single(p => p.Name == "hello");
        Assert.Equal("1.1.0", newer.InstalledVersion);
        Assert.False(newer.UpdateAvailable);

        await File.WriteAllTextAsync(path, Hello + "\n// edited\n");
        Assert.False((await catalog.ListAsync()).Plugins.Single(p => p.Name == "hello").UpdateAvailable);
    }

    [Theory]
    [InlineData("0.2.3", "0.2.2", 1)]
    [InlineData("0.2.2", "0.2.3", -1)]
    [InlineData("0.10.0", "0.9.9", 1)]
    [InlineData("1.0", "1.0.0", 0)]
    [InlineData("v1.2.0", "1.2.0", 0)]
    [InlineData("1.0.0", "1.0.0-beta", 1)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.10", -1)]
    [InlineData("1.0.0-alpha", "1.0.0-beta", -1)]
    [InlineData("1.0.0+build.5", "1.0.0", 0)]
    public void Versions_compare_by_their_numbers(string a, string b, int expected) =>
        Assert.Equal(expected, Math.Sign(PluginCatalog.CompareVersions(a, b)!.Value));

    [Fact]
    public void Without_comparable_versions_an_update_is_a_different_file()
    {
        Assert.Null(PluginCatalog.CompareVersions("latest", "1.0.0"));
        Assert.Null(PluginCatalog.CompareVersions(null, "1.0.0"));
        Assert.True(PluginCatalog.IsUpdate(null, "a", "1.0.0", "b"));
        Assert.False(PluginCatalog.IsUpdate(null, "a\r\n", null, "a"));
        Assert.True(PluginCatalog.IsUpdate("1.0.0", "a", "1.0.1", "a"));
        Assert.False(PluginCatalog.IsUpdate("0.2.3", "a", "0.2.2", "b"));
    }

    [Fact]
    public async Task Unknown_plugins_are_refused()
    {
        var error = await Assert.ThrowsAsync<PluginCatalogException>(() => Catalog().InstallAsync(Repo, "two", replace: false));
        Assert.Contains("no plugin called two", error.Message);
    }

    [Fact]
    public async Task Results_are_cached_until_refreshed()
    {
        var catalog = Catalog();
        await catalog.ListAsync();
        var requests = _github.Requests;
        await catalog.ListAsync();
        Assert.Equal(requests, _github.Requests);

        await catalog.ListAsync(refresh: true);
        Assert.True(_github.Requests > requests);
    }

    [Fact]
    public async Task An_empty_repository_has_no_plugins_and_a_missing_one_an_error()
    {
        _github.Empty("someone/empty");
        var result = await Catalog("someone/empty", "someone/missing", "not a repo", "https://github.com/someone/empty/").ListAsync();

        Assert.Empty(result.Plugins);
        Assert.Collection(result.Repositories,
            r => Assert.True(r.Name == "someone/empty" && r.Error is null && r.Commit is null),
            r => Assert.True(r.Name == "someone/missing" && r.Error!.Contains("no repository someone/missing")),
            r => Assert.Contains("isn't a repository", r.Error));
    }

    [Fact]
    public async Task A_folder_on_this_computer_is_read_from_disk()
    {
        var root = Path.Combine(_workspace.Root, "checkout");
        Directory.CreateDirectory(Path.Combine(root, "hello"));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        Directory.CreateDirectory(Path.Combine(root, "notes"));
        await File.WriteAllTextAsync(Path.Combine(root, "hello", "hello.cs"), Hello);
        await File.WriteAllTextAsync(Path.Combine(root, "hello", "README.md"), HelloReadme);
        await File.WriteAllTextAsync(Path.Combine(root, ".git", "x.cs"), "class X {}");
        await File.WriteAllTextAsync(Path.Combine(root, "notes", "notes.md"), "# Notes");
        var catalog = Catalog(root + Path.DirectorySeparatorChar);

        var result = await catalog.ListAsync();

        var repository = Assert.Single(result.Repositories);
        Assert.Equal(root, repository.Name);
        Assert.Null(repository.Error);
        var hello = Assert.Single(result.Plugins);
        Assert.Equal(("hello", "1.0.0", root, Path.Combine(root, "hello")), (hello.Name, hello.Version, hello.Repository, hello.Url));
        Assert.Equal("Greets people by name, see the docs. Works offline.", hello.Summary);
        Assert.Equal(0, _github.Requests);

        await catalog.InstallAsync(root, "hello", replace: false);
        Assert.Equal(Hello, await File.ReadAllTextAsync(Path.Combine(_workspace.Plugins, "hello.cs")));
    }

    [Theory]
    [InlineData("owner/repo", "owner/repo")]
    [InlineData("owner/repo@dev", "owner/repo")]
    [InlineData("https://github.com/owner/repo", "owner/repo")]
    [InlineData("https://github.com/owner/repo.git", "owner/repo")]
    [InlineData("https://github.com/owner/repo/tree/release/1.0", "owner/repo")]
    public void Repositories_can_be_named_several_ways(string value, string name) =>
        Assert.Equal([name], new PluginCatalog([value], _workspace.Manager()).Repositories);

    [Theory]
    [InlineData("", true)]
    [InlineData("greets", true)]
    [InlineData("HUMANIZER offline", true)]
    [InlineData("greeter", true)]
    [InlineData("hello world", true)]
    [InlineData("hello video", false)]
    public async Task Search_needs_every_word(string query, bool matches)
    {
        var hello = (await Catalog().ListAsync()).Plugins.Single(p => p.Name == "hello");
        Assert.Equal(matches, PluginCatalog.Matches(hello, query));
    }

    [Theory]
    [InlineData("ssh-command", "Ssh Command")]
    [InlineData("yt_dlp.tools", "Yt Dlp Tools")]
    [InlineData("llm", "Llm")]
    public void A_new_plugin_starts_with_a_title_from_its_name(string name, string title)
    {
        Assert.Equal(title, PluginSource.TitleFrom(name));
        Assert.Contains($"#:property Title={title}", _workspace.Manager().Template(name));
    }

    [Fact]
    public void The_title_is_read_and_trimmed_and_empty_means_none()
    {
        Assert.Equal("SSH Command", PluginSource.Parse("ssh", "ssh.cs", "#:property Title=  SSH Command \nclass A {}").Title);
        Assert.Null(PluginSource.Parse("ssh", "ssh.cs", "#:property Title=\nclass A {}").Title);
        Assert.Null(PluginSource.Parse("ssh", "ssh.cs", "class A {}").Title);
    }

    /// <summary>The bits of GitHub the catalog uses: latest commit, the tree, and raw files.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _responses = [];

        public int Requests { get; private set; }

        public void Tree(string repo, string commit, params string[] files)
        {
            _responses[$"https://api.github.com/repos/{repo}/commits/HEAD"] = (HttpStatusCode.OK, commit);
            var entries = files.Select(f => $$"""{"path":"{{f}}","type":"blob"}""")
                .Concat(files.Where(f => f.Contains('/')).Select(f => f[..f.LastIndexOf('/')]).Distinct().Select(d => $$"""{"path":"{{d}}","type":"tree"}"""));
            _responses[$"https://api.github.com/repos/{repo}/git/trees/{commit}?recursive=1"] =
                (HttpStatusCode.OK, $$"""{"sha":"x","tree":[{{string.Join(',', entries)}}],"truncated":false}""");
        }

        public void File(string repo, string commit, string path, string text) =>
            _responses[$"https://raw.githubusercontent.com/{repo}/{commit}/{path}"] = (HttpStatusCode.OK, text);

        public void Empty(string repo) =>
            _responses[$"https://api.github.com/repos/{repo}/commits/HEAD"] = (HttpStatusCode.Conflict, """{"message":"Git Repository is empty."}""");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var (status, body) = _responses.GetValueOrDefault(request.RequestUri!.AbsoluteUri, (HttpStatusCode.NotFound, """{"message":"Not Found"}"""));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8) });
        }
    }
}
