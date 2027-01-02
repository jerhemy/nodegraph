using System.Text.Json;
using NodeGraph.Abstractions;
using NodeGraph.Engine;
using NodeGraph.Engine.Listening;
using NodeGraph.Engine.Runs;
using NodeGraph.Engine.Scheduling;
using NodeGraph.Nodes.Core;
using NodeGraph.Runtime.Plugins;
using NodeGraph.Runtime.Storage;
using NodeGraph.Workflows;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Configuration.Memory;

namespace NodeGraph.Runtime;

/// <summary>
/// Builds NodeGraph: storage, engine, scheduler, plugins and credentials, reached through <see cref="NodeGraphService"/>,
/// plus the webhook listener. The desktop app runs it as is; the web server maps its REST API and editor on top.
/// </summary>
public static class NodeGraphHost
{
    /// <summary>Where plugins are browsed from unless NodeGraph:Plugins:Repositories says otherwise.</summary>
    public const string DefaultPluginRepository = "jerhemy/nodegraph-plugins";

    /// <summary>Defaults that the settings below override.</summary>
    private static readonly Dictionary<string, string?> BuiltInDefaults = new()
    {
        ["Urls"] = "http://0.0.0.0:5180",
        ["Logging:LogLevel:Default"] = "Information",
        ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
    };

    /// <param name="args">Command-line arguments (configuration overrides such as --urls).</param>
    /// <param name="contentRoot">Where relative paths resolve from; the current directory when null.</param>
    /// <param name="defaults">
    /// Configuration defaults (the data folder, for example). Environment variables (NodeGraph__DataPath and so on),
    /// arguments, and the JSON file named by NODEGRAPH_SETTINGS override them.
    /// </param>
    public static WebApplication Create(string[] args, string? contentRoot = null, IDictionary<string, string?>? defaults = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = contentRoot });
        builder.Configuration.Sources.Insert(0, new MemoryConfigurationSource
        {
            InitialData = BuiltInDefaults.Concat(defaults ?? new Dictionary<string, string?>())
                .GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value),
        });

        var settingsFile = Environment.GetEnvironmentVariable("NODEGRAPH_SETTINGS") is { Length: > 0 } named
            ? named
            : Environment.GetEnvironmentVariable(LegacyNames.SettingsVariable);
        if (settingsFile is { Length: > 0 })
        {
            builder.Configuration.AddJsonFile(Path.GetFullPath(settingsFile), optional: true, reloadOnChange: false);
        }

        // Settings still given under the old name (Nodecraft:DataPath, Nodecraft__DataPath): above the defaults, below
        // anything given under NodeGraph.
        if (LegacyNames.Settings(builder.Configuration) is { Count: > 0 } legacy)
        {
            builder.Configuration.Sources.Insert(1, new MemoryConfigurationSource { InitialData = legacy });
        }

        // Workflows, runs and credentials are stored with the same JSON shape as item values and descriptors
        // (camelCase, enums as camelCase strings).
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            var shared = NodeJson.Options;
            options.SerializerOptions.PropertyNamingPolicy = shared.PropertyNamingPolicy;
            options.SerializerOptions.DefaultIgnoreCondition = shared.DefaultIgnoreCondition;
            foreach (var converter in shared.Converters)
            {
                options.SerializerOptions.Converters.Add(converter);
            }
        });

        builder.Services.AddSingleton(TimeProvider.System);
        // Built-in nodes plus plugins: sub-folders of build output, and single .cs files NodeGraph compiles itself.
        // Each plugin gets its own isolated load context. Single-file plugins only build once their NuGet packages are approved.
        // Plugins are loaded here, then kept current while NodeGraph runs (added, updated and removed without a restart).
        var root = builder.Environment.ContentRootPath;
        var dataRoot = Path.GetFullPath(builder.Configuration["NodeGraph:DataPath"] ?? "data", root);
        var pluginsRoot = Path.GetFullPath(builder.Configuration["NodeGraph:PluginsPath"] ?? "plugins", root);
        var filesRoot = builder.Configuration["NodeGraph:FilesPath"] is { Length: > 0 } files ? Path.GetFullPath(files, root) : null;
        // A restore that was confirmed before this start replaces the data now, before anything reads it.
        var restoreLog = InstallBackup.ApplyPending(dataRoot, pluginsRoot, filesRoot, TimeProvider.System);
        var pluginOptions = builder.Configuration.GetSection("NodeGraph:Plugins");
        var registry = new NodeTypeRegistry([typeof(IfNode).Assembly]);
        var pluginManager = new PluginManager(
            pluginsRoot,
            new FilePluginBuilder(new PluginBuilderOptions
            {
                BuildDirectory = Path.Combine(dataRoot, "plugin-builds"),
                Sdk = PluginSdk.FromHost(pluginOptions["GeneratorPath"]),
                PackageSources = pluginOptions.GetSection("PackageSources").Get<string[]>() is { Length: > 0 } sources
                    ? sources
                    : ["https://api.nuget.org/v3/index.json"],
                DotnetPath = pluginOptions["Dotnet"] ?? "dotnet",
            }),
            new PluginApprovals(Path.Combine(dataRoot, "plugin-approvals.json")),
            registry)
        {
            WriteEditorFiles = pluginOptions.GetValue("EditorSupport", true),
        };
        pluginManager.LoadAll();
        builder.Services.AddSingleton(pluginManager);
        // Repositories to browse and install plugins from (owner/name, owner/name@branch or a github.com URL).
        builder.Services.AddSingleton(new PluginCatalog(
            pluginOptions.GetSection("Repositories").Get<string[]>() ?? [DefaultPluginRepository],
            pluginManager,
            pluginOptions["GitHubToken"]));
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton<WorkflowValidator>();
        builder.Services.AddSingleton<IWorkflowStore>(sp =>
            new FileWorkflowStore(DataPath(sp, "workflows"), StorageJson(sp), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<IRunStore>(sp => new FileRunStore(DataPath(sp, "runs"), StorageJson(sp)));
        builder.Services.AddSingleton<IWorkflowSource, StoreWorkflowSource>();
        // Credentials: the encrypted store (editor-managed) first, then the legacy credentials.json file.
        // Secrets are encrypted with Data Protection; its keys live in data/keys (DPAPI-protected on Windows). Back them up
        // with the credentials: without the keys, saved secrets can't be decrypted.
        // The application name is part of the encryption: it stays what it was before the rename, or the credentials
        // saved until then could no longer be read.
        builder.Services.AddDataProtection().SetApplicationName(LegacyNames.Name);
        builder.Services.AddOptions<KeyManagementOptions>().Configure<IServiceProvider>((options, sp) =>
        {
            var loggers = sp.GetRequiredService<ILoggerFactory>();
            options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(DataPath(sp, "keys")), loggers);
            if (OperatingSystem.IsWindows())
            {
                options.XmlEncryptor = new DpapiXmlEncryptor(protectToLocalMachine: false, loggers);
            }
        });
        builder.Services.AddSingleton(sp => new FileCredentialProvider(DataPath(sp, "credentials.json")));
        builder.Services.AddSingleton(sp => new EncryptedCredentialStore(DataPath(sp, "credentials"),
            sp.GetRequiredService<IDataProtectionProvider>(), sp.GetRequiredService<NodeTypeRegistry>(),
            sp.GetRequiredService<TimeProvider>(), StorageJson(sp)));
        builder.Services.AddSingleton<ICredentialProvider>(sp => new CompositeCredentialProvider(
            sp.GetRequiredService<EncryptedCredentialStore>(), sp.GetRequiredService<FileCredentialProvider>()));

        // Engine: in-process dispatcher; remote agents plug in behind INodeDispatcher later.
        builder.Services.AddNodeGraphEngine(options => builder.Configuration.GetSection("NodeGraph:Engine").Bind(options));
        builder.Services.AddNodeGraphScheduler();
        // Run listeners (plugins told of every finished run) are off unless NodeGraph:Listeners:<id>:Enabled is set.
        builder.Services.AddNodeGraphRunListeners(sp => ListenerOptions(sp.GetRequiredService<IConfiguration>()));
        builder.Services.AddSingleton<NodeGraphService>();
        // Workflows as files: out of this NodeGraph and into it.
        builder.Services.AddSingleton(sp => new WorkflowTransfer(
            sp.GetRequiredService<IWorkflowStore>(), sp.GetRequiredService<NodeTypeRegistry>(),
            sp.GetRequiredService<WorkflowValidator>(), sp.GetRequiredService<EncryptedCredentialStore>(),
            sp.GetRequiredService<FileCredentialProvider>(), sp.GetRequiredService<PluginManager>(),
            sp.GetRequiredService<TimeProvider>(), StorageJson(sp)));
        // The whole install as one file, and back from one.
        builder.Services.AddSingleton(sp => new InstallBackup(
            DataPath(sp, ""), sp.GetRequiredService<PluginManager>().PluginsDirectory, filesRoot, sp.GetRequiredService<TimeProvider>()));

        var app = builder.Build();
        app.MapWebhooks();

        foreach (var (level, message) in restoreLog)
        {
            app.Logger.Log(level, "{Message}", message);
        }

        foreach (var (level, message) in pluginManager.StartupLog)
        {
            app.Logger.Log(level, "{Message}", message);
        }

        pluginManager.StartWatching(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NodeGraph.Plugins"));
        // Registered as an instance, so the container won't dispose it: stop watching and building when NodeGraph stops.
        app.Lifetime.ApplicationStopping.Register(pluginManager.Dispose);
        return app;
    }

    /// <summary>
    /// Reads <c>NodeGraph:Listeners:&lt;id&gt;</c> (<c>Enabled</c>, <c>TimeoutSeconds</c>, <c>Parameters:&lt;name&gt;</c>,
    /// <c>Credentials:&lt;slot&gt;</c> = a credential's id) and <c>NodeGraph:ListenerQueueSize</c>.
    /// </summary>
    internal static RunListenerOptions ListenerOptions(IConfiguration configuration)
    {
        var options = new RunListenerOptions();
        if (configuration.GetValue<int?>("NodeGraph:ListenerQueueSize") is > 0 and var size)
        {
            options.QueueSize = size;
        }

        foreach (var section in configuration.GetSection("NodeGraph:Listeners").GetChildren())
        {
            var settings = new RunListenerSettings
            {
                Enabled = section.GetValue("Enabled", false),
                TimeoutSeconds = section.GetValue("TimeoutSeconds", new RunListenerSettings().TimeoutSeconds),
            };
            foreach (var parameter in section.GetSection("Parameters").GetChildren())
            {
                settings.Parameters[parameter.Key] = parameter.Value;
            }

            foreach (var credential in section.GetSection("Credentials").GetChildren())
            {
                settings.Credentials[credential.Key] = credential.Value;
            }

            options.Listeners[section.Key] = settings;
        }

        return options;
    }

    // Read settings when services are created, so test hosts can override them.
    private static string DataPath(IServiceProvider sp, string folder) =>
        Path.Combine(
            sp.GetRequiredService<IConfiguration>()["NodeGraph:DataPath"]
                ?? Path.Combine(sp.GetRequiredService<IWebHostEnvironment>().ContentRootPath, "data"),
            folder);

    private static JsonSerializerOptions StorageJson(IServiceProvider sp) =>
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
}
