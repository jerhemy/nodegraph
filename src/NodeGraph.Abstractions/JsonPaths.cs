using System.Text;
using System.Text.Json.Nodes;

namespace NodeGraph.Abstractions;

/// <summary>
/// Small path language used by the JSON nodes and by the field a connection carries: <c>customer.name</c>, <c>items[0].id</c>, <c>items[*].name</c>,
/// <c>tags.*</c>, <c>["key.with.dots"]</c>. A leading <c>$</c> or <c>$.</c> is allowed and ignored.
/// <c>*</c> matches every property of an object or every element of an array.
/// </summary>
internal static class JsonPaths
{
    private abstract record Segment;

    private sealed record Key(string Name) : Segment;

    private sealed record Index(int Value) : Segment;

    private sealed record Wildcard : Segment;

    /// <summary>A concrete location: property names (string) and array indexes (int).</summary>
    internal sealed class Location(IReadOnlyList<object> steps)
    {
        public IReadOnlyList<object> Steps { get; } = steps;
    }

    /// <summary>Splits a field list on new lines and commas; blank entries are dropped.</summary>
    public static IReadOnlyList<string> SplitList(string? fields) =>
        (fields ?? "").Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Why <paramref name="path"/> can't name one field (empty, unreadable, or a wildcard), or null when it can.</summary>
    public static string? FieldProblem(string path)
    {
        try
        {
            var segments = Parse(path);
            return segments.Count == 0 ? "The field is empty."
                : segments.Any(s => s is Wildcard) ? $"'{path}' can match several values. Name one field, without *."
                : null;
        }
        catch (NodeExecutionException e)
        {
            return e.Message;
        }
    }

    /// <summary>All values the path matches, in document order. Missing paths match nothing.</summary>
    public static IEnumerable<JsonNode?> Select(JsonNode? root, string path) =>
        Locate(root, path).Select(l => Navigate(root, l.Steps));

    /// <summary>The first value the path matches, or <paramref name="found"/> false.</summary>
    public static JsonNode? First(JsonNode? root, string path, out bool found)
    {
        foreach (var location in Locate(root, path))
        {
            found = true;
            return Navigate(root, location.Steps);
        }

        found = false;
        return null;
    }

    /// <summary>A copy of <paramref name="root"/> holding only the given paths (and the objects/arrays around them).</summary>
    public static JsonNode? Keep(JsonNode? root, IEnumerable<string> paths)
    {
        var trie = new Trie();
        foreach (var path in paths)
        {
            foreach (var location in Locate(root, path))
            {
                trie.Add(location.Steps);
            }
        }

        if (trie.Leaf)
        {
            return root?.DeepClone();
        }

        return root switch
        {
            JsonObject or JsonArray => Copy(root, trie),
            _ => null,
        };
    }

    /// <summary>A copy of <paramref name="root"/> without the given paths.</summary>
    public static JsonNode? Remove(JsonNode? root, IEnumerable<string> paths)
    {
        var copy = root?.DeepClone();
        var locations = paths.SelectMany(p => Locate(root, p)).Select(l => l.Steps).ToList();

        // Deepest and highest array index first, so removing one location doesn't shift another.
        locations.Sort((a, b) => -Compare(a, b));
        foreach (var steps in locations)
        {
            if (steps.Count == 0)
            {
                return null;
            }

            var parent = Navigate(copy, steps.Take(steps.Count - 1).ToList());
            switch (parent, steps[^1])
            {
                case (JsonObject o, string name):
                    o.Remove(name);
                    break;
                case (JsonArray a, int i) when i < a.Count:
                    a.RemoveAt(i);
                    break;
            }
        }

        return copy;
    }

    /// <summary>Concrete locations the path matches in <paramref name="root"/>.</summary>
    public static IEnumerable<Location> Locate(JsonNode? root, string path)
    {
        var segments = Parse(path);
        var results = new List<Location>();
        Walk(root, segments, 0, [], results);
        return results;
    }

    private static void Walk(JsonNode? node, IReadOnlyList<Segment> segments, int at, List<object> prefix, List<Location> results)
    {
        if (at == segments.Count)
        {
            results.Add(new Location([.. prefix]));
            return;
        }

        void Step(object step, JsonNode? child)
        {
            prefix.Add(step);
            Walk(child, segments, at + 1, prefix, results);
            prefix.RemoveAt(prefix.Count - 1);
        }

        switch (segments[at], node)
        {
            case (Key key, JsonObject o) when o.TryGetPropertyValue(key.Name, out var child):
                Step(key.Name, child);
                break;
            case (Key key, JsonArray a) when int.TryParse(key.Name, out var i) && i >= 0 && i < a.Count:
                Step(i, a[i]);
                break;
            case (Index index, JsonArray a):
                var position = index.Value < 0 ? a.Count + index.Value : index.Value;
                if (position >= 0 && position < a.Count)
                {
                    Step(position, a[position]);
                }

                break;
            case (Wildcard, JsonObject o):
                foreach (var (name, child) in o.ToList())
                {
                    Step(name, child);
                }

                break;
            case (Wildcard, JsonArray a):
                for (var i = 0; i < a.Count; i++)
                {
                    Step(i, a[i]);
                }

                break;
        }
    }

    private static JsonNode? Navigate(JsonNode? node, IReadOnlyList<object> steps)
    {
        foreach (var step in steps)
        {
            node = (node, step) switch
            {
                (JsonObject o, string name) => o[name],
                (JsonArray a, int i) when i < a.Count => a[i],
                _ => null,
            };
        }

        return node;
    }

    private static JsonNode Copy(JsonNode node, Trie trie)
    {
        if (node is JsonObject o)
        {
            var result = new JsonObject();
            foreach (var (name, child) in o)
            {
                if (trie.Children.TryGetValue(name, out var sub))
                {
                    result[name] = sub.Leaf || child is not (JsonObject or JsonArray) ? child?.DeepClone() : Copy(child, sub);
                }
            }

            return result;
        }

        var array = (JsonArray)node;
        var list = new JsonArray();
        for (var i = 0; i < array.Count; i++)
        {
            if (trie.Children.TryGetValue(i, out var sub))
            {
                var child = array[i];
                list.Add(sub.Leaf || child is not (JsonObject or JsonArray) ? child?.DeepClone() : Copy(child, sub));
            }
        }

        return list;
    }

    private static int Compare(IReadOnlyList<object> a, IReadOnlyList<object> b)
    {
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            var c = (a[i], b[i]) switch
            {
                (int x, int y) => x.CompareTo(y),
                (string x, string y) => string.CompareOrdinal(x, y),
                (int, string) => -1,
                _ => 1,
            };
            if (c != 0)
            {
                return c;
            }
        }

        return a.Count.CompareTo(b.Count);
    }

    private static List<Segment> Parse(string path)
    {
        var text = path.Trim();
        if (text.StartsWith('$'))
        {
            text = text[1..].TrimStart('.');
        }

        var segments = new List<Segment>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '.')
            {
                i++;
                continue;
            }

            if (c == '[')
            {
                var end = FindClose(text, i);
                var inner = text[(i + 1)..end].Trim();
                i = end + 1;
                if (inner == "*")
                {
                    segments.Add(new Wildcard());
                }
                else if (inner.Length >= 2 && (inner[0] is '"' or '\'') && inner[^1] == inner[0])
                {
                    segments.Add(new Key(inner[1..^1]));
                }
                else if (int.TryParse(inner, out var index))
                {
                    segments.Add(new Index(index));
                }
                else
                {
                    throw new NodeExecutionException($"'[{inner}]' in path '{path}' isn't an index, * or a quoted key.");
                }

                continue;
            }

            var name = new StringBuilder();
            while (i < text.Length && text[i] is not '.' and not '[')
            {
                name.Append(text[i++]);
            }

            var segment = name.ToString().Trim();
            segments.Add(segment == "*" ? new Wildcard() : new Key(segment));
        }

        return segments;
    }

    private static int FindClose(string text, int open)
    {
        char? quote = null;
        for (var i = open + 1; i < text.Length; i++)
        {
            var c = text[i];
            if (quote is not null)
            {
                if (c == quote)
                {
                    quote = null;
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == ']')
            {
                return i;
            }
        }

        throw new NodeExecutionException($"Missing ']' in path '{text}'.");
    }

    private sealed class Trie
    {
        public Dictionary<object, Trie> Children { get; } = [];

        public bool Leaf { get; private set; }

        public void Add(IReadOnlyList<object> steps)
        {
            var node = this;
            foreach (var step in steps)
            {
                if (node.Leaf)
                {
                    return; // an ancestor is already kept whole
                }

                if (!node.Children.TryGetValue(step, out var next))
                {
                    node.Children[step] = next = new Trie();
                }

                node = next;
            }

            node.Leaf = true;
            node.Children.Clear();
        }
    }
}
