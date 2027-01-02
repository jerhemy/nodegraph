using System.Runtime.Loader;
using NodeGraph.Abstractions;
using NodeGraph.Runtime.Plugins;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime.Tests;

/// <summary>A small single-file plugin, used by the build tests.</summary>
internal static class SamplePlugins
{
    public const string Shout = """
        // A test plugin.
        #:package NodeGraph.Abstractions@0.1.0
        #:property Version=1.2.3
        #:property Description=Upper-cases text.

        using NodeGraph.Abstractions;

        namespace Samples;

        [Node("sample.shout", "Shout", Category = "Text")]
        public sealed partial class ShoutNode : NodeBase
        {
            [Input("Text", Required = true)]
            public partial string Text { get; set; }

            [Output("Text")]
            public partial string Result { get; set; }

            public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
            {
                Result = Text.ToUpperInvariant() + "!";
                return ValueTask.CompletedTask;
            }
        }
        """;

    /// <summary>A temp folder with a plugins folder and a data folder, deleted on dispose (best effort).</summary>
    public sealed class Workspace : IDisposable
    {
        public Workspace()
        {
            Root = Directory.CreateTempSubdirectory("nodegraph-plugins-").FullName;
            Directory.CreateDirectory(Plugins);
        }

        public string Root { get; }

        public string Plugins => Path.Combine(Root, "plugins");

        public string Data => Path.Combine(Root, "data");

        public string Write(string name, string text)
        {
            var path = Path.Combine(Plugins, name + ".cs");
            File.WriteAllText(path, text);
            return path;
        }

        public FilePluginBuilder Builder() => new(new PluginBuilderOptions
        {
            BuildDirectory = Path.Combine(Data, "plugin-builds"),
            Sdk = PluginSdk.FromHost(),
        });

        public NodeTypeRegistry Registry { get; } = new([]);

        public PluginManager Manager(NodeTypeRegistry? registry = null) =>
            new(Plugins, Builder(), new PluginApprovals(Path.Combine(Data, "plugin-approvals.json")), registry ?? Registry);

        public void Dispose()
        {
            // Loaded plugin assemblies stay locked until the test process exits.
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

public sealed class PluginSourceTests
{
    [Fact]
    public void Directives_are_the_manifest()
    {
        var source = PluginSource.Parse("shout", "shout.cs", SamplePlugins.Shout);

        Assert.Empty(source.Problems);
        Assert.Equal("0.1.0", source.SdkVersion);
        Assert.Empty(source.Packages); // the SDK package is provided by the server
        Assert.Equal("1.2.3", source.Version);
        Assert.Equal("Upper-cases text.", source.Description);

        // The SDK directive is commented out on the same line, so compiler line numbers still match the file.
        var lines = source.BuildText.Split('\n');
        Assert.Equal(SamplePlugins.Shout.Split('\n').Length, lines.Length);
        Assert.StartsWith("// #:package NodeGraph.Abstractions@0.1.0", lines[1]);
    }

    [Theory]
    [InlineData("#:package SSH.NET", "needs an exact version", 1)]
    [InlineData("#:project ../other.csproj", "'#:project' isn't supported", 1)]
    [InlineData("#:property OutputType=Exe", "'OutputType' is set by the NodeGraph server", 1)]
    [InlineData("#:sdk Microsoft.NET.Sdk.Web", "'#:sdk Microsoft.NET.Sdk.Web' isn't supported", 1)]
    [InlineData("#:nonsense", "Unknown directive '#:nonsense'", 1)]
    [InlineData("class A {}\n#:package X@1.0.0", "must come before any code", 2)]
    public void Bad_directives_are_reported_with_their_line(string text, string message, int line)
    {
        var problem = Assert.Single(PluginSource.Parse("p", "p.cs", text).Problems);
        Assert.Contains(message, problem.Message);
        Assert.Equal(line, problem.Line);
    }

    [Fact]
    public void Packages_and_versions_are_read()
    {
        var source = PluginSource.Parse("p", "p.cs", "#!/usr/bin/env dotnet\n#:package SSH.NET@2026.0.0\n#:package Humanizer.Core@2.14.1\nclass A {}");
        Assert.Equal([new PackageRequest("SSH.NET", "2026.0.0"), new PackageRequest("Humanizer.Core", "2.14.1")], source.Packages);
    }

    [Fact]
    public void Approvals_match_exact_versions_and_patterns()
    {
        using var workspace = new SamplePlugins.Workspace();
        var approvals = new PluginApprovals(Path.Combine(workspace.Data, "approvals.json"));
        var ssh = new PackageRequest("SSH.NET", "2026.0.0");
        Assert.False(approvals.IsApproved(ssh));

        approvals.Approve([ssh]);
        Assert.True(approvals.IsApproved(ssh));
        Assert.True(approvals.IsApproved(new PackageRequest("ssh.net", "2026.0.0")));
        Assert.False(approvals.IsApproved(new PackageRequest("SSH.NET", "2026.0.1")));

        File.WriteAllText(approvals.Path, """{ "packages": [ { "id": "SSH.NET", "version": "2026.*" }, { "id": "Anything", "version": "*" } ] }""");
        Assert.True(approvals.IsApproved(new PackageRequest("SSH.NET", "2026.0.1")));
        Assert.False(approvals.IsApproved(new PackageRequest("SSH.NET", "2027.0.0")));
        Assert.True(approvals.IsApproved(new PackageRequest("Anything", "9.9.9")));
    }

    [Fact]
    public void Registry_swaps_sources_and_refuses_takeovers()
    {
        var registry = new NodeTypeRegistry([typeof(NodeGraph.Nodes.Core.IfNode).Assembly]);
        var http = registry.FindRegistration("http.request", 1)!;
        var builtIns = registry.All.Count();
        Assert.NotNull(registry.FindCredentialType("http.basic"));

        // A plugin can't take over a node type another source provides.
        var conflicts = registry.ReplaceSource("plugin x.cs", [http with { Descriptor = http.Descriptor with { DisplayName = "Hijacked" } }]);
        Assert.Contains("http.request@1 is already provided by built-in", Assert.Single(conflicts));
        Assert.Equal("HTTP Request", registry.Find("http.request", 1)!.DisplayName);

        // Add, replace, remove.
        var custom = http with { Descriptor = http.Descriptor with { Type = "custom.fetch", DisplayName = "Fetch" } };
        var version = registry.Version;
        registry.ReplaceSource("plugin x.cs", [custom]);
        Assert.Equal("Fetch", registry.Find("custom.fetch", 1)!.DisplayName);
        Assert.Equal(builtIns + 1, registry.All.Count());
        registry.ReplaceSource("plugin x.cs", [custom with { Descriptor = custom.Descriptor with { DisplayName = "Fetch 2" } }]);
        Assert.Equal("Fetch 2", registry.Find("custom.fetch", 1)!.DisplayName);
        registry.RemoveSource("plugin x.cs");
        Assert.Null(registry.Find("custom.fetch", 1));
        Assert.Equal(version + 3, registry.Version);

        // Credential types follow the nodes that use them.
        registry.RemoveSource(NodeTypeRegistry.BuiltInSource);
        Assert.Null(registry.FindCredentialType("http.basic"));
    }

    [Fact]
    public void Sdk_compatibility_follows_semantic_versions()
    {
        var sdk = PluginSdk.FromHost() with { SdkVersion = "0.1.4" };
        Assert.True(sdk.IsCompatible("0.1.0"));
        Assert.True(sdk.IsCompatible("0.1.4"));
        Assert.False(sdk.IsCompatible("0.1.5")); // needs a newer SDK
        Assert.False(sdk.IsCompatible("0.2.0")); // 0.x: minor versions are breaking
        Assert.True((sdk with { SdkVersion = "1.3.0" }).IsCompatible("1.0.0"));
        Assert.False((sdk with { SdkVersion = "2.0.0" }).IsCompatible("1.0.0"));
    }
}

/// <summary>These tests run real <c>dotnet build</c>s of single-file plugins.</summary>
public sealed class PluginBuildTests
{
    [Fact]
    public async Task A_single_file_plugin_builds_against_the_host_sdk_and_loads_isolated()
    {
        using var workspace = new SamplePlugins.Workspace();
        var path = workspace.Write("shout", SamplePlugins.Shout);
        var builder = workspace.Builder();
        var source = PluginSource.Read(path);

        var build = await builder.BuildAsync(source, refreshLock: false, CancellationToken.None);

        Assert.True(build.Succeeded, string.Join("\n", build.Diagnostics) + "\n" + build.LogTail);
        var files = Directory.GetFiles(build.OutputPath!).Select(Path.GetFileName).ToList();
        Assert.Contains("NodeGraph.Plugin.shout.dll", files);
        Assert.DoesNotContain("NodeGraph.Abstractions.dll", files); // shared from the host, never shipped
        Assert.Contains(build.Resolved, r => r.Kind == "host" && r.Id == "Microsoft.Extensions.Logging.Abstractions");

        var (assembly, info, context) = PluginLoader.LoadFolder("shout", build.OutputPath!);
        Assert.True(info.Loaded, info.Error);
        Assert.Same(context, AssemblyLoadContext.GetLoadContext(assembly!));

        // Held, the context survives garbage collections and can still load the plugin's dependencies later (an
        // unreferenced collectible context is finalized, which starts unloading it).
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Same(assembly, context!.LoadFromAssemblyPath(info.Path));
        Assert.Equal("1.2.3", info.Version);
        Assert.Equal(["sample.shout@1"], info.NodeTypes);
        Assert.NotSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(assembly!));
        Assert.True(typeof(INode).IsAssignableFrom(new NodeTypeRegistry([assembly!]).FindRegistration("sample.shout", 1)!.NodeType));

        // Unchanged source: the build is reused.
        Assert.Equal(build.SourceHash, builder.Cached(source)?.SourceHash);
        Assert.Null(builder.Cached(PluginSource.Parse("shout", path, SamplePlugins.Shout + "\n// edited")));
    }

    [Fact]
    public async Task Compile_errors_point_at_lines_in_the_plugin_file()
    {
        using var workspace = new SamplePlugins.Workspace();
        var broken = SamplePlugins.Shout.Replace("Result = Text.ToUpperInvariant() + \"!\";", "Result = Text.NoSuchMethod();");
        var path = workspace.Write("shout", broken);

        var build = await workspace.Builder().BuildAsync(PluginSource.Read(path), refreshLock: false, CancellationToken.None);

        Assert.False(build.Succeeded);
        var error = Assert.Single(build.Diagnostics, d => d.Severity == "error");
        Assert.Equal("CS1061", error.Code);
        var expectedLine = Array.FindIndex(broken.Split('\n'), l => l.Contains("NoSuchMethod")) + 1;
        Assert.Equal(expectedLine, error.Line);
        Assert.Contains("NoSuchMethod", error.Message);
    }

    [Fact]
    public async Task Plugins_with_unapproved_packages_wait_and_approval_builds_them()
    {
        using var workspace = new SamplePlugins.Workspace();
        workspace.Write("humanize", SamplePlugins.Shout
            .Replace("#:property Version=1.2.3", "#:package Humanizer.Core@2.14.1\n#:property Version=1.2.3")
            .Replace("sample.shout", "sample.humanize")
            .Replace("Text.ToUpperInvariant() + \"!\"", "Humanizer.StringHumanizeExtensions.Humanize(Text)"));
        using var manager = workspace.Manager();

        manager.LoadAll();
        var waiting = manager.Get("humanize")!;
        Assert.Equal("needsApproval", waiting.State); // nothing built: the package isn't approved
        Assert.Equal([new PackageStatus("Humanizer.Core", "2.14.1", false)], waiting.Packages);
        Assert.False(Directory.Exists(Path.Combine(workspace.Data, "plugin-builds", "humanize", "builds")));
        Assert.Null(workspace.Registry.Find("sample.humanize", 1));

        // Approving builds and loads it while running.
        manager.StartWatching(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        manager.Approve("humanize");
        var status = await WaitFor(manager, "humanize", s => s.State is not ("building" or "needsApproval"));

        Assert.Equal("loaded", status.State);
        Assert.Contains("sample.humanize@1", status.NodeTypes);
        Assert.Contains(status.Resolved, r => r.Id == "Humanizer.Core" && r.Version == "2.14.1" && r.Kind == "direct");
        Assert.True(File.Exists(Path.Combine(workspace.Data, "plugin-builds", "humanize", "packages.lock.json")));
        var registration = workspace.Registry.FindRegistration("sample.humanize", 1)!;
        Assert.Equal("NodeGraph.Plugin.humanize", registration.NodeType.Assembly.GetName().Name);
        Assert.Equal("plugin humanize.cs", workspace.Registry.SourceOf("sample.humanize", 1));
    }

    [Fact]
    public async Task Plugin_files_are_added_updated_and_removed_while_running()
    {
        using var workspace = new SamplePlugins.Workspace();
        using var manager = workspace.Manager();
        manager.LoadAll();
        manager.StartWatching(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var registry = workspace.Registry;

        // Add.
        var path = workspace.Write("shout", SamplePlugins.Shout);
        await WaitFor(manager, "shout", s => s.State == "loaded");
        var first = registry.FindRegistration("sample.shout", 1)!;
        Assert.Equal("Shout", first.Descriptor.DisplayName);

        // Update: a new version replaces the old one's node types.
        File.WriteAllText(path, SamplePlugins.Shout.Replace("Version=1.2.3", "Version=1.2.4").Replace("\"Shout\"", "\"Shout louder\""));
        var updated = await WaitFor(manager, "shout", s => s is { State: "loaded", Version: "1.2.4" });
        var second = registry.FindRegistration("sample.shout", 1)!;
        Assert.Equal("Shout louder", second.Descriptor.DisplayName);
        Assert.NotSame(first.NodeType.Assembly, second.NodeType.Assembly);
        Assert.NotSame(AssemblyLoadContext.GetLoadContext(first.NodeType.Assembly), AssemblyLoadContext.GetLoadContext(second.NodeType.Assembly));
        Assert.NotNull(updated.LoadedAt);

        // A broken edit doesn't take the plugin down: the last good version keeps serving.
        File.WriteAllText(path, SamplePlugins.Shout.Replace("Version=1.2.3", "Version=1.2.5").Replace("Text.ToUpperInvariant()", "Text.Nope()"));
        var broken = await WaitFor(manager, "shout", s => s.State == "failed");
        Assert.Equal("1.2.4", broken.LoadedVersion);
        Assert.Contains("stays loaded", broken.Message);
        Assert.Same(second, registry.FindRegistration("sample.shout", 1));

        // Remove: its node types go away.
        var version = registry.Version;
        File.Delete(path);
        await WaitUntil(() => manager.Get("shout") is null);
        Assert.Null(registry.Find("sample.shout", 1));
        Assert.True(registry.Version > version);
    }

    [Fact]
    public async Task Folder_plugins_load_from_copies_so_they_can_be_replaced_while_running()
    {
        using var workspace = new SamplePlugins.Workspace();
        var builder = workspace.Builder();

        // Two builds of a plugin, as a folder plugin's author would produce them.
        var source = Path.Combine(workspace.Root, "src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "shout.cs"), SamplePlugins.Shout.Replace("sample.shout", "sample.folder"));
        var v1 = await builder.BuildAsync(PluginSource.Read(Path.Combine(source, "shout.cs")), false, CancellationToken.None);
        File.WriteAllText(Path.Combine(source, "shout.cs"), SamplePlugins.Shout.Replace("sample.shout", "sample.folder").Replace("Version=1.2.3", "Version=2.0.0"));
        var v2 = await builder.BuildAsync(PluginSource.Read(Path.Combine(source, "shout.cs")), false, CancellationToken.None);
        Assert.True(v1.Succeeded && v2.Succeeded);

        using var manager = workspace.Manager();
        manager.LoadAll();
        manager.StartWatching(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var folder = Path.Combine(workspace.Plugins, "shouter");

        // Add.
        CopyFolder(v1.OutputPath!, folder);
        var loaded = await WaitFor(manager, "shouter", s => s.State == "loaded");
        Assert.Equal("1.2.3", loaded.Version);
        Assert.StartsWith(manager.ShadowDirectory, workspace.Registry.FindRegistration("sample.folder", 1)!.NodeType.Assembly.Location);

        // Update in place: the originals aren't locked, so they can be overwritten.
        CopyFolder(v2.OutputPath!, folder);
        await WaitFor(manager, "shouter", s => s is { State: "loaded", Version: "2.0.0" });

        // Remove.
        Directory.Delete(folder, recursive: true);
        await WaitUntil(() => manager.Get("shouter") is null);
        Assert.Null(workspace.Registry.Find("sample.folder", 1));
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
            File.SetLastWriteTimeUtc(Path.Combine(to, Path.GetFileName(file)), DateTime.UtcNow);
        }
    }

    internal static async Task WaitUntil(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (!done())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task Incompatible_sdk_versions_are_refused()
    {
        using var workspace = new SamplePlugins.Workspace();
        var path = workspace.Write("future", SamplePlugins.Shout.Replace("NodeGraph.Abstractions@0.1.0", "NodeGraph.Abstractions@9.0.0"));

        var build = await workspace.Builder().BuildAsync(PluginSource.Read(path), refreshLock: false, CancellationToken.None);

        Assert.False(build.Succeeded);
        Assert.Contains("Written for NodeGraph SDK 9.0.0", Assert.Single(build.Diagnostics).Message);
    }

    [Fact]
    public async Task Extra_assemblies_in_a_plugin_folder_do_not_hide_the_plugin()
    {
        using var workspace = new SamplePlugins.Workspace();
        var build = await workspace.Builder().BuildAsync(PluginSource.Read(workspace.Write("shout", SamplePlugins.Shout)), false, CancellationToken.None);
        Assert.True(build.Succeeded);

        // A folder that also holds the SDK and a library, each with a .deps.json (e.g. from a shared output folder).
        var folder = Directory.CreateDirectory(Path.Combine(workspace.Root, "folder-plugin")).FullName;
        foreach (var file in Directory.EnumerateFiles(build.OutputPath!))
        {
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }

        File.Copy(typeof(INode).Assembly.Location, Path.Combine(folder, "NodeGraph.Abstractions.dll"));
        File.WriteAllText(Path.Combine(folder, "NodeGraph.Abstractions.deps.json"), "{}");
        File.Copy(typeof(PluginLoader).Assembly.Location, Path.Combine(folder, "NodeGraph.Workflows.dll"));
        File.WriteAllText(Path.Combine(folder, "NodeGraph.Workflows.deps.json"), "{}");

        var (_, info, _) = PluginLoader.LoadFolder("shout", folder);

        Assert.True(info.Loaded, info.Error);
        Assert.EndsWith("NodeGraph.Plugin.shout.dll", info.Path);
    }

    internal static async Task<PluginStatus> WaitFor(PluginManager manager, string name, Func<PluginStatus, bool> done)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            // Null until the watcher has noticed a new plugin.
            if (manager.Get(name) is { } status && done(status))
            {
                return status;
            }

            await Task.Delay(250);
        }

        var last = manager.Get(name);
        throw new TimeoutException($"Plugin {name} is still {last?.State ?? "unknown"}: {last?.Message} {string.Join("; ", last?.Diagnostics ?? [])}");
    }
}

/// <summary>The plugin repository's ssh.cs, approved and loaded by a running NodeGraph without a restart.</summary>
public sealed class SshPluginTests(RepositoryPluginsFixture nodegraph) : IClassFixture<RepositoryPluginsFixture>
{
    [PluginsRepositoryFact]
    public async Task Ssh_plugin_is_approved_and_loaded_without_a_restart()
    {
        var service = nodegraph.Service;

        // Not approved: not built, and no ssh.command yet.
        Assert.Equal("needsApproval", service.Plugins.Get("ssh")!.State);
        var typesVersion = service.Registry.Version;
        Assert.DoesNotContain(service.NodeTypes(), t => t.Type == "ssh.command");

        // Approving builds and loads it while NodeGraph runs.
        Assert.NotNull(service.Plugins.Approve("ssh"));
        PluginStatus ssh;
        var deadline = DateTime.UtcNow.AddMinutes(3);
        do
        {
            await Task.Delay(250);
            ssh = service.Plugins.Get("ssh")!;
        }
        while (ssh.State is "building" or "needsApproval" && DateTime.UtcNow < deadline);

        Assert.True(ssh.State == "loaded", $"{ssh.State}: {ssh.Message}");
        Assert.True(service.Registry.Version > typesVersion);
        Assert.Contains(service.NodeTypes(), t => t.Type == "ssh.command");
        Assert.Equal("file", ssh.Kind);
        Assert.Equal(["ssh.command@1"], ssh.NodeTypes);
        Assert.Contains(ssh.Resolved, r => r.Id == "BouncyCastle.Cryptography" && r.Kind == "dependency");
        Assert.True(File.Exists(Path.Combine(nodegraph.DataPath, "plugin-builds", "ssh", "packages.lock.json")));

        // The plugin's credential class becomes a form, private key included.
        var login = service.CredentialTypes().Single(t => t.Type == "ssh.login");
        var key = login.Fields.Single(f => f.Name == "privateKey");
        Assert.True(key.Secret && key.Multiline);

        var credential = (await service.CreateCredentialAsync(new Storage.SaveCredentialRequest("Test login", "ssh.login", new()
        {
            ["username"] = "tester",
            ["password"] = "not-a-real-password",
        }))).Id;

        // Nothing listens on port 1: the node fails with a connection error.
        var workflow = NodeGraphFixture.Workflow($$"""
            {
              "name": "SSH",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "ssh", "type": "ssh.command", "name": "Uptime",
                  "parameters": { "timeoutSeconds": 5 },
                  "inputs": { "host": { "value": "127.0.0.1:1" }, "command": { "value": "uptime" } },
                  "credentials": { "login": "{{credential}}" } }
              ],
              "connections": [
                { "id": "c", "from": { "node": "t", "port": "fired" }, "to": { "node": "ssh", "port": "trigger" } }
              ]
            }
            """);

        var run = await nodegraph.RunAsync(workflow);

        var node = run.Nodes["ssh"];
        Assert.Equal(Engine.Runs.NodeRunStatus.Failed, node.Status);
        Assert.StartsWith("Couldn't connect to 127.0.0.1:1", node.Error!.Message);

        // With 'Fail on connection error' off, every host that can't be reached is a result, and the run goes on.
        var list = NodeGraphFixture.Workflow($$$"""
            {
              "name": "SSH list",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start", "parameters": { "testPayload": ["127.0.0.1:1", "127.0.0.1:2"] } },
                { "id": "ssh", "type": "ssh.command", "name": "Uptime",
                  "parameters": { "timeoutSeconds": 5, "failOnConnectionError": false },
                  "inputs": { "host": { "expression": "{{ $json }}" }, "command": { "value": "uptime" } },
                  "credentials": { "login": "{{{credential}}}" } }
              ],
              "connections": [
                { "id": "c", "from": { "node": "t", "port": "fired" }, "to": { "node": "ssh", "port": "trigger" } }
              ]
            }
            """);

        run = await nodegraph.RunAsync(list);

        node = run.Nodes["ssh"];
        Assert.True(node.Status == Engine.Runs.NodeRunStatus.Succeeded, node.Error?.Message);
        var results = node.Outputs!["result"].Select(i => i.Json!).ToList();
        Assert.Equal([1, 2], results.Select(r => r["port"]!.GetValue<int>()));
        Assert.All(results, r =>
        {
            Assert.Equal(-1, r["exitCode"]!.GetValue<int>());
            Assert.StartsWith("Couldn't connect to 127.0.0.1:", r["stderr"]!.GetValue<string>());
            Assert.Null(r["data"]);
        });
    }
}
