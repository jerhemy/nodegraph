using NodeGraph.Abstractions;
using NodeGraph.Engine.Dispatch;
using NodeGraph.Engine.Listening;
using NodeGraph.Engine.Runs;
using NodeGraph.Engine.Scheduling;
using NodeGraph.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace NodeGraph.Engine;

public static class EngineServiceCollectionExtensions
{
    /// <summary>
    /// Registers the engine: executor, in-process dispatcher, run service and default in-memory stores.
    /// Register your own <see cref="IRunStore"/>, <see cref="ICredentialProvider"/> or <see cref="INodeStateStore"/>
    /// before or after this call to replace the defaults. Requires a <see cref="NodeTypeRegistry"/> and a
    /// <see cref="WorkflowValidator"/>.
    /// </summary>
    public static IServiceCollection AddNodeGraphEngine(this IServiceCollection services, Action<EngineOptions>? configure = null)
    {
        var options = new EngineOptions();
        configure?.Invoke(options);

        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<WorkflowValidator>();
        services.TryAddSingleton<IRunStore, InMemoryRunStore>();
        services.TryAddSingleton<ICredentialProvider, InMemoryCredentialProvider>();
        services.TryAddSingleton<INodeStateStore, InMemoryNodeStateStore>();
        services.TryAddSingleton<IBlobStore, InMemoryBlobStore>();
        services.TryAddSingleton<INodeDispatcher, LocalNodeDispatcher>();
        services.TryAddSingleton<WorkflowExecutor>();
        services.TryAddSingleton<RunService>();

        // Nodes take HttpClient in their constructors; give each node instance a pooled client.
        services.AddHttpClient("NodeGraph.Nodes");
        services.TryAddTransient(sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient("NodeGraph.Nodes"));
        services.AddLogging();
        return services;
    }

    /// <summary>
    /// Adds the cron scheduler and the host for long-lived (plugin) triggers of active workflows.
    /// Requires an <see cref="IWorkflowSource"/>.
    /// </summary>
    public static IServiceCollection AddNodeGraphScheduler(this IServiceCollection services)
    {
        services.TryAddSingleton<WorkflowScheduler>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<WorkflowScheduler>());
        services.TryAddSingleton<TriggerHost>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<TriggerHost>());
        return services;
    }

    /// <summary>
    /// Adds the host that tells run listeners (<see cref="IRunListener"/>) of finished runs. Every listener is off
    /// unless <paramref name="options"/> switches it on.
    /// </summary>
    public static IServiceCollection AddNodeGraphRunListeners(this IServiceCollection services, Func<IServiceProvider, RunListenerOptions>? options = null)
    {
        if (options is null)
        {
            services.TryAddSingleton(new RunListenerOptions());
        }
        else
        {
            services.AddSingleton(options);
        }

        services.TryAddSingleton<RunListenerHost>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<RunListenerHost>());
        return services;
    }
}
