using Avalonia.Controls;
using Avalonia.Layout;

namespace NodeGraph.Desktop.Views;

/// <summary>
/// A dropdown of IANA timezones ("America/Chicago (UTC-06:00)"), with a first entry for the default. A value that
/// isn't in the list (typed by hand, or from another machine) stays selectable as itself.
/// </summary>
public static class TimezonePicker
{
    private static IReadOnlyList<(string Id, string Label)>? _zones;

    /// <summary>The system's timezones by IANA id, sorted by name; UTC first.</summary>
    public static IReadOnlyList<(string Id, string Label)> Zones => _zones ??= Load();

    private static List<(string Id, string Label)> Load()
    {
        var zones = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        foreach (var zone in TimeZoneInfo.GetSystemTimeZones())
        {
            var id = zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : null;
            if (id is not null && id != "UTC" && !id.StartsWith("Etc/", StringComparison.Ordinal))
            {
                zones.TryAdd(id, zone.BaseUtcOffset);
            }
        }

        var list = zones.OrderBy(z => z.Key, StringComparer.OrdinalIgnoreCase).Select(z => (z.Key, $"{z.Key} ({Offset(z.Value)})")).ToList();
        list.Insert(0, ("UTC", "UTC"));
        return list;
    }

    private static string Offset(TimeSpan offset) =>
        offset == TimeSpan.Zero ? "UTC" : $"UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration():hh\\:mm}";

    /// <summary>
    /// The dropdown; <paramref name="set"/> gets the chosen id, or null for <paramref name="defaultLabel"/>.
    /// </summary>
    public static ComboBox Create(string? current, string defaultLabel, Action<string?> set)
    {
        var items = new List<ComboBoxItem> { new() { Content = defaultLabel, Tag = "" } };
        if (!string.IsNullOrWhiteSpace(current) && !Zones.Any(z => string.Equals(z.Id, current, StringComparison.OrdinalIgnoreCase)))
        {
            items.Add(new ComboBoxItem { Content = $"{current} (not on this computer)", Tag = current });
        }

        items.AddRange(Zones.Select(z => new ComboBoxItem { Content = z.Label, Tag = z.Id }));
        var combo = new ComboBox
        {
            ItemsSource = items,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxDropDownHeight = 360,
            SelectedItem = items.FirstOrDefault(i => string.Equals((string?)i.Tag, current ?? "", StringComparison.OrdinalIgnoreCase)) ?? items[0],
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: string id })
            {
                var value = id.Length == 0 ? null : id;
                if (!string.Equals(value, current, StringComparison.Ordinal))
                {
                    current = value;
                    set(value);
                }
            }
        };
        return combo;
    }
}
