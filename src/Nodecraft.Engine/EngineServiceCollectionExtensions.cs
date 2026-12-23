using Nodecraft.Abstractions;
using Nodecraft.Engine.Dispatch;
using Nodecraft.Engine.Listening;
using Nodecraft.Engine.Runs;
using Nodecraft.Engine.Scheduling;
using Nodecraft.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Nodecraft.Engine;

public static class EngineServiceCollectionExtensions
{
    /// <summary>
    /// Registers the engine: executor, in-process dispatcher, run service and default in-memory stores.
    /// Register your own <see cref="IRunStore"/>, <see cref="ICredentialProvider"/> or <see cref="INodeStateStore"/>
    /// before or after this call to replace the defaults. Requires a <see cref="NodeTypeRegistry"/> and a
    /// <see cref="WorkflowValidator"/>.
    /// </summary>
    public static IServiceCollection AddNodecraftEngine(this IServiceCollection services, Action<EngineOptions>? configure = null)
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
        services.AddHttpClient("Nodecraft.Nodes");
        services.TryAddTransient(sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient("Nodecraft.Nodes"));
        services.AddLogging();
        return services;
    }

    /// <summary>
    /// Adds the cron scheduler and the host for long-lived (plugin) triggers of active workflows.
    /// Requires an <see cref="IWorkflowSource"/>.
    /// </summary>
    public static IServiceCollection AddNodecraftScheduler(this IServiceCollection services)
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
    public static IServiceCollection AddNodecraftRunListeners(this IServiceCollection services, Func<IServiceProvider, RunListenerOptions>? options = null)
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
