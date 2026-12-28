using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace NodeGraph.Engine.Expressions;

/// <summary>
/// n8n-style template expressions: text with <c>{{ … }}</c> blocks holding a small, sandboxed JavaScript-like
/// language. A template that is a single block evaluates to that block's typed value; anything else becomes text.
/// </summary>
/// <remarks>
/// Supported: literals, <c>$json</c>, <c>$input</c>, <c>$('Node')</c> / <c>$node["Node"]</c>, <c>$itemIndex</c>,
/// <c>$now</c>, <c>$today</c>, <c>$workflow</c>, <c>$execution</c>, <c>$inputs</c>; member and index access (null-safe);
/// arithmetic, comparison, logical, <c>??</c> and ternary operators; array and object literals; arrow functions
/// for array methods; a handful of string, array, number, <c>Math</c>, <c>JSON</c> and <c>Object</c> helpers.
/// There is no assignment, no loops, and no access to .NET, so templates can't have side effects.
/// </remarks>
public sealed class Template
{
    private static readonly ConcurrentDictionary<string, Template> Cache = new(StringComparer.Ordinal);

    private readonly IReadOnlyList<object> _segments; // string | Expr

    private Template(string source, IReadOnlyList<object> segments)
    {
        Source = source;
        _segments = segments;
    }

    public string Source { get; }

    public static Template Parse(string source)
    {
        if (Cache.TryGetValue(source, out var cached))
        {
            return cached;
        }

        var template = new Template(source, Split(source));
        if (Cache.Count < 10_000)
        {
            Cache.TryAdd(source, template);
        }

        return template;
    }

    /// <summary>Evaluates the template. Throws <see cref="ExpressionException"/> on errors.</summary>
    public JsonNode? Evaluate(IExpressionScope scope)
    {
        var expressions = _segments.OfType<Expr>().ToList();
        if (expressions.Count == 1 && _segments.All(s => s is Expr || ((string)s).Trim().Length == 0))
        {
            return Values.ToJson(Evaluator.Eval(expressions[0], new Env(scope, null)));
        }

        if (expressions.Count == 0)
        {
            return JsonValue.Create(Source);
        }

        var text = new StringBuilder();
        foreach (var segment in _segments)
        {
            text.Append(segment is Expr e ? Values.ToText(Evaluator.Eval(e, new Env(scope, null))) : (string)segment);
        }

        return JsonValue.Create(text.ToString());
    }

    /// <summary>Convenience: parse and evaluate.</summary>
    public static JsonNode? Evaluate(string source, IExpressionScope scope) => Parse(source).Evaluate(scope);

    private static List<object> Split(string source)
    {
        var segments = new List<object>();
        var position = 0;
        while (position < source.Length)
        {
            var open = source.IndexOf("{{", position, StringComparison.Ordinal);
            if (open < 0)
            {
                segments.Add(source[position..]);
                break;
            }

            if (open > position)
            {
                segments.Add(source[position..open]);
            }

            var close = FindClose(source, open + 2);
            if (close < 0)
            {
                throw new ExpressionException($"Missing '}}}}' for the '{{{{' at position {open}.");
            }

            var body = source[(open + 2)..close];
            if (body.Trim().Length == 0)
            {
                throw new ExpressionException($"Empty expression at position {open}.");
            }

            segments.Add(new Parser(body, open + 2).ParseAll());
            position = close + 2;
        }

        return segments;
    }

    // Finds the closing "}}", skipping string literals so "}}" inside quotes doesn't end the block.
    private static int FindClose(string source, int start)
    {
        char? quote = null;
        for (var i = start; i < source.Length; i++)
        {
            var c = source[i];
            if (quote is not null)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = null;
                }
            }
            else if (c is '\'' or '"' or '`')
            {
                quote = c;
            }
            else if (c == '}' && i + 1 < source.Length && source[i + 1] == '}')
            {
                // "}}}" closes an object literal first: prefer the last brace of a run.
                var end = i;
                while (end + 2 < source.Length && source[end + 2] == '}')
                {
                    end++;
                }

                return end;
            }
        }

        return -1;
    }
}

internal abstract record Expr;

internal sealed record LiteralExpr(object? Value) : Expr;

internal sealed record NameExpr(string Name) : Expr;

internal sealed record MemberExpr(Expr Target, string Name) : Expr;

internal sealed record IndexExpr(Expr Target, Expr Index) : Expr;

internal sealed record CallExpr(Expr Callee, IReadOnlyList<Expr> Args) : Expr;

internal sealed record UnaryExpr(string Op, Expr Operand) : Expr;

internal sealed record BinaryExpr(string Op, Expr Left, Expr Right) : Expr;

internal sealed record ConditionalExpr(Expr Condition, Expr WhenTrue, Expr WhenFalse) : Expr;

internal sealed record ArrayExpr(IReadOnlyList<Expr> Elements) : Expr;

internal sealed record ObjectExpr(IReadOnlyList<(string Key, Expr Value)> Properties) : Expr;

internal sealed record LambdaExpr(IReadOnlyList<string> Parameters, Expr Body) : Expr;

internal enum TokenKind
{
    Number,
    String,
    Identifier,
    Operator,
    End,
}

internal readonly record struct Token(TokenKind Kind, string Text, int Position, double Number = 0);

internal static class Lexer
{
    private static readonly string[] Operators =
    [
        "===", "!==", "==", "!=", "<=", ">=", "&&", "||", "??", "=>", "?.",
        "+", "-", "*", "/", "%", "<", ">", "!", "?", ":", ".", ",", "(", ")", "[", "]", "{", "}",
    ];

    public static List<Token> Tokenize(string text, int offset)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            var start = i;
            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
            {
                while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.'))
                {
                    i++;
                }

                if (i < text.Length && text[i] is 'e' or 'E')
                {
                    i++;
                    if (i < text.Length && text[i] is '+' or '-')
                    {
                        i++;
                    }

                    while (i < text.Length && char.IsAsciiDigit(text[i]))
                    {
                        i++;
                    }
                }

                var literal = text[start..i];
                if (!double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    throw new ExpressionException($"Invalid number '{literal}' at position {offset + start}.");
                }

                tokens.Add(new(TokenKind.Number, literal, offset + start, number));
                continue;
            }

            if (c is '\'' or '"' or '`')
            {
                var value = new StringBuilder();
                i++;
                while (true)
                {
                    if (i >= text.Length)
                    {
                        throw new ExpressionException($"Unterminated string at position {offset + start}.");
                    }

                    var ch = text[i++];
                    if (ch == c)
                    {
                        break;
                    }

                    if (ch == '\\' && i < text.Length)
                    {
                        var escaped = text[i++];
                        value.Append(escaped switch
                        {
                            'n' => '\n',
                            't' => '\t',
                            'r' => '\r',
                            _ => escaped,
                        });
                    }
                    else
                    {
                        value.Append(ch);
                    }
                }

                tokens.Add(new(TokenKind.String, value.ToString(), offset + start));
                continue;
            }

            if (char.IsLetter(c) || c is '_' or '$')
            {
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '$'))
                {
                    i++;
                }

                tokens.Add(new(TokenKind.Identifier, text[start..i], offset + start));
                continue;
            }

            var op = Operators.FirstOrDefault(o => string.CompareOrdinal(text, i, o, 0, o.Length) == 0);
            if (op is null)
            {
                throw new ExpressionException($"Unexpected character '{c}' at position {offset + start}.");
            }

            tokens.Add(new(TokenKind.Operator, op, offset + start));
            i += op.Length;
        }

        tokens.Add(new(TokenKind.End, "", offset + text.Length));
        return tokens;
    }
}

internal sealed class Parser(string text, int offset)
{
    private readonly List<Token> _tokens = Lexer.Tokenize(text, offset);
    private int _position;

    private Token Current => _tokens[_position];

    public Expr ParseAll()
    {
        var expr = ParseExpression();
        if (Current.Kind != TokenKind.End)
        {
            throw Error($"Unexpected '{Current.Text}'");
        }

        return expr;
    }

    private Expr ParseExpression()
    {
        if (TryParseLambda(out var lambda))
        {
            return lambda;
        }

        var condition = ParseBinary(0);
        if (!Accept("?"))
        {
            return condition;
        }

        var whenTrue = ParseExpression();
        Expect(":");
        var whenFalse = ParseExpression();
        return new ConditionalExpr(condition, whenTrue, whenFalse);
    }

    private bool TryParseLambda(out Expr lambda)
    {
        lambda = null!;
        var start = _position;
        var parameters = new List<string>();
        if (Current.Kind == TokenKind.Identifier && Peek(1) is { Kind: TokenKind.Operator, Text: "=>" })
        {
            parameters.Add(Current.Text);
            _position += 2;
        }
        else if (IsOperator(Current, "("))
        {
            var i = _position + 1;
            while (_tokens[i].Kind == TokenKind.Identifier)
            {
                parameters.Add(_tokens[i].Text);
                i++;
                if (IsOperator(_tokens[i], ","))
                {
                    i++;
                }
                else
                {
                    break;
                }
            }

            if (!IsOperator(_tokens[i], ")") || !IsOperator(_tokens[i + 1], "=>"))
            {
                return false;
            }

            _position = i + 2;
        }
        else
        {
            return false;
        }

        if (_position == start)
        {
            return false;
        }

        lambda = new LambdaExpr(parameters, ParseExpression());
        return true;
    }

    private static readonly string[][] Precedence =
    [
        ["??"],
        ["||"],
        ["&&"],
        ["==", "!=", "===", "!=="],
        ["<", "<=", ">", ">="],
        ["+", "-"],
        ["*", "/", "%"],
    ];

    private Expr ParseBinary(int level)
    {
        if (level == Precedence.Length)
        {
            return ParseUnary();
        }

        var left = ParseBinary(level + 1);
        while (Current.Kind == TokenKind.Operator && Precedence[level].Contains(Current.Text))
        {
            var op = Current.Text;
            _position++;
            left = new BinaryExpr(op, left, ParseBinary(level + 1));
        }

        return left;
    }

    private Expr ParseUnary()
    {
        if (Current.Kind == TokenKind.Operator && Current.Text is "!" or "-" or "+")
        {
            var op = Current.Text;
            _position++;
            return new UnaryExpr(op, ParseUnary());
        }

        return ParsePostfix(ParsePrimary());
    }

    private Expr ParsePostfix(Expr expr)
    {
        while (true)
        {
            if (Accept(".") || Accept("?."))
            {
                if (Current.Kind != TokenKind.Identifier)
                {
                    throw Error("Expected a property name");
                }

                expr = new MemberExpr(expr, Current.Text);
                _position++;
            }
            else if (Accept("["))
            {
                var index = ParseExpression();
                Expect("]");
                expr = new IndexExpr(expr, index);
            }
            else if (Accept("("))
            {
                expr = new CallExpr(expr, ParseList(")"));
            }
            else
            {
                return expr;
            }
        }
    }

    private Expr ParsePrimary()
    {
        var token = Current;
        switch (token.Kind)
        {
            case TokenKind.Number:
                _position++;
                return new LiteralExpr(token.Number);
            case TokenKind.String:
                _position++;
                return new LiteralExpr(token.Text);
            case TokenKind.Identifier:
                _position++;
                return token.Text switch
                {
                    "true" => new LiteralExpr(true),
                    "false" => new LiteralExpr(false),
                    "null" or "undefined" => new LiteralExpr(null),
                    _ => new NameExpr(token.Text),
                };
        }

        if (Accept("("))
        {
            var inner = ParseExpression();
            Expect(")");
            return inner;
        }

        if (Accept("["))
        {
            return new ArrayExpr(ParseList("]"));
        }

        if (Accept("{"))
        {
            var properties = new List<(string, Expr)>();
            while (!Accept("}"))
            {
                if (Current.Kind is not (TokenKind.Identifier or TokenKind.String))
                {
                    throw Error("Expected a property name");
                }

                var key = Current.Text;
                _position++;
                Expect(":");
                properties.Add((key, ParseExpression()));
                if (!Accept(","))
                {
                    Expect("}");
                    break;
                }
            }

            return new ObjectExpr(properties);
        }

        throw Error(token.Kind == TokenKind.End ? "Unexpected end of expression" : $"Unexpected '{token.Text}'");
    }

    private List<Expr> ParseList(string close)
    {
        var items = new List<Expr>();
        if (Accept(close))
        {
            return items;
        }

        do
        {
            items.Add(ParseExpression());
        }
        while (Accept(","));

        Expect(close);
        return items;
    }

    private Token Peek(int ahead) => _tokens[Math.Min(_position + ahead, _tokens.Count - 1)];

    private static bool IsOperator(Token token, string op) => token.Kind == TokenKind.Operator && token.Text == op;

    private bool Accept(string op)
    {
        if (IsOperator(Current, op))
        {
            _position++;
            return true;
        }

        return false;
    }

    private void Expect(string op)
    {
        if (!Accept(op))
        {
            throw Error(Current.Kind == TokenKind.End ? $"Expected '{op}' before the end" : $"Expected '{op}' but found '{Current.Text}'");
        }
    }

    private ExpressionException Error(string message) => new($"{message} at position {Current.Position}.");
}
