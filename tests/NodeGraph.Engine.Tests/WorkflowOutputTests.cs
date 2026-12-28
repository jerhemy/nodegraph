using NodeGraph.Engine.Runs;
using static NodeGraph.Engine.Tests.Flow;

namespace NodeGraph.Engine.Tests;

public sealed class WorkflowOutputTests : IDisposable
{
    private readonly TestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task One_item_is_the_result_itself()
    {
        var run = await _host.RunAsync(Manual(new { name = "Ada" })
            .Node("out", "core.output")
            .Link("trigger", "fired", "out", "value")
            .Build());

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal("""{"name":"Ada"}""", run.Result!.ToJsonString());
    }

    [Fact]
    public async Task Several_items_are_a_list()
    {
        var run = await _host.RunAsync(Manual(new[] { new { n = 1 }, new { n = 2 } })
            .Node("out", "core.output")
            .Link("trigger", "fired", "out", "value")
            .Build());

        Assert.Equal("""[{"n":1},{"n":2}]""", run.Result!.ToJsonString());
    }

    [Fact]
    public async Task Always_a_list_wraps_a_single_item()
    {
        var run = await _host.RunAsync(Manual(new { n = 1 })
            .Node("out", "core.output", parameters: Params(("alwaysList", true)))
            .Link("trigger", "fired", "out", "value")
            .Build());

        Assert.Equal("""[{"n":1}]""", run.Result!.ToJsonString());
    }

    [Fact]
    public async Task Only_the_branch_that_runs_returns_items()
    {
        var run = await _host.RunAsync(Manual(new { price = 150 })
            .Node("if", "flow.if", inputs: new() { ["condition"] = Expr("{{ $json.price > 100 }}") })
            .Node("expensive", "core.output", parameters: Params(("alwaysList", true)))
            .Node("cheap", "core.output", parameters: Params(("alwaysList", true)))
            .Link("trigger", "fired", "if", "value")
            .Link("if", "true", "expensive", "value")
            .Link("if", "false", "cheap", "value")
            .Build());

        Assert.Equal("""[{"price":150}]""", run.Result!.ToJsonString());
    }

    [Fact]
    public async Task Items_pass_through_to_later_nodes()
    {
        var run = await _host.RunAsync(Manual(new { name = "Ada" })
            .Node("out", "core.output")
            .Node("set", "items.set-field", parameters: Params(("field", "seen")), inputs: new() { ["value"] = Value(true) })
            .Link("trigger", "fired", "out", "value")
            .Link("out", "output", "set", "item")
            .Build());

        Assert.Equal("""[{"name":"Ada","seen":true}]""", run.Output("set", "result").Json());
        Assert.Equal("""{"name":"Ada"}""", run.Result!.ToJsonString());
    }

    [Fact]
    public async Task Without_an_output_node_there_is_no_result()
    {
        var run = await _host.RunAsync(Manual(new { name = "Ada" }).Build());

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Null(run.Result);
    }

    [Fact]
    public async Task A_failed_run_has_no_result()
    {
        var run = await _host.RunAsync(Manual(new { name = "Ada" })
            .Node("out", "core.output")
            .Node("stop", "flow.stop", inputs: new() { ["message"] = Value("Nope") })
            .Link("trigger", "fired", "out", "value")
            .Link("out", "output", "stop", "value")
            .Build());

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Null(run.Result);
    }
}
