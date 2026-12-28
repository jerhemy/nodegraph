using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime;
using NodeGraph.Runtime.Storage;
using NodeGraph.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace NodeGraph.Desktop;

/// <summary>
/// NodeGraph running inside the app: storage, engine, scheduler, plugins and credentials, called directly through
/// <see cref="NodeGraphService"/>. The only network listener is for Webhook triggers.
/// </summary>
public sealed class Backend : IAsyncDisposable
{
    private const int DefaultPort = 5180;
    private readonly WebApplication _app;

    private Backend(WebApplication app, string home)
    {
        _app = app;
        Home = home;
        Service = app.Services.GetRequiredService<NodeGraphService>();
    }

    /// <summary>Workflows, runs, activation, the dashboard, credentials and plugins.</summary>
    public NodeGraphService Service { get; }

    /// <summary>Where workflows, runs, credentials and plugins live.</summary>
    public string Home { get; }

    public NodeTypeRegistry Registry => Service.Registry;

    /// <summary>The address webhook URLs start with, e.g. http://this-pc:5180; null when webhooks aren't available.</summary>
    public string? WebhookBase { get; private set; }

    /// <summary>Why webhooks aren't reachable from other machines, when they aren't.</summary>
    public string? WebhookNote { get; private set; }

    /// <summary>
    /// Starts NodeGraph. Data lives in the OS's per-user app-data folder (NodeGraph/data and NodeGraph/plugins) unless
    /// NodeGraph:DataPath / NodeGraph:PluginsPath are set (environment variables NodeGraph__DataPath and so on, or the
    /// JSON file named by NODEGRAPH_SETTINGS). Plugins are installed from the Plugins page's Browse tab.
    /// </summary>
    public static async Task<Backend> StartAsync(string[] args)
    {
        var (defaults, dataPath, pluginsPath, home) = ResolvePaths(args);
        Directory.CreateDirectory(dataPath);
        Directory.CreateDirectory(pluginsPath);

        var app = NodeGraphHost.Create(args, AppContext.BaseDirectory, defaults);
        var backend = new Backend(app, Path.GetDirectoryName(dataPath) ?? home);

        await StartListeningAsync(app, backend);
        return backend;
    }

    /// <summary>The data and plugins folders NodeGraph will use, from the defaults, environment and arguments.</summary>
    public static (string Data, string Plugins) ResolveFolders(string[] args)
    {
        var (_, data, plugins, _) = ResolvePaths(args);
        return (data, plugins);
    }

    private static (Dictionary<string, string?> Defaults, string Data, string Plugins, string Home) ResolvePaths(string[] args)
    {
        var home = LegacyNames.Folder(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create));
        var defaults = new Dictionary<string, string?>
        {
            ["NodeGraph:DataPath"] = Path.Combine(home, "data"),
            ["NodeGraph:PluginsPath"] = Path.Combine(home, "plugins"),
        };

#if DEBUG
        // Running from source: use the repository's data and plugins.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NodeGraph.slnx")))
            {
                defaults["NodeGraph:DataPath"] = Path.Combine(dir.FullName, "src", "NodeGraph.Server", "data");
                defaults["NodeGraph:PluginsPath"] = Path.Combine(dir.FullName, "plugins");
                break;
            }
        }
#endif

        // Read the same way NodeGraph will: environment variables and arguments override the defaults.
        // Ones still given under the old name (Nodecraft__DataPath) count too, below the new names.
        var given = new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args).Build();
        var settings = new ConfigurationBuilder()
            .AddInMemoryCollection(defaults)
            .AddInMemoryCollection(LegacyNames.Settings(given))
            .AddConfiguration(given)
            .Build();
        string Resolve(string key) => Path.GetFullPath(settings[key]!, AppContext.BaseDirectory);

        return (defaults, Resolve("NodeGraph:DataPath"), Resolve("NodeGraph:PluginsPath"), home);
    }

    /// <summary>
    /// Starts the webhook listener on the configured address (all interfaces, port 5180 by default). If that port is
    /// taken, NodeGraph still runs, with webhooks on a free local port only.
    /// </summary>
    private static async Task StartListeningAsync(WebApplication app, Backend backend)
    {
        var url = app.Configuration["Urls"] ?? $"http://0.0.0.0:{DefaultPort}";
        var port = Uri.TryCreate(url.Split(';')[0].Replace("0.0.0.0", "localhost").Replace("*", "localhost").Replace("+", "localhost"), UriKind.Absolute, out var uri) ? uri.Port : DefaultPort;
        if (!PortIsFree(port))
        {
            app.Urls.Clear();
            app.Urls.Add("http://127.0.0.1:0");
            backend.WebhookNote = $"Port {port} is in use (is another NodeGraph running?), so webhooks only work on this computer.";
        }

        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        if (address is not null)
        {
            var machine = Environment.MachineName.ToLowerInvariant();
            backend.WebhookBase = address.Replace("0.0.0.0", machine).Replace("[::]", machine);
        }
    }

    private static bool PortIsFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public IReadOnlyList<NodeDescriptor> NodeTypes() => Service.NodeTypes();

    public Task<IReadOnlyList<WorkflowSummary>> ListWorkflowsAsync() => Service.ListWorkflowsAsync();

    public async Task<WorkflowDefinition> GetWorkflowAsync(string id) =>
        await Service.GetWorkflowAsync(id) ?? throw new KeyNotFoundException("That workflow no longer exists.");

    /// <inheritdoc cref="NodeGraphService.SaveWorkflowAsync"/>
    public Task<SaveWorkflowResult> SaveWorkflowAsync(WorkflowDefinition workflow) => Service.SaveWorkflowAsync(workflow);

    public Task<bool> DeleteWorkflowAsync(string id) => Service.DeleteWorkflowAsync(id);

    public IReadOnlyList<ValidationIssue> Validate(WorkflowDefinition workflow) => Service.Validate(workflow);

    /// <summary>
    /// Runs the workflow as given (the editor's current state, saved or not), with <paramref name="inputs"/> as the
    /// values of its Input Form fields. Returns the run's id.
    /// </summary>
    public Task<string> StartRunAsync(WorkflowDefinition workflow, string? targetNodeId = null, JsonObject? inputs = null) =>
        Service.StartRunAsync(workflow, new RunRequest { TargetNodeId = targetNodeId, Payload = inputs });

    public Task<RunRecord?> GetRunAsync(string runId) => Service.GetRunAsync(runId);

    public Task<IReadOnlyList<RunSummary>> ListRunsAsync(string workflowId, int limit = 20) => Service.ListRunsAsync(workflowId, limit);

    public void CancelRun(string runId) => Service.CancelRun(runId);

    /// <summary>Stops schedules and webhooks and lets running workflows wind down.</summary>
    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await _app.StopAsync(timeout.Token);
        }
        finally
        {
            await _app.DisposeAsync();
        }
    }
}
