using NodeGraph.Engine.Runs;
using static NodeGraph.Engine.Tests.Flow;

namespace NodeGraph.Engine.Tests;

public sealed class DataNodeTests
{
    private static readonly object Leases = new
    {
        status = "ok",
        meta = new { count = 3, host = "pfsense" },
        data = new[]
        {
            new { ip = "10.0.0.3", mac = "aa", hostname = "pi-b", active = true },
            new { ip = "10.0.0.1", mac = "bb", hostname = "pi-a", active = false },
            new { ip = "10.0.0.2", mac = "aa", hostname = "pi-c", active = true },
        },
    };

    [Fact]
    public async Task Parse_json_parses_text_and_routes_invalid_text()
    {
        using var host = new TestHost();
        var workflow = Manual(new[] { new { body = """{ "a": [1, 2], /* comment */ "b": "x", }""" }, new { body = "not json" } })
            .Node("parse", "json.parse", parameters: Params(("failOnError", false)), inputs: new() { ["text"] = Expr("{{ $json.body }}") })
            .Link("trigger", "fired", "parse", "trigger")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal("""[{"a":[1,2],"b":"x"}]""", run.Output("parse", "data").Json());
        Assert.Equal("""["not json"]""", run.Output("parse", "invalid").Json());
    }

    [Fact]
    public async Task Keep_fields_trims_nested_paths_and_wildcards()
    {
        using var host = new TestHost();
        var workflow = Manual(Leases)
            .Node("keep", "json.fields", parameters: Params(("mode", "keep"), ("fields", "meta.count\ndata[*].ip, data[*].hostname")),
                inputs: new() { ["data"] = Expr("{{ $json }}") })
            .Link("trigger", "fired", "keep", "trigger")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal(
            """[{"meta":{"count":3},"data":[{"ip":"10.0.0.3","hostname":"pi-b"},{"ip":"10.0.0.1","hostname":"pi-a"},{"ip":"10.0.0.2","hostname":"pi-c"}]}]""",
            run.Output("keep", "result").Json());
    }

    [Fact]
    public async Task Remove_fields_drops_paths_and_array_elements()
    {
        using var host = new TestHost();
        var workflow = Manual(Leases)
            .Node("remove", "json.fields", parameters: Params(("mode", "remove"), ("fields", "meta\ndata[*].mac\ndata[0]\nstatus")),
                inputs: new() { ["data"] = Expr("{{ $json }}") })
            .Link("trigger", "fired", "remove", "trigger")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal(
            """[{"data":[{"ip":"10.0.0.1","hostname":"pi-a","active":false},{"ip":"10.0.0.2","hostname":"pi-c","active":true}]}]""",
            run.Output("remove", "result").Json());
    }

    [Fact]
    public async Task Get_value_returns_first_list_or_split_items()
    {
        using var host = new TestHost();
        var workflow = Manual(Leases)
            .Node("first", "json.get", inputs: new() { ["data"] = Expr("{{ $json }}"), ["path"] = Value("$.data[-1].hostname") })
            .Node("list", "json.get", parameters: Params(("matches", "list")),
                inputs: new() { ["data"] = Expr("{{ $json }}"), ["path"] = Value("data[*].ip") })
            .Node("split", "json.get", parameters: Params(("matches", "splitIntoItems")),
                inputs: new() { ["data"] = Expr("{{ $json }}"), ["path"] = Value("data") })
            .Node("missing", "json.get", inputs: new() { ["data"] = Expr("{{ $json.meta }}"), ["path"] = Value("nope") })
            .Link("trigger", "fired", "first", "trigger")
            .Link("trigger", "fired", "list", "trigger")
            .Link("trigger", "fired", "split", "trigger")
            .Link("trigger", "fired", "missing", "trigger")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal("""["pi-c"]""", run.Output("first", "value").Json());
        Assert.Equal("""[["10.0.0.3","10.0.0.1","10.0.0.2"]]""", run.Output("list", "value").Json());
        Assert.Single(run.Output("split", "value")); // one match (the array itself)
        Assert.Equal("""[{"count":3,"host":"pfsense"}]""", run.Output("missing", "missing").Json());
    }

    [Fact]
    public async Task Sort_and_remove_duplicates_work_on_all_items()
    {
        using var host = new TestHost();
        var workflow = Manual(Leases)
            .Node("split", "items.split-out", inputs: new() { ["list"] = Expr("{{ $json.data }}") })
            .Node("sort", "items.sort", parameters: Params(("field", "ip"), ("direction", "descending")))
            .Node("dedupe", "items.dedupe", parameters: Params(("fields", "mac")))
            .Link("trigger", "fired", "split", "trigger")
            .Link("split", "item", "sort", "items")
            .Link("sort", "sorted", "dedupe", "items")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal(["10.0.0.3", "10.0.0.2", "10.0.0.1"], run.Output("sort", "sorted").Select(i => i!["ip"]!.GetValue<string>()));
        Assert.Equal(["10.0.0.3", "10.0.0.1"], run.Output("dedupe", "unique").Select(i => i!["ip"]!.GetValue<string>()));
        Assert.Equal(["10.0.0.2"], run.Output("dedupe", "duplicates").Select(i => i!["ip"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Encode_hashes_and_round_trips_base64()
    {
        using var host = new TestHost();
        var workflow = Manual(new { text = "hello" })
            .Node("sha", "data.encode", inputs: new() { ["text"] = Expr("{{ $json.text }}") })
            .Node("b64", "data.encode", parameters: Params(("operation", "base64Encode")), inputs: new() { ["text"] = Expr("{{ $json.text }}") })
            .Node("back", "data.encode", parameters: Params(("operation", "base64Decode")), inputs: new() { ["text"] = Expr("{{ $json }}") })
            .Link("trigger", "fired", "sha", "trigger")
            .Link("trigger", "fired", "b64", "trigger")
            .Link("b64", "result", "back", "trigger")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal("""["2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"]""", run.Output("sha", "result").Json());
        Assert.Equal("""["aGVsbG8="]""", run.Output("b64", "result").Json());
        Assert.Equal("""["hello"]""", run.Output("back", "result").Json());
    }

    [Fact]
    public async Task Stop_and_error_fails_the_run_with_the_message()
    {
        using var host = new TestHost();
        var workflow = Manual(new { id = 7 })
            .Node("stop", "flow.stop", inputs: new() { ["message"] = Expr("Order {{ $json.id }} has no customer") })
            .Link("trigger", "fired", "stop", "value")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("Order 7 has no customer", run.Nodes["stop"].Error!.Message);
    }
}
