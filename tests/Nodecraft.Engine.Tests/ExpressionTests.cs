using System.Text.Json.Nodes;
using Nodecraft.Engine.Expressions;

namespace Nodecraft.Engine.Tests;

public sealed class ExpressionTests
{
    private static readonly StaticExpressionScope Scope = new()
    {
        Json = JsonNode.Parse("""{"name":"Ada","price":120,"tags":["a","b"],"items":[{"p":2},{"p":3}],"active":true,"none":null}"""),
        Nodes = new()
        {
            ["HTTP Request"] = [JsonNode.Parse("""{"status":200}"""), JsonNode.Parse("""{"status":404}""")],
        },
    };

    [Theory]
    [InlineData("{{ $json.price * 1.5 }}", "180")]
    [InlineData("{{ $json.price / 100 }}", "1.2")]
    [InlineData("{{ $json.price > 100 }}", "true")]
    [InlineData("{{ $json.name }}", "\"Ada\"")]
    [InlineData("Hello {{ $json.name }}!", "\"Hello Ada!\"")]
    [InlineData("{{ $json.tags }}", "[\"a\",\"b\"]")]
    [InlineData("{{ $json.tags.length }}", "2")]
    [InlineData("{{ $json.tags[1].toUpperCase() }}", "\"B\"")]
    [InlineData("{{ $json['name'] }}", "\"Ada\"")]
    [InlineData("{{ $json.missing.deeper }}", "null")]
    [InlineData("{{ $json.missing ?? 'fallback' }}", "\"fallback\"")]
    [InlineData("{{ $json.active ? 'on' : 'off' }}", "\"on\"")]
    [InlineData("{{ !$json.active || $json.price >= 120 }}", "true")]
    [InlineData("{{ $json.items.map(i => i.p * 10) }}", "[20,30]")]
    [InlineData("{{ $json.items.filter(i => i.p > 2).length }}", "1")]
    [InlineData("{{ $json.items.reduce((sum, i) => sum + i.p, 0) }}", "5")]
    [InlineData("{{ $json.tags.join('-') }}", "\"a-b\"")]
    [InlineData("{{ { total: $json.price, name: $json.name } }}", "{\"total\":120,\"name\":\"Ada\"}")]
    [InlineData("{{ [1, 2, 3].includes(2) }}", "true")]
    [InlineData("{{ Math.round(2.5) + Math.max(1, 4) }}", "7")]
    [InlineData("{{ (0.1 + 0.2).toFixed(2) }}", "\"0.30\"")]
    [InlineData("{{ $('HTTP Request').first().json.status }}", "200")]
    [InlineData("{{ $('HTTP Request').all().length }}", "2")]
    [InlineData("{{ $node['HTTP Request'].json.status }}", "200")]
    [InlineData("{{ $('HTTP Request').item.json.status }}", "200")]
    [InlineData("{{ JSON.stringify({a: 1}) == '{\"a\":1}' }}", "true")]
    [InlineData("{{ Object.keys($json.items[0]) }}", "[\"p\"]")]
    [InlineData("{{ '5' == 5 }}", "true")]
    [InlineData("{{ '5' === 5 }}", "false")]
    [InlineData("{{ 'abc'.slice(-2) }}", "\"bc\"")]
    [InlineData("{{ parseInt('42px') + 1 }}", "43")]
    [InlineData("{{ $input.item.json.name }}", "\"Ada\"")]
    [InlineData("no braces", "\"no braces\"")]
    [InlineData("{{ 1 }}{{ 2 }}", "\"12\"")]
    [InlineData("{{ $json.none }} items", "\" items\"")]
    public void Evaluates(string template, string expected)
    {
        var result = Template.Evaluate(template, Scope);
        Assert.Equal(expected, result?.ToJsonString() ?? "null");
    }

    [Theory]
    [InlineData("{{ nope }}", "Unknown name 'nope'")]
    [InlineData("{{ $json.name", "Missing '}}'")]
    [InlineData("{{ 'open }}", "Missing '}}'")]
    [InlineData("{{ 1 + }}", "Unexpected end")]
    [InlineData("{{ $('Missing').first() }}", "No node named 'Missing'")]
    [InlineData("{{ $json.name.nope() }}", "'nope()' isn't available on text")]
    [InlineData("{{ }}", "Empty expression")]
    [InlineData("{{ $('HTTP Request') }}", "is a node, not a value")]
    public void Reports_errors(string template, string message)
    {
        var error = Assert.Throws<ExpressionException>(() => Template.Evaluate(template, Scope));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void Evaluation_does_not_change_the_input()
    {
        var before = Scope.Json!.ToJsonString();
        Template.Evaluate("{{ $json.items.map(i => i).reverse() }}", Scope);
        Assert.Equal(before, Scope.Json.ToJsonString());
    }
}
