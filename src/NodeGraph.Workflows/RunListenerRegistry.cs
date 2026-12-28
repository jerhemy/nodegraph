using System.Collections.Immutable;
using NodeGraph.Abstractions;

namespace NodeGraph.Workflows;

/// <summary>A run listener and the source (a plugin, or built-in) that provides it.</summary>
public sealed record RunListenerEntry(RunListenerRegistration Registration, string Source);

/// <summary>
/// The run listeners plugins provide, keyed by their id. Like node types, every listener belongs to a source, and
/// <see cref="ReplaceSource"/> swaps a source's listeners in one step, so a reloaded plugin's new version takes over
/// and a removed plugin's listeners are gone. Readers always see a consistent, immutable snapshot.
/// </summary>
public sealed class RunListenerRegistry
{
    private readonly Lock _lock = new();
    private volatile ImmutableDictionary<string, RunListenerEntry> _current =
        ImmutableDictionary<string, RunListenerEntry>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>Raised after the listeners change (on the thread that changed them).</summary>
    public event Action? Changed;

    public IReadOnlyList<RunListenerEntry> All =>
        [.. _current.Values.OrderBy(e => e.Registration.Descriptor.Type, StringComparer.Ordinal)];

    public RunListenerEntry? Find(string type) => _current.GetValueOrDefault(type);

    /// <summary>
    /// Makes <paramref name="registrations"/> the complete set of listeners from <paramref name="source"/>. A listener
    /// id that another source already provides is skipped and returned as a conflict.
    /// </summary>
    public IReadOnlyList<string> ReplaceSource(string source, IReadOnlyList<RunListenerRegistration> registrations)
    {
        var conflicts = new List<string>();
        bool changed;
        lock (_lock)
        {
            var before = _current;
            var listeners = before.Where(p => p.Value.Source != source).ToImmutableDictionary(StringComparer.Ordinal);
            foreach (var registration in registrations)
            {
                var type = registration.Descriptor.Type;
                if (listeners.TryGetValue(type, out var owner) && owner.Source != source)
                {
                    conflicts.Add($"listener {type} is already provided by {owner.Source}");
                    continue;
                }

                listeners = listeners.SetItem(type, new RunListenerEntry(registration, source));
            }

            changed = before.Count != 0 || listeners.Count != 0;
            _current = listeners;
        }

        if (changed)
        {
            Changed?.Invoke();
        }

        return conflicts;
    }

    public void RemoveSource(string source) => ReplaceSource(source, []);
}
