using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Nodecraft.Abstractions;

/// <summary>
/// The programs a single-file plugin declares with <c>#:tool</c> lines, which the server downloads into the plugin's
/// own folder. Nodes usually call <see cref="NodeBase.ToolPath"/>; this is the same lookup for any type in a plugin.
/// </summary>
public static class PluginTools
{
    private static readonly ConditionalWeakTable<Assembly, IReadOnlyDictionary<string, string>> Tools = new();

    /// <summary>
    /// Where the named tool is on this server: its program, or its folder for an archive whose <c>#:tool</c> line names
    /// no program. Null when the plugin has no download of it for this platform.
    /// </summary>
    public static string? Find(Assembly plugin, string name) =>
        Tools.TryGetValue(plugin, out var tools) && tools.TryGetValue(name, out var path) ? path : null;

    /// <summary>For the host: records where a loaded plugin assembly's tools are.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(Assembly plugin, IReadOnlyDictionary<string, string> tools) =>
        Tools.AddOrUpdate(plugin, new Dictionary<string, string>(tools, StringComparer.OrdinalIgnoreCase));
}
