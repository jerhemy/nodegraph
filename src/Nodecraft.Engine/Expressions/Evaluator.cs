using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nodecraft.Engine.Expressions;

// Runtime values: null, bool, double, string, JsonObject, JsonArray, or one of the records below.
internal sealed record NodeRef(string Name);

internal sealed record InputRef;

internal sealed record Closure(LambdaExpr Lambda, Env Env);

internal sealed record Namespace(string Name);

internal sealed record Builtin(string Name);

internal sealed class Env(IExpressionScope scope, Env? parent)
{
    private readonly Dictionary<string, object?> _locals = [];

    public IExpressionScope Scope { get; } = scope;

    public Env With(IReadOnlyList<string> names, IReadOnlyList<object?> values)
    {
        var child = new Env(Scope, this);
        for (var i = 0; i < names.Count; i++)
        {
            child._locals[names[i]] = i < values.Count ? values[i] : null;
        }

        return child;
    }

    public bool TryGetLocal(string name, out object? value)
    {
        for (var env = this; env is not null; env = env.Parent)
        {
            if (env._locals.TryGetValue(name, out value))
            {
                return true;
            }
        }

        value = null;
        return false;
    }

    private Env? Parent { get; } = parent;
}

internal static class Evaluator
{
    private const int MaxDepth = 64;

    [ThreadStatic]
    private static int _depth;

    public static object? Eval(Expr expr, Env env)
    {
        _depth++;
        try
        {
            if (_depth > MaxDepth)
            {
                throw new ExpressionException("Expression is nested too deeply.");
            }

            return expr switch
            {
                LiteralExpr l => l.Value,
                NameExpr n => ResolveName(n.Name, env),
                MemberExpr m => Member(Eval(m.Target, env), m.Name, env),
                IndexExpr ix => Index(Eval(ix.Target, env), Eval(ix.Index, env), env),
                CallExpr c => Call(c, env),
                UnaryExpr u => Unary(u.Op, Eval(u.Operand, env)),
                BinaryExpr b => Binary(b, env),
                ConditionalExpr c => Values.Truthy(Eval(c.Condition, env)) ? Eval(c.WhenTrue, env) : Eval(c.WhenFalse, env),
                ArrayExpr a => new JsonArray(a.Elements.Select(e => Values.ToJson(Eval(e, env))).ToArray()),
                ObjectExpr o => BuildObject(o, env),
                LambdaExpr l => new Closure(l, env),
                _ => throw new ExpressionException($"Unsupported expression {expr.GetType().Name}."),
            };
        }
        finally
        {
            _depth--;
        }
    }

    private static JsonObject BuildObject(ObjectExpr o, Env env)
    {
        var result = new JsonObject();
        foreach (var (key, value) in o.Properties)
        {
            result[key] = Values.ToJson(Eval(value, env));
        }

        return result;
    }

    private static object? ResolveName(string name, Env env)
    {
        if (env.TryGetLocal(name, out var local))
        {
            return local;
        }

        var scope = env.Scope;
        return name switch
        {
            "$json" => Values.FromJson(scope.Json),
            "$input" => new InputRef(),
            "$itemIndex" => (double)scope.ItemIndex,
            "$now" => scope.Now.ToString("o", CultureInfo.InvariantCulture),
            "$today" => scope.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "$workflow" => scope.Workflow,
            "$execution" => scope.Execution,
            "$inputs" => scope.Inputs,
            "$node" => new Namespace("$node"),
            "Math" or "JSON" or "Object" or "Array" => new Namespace(name),
            "$" or "String" or "Number" or "Boolean" or "parseInt" or "parseFloat" => new Builtin(name),
            _ => throw new ExpressionException($"Unknown name '{name}'."),
        };
    }

    private static object? Member(object? target, string name, Env env) => target switch
    {
        null => null,
        JsonObject o => o.TryGetPropertyValue(name, out var v) ? Values.FromJson(v) : null,
        JsonArray a when name == "length" => (double)a.Count,
        string s when name == "length" => (double)s.Length,
        NodeRef n => name switch
        {
            "item" => WrapItem(env.Scope.PairedItem(n.Name)),
            "json" => env.Scope.NodeItems(n.Name) is { Count: > 0 } items ? Values.FromJson(items[0]) : null,
            "isExecuted" => TryNodeItems(env, n.Name) is not null,
            _ => throw new ExpressionException($"$('{n.Name}') has no '{name}'. Use .item, .first(), .last() or .all()."),
        },
        InputRef => name switch
        {
            "item" => WrapItem(env.Scope.Json),
            _ => throw new ExpressionException($"$input has no '{name}'. Use .item, .first(), .last() or .all()."),
        },
        Namespace { Name: "Math" } => name switch
        {
            "PI" => Math.PI,
            "E" => Math.E,
            _ => null,
        },
        _ => null,
    };

    private static object? Index(object? target, object? index, Env env) => target switch
    {
        null => null,
        JsonArray a => ValidIndex(index, a.Count) is { } i ? Values.FromJson(a[i]) : null,
        string s => ValidIndex(index, s.Length) is { } i ? s[i].ToString() : null,
        Namespace { Name: "$node" } => new NodeRef(Values.ToText(index)),
        _ => Member(target, Values.ToText(index), env),
    };

    internal static int? ValidIndex(object? index, int count) =>
        index is double d && d >= 0 && d < count && d == Math.Floor(d) ? (int)d : null;

    private static object? Call(CallExpr call, Env env)
    {
        var args = call.Args.Select(a => Eval(a, env)).ToList();
        if (call.Callee is MemberExpr member)
        {
            return Methods.Invoke(Eval(member.Target, env), member.Name, args, env);
        }

        var callee = Eval(call.Callee, env);
        return callee switch
        {
            Builtin { Name: "$" } => new NodeRef(args.Count > 0 && args[0] is string s
                ? s
                : throw new ExpressionException("$() takes a node name, e.g. $('HTTP Request').")),
            Builtin b => Methods.InvokeGlobal(b.Name, args),
            Closure c => Invoke(c, args),
            _ => throw new ExpressionException("That value can't be called."),
        };
    }

    public static object? Invoke(Closure closure, IReadOnlyList<object?> args) =>
        Eval(closure.Lambda.Body, closure.Env.With(closure.Lambda.Parameters, args));

    private static object? Unary(string op, object? value) => op switch
    {
        "!" => !Values.Truthy(value),
        "-" => -Values.ToNumber(value),
        _ => Values.ToNumber(value),
    };

    private static object? Binary(BinaryExpr b, Env env)
    {
        switch (b.Op)
        {
            case "&&":
            {
                var left = Eval(b.Left, env);
                return Values.Truthy(left) ? Eval(b.Right, env) : left;
            }

            case "||":
            {
                var left = Eval(b.Left, env);
                return Values.Truthy(left) ? left : Eval(b.Right, env);
            }

            case "??":
                return Eval(b.Left, env) ?? Eval(b.Right, env);
        }

        var l = Eval(b.Left, env);
        var r = Eval(b.Right, env);
        return b.Op switch
        {
            "+" when l is string || r is string => Values.ToText(l) + Values.ToText(r),
            "+" => Values.ToNumber(l) + Values.ToNumber(r),
            "-" => Values.ToNumber(l) - Values.ToNumber(r),
            "*" => Values.ToNumber(l) * Values.ToNumber(r),
            "/" => Values.ToNumber(l) / Values.ToNumber(r),
            "%" => Values.ToNumber(l) % Values.ToNumber(r),
            "==" => Values.LooseEquals(l, r),
            "!=" => !Values.LooseEquals(l, r),
            "===" => Values.StrictEquals(l, r),
            "!==" => !Values.StrictEquals(l, r),
            "<" => Values.Compare(l, r) is { } c1 && c1 < 0,
            "<=" => Values.Compare(l, r) is { } c2 && c2 <= 0,
            ">" => Values.Compare(l, r) is { } c3 && c3 > 0,
            ">=" => Values.Compare(l, r) is { } c4 && c4 >= 0,
            _ => throw new ExpressionException($"Unknown operator '{b.Op}'."),
        };
    }

    private static JsonObject? WrapItem(JsonNode? json) => new() { ["json"] = json?.DeepClone() };

    private static IReadOnlyList<JsonNode?>? TryNodeItems(Env env, string name)
    {
        try
        {
            return env.Scope.NodeItems(name);
        }
        catch (ExpressionException)
        {
            return null;
        }
    }

    internal static JsonArray WrapItems(IEnumerable<JsonNode?> items) =>
        new(items.Select(i => (JsonNode?)new JsonObject { ["json"] = i?.DeepClone() }).ToArray());
}

internal static class Values
{
    public static object? FromJson(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        },

        // Cast so the switch's type is object: otherwise it's JsonNode, and the converted primitives above
        // would be wrapped straight back into JsonValues by JsonNode's implicit operators.
        _ => (object)node,
    };

    public static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        double d when double.IsFinite(d) && d == Math.Floor(d) && Math.Abs(d) < 9e15 => JsonValue.Create((long)d),
        double d when double.IsFinite(d) => JsonValue.Create(d),
        double => null,
        string s => JsonValue.Create(s),
        JsonNode n => n.DeepClone(),
        NodeRef n => throw new ExpressionException($"$('{n.Name}') is a node, not a value. Use .item.json or .first().json."),
        InputRef => throw new ExpressionException("$input is not a value. Use $json, $input.item.json or $input.all()."),
        Closure => throw new ExpressionException("A function can't be used as a value."),
        _ => throw new ExpressionException("That value can't be used as data."),
    };

    public static bool Truthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        double d => d != 0 && !double.IsNaN(d),
        string s => s.Length > 0,
        _ => true,
    };

    public static double ToNumber(object? value) => value switch
    {
        null => 0,
        bool b => b ? 1 : 0,
        double d => d,
        string s when s.Trim().Length == 0 => 0,
        string s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN,
        _ => double.NaN,
    };

    public static string ToText(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        double d => FormatNumber(d),
        string s => s,
        JsonNode n => n.ToJsonString(),
        NodeRef n => $"[node {n.Name}]",
        _ => "",
    };

    public static string FormatNumber(double d) =>
        double.IsNaN(d) ? "NaN"
        : double.IsInfinity(d) ? (d > 0 ? "Infinity" : "-Infinity")
        : d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture)
        : d.ToString("R", CultureInfo.InvariantCulture);

    public static bool StrictEquals(object? a, object? b) => (a, b) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (double x, double y) => x == y,
        (string x, string y) => string.Equals(x, y, StringComparison.Ordinal),
        (bool x, bool y) => x == y,
        (JsonNode x, JsonNode y) => JsonNode.DeepEquals(x, y),
        _ => false,
    };

    public static bool LooseEquals(object? a, object? b) => (a, b) switch
    {
        (double, string) or (string, double) or (bool, _) or (_, bool) when a is not null && b is not null =>
            ToNumber(a) == ToNumber(b),
        _ => StrictEquals(a, b),
    };

    public static int? Compare(object? a, object? b)
    {
        if (a is string x && b is string y)
        {
            return string.CompareOrdinal(x, y);
        }

        var l = ToNumber(a);
        var r = ToNumber(b);
        return double.IsNaN(l) || double.IsNaN(r) ? null : l.CompareTo(r);
    }
}
