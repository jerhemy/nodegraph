using System.Text.Json;
using Nodecraft.Abstractions;
using Nodecraft.Engine;
using Nodecraft.Engine.Listening;
using Nodecraft.Engine.Runs;
using Nodecraft.Engine.Scheduling;
using Nodecraft.Nodes.Core;
using Nodecraft.Runtime.Plugins;
using Nodecraft.Runtime.Storage;
using Nodecraft.Workflows;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Configuration.Memory;

namespace Nodecraft.Runtime;

/// <summary>
/// Builds Nodecraft: storage, engine, scheduler, plugins and credentials, reached through <see cref="NodecraftService"/>,
/// plus the webhook listener. The desktop app runs it as is; the web server maps its REST API and editor on top.
/// </summary>
public static class NodecraftHost
{
    /// <summary>Where plugins are browsed from unless Nodecraft:Plugins:Repositories says otherwise.</summary>
    public const string DefaultPluginRepository = "jerhemy/nodecraft-plugins";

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
    /// Configuration defaults (the data folder, for example). Environment variables (Nodecraft__DataPath and so on),
    /// arguments, and the JSON file named by NODECRAFT_SETTINGS override them.
    /// </param>
    public static WebApplication Create(string[] args, string? contentRoot = null, IDictionary<string, string?>? defaults = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = contentRoot });
        builder.Configuration.Sources.Insert(0, new MemoryConfigurationSource
        {
            InitialData = BuiltInDefaults.Concat(defaults ?? new Dictionary<string, string?>())
                .GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value),
        });

        if (Environment.GetEnvironmentVariable("NODECRAFT_SETTINGS") is { Length: > 0 } settingsFile)
        {
            builder.Configuration.AddJsonFile(Path.GetFullPath(settingsFile), optional: true, reloadOnChange: false);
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
        // Built-in nodes plus plugins: sub-folders of build output, and single .cs files Nodecraft compiles itself.
        // Each plugin gets its own isolated load context. Single-file plugins only build once their NuGet packages are approved.
        // Plugins are loaded here, then kept current while Nodecraft runs (added, updated and removed without a restart).
        var root = builder.Environment.ContentRootPath;
        var dataRoot = Path.GetFullPath(builder.Configuration["Nodecraft:DataPath"] ?? "data", root);
        var pluginOptions = builder.Configuration.GetSection("Nodecraft:Plugins");
        var registry = new NodeTypeRegistry([typeof(IfNode).Assembly]);
        var pluginManager = new PluginManager(
            Path.GetFullPath(builder.Configuration["Nodecraft:PluginsPath"] ?? "plugins", root),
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
        builder.Services.AddDataProtection().SetApplicationName("Nodecraft");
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
        builder.Services.AddNodecraftEngine(options => builder.Configuration.GetSection("Nodecraft:Engine").Bind(options));
        builder.Services.AddNodecraftScheduler();
        // Run listeners (plugins told of every finished run) are off unless Nodecraft:Listeners:<id>:Enabled is set.
        builder.Services.AddNodecraftRunListeners(sp => ListenerOptions(sp.GetRequiredService<IConfiguration>()));
        builder.Services.AddSingleton<NodecraftService>();
        // Workflows as files: out of this Nodecraft and into it.
        builder.Services.AddSingleton(sp => new WorkflowTransfer(
            sp.GetRequiredService<IWorkflowStore>(), sp.GetRequiredService<NodeTypeRegistry>(),
            sp.GetRequiredService<WorkflowValidator>(), sp.GetRequiredService<EncryptedCredentialStore>(),
            sp.GetRequiredService<FileCredentialProvider>(), sp.GetRequiredService<PluginManager>(),
            sp.GetRequiredService<TimeProvider>(), StorageJson(sp)));

        var app = builder.Build();
        app.MapWebhooks();

        foreach (var (level, message) in pluginManager.StartupLog)
        {
            app.Logger.Log(level, "{Message}", message);
        }

        pluginManager.StartWatching(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Nodecraft.Plugins"));
        // Registered as an instance, so the container won't dispose it: stop watching and building when Nodecraft stops.
        app.Lifetime.ApplicationStopping.Register(pluginManager.Dispose);
        return app;
    }

    /// <summary>
    /// Reads <c>Nodecraft:Listeners:&lt;id&gt;</c> (<c>Enabled</c>, <c>TimeoutSeconds</c>, <c>Parameters:&lt;name&gt;</c>,
    /// <c>Credentials:&lt;slot&gt;</c> = a credential's id) and <c>Nodecraft:ListenerQueueSize</c>.
    /// </summary>
    internal static RunListenerOptions ListenerOptions(IConfiguration configuration)
    {
        var options = new RunListenerOptions();
        if (configuration.GetValue<int?>("Nodecraft:ListenerQueueSize") is > 0 and var size)
        {
            options.QueueSize = size;
        }

        foreach (var section in configuration.GetSection("Nodecraft:Listeners").GetChildren())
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
            sp.GetRequiredService<IConfiguration>()["Nodecraft:DataPath"]
                ?? Path.Combine(sp.GetRequiredService<IWebHostEnvironment>().ContentRootPath, "data"),
            folder);

    private static JsonSerializerOptions StorageJson(IServiceProvider sp) =>
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
}
