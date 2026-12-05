namespace Nodecraft.Desktop;

/// <summary>How run times and durations read in the editor (same wording as the web editor).</summary>
public static class RunFormat
{
    public static string Duration(double? ms) => ms switch
    {
        null => "",
        < 1000 => $"{Math.Round(ms.Value)} ms",
        < 60_000 => $"{ms.Value / 1000:0.0} s",
        _ => $"{Math.Floor(ms.Value / 60_000)} min {Math.Round(ms.Value % 60_000 / 1000)} s",
    };

    public static string When(DateTimeOffset at)
    {
        var seconds = (DateTimeOffset.Now - at).TotalSeconds;
        return seconds switch
        {
            < 60 => "just now",
            < 3600 => $"{Math.Floor(seconds / 60)} min ago",
            < 86_400 => $"{Math.Floor(seconds / 3600)} h ago",
            _ => at.ToLocalTime().ToString("g"),
        };
    }
}
