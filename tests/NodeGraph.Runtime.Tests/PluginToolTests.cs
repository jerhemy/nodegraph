using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using NodeGraph.Abstractions;
using NodeGraph.Runtime.Plugins;

namespace NodeGraph.Runtime.Tests;

public sealed class ToolDirectiveTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void Tool_lines_are_parsed_per_platform_and_hidden_from_the_build()
    {
        var text = $"""
            #:package NodeGraph.Abstractions@0.1.0
            #:tool ffmpeg@7.1 linux-x64 https://example.com/ffmpeg-linux.tar.xz sha256:{Hash.ToUpperInvariant()} ffmpeg-7.1/bin/ffmpeg
            #:tool ffmpeg@7.1 win-x64 https://example.com/ffmpeg-win.zip sha256:{Hash} bin/ffmpeg.exe
            #:tool helper@1.0 any https://example.com/helper.sh sha256:{Hash}
            using NodeGraph.Abstractions;
            """;

        var source = PluginSource.Parse("media", "media.cs", text);

        Assert.Empty(source.Problems);
        Assert.Equal(3, source.Tools.Count);
        var linux = source.ToolsFor("linux-x64");
        Assert.Equal(["ffmpeg", "helper"], linux.Select(t => t.Name));
        Assert.Equal("ffmpeg-7.1/bin/ffmpeg", linux[0].Executable);
        Assert.Equal(Hash, linux[0].Sha256);
        Assert.Equal(["helper"], source.ToolsFor("osx-arm64").Select(t => t.Name));

        // The dotnet CLI rejects directives it doesn't know: the build sees them commented out, on the same lines.
        var built = source.BuildText.Split('\n');
        Assert.StartsWith("// #:tool ffmpeg@7.1 linux-x64", built[1]);
        Assert.Equal(text.Split('\n').Length, built.Length);
    }

    [Theory]
    [InlineData("#:tool ffmpeg linux-x64 https://e.com/f.zip sha256:" + Hash, "exact version")]
    [InlineData("#:tool ffmpeg@7 beos https://e.com/f.zip sha256:" + Hash, "isn't a platform")]
    [InlineData("#:tool ffmpeg@7 linux-x64 http://e.com/f.zip sha256:" + Hash, "https://")]
    [InlineData("#:tool ffmpeg@7 linux-x64 https://e.com/f.zip md5:abc", "sha256")]
    [InlineData("#:tool ffmpeg@7 linux-x64 https://e.com/f.zip sha256:" + Hash + " ../../etc/passwd", "inside the download")]
    [InlineData("#:tool ffmpeg@7 linux-x64 https://e.com/f.zip", "needs a name@version")]
    public void Bad_tool_lines_are_reported(string line, string expected)
    {
        var source = PluginSource.Parse("media", "media.cs", line + "\nusing System;\n");

        var problem = Assert.Single(source.Problems);
        Assert.Contains(expected, problem.Message);
        Assert.Equal(1, problem.Line);
    }

    [Fact]
    public void A_tool_has_one_version_and_one_line_per_platform()
    {
        var source = PluginSource.Parse("media", "media.cs", $"""
            #:tool ffmpeg@7.1 linux-x64 https://e.com/a.zip sha256:{Hash}
            #:tool ffmpeg@7.1 linux-x64 https://e.com/b.zip sha256:{Hash}
            #:tool ffmpeg@7.0 win-x64 https://e.com/c.zip sha256:{Hash}
            """);

        Assert.Equal(2, source.Problems.Count);
        Assert.Contains("already has a linux-x64 line", source.Problems[0].Message);
        Assert.Contains("same version", source.Problems[1].Message);
    }

    [Fact]
    public void Approval_is_for_the_exact_download()
    {
        using var workspace = new SamplePlugins.Workspace();
        var approvals = new PluginApprovals(Path.Combine(workspace.Data, "plugin-approvals.json"));
        var tool = new ToolRequest("ffmpeg", "7.1", "linux-x64", "https://e.com/a.zip", Hash, null);
        approvals.Approve([new PackageRequest("Humanizer.Core", "2.14.1")], [tool]);

        Assert.True(approvals.IsApproved(tool));
        Assert.False(approvals.IsApproved(tool with { Sha256 = new string('b', 64) }));
        Assert.False(approvals.IsApproved(tool with { Url = "https://e.com/other.zip" }));
        Assert.True(approvals.IsApproved(new PackageRequest("Humanizer.Core", "2.14.1")));
    }
}

public sealed class PluginToolStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nodegraph-tools-").FullName;
    private readonly FakeDownloads _downloads = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task A_single_file_download_is_checked_and_kept_under_its_name()
    {
        var store = Store();
        var tool = _downloads.Add("https://example.com/v1/runme", Encoding.UTF8.GetBytes("#!/bin/sh\necho hi\n"), "runme", "1.0");

        var paths = await store.EnsureAsync("media", [tool], null, CancellationToken.None);

        var path = paths["runme"];
        Assert.Equal("runme", Path.GetFileName(path));
        Assert.StartsWith(Path.Combine(store.Directory, "media", "runme"), path);
        Assert.Equal("#!/bin/sh\necho hi\n", await File.ReadAllTextAsync(path));
        Assert.Equal(path, store.Installed("media", tool));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute));
        }

        // Already here: no second download.
        await store.EnsureAsync("media", [tool], null, CancellationToken.None);
        Assert.Equal(1, _downloads.Requests);
    }

    [Fact]
    public async Task A_download_with_the_wrong_hash_is_refused_and_deleted()
    {
        var store = Store();
        var tool = _downloads.Add("https://example.com/evil", [1, 2, 3], "evil", "1.0") with { Sha256 = new string('0', 64) };

        var error = await Assert.ThrowsAsync<PluginToolException>(() => store.EnsureAsync("media", [tool], null, CancellationToken.None));

        Assert.Contains("isn't the file the plugin pinned", error.Message);
        Assert.Null(store.Installed("media", tool));
        Assert.Empty(Directory.EnumerateFiles(store.Directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Archives_are_unpacked_and_the_named_program_returned()
    {
        var store = Store();
        var zip = _downloads.Add("https://example.com/ffmpeg.zip", Zip(("ffmpeg-7/bin/ffmpeg.exe", "exe"), ("ffmpeg-7/bin/ffprobe.exe", "probe")), "ffmpeg", "7")
            with { Executable = "ffmpeg-7/bin/ffmpeg.exe" };
        var tar = _downloads.Add("https://example.com/deno.tar.gz", TarGz(("deno", "deno")), "deno", "2");

        var paths = await store.EnsureAsync("media", [zip, tar], null, CancellationToken.None);

        Assert.Equal("exe", await File.ReadAllTextAsync(paths["ffmpeg"]));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(paths["ffmpeg"])!, "ffprobe.exe")));
        Assert.True(Directory.Exists(paths["deno"]), "an archive with no program named resolves to its folder");
        Assert.Equal("deno", await File.ReadAllTextAsync(Path.Combine(paths["deno"], "deno")));
    }

    [Fact]
    public async Task A_missing_program_inside_the_archive_is_an_error()
    {
        var store = Store();
        var tool = _downloads.Add("https://example.com/x.zip", Zip(("bin/other", "x")), "x", "1") with { Executable = "bin/x" };

        var error = await Assert.ThrowsAsync<PluginToolException>(() => store.EnsureAsync("media", [tool], null, CancellationToken.None));

        Assert.Contains("has no 'bin/x'", error.Message);
        Assert.Empty(Directory.EnumerateFiles(store.Directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Old_versions_are_cleaned_and_a_removed_plugin_takes_its_tools_along()
    {
        var store = Store();
        var v1 = _downloads.Add("https://example.com/v1/tool", [1], "tool", "1");
        var v2 = _downloads.Add("https://example.com/v2/tool", [2], "tool", "2");
        var other = _downloads.Add("https://example.com/other", [3], "other", "1");
        await store.EnsureAsync("media", [v1, other], null, CancellationToken.None);
        await store.EnsureAsync("media", [v2], null, CancellationToken.None);
        await store.EnsureAsync("keep", [v1], null, CancellationToken.None);

        store.Clean("media", [v2]);

        Assert.Null(store.Installed("media", v1));
        Assert.Null(store.Installed("media", other));
        Assert.NotNull(store.Installed("media", v2));
        Assert.NotNull(store.Installed("keep", v1));

        Assert.True(store.Remove("media"));
        Assert.False(Directory.Exists(Path.Combine(store.Directory, "media")));

        store.RemoveOrphans(["something-else"]);
        Assert.False(Directory.Exists(Path.Combine(store.Directory, "keep")));
    }

    [Fact]
    public async Task A_dropped_download_is_tried_again()
    {
        var store = Store();
        var tool = _downloads.Add("https://example.com/flaky", Encoding.UTF8.GetBytes(new string('x', 200_000)), "flaky", "1.0");
        _downloads.Drops = 2;
        var progress = new List<string>();

        var paths = await store.EnsureAsync("media", [tool], progress.Add, CancellationToken.None);

        Assert.Equal(200_000, new FileInfo(paths["flaky"]).Length);
        Assert.Equal(3, _downloads.Requests);
        Assert.Contains(progress, p => p.Contains("trying again (3 of 3)"));
    }

    [Fact]
    public async Task A_download_that_keeps_dropping_fails_after_three_tries()
    {
        var store = Store();
        var tool = _downloads.Add("https://example.com/broken", new byte[200_000], "broken", "1.0");
        _downloads.Drops = int.MaxValue;

        var error = await Assert.ThrowsAsync<PluginToolException>(() => store.EnsureAsync("media", [tool], null, CancellationToken.None));

        Assert.Contains("3 tries", error.Message);
        Assert.Equal(3, _downloads.Requests);
        Assert.Empty(Directory.EnumerateFiles(store.Directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_missing_download_is_not_tried_again()
    {
        var store = Store();
        var tool = new ToolRequest("gone", "1.0", PluginToolStore.CurrentPlatform, "https://example.com/gone", new string('a', 64), null);

        var error = await Assert.ThrowsAsync<PluginToolException>(() => store.EnsureAsync("media", [tool], null, CancellationToken.None));

        Assert.Contains("404", error.Message);
        Assert.Equal(1, _downloads.Requests);
    }

    private PluginToolStore Store() => new(Path.Combine(_root, "plugin-tools"), new HttpClient(_downloads)) { RetryDelay = TimeSpan.Zero };

    private static byte[] Zip(params (string Path, string Text)[] files)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }
        }

        return memory.ToArray();
    }

    private static byte[] TarGz(params (string Path, string Text)[] files)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            foreach (var (path, text) in files)
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            }
        }

        return memory.ToArray();
    }
}

public sealed class PluginToolLifecycleTests
{
    private const string Hash = "0000000000000000000000000000000000000000000000000000000000000000";

    [Fact]
    public async Task Tools_need_approval_are_downloaded_for_the_plugin_and_deleted_with_it()
    {
        using var workspace = new SamplePlugins.Workspace();
        var downloads = new FakeDownloads();
        var tool = downloads.Add("https://tools.example.com/hello-1.0.txt", Encoding.UTF8.GetBytes("hello tool"), "hello", "1.0");
        var platform = PluginToolStore.CurrentPlatform;
        var source = $$"""
            #:package NodeGraph.Abstractions@0.1.0
            #:tool hello@1.0 {{platform}} {{tool.Url}} sha256:{{tool.Sha256}}
            #:tool hello@1.0 any https://tools.example.com/other.txt sha256:{{Hash}}
            #:tool elsewhere@1.0 {{(platform == "win-arm64" ? "osx-x64" : "win-arm64")}} https://tools.example.com/e.txt sha256:{{Hash}}
            #:property Version=1.0.0
            using NodeGraph.Abstractions;

            namespace Samples;

            [Node("sample.tooled", "Tooled")]
            public sealed partial class TooledNode : NodeBase
            {
                [Output("Path")]
                public partial string Path { get; set; }

                public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
                {
                    Path = ToolPath("hello") ?? "";
                    return ValueTask.CompletedTask;
                }
            }
            """;
        var file = workspace.Write("tooled", source);
        var store = new PluginToolStore(Path.Combine(workspace.Data, "plugin-tools"), new HttpClient(downloads));
        using var manager = new PluginManager(workspace.Plugins, workspace.Builder(),
            new PluginApprovals(Path.Combine(workspace.Data, "plugin-approvals.json")), workspace.Registry) { Tools = store };

        manager.LoadAll();
        var waiting = manager.Get("tooled")!;
        Assert.Equal("needsApproval", waiting.State);
        Assert.Contains("hello 1.0 (from tools.example.com)", waiting.Message);
        var status = Assert.Single(waiting.Tools);
        Assert.Equal(platform, status.Platform);
        Assert.False(status.Approved);
        Assert.Equal(["elsewhere"], waiting.UnavailableTools);
        Assert.Equal(0, downloads.Requests);

        manager.StartWatching(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        manager.Approve("tooled");
        var loaded = await WaitFor(manager, "tooled", s => s.State is "loaded" or "failed");
        Assert.True(loaded.State == "loaded", loaded.Message + string.Join("; ", loaded.Diagnostics));
        Assert.True(Assert.Single(loaded.Tools).Downloaded);

        var assembly = workspace.Registry.FindRegistration("sample.tooled", 1)!.NodeType.Assembly;
        var path = PluginTools.Find(assembly, "hello");
        Assert.NotNull(path);
        Assert.Equal("hello tool", await File.ReadAllTextAsync(path));
        Assert.Null(PluginTools.Find(assembly, "elsewhere"));

        File.Delete(file);
        await WaitUntil(() => manager.Get("tooled") is null);
        Assert.False(Directory.Exists(Path.Combine(store.Directory, "tooled")));
    }

    private static async Task<PluginStatus> WaitFor(PluginManager manager, string name, Func<PluginStatus, bool> done)
    {
        for (var i = 0; i < 600; i++)
        {
            if (manager.Get(name) is { } status && done(status))
            {
                return status;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"{name}: {manager.Get(name)?.State} {manager.Get(name)?.Message}");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(100);
        }

        Assert.True(condition());
    }
}

/// <summary>Serves fixed bytes for known URLs, standing in for the internet.</summary>
internal sealed class FakeDownloads : HttpMessageHandler
{
    private readonly Dictionary<string, byte[]> _files = [];

    public int Requests { get; private set; }

    /// <summary>How many of the next downloads lose the connection partway through.</summary>
    public int Drops { get; set; }

    public ToolRequest Add(string url, byte[] content, string name, string version)
    {
        _files[url] = content;
        return new ToolRequest(name, version, PluginToolStore.CurrentPlatform, url, Convert.ToHexStringLower(SHA256.HashData(content)), null);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        if (!_files.TryGetValue(request.RequestUri!.AbsoluteUri, out var content))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        if (Drops > 0)
        {
            Drops--;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new DroppingStream(content)) });
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
    }

    // Sends the first half, then fails the way a dropped connection does.
    private sealed class DroppingStream(byte[] content) : MemoryStream(content, 0, content.Length / 2)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, count) is > 0 and var read ? read : throw Dropped();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            await base.ReadAsync(buffer, cancellationToken) is > 0 and var read ? read : throw Dropped();

        private static IOException Dropped() => new("Received an unexpected EOF or 0 bytes from the transport stream.");
    }
}
