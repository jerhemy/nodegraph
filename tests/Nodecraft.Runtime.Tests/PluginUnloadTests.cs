using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Nodecraft.Engine;
using Nodecraft.Engine.Runs;
using Nodecraft.Runtime.Plugins;
using Nodecraft.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nodecraft.Runtime.Tests;

/// <summary>Replaced and removed plugin versions are freed from memory, not just swapped out.</summary>
public sealed class PluginUnloadTests
{
    // Its own record, enum and credential class, so JSON metadata, credential binding and DI all see plugin types.
    internal const string Plugin = """
        #:package Nodecraft.Abstractions@0.1.0
        #:property Version=VERSION

        using Nodecraft.Abstractions;
        using Microsoft.Extensions.Logging;

        namespace Unload;

        public enum Style { Loud, Quiet }

        public sealed record ShoutResult(string Text, int Length, Style Style);

        public sealed class ShoutLogin { public string? Suffix { get; init; } }

        [Node("unload.shout", "Shout", Category = "Text")]
        public sealed partial class ShoutNode : NodeBase
        {
            [Parameter("Style")] public Style Style { get; set; } = Style.Loud;

            [Credential("unload.login")] public ShoutLogin? Login { get; set; }

            [Input("Text", Required = true)] public partial string Text { get; set; }

            [Output("Result")] public partial ShoutResult Result { get; set; }

            public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
            {
                context.Logger.LogInformation("Shouting {Text}", Text);
                var text = (Style == Style.Loud ? Text.ToUpperInvariant() : Text) + (Login?.Suffix ?? "") + "MARK";
                Result = new ShoutResult(text, text.Length, Style);
                return ValueTask.CompletedTask;
            }
        }
        """;

    [Fact]
    public async Task Replaced_and_removed_versions_are_freed_after_they_ran()
    {
        // Freeing depends on System.Text.Json's hot-reload cache handler; fail loudly if a runtime drops it.
        Assert.True(JsonMetadataCaches.Supported);

        using var workspace = new SamplePlugins.Workspace();
        var path = workspace.Write("shout", Source("1.0.0", "v1"));
        var registry = new NodeTypeRegistry([typeof(Nodecraft.Nodes.Core.IfNode).Assembly]);
        using var manager = workspace.Manager(registry);
        manager.LoadAll();
        manager.StartWatching(NullLogger.Instance);
        await using var engine = Engine(registry);

        // v1 runs through the real engine: DI creates the node, credentials and outputs go through JSON.
        Assert.Equal("""{"text":"HELLO-v1","length":8,"style":"loud"}""", await RunAsync(engine));
        var v1 = WeakContext(registry);
        var v1Folder = LoadedFolder(registry);

        // Update: v2 serves, and v1 is freed and its build folder deleted.
        File.WriteAllText(path, Source("1.1.0", "v2"));
        await PluginBuildTests.WaitFor(manager, "shout", s => s is { State: "loaded", Version: "1.1.0" });
        Assert.Equal("""{"text":"HELLO-v2","length":8,"style":"loud"}""", await RunAsync(engine));
        await FreedAsync(manager, v1);
        Assert.False(Directory.Exists(v1Folder), "v1's build folder should be deleted once it's freed.");
        Assert.Empty(manager.Get("shout")!.Retiring);

        // Remove: v2 is freed too.
        var v2 = WeakContext(registry);
        File.Delete(path);
        await PluginBuildTests.WaitUntil(() => manager.Get("shout") is null);
        await FreedAsync(manager, v2);
        Assert.Empty(manager.Retiring);
    }

    [Fact]
    public async Task A_version_stays_in_memory_while_something_still_uses_it()
    {
        using var workspace = new SamplePlugins.Workspace();
        var path = workspace.Write("shout", Source("1.0.0", "v1"));
        using var manager = workspace.Manager();
        manager.LoadAll();
        manager.StartWatching(NullLogger.Instance);

        // Like a run that started on v1 and hasn't finished: it holds v1's node type.
        var holder = new List<object> { workspace.Registry.FindRegistration("unload.shout", 1)!.NodeType };
        var v1 = WeakContext(workspace.Registry);

        File.WriteAllText(path, Source("1.1.0", "v2"));
        await PluginBuildTests.WaitFor(manager, "shout", s => s is { State: "loaded", Version: "1.1.0" });
        manager.CollectRetired();
        Assert.True(v1.IsAlive);
        Assert.Equal("1.0.0", Assert.Single(manager.Get("shout")!.Retiring).Version);

        // When the run is done, v1 goes.
        holder.Clear();
        await FreedAsync(manager, v1);
    }

    private static string Source(string version, string suffix) =>
        Plugin.Replace("VERSION", version).Replace("\"MARK\"", $"\"{suffix}\"");

    private static ServiceProvider Engine(NodeTypeRegistry registry)
    {
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSingleton<ICredentialProvider>(new InMemoryCredentialProvider().Add("c1", new { suffix = "-" }));
        services.AddNodecraftEngine();
        return services.BuildServiceProvider();
    }

    // Runs manual trigger → shout and returns the shout's output JSON. Only strings come back, so nothing here
    // keeps the plugin alive.
    private static async Task<string> RunAsync(ServiceProvider engine)
    {
        var workflow = new WorkflowDefinition
        {
            Id = "wf_unload",
            Nodes =
            [
                new WorkflowNode { Id = "t", Type = "core.manual-trigger", Name = "Start" },
                new WorkflowNode
                {
                    Id = "s",
                    Type = "unload.shout",
                    Name = "Shout",
                    Inputs = new() { ["text"] = new InputValue { Value = "hello" } },
                    Credentials = new() { ["login"] = "c1" },
                },
            ],
            Connections = [new WorkflowConnection("c", new PortRef("t", "fired"), new PortRef("s", "trigger"))],
        };

        var runs = engine.GetRequiredService<RunService>();
        var started = await runs.StartAsync(workflow, new RunRequest(), CancellationToken.None);
        Assert.True(started.RunId is not null, started.Message + string.Join("; ", started.Issues.Select(i => i.Message)));
        var run = await runs.WaitAsync(started.RunId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        var node = run!.Nodes["s"];
        Assert.True(node.Status == NodeRunStatus.Succeeded, node.Error?.Message);
        return node.Outputs!["result"][0].Json!.ToJsonString();
    }

    // Kept out of the async test methods: locals there live in the state machine for the whole test.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WeakContext(NodeTypeRegistry registry) =>
        new(AssemblyLoadContext.GetLoadContext(registry.FindRegistration("unload.shout", 1)!.NodeType.Assembly));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string LoadedFolder(NodeTypeRegistry registry) =>
        Path.GetDirectoryName(registry.FindRegistration("unload.shout", 1)!.NodeType.Assembly.Location)!;

    private static async Task FreedAsync(PluginManager manager, WeakReference context)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (context.IsAlive || manager.RetiringCount > 0)
        {
            Assert.True(DateTime.UtcNow < deadline,
                $"Still in memory after 30 s: {string.Join(", ", manager.Retiring.Select(r => $"{r.Name} {r.Version}"))}");
            manager.CollectRetired();
            await Task.Delay(200);
        }
    }
}
