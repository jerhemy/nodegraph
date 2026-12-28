using System.Text.Json;
using NodeGraph.Runtime;

namespace NodeGraph.Desktop;

/// <summary>Per-user desktop settings, kept in the OS's app-data folder (not next to the app, which updates replace).</summary>
public sealed class AppSettings
{
    /// <summary>The workflow tab that was showing.</summary>
    public string? LastWorkflowId { get; set; }

    /// <summary>The saved workflows open as tabs in the editor, in tab order.</summary>
    public List<string> OpenWorkflowIds { get; set; } = [];

    /// <summary>Widths of the editor's Nodes pane and inspector, as last dragged.</summary>
    public double? PaletteWidth { get; set; }

    public double? InspectorWidth { get; set; }

    /// <summary>What closing the window does: "tray" (keep running, the default once chosen) or "quit". Null: ask.</summary>
    public string? CloseAction { get; set; }

    /// <summary>Where the settings are kept; tests point it at a temp file.</summary>
    internal static string FilePath
    {
        get => _filePath ??= Path.Combine(
            LegacyNames.Folder(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)), "desktop.json");
        set => _filePath = value;
    }

    private static string? _filePath;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience; failing to save them shouldn't interrupt editing.
        }
    }
}
