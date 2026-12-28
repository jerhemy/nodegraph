using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NodeGraph.Engine;
using NodeGraph.Engine.Dispatch;
using NodeGraph.Engine.Listening;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime.Plugins;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime.Tests;

/// <summary>
/// The plugin repository's cortex.cs, its run listener: which finished runs it tells a stand-in Cortex of, and how.
/// </summary>
public sealed class CortexListenerTests(CortexListenerTests.BuiltPlugin plugin) : IClassFixture<CortexListenerTests.BuiltPlugin>
{
    private const string Token = "ctx_test-device-token";

    [PluginsRepositoryFact]
    public async Task The_plugin_provides_the_listener_beside_its_nodes()
    {
        var status = plugin.Manager.Get("cortex")!;

        Assert.True(status.State == "loaded", status.Message);
        Assert.Equal(["cortex.results"], status.Listeners);
        Assert.Equal(6, status.NodeTypes.Count);
        await using var cortex = await StandInCortex.StartAsync();
        await using var engine = await plugin.EngineAsync(cortex.Address);
        Assert.True(Assert.Single(engine.Host.Statuses()) is { Type: "cortex.results", Enabled: true, Source: "plugin cortex.cs" });
    }

    [PluginsRepositoryFact]
    public async Task A_run_with_a_result_is_told_with_only_its_ids()
    {
        await using var cortex = await StandInCortex.StartAsync();
        await using var engine = await plugin.EngineAsync(cortex.Address);

        var run = await engine.RunAsync(result: true);

        var (route, authorization, body) = Assert.Single(cortex.Seen);
        Assert.Equal("POST /api/v1/workflows/finished", route);
        Assert.Equal($"Bearer {Token}", authorization);
        Assert.Equal($$"""{"runId":"{{run.Id}}","workflowId":"wf_listen"}""", body); // never the result itself: Cortex reads the run
        Assert.True(Assert.Single(engine.Host.Statuses()) is { Told: 1, Failed: 0 });
    }

    [PluginsRepositoryFact]
    public async Task A_run_without_a_result_is_not_told()
    {
        await using var cortex = await StandInCortex.StartAsync();
        await using var engine = await plugin.EngineAsync(cortex.Address);

        await engine.RunAsync(result: false);

        Assert.Empty(cortex.Seen);
    }

    [PluginsRepositoryFact]
    public async Task Failed_runs_are_told_and_so_is_the_first_run_that_works_again()
    {
        await using var cortex = await StandInCortex.StartAsync();
        await using var engine = await plugin.EngineAsync(cortex.Address);

        engine.Failing = true;
        var first = await engine.RunAsync(result: false);
        var second = await engine.RunAsync(result: false);
        engine.Failing = false;
        var recovered = await engine.RunAsync(result: false);
        await engine.RunAsync(result: false); // working, no result: nothing to tell

        Assert.Equal(RunStatus.Failed, first.Status);
        Assert.Equal(
            [first.Id, second.Id, recovered.Id],
            cortex.Seen.Select(s => JsonNode.Parse(s.Body)!["runId"]!.GetValue<string>()));
    }

    [PluginsRepositoryFact]
    public async Task Only_the_workflows_its_parameter_names_are_told()
    {
        await using var cortex = await StandInCortex.StartAsync();
        await using (var other = await plugin.EngineAsync(cortex.Address, workflows: "wf_other"))
        {
            await other.RunAsync(result: true);
        }

        Assert.Empty(cortex.Seen);

        await using var named = await plugin.EngineAsync(cortex.Address, workflows: "wf_other, wf_listen");
        await named.RunAsync(result: true);
        Assert.Single(cortex.Seen);
    }

    [PluginsRepositoryFact]
    public async Task While_Cortex_cant_answer_it_tries_again()
    {
        await using var cortex = await StandInCortex.StartAsync(503);
        await using var engine = await plugin.EngineAsync(cortex.Address);

        await engine.RunAsync(result: true);

        Assert.Equal(2, cortex.Seen.Count); // the 503, then taken about 3 s later
        Assert.True(Assert.Single(engine.Host.Statuses()) is { Told: 1, Failed: 0 });
    }

    [PluginsRepositoryFact]
    public async Task A_refused_token_is_not_tried_again_and_says_to_pair_again()
    {
        await using var cortex = await StandInCortex.StartAsync();
        await using var engine = await plugin.EngineAsync(cortex.Address, token: "ctx_revoked");

        var run = await engine.RunAsync(result: true);

        Assert.Equal(RunStatus.Succeeded, run.Status); // the listener's trouble is never the run's
        Assert.Single(cortex.Seen);
        var status = Assert.Single(engine.Host.Statuses());
        Assert.Equal(1, status.Failed);
        Assert.Contains("pair NodeGraph again", status.LastError, StringComparison.Ordinal);
    }

    [PluginsRepositoryFact]
    public async Task With_only_an_address_it_tells_a_Cortex_whose_sign_in_is_off_and_sends_no_token()
    {
        await using var cortex = await StandInCortex.StartAsync();
        cortex.SignIn = false;
        await using var engine = await plugin.EngineAsync(cortex.Address, credential: null, addressParameter: cortex.Address);

        await engine.RunAsync(result: true);

        var (route, authorization, _) = Assert.Single(cortex.Seen);
        Assert.Equal(("POST /api/v1/workflows/finished", ""), (route, authorization));
        Assert.True(Assert.Single(engine.Host.Statuses()) is { Told: 1, Failed: 0 });
    }

    [PluginsRepositoryFact]
    public async Task Without_a_device_credential_it_says_which_setting_is_missing()
    {
        await using var cortex = await StandInCortex.StartAsync();
        await using var engine = await plugin.EngineAsync(cortex.Address, credential: null);

        await engine.RunAsync(result: true);

        Assert.Empty(cortex.Seen);
        Assert.Contains("NodeGraph:Listeners:cortex.results:Credentials:device", Assert.Single(engine.Host.Statuses()).LastError, StringComparison.Ordinal);
        Assert.Contains("NodeGraph:Listeners:cortex.results:Parameters:Address", Assert.Single(engine.Host.Statuses()).LastError, StringComparison.Ordinal);
    }

    /// <summary>cortex.cs built once for the class, as NodeGraph builds an installed plugin.</summary>
    public sealed class BuiltPlugin : IDisposable
    {
        private readonly SamplePlugins.Workspace _workspace = new();

        public BuiltPlugin()
        {
            Registry = new NodeTypeRegistry([typeof(NodeGraph.Nodes.Core.IfNode).Assembly]);
            Manager = _workspace.Manager(Registry);
            if (PluginsRepository.Root is not null)
            {
                _workspace.Write("cortex", File.ReadAllText(PluginsRepository.File("cortex")));
                Manager.LoadAll();
            }
        }

        public NodeTypeRegistry Registry { get; }

        public PluginManager Manager { get; }

        public async Task<Engine> EngineAsync(string address, string token = Token, string? credential = "dev", string? workflows = null, string? addressParameter = null)
        {
            var settings = new RunListenerSettings { Enabled = true };
            if (addressParameter is not null)
            {
                settings.Parameters["Address"] = addressParameter;
            }

            if (credential is not null)
            {
                settings.Credentials["device"] = credential;
            }

            if (workflows is not null)
            {
                settings.Parameters["Workflows"] = workflows;
            }

            var options = new RunListenerOptions();
            options.Listeners["cortex.results"] = settings;
            var flaky = new FlakyDispatcher();
            var services = new ServiceCollection();
            services.AddSingleton(Registry);
            services.AddSingleton<ICredentialProvider>(new InMemoryCredentialProvider().Add("dev", new { address, token }));
            services.AddSingleton<LocalNodeDispatcher>();
            services.AddSingleton<INodeDispatcher>(sp =>
            {
                flaky.Inner = sp.GetRequiredService<LocalNodeDispatcher>();
                return flaky;
            });
            services.AddNodeGraphEngine();
            services.AddNodeGraphRunListeners(_ => options);
            var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<RunListenerHost>().StartAsync(CancellationToken.None);
            return new Engine(provider, flaky);
        }

        public void Dispose()
        {
            Manager.Dispose();
            _workspace.Dispose();
        }
    }

    /// <summary>An engine with the listener switched on; runs wait until the listener has been told of them.</summary>
    public sealed class Engine(ServiceProvider services, FlakyDispatcher flaky) : IAsyncDisposable
    {
        public RunListenerHost Host => services.GetRequiredService<RunListenerHost>();

        /// <summary>While set, every run fails.</summary>
        public bool Failing
        {
            get => flaky.Fail;
            set => flaky.Fail = value;
        }

        public async Task<RunRecord> RunAsync(bool result)
        {
            var nodes = new List<WorkflowNode>
            {
                new()
                {
                    Id = "t",
                    Type = "core.manual-trigger",
                    Name = "Start",
                    Parameters = new() { ["testPayload"] = new JsonObject { ["n"] = 1 } },
                },
                new() { Id = "o", Type = result ? "core.output" : "items.aggregate", Name = "Next" },
            };
            var workflow = new WorkflowDefinition
            {
                Id = "wf_listen",
                Name = "Listen",
                Nodes = nodes,
                Connections = [new WorkflowConnection("c", new PortRef("t", "fired"), new PortRef("o", result ? "value" : "items"))],
            };

            var runs = services.GetRequiredService<RunService>();
            var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnCompleted(RunRecord run) => raised.TrySetResult();
            runs.RunCompleted += OnCompleted; // after the listener host's own handler, so the run is queued by then
            RunRecord? finished;
            try
            {
                var started = await runs.StartAsync(workflow, new RunRequest(), CancellationToken.None);
                Assert.True(started.RunId is not null, started.Message + string.Join("; ", started.Issues.Select(i => i.Message)));
                finished = await runs.WaitAsync(started.RunId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
                await raised.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                runs.RunCompleted -= OnCompleted;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await Host.DrainAsync(timeout.Token);
            return finished!;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync(CancellationToken.None);
            await services.DisposeAsync();
        }
    }

    public sealed class FlakyDispatcher : INodeDispatcher
    {
        public INodeDispatcher? Inner { get; set; }

        public bool Fail { get; set; }

        public ValueTask<NodeJobResult> DispatchAsync(NodeJob job, CancellationToken cancellationToken) =>
            Fail ? throw new InvalidOperationException("boom") : Inner!.DispatchAsync(job, cancellationToken);
    }

    /// <summary>A Cortex that takes finished runs from the test token only, and remembers what it was sent.</summary>
    private sealed class StandInCortex : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Queue<int> _first;

        /// <summary>False: a Cortex whose sign-in is off, which answers a caller with no token.</summary>
        public bool SignIn { get; set; } = true;

        private StandInCortex(WebApplication app, IEnumerable<int> first)
        {
            _app = app;
            _first = new Queue<int>(first);
        }

        public string Address { get; private set; } = "";

        public List<(string Route, string? Authorization, string Body)> Seen { get; } = [];

        /// <param name="first">The status codes of its first answers; after them it takes every run.</param>
        public static async Task<StandInCortex> StartAsync(params int[] first)
        {
            var app = WebApplication.CreateSlimBuilder().Build();
            app.Urls.Add("http://127.0.0.1:0");
            var cortex = new StandInCortex(app, first);
            app.Run(async context =>
            {
                using var reader = new StreamReader(context.Request.Body);
                var body = await reader.ReadToEndAsync();
                var authorization = context.Request.Headers.Authorization.ToString();
                int status;
                lock (cortex.Seen)
                {
                    cortex.Seen.Add(($"{context.Request.Method} {context.Request.Path}", authorization, body));
                    status = cortex.SignIn && authorization != $"Bearer {Token}" ? 401 : cortex._first.Count > 0 ? cortex._first.Dequeue() : 200;
                }

                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(status == 200 ? """{"taken":true,"why":null}""" : """{"detail":"Not now."}""");
            });
            await app.StartAsync();
            cortex.Address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return cortex;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}
