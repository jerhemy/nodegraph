using System.Collections;
using System.Text.Json.Nodes;

namespace NodeGraph.Abstractions;

/// <summary>
/// The unit of data that flows along a connection. Connections always carry a list of items;
/// a single value is a list of one.
/// </summary>
/// <param name="Json">The item's JSON value.</param>
/// <param name="Binary">Named binary attachments, stored in the blob store.</param>
/// <param name="PairedItem">Which input item(s) this item was derived from.</param>
public sealed record Item(
    JsonNode? Json,
    IReadOnlyDictionary<string, BlobRef>? Binary = null,
    ItemLineage? PairedItem = null)
{
    public static Item From<T>(T value) => new(NodeValueConverter.ToJson(value));
}

/// <summary>Lineage pointer from an output item back to the input item(s) it came from.</summary>
public sealed record ItemLineage(string InputPort, IReadOnlyList<int> Indexes)
{
    public static ItemLineage Of(string inputPort, int index) => new(inputPort, [index]);
}

/// <summary>Reference to a binary payload in the blob store.</summary>
public sealed record BlobRef(string Id, string MimeType, long Size, string? FileName = null);

/// <summary>
/// The item stream of a Many port. Distinct from <see cref="IReadOnlyList{T}"/>, which as a port type
/// means a single item whose value is a list.
/// </summary>
public sealed class Items<T> : IReadOnlyList<T>
{
    private readonly T[] _values;

    public Items(IEnumerable<T> values) => _values = values as T[] ?? values.ToArray();

    public static Items<T> Empty { get; } = new([]);

    public int Count => _values.Length;

    public T this[int index] => _values[index];

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_values).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _values.GetEnumerator();

    public static implicit operator Items<T>(T[] values) => new(values);

    public static implicit operator Items<T>(List<T> values) => new(values);
}

/// <summary>Factory helpers for <see cref="Items{T}"/>.</summary>
public static class Items
{
    public static Items<T> Of<T>(params T[] values) => new(values);
}
