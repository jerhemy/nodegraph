using System.Reflection;
using System.Reflection.Metadata;
using System.Text.Json;

namespace NodeGraph.Runtime.Plugins;

/// <summary>
/// Clears System.Text.Json's process-wide metadata caches. Its reflection-emit member accessors are cached
/// statically and hold on to every type they were created for, which would keep unloaded plugins in memory.
/// </summary>
/// <remarks>
/// Uses the hot-reload contract instead of private APIs: libraries register cache-reset handlers with
/// <see cref="MetadataUpdateHandlerAttribute"/>, and <c>dotnet watch</c> calls their static <c>ClearCache(Type[]?)</c>
/// when types change. Unloading a plugin is the same situation. The only cost is that serializers rebuild their
/// metadata on next use.
/// </remarks>
public static class JsonMetadataCaches
{
    private static readonly MethodInfo[] Handlers = Find();

    /// <summary>Whether System.Text.Json exposes cache handlers in this runtime.</summary>
    public static bool Supported => Handlers.Length > 0;

    public static void Clear()
    {
        foreach (var handler in Handlers)
        {
            handler.Invoke(null, [null]);
        }
    }

    private static MethodInfo[] Find() =>
        typeof(JsonSerializer).Assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>()
            .Select(a => a.HandlerType.GetMethod("ClearCache", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, [typeof(Type[])]))
            .Where(m => m is not null)
            .Select(m => m!)
            .ToArray();
}
