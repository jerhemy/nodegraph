namespace Nodecraft.Runtime.Tests;

/// <summary>
/// The plugin repository (github.com/jerhemy/nodecraft-plugins), for tests that load the real plugins: the folder in
/// NODECRAFT_PLUGINS_REPO, or a checkout next to this repository's. Without one, those tests are skipped.
/// </summary>
internal static class PluginsRepository
{
    public const string SkipReason = "Needs the nodecraft-plugins repository: clone it next to this one, or set NODECRAFT_PLUGINS_REPO.";

    public static string? Root { get; } = Find();

    /// <summary>A plugin's source file, <c>&lt;name&gt;/&lt;name&gt;.cs</c>.</summary>
    public static string File(string name) =>
        Path.Combine(Root ?? throw new InvalidOperationException(SkipReason), name, name + ".cs");

    /// <summary>Copies every plugin's file into <paramref name="folder"/>, the way installing them does.</summary>
    public static void CopyTo(string folder)
    {
        Directory.CreateDirectory(folder);
        if (Root is null)
        {
            return;
        }

        foreach (var plugin in Directory.EnumerateDirectories(Root))
        {
            var file = Path.Combine(plugin, Path.GetFileName(plugin) + ".cs");
            if (System.IO.File.Exists(file))
            {
                System.IO.File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);
            }
        }
    }

    private static string? Find()
    {
        var configured = Environment.GetEnvironmentVariable("NODECRAFT_PLUGINS_REPO");
        // The project records where this repository is when it's built, so this works wherever the build output goes.
        var root = typeof(PluginsRepository).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "RepositoryRoot")?.Value;
        var candidates = new[]
        {
            string.IsNullOrWhiteSpace(configured) ? null : configured,
            root is null ? null : Path.Combine(root, "..", "nodecraft-plugins"),
        };
        return candidates.OfType<string>().Select(Path.GetFullPath)
            .FirstOrDefault(path => System.IO.File.Exists(Path.Combine(path, "ssh", "ssh.cs")));
    }
}

/// <summary>A test that loads the real plugins: skipped when the plugin repository isn't checked out.</summary>
public sealed class PluginsRepositoryFactAttribute : FactAttribute
{
    public PluginsRepositoryFactAttribute()
    {
        if (PluginsRepository.Root is null)
        {
            Skip = PluginsRepository.SkipReason;
        }
    }
}

/// <inheritdoc cref="PluginsRepositoryFactAttribute"/>
public sealed class PluginsRepositoryTheoryAttribute : TheoryAttribute
{
    public PluginsRepositoryTheoryAttribute()
    {
        if (PluginsRepository.Root is null)
        {
            Skip = PluginsRepository.SkipReason;
        }
    }
}
