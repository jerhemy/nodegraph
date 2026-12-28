namespace NodeGraph.Runtime;

/// <summary>
/// NodeGraph used to be called Nodecraft. What an install from then left behind keeps working: its settings, its
/// folders and its files.
/// </summary>
public static class LegacyNames
{
    public const string Name = "Nodecraft";

    /// <summary>The environment variable that named the settings file; NODEGRAPH_SETTINGS wins when both are set.</summary>
    public const string SettingsVariable = "NODECRAFT_SETTINGS";

    /// <summary>
    /// Settings given under the old name (Nodecraft:DataPath, Nodecraft__DataPath, …) as settings under NodeGraph.
    /// Add them under the real settings, so the new names win.
    /// </summary>
    public static Dictionary<string, string?> Settings(IConfiguration configuration) =>
        configuration.GetSection(Name).AsEnumerable(makePathsRelative: true)
            .Where(setting => setting.Key.Length > 0 && setting.Value is not null)
            .ToDictionary(setting => $"NodeGraph:{setting.Key}", setting => setting.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The NodeGraph folder in <paramref name="parent"/>. A Nodecraft folder there is renamed to it the first time; if
    /// that can't be done (the old app is still running, say), the old folder is used as it is.
    /// </summary>
    public static string Folder(string parent)
    {
        var folder = Path.Combine(parent, "NodeGraph");
        var old = Path.Combine(parent, Name);
        if (Directory.Exists(folder) || !Directory.Exists(old))
        {
            return folder;
        }

        try
        {
            Directory.Move(old, folder);
            return folder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return old;
        }
    }
}
