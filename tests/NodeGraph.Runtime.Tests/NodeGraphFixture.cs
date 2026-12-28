using System.Text.Json;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace NodeGraph.Runtime.Tests;

/// <summary>
/// NodeGraph as the desktop app runs it, in a temp data folder: tests call <see cref="Service"/> directly and reach
/// the webhook listener through <see cref="Http"/>.
/// </summary>
public class NodeGraphFixture : IAsyncLifetime
{
    private WebApplication? _app;

    public string DataPath { get; } = Path.Combine(Path.GetTempPath(), "nodegraph-tests-" + Guid.NewGuid().ToString("N"));

    /// <summary>An empty plugins folder, or the plugin repository's plugins for <see cref="RepositoryPluginsFixture"/>.</summary>
    public virtual string PluginsPath => Path.Combine(DataPath, "plugins");

    public NodeGraphService Service { get; private set; } = null!;

    public IServiceProvider Services => _app!.Services;

    /// <summary>Points at the webhook listener (a free local port).</summary>
    public HttpClient Http { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(DataPath);
        Directory.CreateDirectory(PluginsPath);
        _app = NodeGraphHost.Create(["--urls", "http://127.0.0.1:0"], defaults: new Dictionary<string, string?>
        {
            ["NodeGraph:DataPath"] = DataPath,
            ["NodeGraph:PluginsPath"] = PluginsPath,
            // Don't write IDE files into the test's plugins folder.
            ["NodeGraph:Plugins:EditorSupport"] = "false",
        });
        await _app.StartAsync();
        Service = _app.Services.GetRequiredService<NodeGraphService>();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Http = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        Http.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try
        {
            Directory.Delete(DataPath, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Loaded plugins keep their build output locked until the test process exits (Windows).
        }
    }

    /// <summary>Starts a run and waits for it to finish.</summary>
    public async Task<RunRecord> RunAsync(WorkflowDefinition workflow, RunRequest? request = null)
    {
        var runId = await Service.StartRunAsync(workflow, request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return (await Service.WaitForRunAsync(runId, timeout.Token))!;
    }

    /// <summary>A workflow from JSON, read the way NodeGraph stores it (camelCase).</summary>
    public static WorkflowDefinition Workflow(string json) => JsonSerializer.Deserialize<WorkflowDefinition>(json, NodeJson.Options)!;
}

/// <summary>
/// A plugins folder holding a copy of every plugin in the plugin repository (llm.cs, file-read.cs, ssh.cs and so on),
/// as if each had been installed. Empty when the repository isn't checked out (its tests are skipped then).
/// </summary>
public sealed class RepositoryPluginsFixture : NodeGraphFixture
{
    private string? _plugins;

    // Inside the data folder, so it's deleted with it.
    public override string PluginsPath
    {
        get
        {
            if (_plugins is null)
            {
                _plugins = Path.Combine(DataPath, "plugins");
                PluginsRepository.CopyTo(_plugins);
            }

            return _plugins;
        }
    }
}
