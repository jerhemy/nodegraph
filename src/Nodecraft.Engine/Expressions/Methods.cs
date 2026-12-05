using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nodecraft.Engine.Expressions;

/// <summary>The built-in methods and global functions available to expressions.</summary>
internal static class Methods
{
    public static object? Invoke(object? target, string name, IReadOnlyList<object?> args, Env env) => target switch
    {
        NodeRef node => NodeMethod(node, name, env),
        InputRef => InputMethod(name, env),
        Namespace ns => NamespaceMethod(ns.Name, name, args),
        string s => StringMethod(s, name, args),
        JsonArray a => ArrayMethod(a, name, args),
        double d => NumberMethod(d, name, args),
        null => throw new ExpressionException($"Can't call '{name}()' on null."),
        _ => throw new ExpressionException($"'{name}()' isn't available on {TypeName(target)}."),
    };

    public static object? InvokeGlobal(string name, IReadOnlyList<object?> args)
    {
        var first = args.Count > 0 ? args[0] : null;
        return name switch
        {
            "String" => Values.ToText(first),
            "Number" => Values.ToNumber(first),
            "Boolean" => Values.Truthy(first),
            "parseFloat" => Values.ToNumber(Values.ToText(first).Trim()),
            "parseInt" => ParseInt(Values.ToText(first)),
            _ => throw new ExpressionException($"Unknown function '{name}'."),
        };
    }

    private static object? NodeMethod(NodeRef node, string name, Env env)
    {
        var items = env.Scope.NodeItems(node.Name);
        return name switch
        {
            "all" => Evaluator.WrapItems(items),
            "first" => items.Count > 0 ? Evaluator.WrapItems([items[0]])[0] : null,
            "last" => items.Count > 0 ? Evaluator.WrapItems([items[^1]])[0] : null,
            _ => throw new ExpressionException($"$('{node.Name}') has no '{name}()'. Use .item, .first(), .last() or .all()."),
        };
    }

    private static object? InputMethod(string name, Env env)
    {
        var items = env.Scope.InputItems;
        return name switch
        {
            "all" => Evaluator.WrapItems(items),
            "first" => items.Count > 0 ? Evaluator.WrapItems([items[0]])[0] : null,
            "last" => items.Count > 0 ? Evaluator.WrapItems([items[^1]])[0] : null,
            _ => throw new ExpressionException($"$input has no '{name}()'. Use .item, .first(), .last() or .all()."),
        };
    }

    private static object? NamespaceMethod(string ns, string name, IReadOnlyList<object?> args)
    {
        var first = args.Count > 0 ? args[0] : null;
        double Num(int i) => i < args.Count ? Values.ToNumber(args[i]) : double.NaN;

        return (ns, name) switch
        {
            ("Math", "round") => Math.Round(Num(0), MidpointRounding.AwayFromZero),
            ("Math", "floor") => Math.Floor(Num(0)),
            ("Math", "ceil") => Math.Ceiling(Num(0)),
            ("Math", "abs") => Math.Abs(Num(0)),
            ("Math", "sqrt") => Math.Sqrt(Num(0)),
            ("Math", "pow") => Math.Pow(Num(0), Num(1)),
            ("Math", "min") => args.Count == 0 ? double.PositiveInfinity : args.Select(Values.ToNumber).Min(),
            ("Math", "max") => args.Count == 0 ? double.NegativeInfinity : args.Select(Values.ToNumber).Max(),
            ("Math", "random") => Random.Shared.NextDouble(),
            ("JSON", "stringify") => first is null ? "null" : Values.ToJson(first)?.ToJsonString() ?? "null",
            ("JSON", "parse") => ParseJson(Values.ToText(first)),
            ("Object", "keys") => first is JsonObject o ? new JsonArray(o.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray()) : new JsonArray(),
            ("Object", "values") => first is JsonObject o2 ? new JsonArray(o2.Select(p => p.Value?.DeepClone()).ToArray()) : new JsonArray(),
            ("Array", "isArray") => first is JsonArray,
            _ => throw new ExpressionException($"Unknown function '{ns}.{name}()'."),
        };
    }

    private static object? StringMethod(string s, string name, IReadOnlyList<object?> args)
    {
        string Arg(int i) => i < args.Count ? Values.ToText(args[i]) : "";
        int? IntArg(int i) => i < args.Count && args[i] is not null ? (int)Values.ToNumber(args[i]) : null;

        return name switch
        {
            "toUpperCase" => s.ToUpperInvariant(),
            "toLowerCase" => s.ToLowerInvariant(),
            "trim" => s.Trim(),
            "trimStart" => s.TrimStart(),
            "trimEnd" => s.TrimEnd(),
            "includes" => s.Contains(Arg(0), StringComparison.Ordinal),
            "startsWith" => s.StartsWith(Arg(0), StringComparison.Ordinal),
            "endsWith" => s.EndsWith(Arg(0), StringComparison.Ordinal),
            "indexOf" => (double)s.IndexOf(Arg(0), StringComparison.Ordinal),
            "split" => new JsonArray((args.Count == 0 ? [s] : s.Split(Arg(0))).Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
            "replace" => ReplaceFirst(s, Arg(0), Arg(1)),
            "replaceAll" => Arg(0).Length == 0 ? s : s.Replace(Arg(0), Arg(1), StringComparison.Ordinal),
            "slice" or "substring" => Slice(s.Length, IntArg(0), IntArg(1), name == "substring") is var (start, end) ? s[start..end] : s,
            "padStart" => s.PadLeft(IntArg(0) ?? 0, args.Count > 1 ? Arg(1).FirstOrDefault(' ') : ' '),
            "padEnd" => s.PadRight(IntArg(0) ?? 0, args.Count > 1 ? Arg(1).FirstOrDefault(' ') : ' '),
            "toString" => s,
            _ => throw new ExpressionException($"'{name}()' isn't available on text."),
        };
    }

    private static object? ArrayMethod(JsonArray a, string name, IReadOnlyList<object?> args)
    {
        var first = args.Count > 0 ? args[0] : null;
        IEnumerable<object?> Elements() => a.Select(Values.FromJson);

        object? Apply(object? element, int index) => first is Closure c
            ? Evaluator.Invoke(c, [element, (double)index])
            : throw new ExpressionException($"'{name}()' takes a function, e.g. {name}(x => x.price).");

        switch (name)
        {
            case "map":
                return new JsonArray(Elements().Select((e, i) => Values.ToJson(Apply(e, i))).ToArray());
            case "filter":
                return new JsonArray(a.Where((e, i) => Values.Truthy(Apply(Values.FromJson(e), i))).Select(e => e?.DeepClone()).ToArray());
            case "find":
                return Elements().Select((e, i) => (e, i)).FirstOrDefault(p => Values.Truthy(Apply(p.e, p.i))).e;
            case "some":
                return Elements().Select((e, i) => (e, i)).Any(p => Values.Truthy(Apply(p.e, p.i)));
            case "every":
                return Elements().Select((e, i) => (e, i)).All(p => Values.Truthy(Apply(p.e, p.i)));
            case "reduce":
            {
                if (first is not Closure reducer)
                {
                    throw new ExpressionException("'reduce()' takes a function, e.g. reduce((sum, x) => sum + x, 0).");
                }

                var accumulator = args.Count > 1 ? args[1] : null;
                var index = 0;
                foreach (var element in Elements())
                {
                    accumulator = args.Count < 2 && index == 0
                        ? element
                        : Evaluator.Invoke(reducer, [accumulator, element, (double)index]);
                    index++;
                }

                return accumulator;
            }

            case "includes":
                return Elements().Any(e => Values.StrictEquals(e, first));
            case "indexOf":
                return (double)Elements().Select((e, i) => (e, i)).FirstOrDefault(p => Values.StrictEquals(p.e, first), (null, -1)).i;
            case "join":
                return string.Join(args.Count > 0 ? Values.ToText(first) : ",", Elements().Select(Values.ToText));
            case "slice":
            {
                var (start, end) = Slice(a.Count, args.Count > 0 ? (int)Values.ToNumber(first) : null,
                    args.Count > 1 ? (int)Values.ToNumber(args[1]) : null, substring: false);
                return new JsonArray(a.Skip(start).Take(end - start).Select(e => e?.DeepClone()).ToArray());
            }

            case "concat":
                return new JsonArray(a.Select(e => e?.DeepClone())
                    .Concat(args.SelectMany(x => x is JsonArray other ? other.Select(e => e?.DeepClone()) : [Values.ToJson(x)]))
                    .ToArray());
            case "reverse":
                return new JsonArray(a.Reverse().Select(e => e?.DeepClone()).ToArray());
            case "first":
                return a.Count > 0 ? Values.FromJson(a[0]) : null;
            case "last":
                return a.Count > 0 ? Values.FromJson(a[^1]) : null;
            case "sum":
                return Elements().Sum(Values.ToNumber);
            default:
                throw new ExpressionException($"'{name}()' isn't available on a list.");
        }
    }

    private static object? NumberMethod(double d, string name, IReadOnlyList<object?> args) => name switch
    {
        "toFixed" => d.ToString("F" + Math.Clamp(args.Count > 0 ? (int)Values.ToNumber(args[0]) : 0, 0, 20), CultureInfo.InvariantCulture),
        "toString" => Values.FormatNumber(d),
        _ => throw new ExpressionException($"'{name}()' isn't available on a number."),
    };

    private static (int Start, int End) Slice(int length, int? start, int? end, bool substring)
    {
        int Clamp(int value) => substring
            ? Math.Clamp(value, 0, length)
            : value < 0 ? Math.Max(length + value, 0) : Math.Min(value, length);

        var s = Clamp(start ?? 0);
        var e = Clamp(end ?? length);
        if (substring && s > e)
        {
            (s, e) = (e, s);
        }

        return (s, Math.Max(s, e));
    }

    private static string ReplaceFirst(string s, string find, string replacement)
    {
        var index = s.IndexOf(find, StringComparison.Ordinal);
        return index < 0 ? s : string.Concat(s.AsSpan(0, index), replacement, s.AsSpan(index + find.Length));
    }

    private static double ParseInt(string text)
    {
        var trimmed = text.Trim();
        var length = 0;
        while (length < trimmed.Length && (char.IsAsciiDigit(trimmed[length]) || (length == 0 && trimmed[0] is '-' or '+')))
        {
            length++;
        }

        return long.TryParse(trimmed.AsSpan(0, length), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : double.NaN;
    }

    private static object? ParseJson(string text)
    {
        try
        {
            return Values.FromJson(JsonNode.Parse(text));
        }
        catch (JsonException e)
        {
            throw new ExpressionException($"JSON.parse failed: {e.Message}");
        }
    }

    private static string TypeName(object? value) => value switch
    {
        bool => "true/false",
        JsonObject => "an object",
        Closure => "a function",
        _ => "this value",
    };
}
