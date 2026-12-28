using System.Reflection;
using System.Runtime.Loader;
using NodeGraph.Abstractions;

namespace NodeGraph.Workflows;

/// <summary>A node package found in the plugins folder.</summary>
public sealed record PluginInfo(string Name, string Path, string? Version, IReadOnlyList<string> NodeTypes, string? Error)
{
    public bool Loaded => Error is null;

    /// <summary>The ids of the run listeners it provides.</summary>
    public IReadOnlyList<string> Listeners { get; init; } = [];
}

/// <summary>
/// Loads node packages from a plugins folder. Each sub-folder is one plugin: the output of
/// <c>dotnet build</c> or <c>dotnet publish</c> of a project with <c>EnableDynamicLoading</c>. The plugin's main
/// assembly is the one with a <c>.deps.json</c>. Every plugin gets its own <see cref="AssemblyLoadContext"/>, so its
/// NuGet dependencies (and their versions) don't clash with the host's or with other plugins'.
/// </summary>
public static class PluginLoader
{
    // The load contexts of plugins loaded by LoadAll, which are never unloaded: a collectible context that nothing
    // references is finalized, and finalizing it starts unloading it while its assemblies are still in use.
    private static readonly List<AssemblyLoadContext> Kept = [];

    public static (IReadOnlyList<Assembly> Assemblies, IReadOnlyList<PluginInfo> Plugins) LoadAll(string pluginsDirectory)
    {
        var assemblies = new List<Assembly>();
        var plugins = new List<PluginInfo>();
        if (!Directory.Exists(pluginsDirectory))
        {
            return (assemblies, plugins);
        }

        foreach (var folder in Directory.EnumerateDirectories(pluginsDirectory).Order(StringComparer.OrdinalIgnoreCase))
        {
            var (assembly, info, context) = LoadFolder(System.IO.Path.GetFileName(folder), folder);
            plugins.Add(info);
            if (assembly is not null)
            {
                assemblies.Add(assembly);
                lock (Kept)
                {
                    Kept.Add(context!);
                }
            }
        }

        return (assemblies, plugins);
    }

    /// <summary>
    /// Loads one plugin from a folder of build output, in its own unloadable load context. To unload it, drop every
    /// reference to its types and call <see cref="AssemblyLoadContext.Unload"/> on the returned context; it's freed
    /// once the GC finds it unreferenced.
    /// </summary>
    /// <remarks>
    /// Keep a reference to the returned context for as long as the plugin is in use. Its assemblies don't keep it
    /// alive: once nothing references it, the GC finalizes it, which starts unloading it. The plugin's own types keep
    /// working, but every dependency it loads after that (its NuGet packages, usually the first time a node runs)
    /// fails with "AssemblyLoadContext is unloading or was already unloaded".
    /// </remarks>
    public static (Assembly? Assembly, PluginInfo Info, AssemblyLoadContext? Context) LoadFolder(string name, string folder)
    {
        var main = FindMainAssembly(folder);
        if (main is null)
        {
            return (null, new PluginInfo(name, folder, null, [], "No plugin assembly found (expected a .dll with matching .deps.json and .runtimeconfig.json; build the plugin with EnableDynamicLoading)."), null);
        }

        var context = new PluginLoadContext(main);
        try
        {
            var assembly = context.LoadFromAssemblyPath(main);
            var nodes = NodeCatalogs.Discover(assembly).Select(r => $"{r.Descriptor.Type}@{r.Descriptor.Version}").ToList();
            var listeners = NodeCatalogs.DiscoverListeners(assembly).Select(r => r.Descriptor.Type).ToList();
            if (nodes.Count > 0 || listeners.Count > 0)
            {
                return (assembly, new PluginInfo(name, main, Version(assembly), nodes, null) { Listeners = listeners }, context);
            }

            var version = Version(assembly);
            context.Unload();
            return (null, new PluginInfo(name, main, version, [], "The assembly has no NodeGraph node catalog. Does it reference the NodeGraph source generator?"), null);
        }
        catch (Exception e) when (e is BadImageFormatException or FileLoadException or FileNotFoundException or ReflectionTypeLoadException or TypeLoadException)
        {
            context.Unload();
            return (null, new PluginInfo(name, main, null, [], $"{e.GetType().Name}: {e.Message}"), null);
        }
    }

    // The plugin's own assembly: built with EnableDynamicLoading it has a .deps.json and a .runtimeconfig.json.
    // Library assemblies can have a .deps.json too, so prefer the runtimeconfig, and never pick a shared contract.
    private static string? FindMainAssembly(string folder)
    {
        var candidates = Directory.EnumerateFiles(folder, "*.deps.json")
            .Select(deps => System.IO.Path.GetFileName(deps)[..^".deps.json".Length])
            .Where(name => !IsShared(name) && File.Exists(System.IO.Path.Combine(folder, name + ".dll")))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var main = candidates.FirstOrDefault(name => File.Exists(System.IO.Path.Combine(folder, name + ".runtimeconfig.json")))
            ?? (candidates.Count == 1 ? candidates[0] : null);
        return main is null ? null : System.IO.Path.Combine(folder, main + ".dll");
    }

    /// <summary>Assemblies plugins share with the host instead of loading their own copies.</summary>
    public static bool IsShared(string name) =>
        name == "NodeGraph.Abstractions"
        || (name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) && name.EndsWith(".Abstractions", StringComparison.Ordinal));

    private static string? Version(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? assembly.GetName().Version?.ToString();

    /// <summary>
    /// Resolves a plugin's own dependencies from its folder, but shares the contract assemblies with the host so
    /// types like <see cref="INode"/>, <c>ILogger</c> and <c>IServiceProvider</c> are the same on both sides.
    /// </summary>
    private sealed class PluginLoadContext(string mainAssemblyPath)
        : AssemblyLoadContext(System.IO.Path.GetFileNameWithoutExtension(mainAssemblyPath), isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(mainAssemblyPath);

        protected override Assembly? Load(AssemblyName name)
        {
            if (IsShared(name))
            {
                return null; // use the host's copy
            }

            var path = _resolver.ResolveAssemblyToPath(name);
            return path is null ? null : LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }

        private static bool IsShared(AssemblyName name) => name.Name is { } n && PluginLoader.IsShared(n);
    }
}
