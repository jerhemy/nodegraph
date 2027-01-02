using NodeGraph.Abstractions;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using static NodeGraph.Engine.Tests.Flow;

namespace NodeGraph.Engine.Tests;

/// <summary>Connections that pass on one field of each item (<see cref="WorkflowConnection.Field"/>).</summary>
public sealed class ConnectionFieldTests
{
    private static readonly object Requests = new[]
    {
        new { body = new { name = "a", tags = new[] { "x", "y" } }, id = 1 },
        new { body = new { name = "b", tags = new[] { "z", "w" } }, id = 2 },
    };

    [Fact]
    public async Task A_field_reaches_the_input_and_json_is_still_the_whole_item()
    {
        using var host = new TestHost();
        var workflow = WithField(Manual(Requests)
            .Node("set", "items.set-field", parameters: Params(("field", "copy")), inputs: new() { ["value"] = Expr("{{ $json.id }}") })
            .Link("trigger", "fired", "set", "item").Build(), "body");

        var run = await host.RunAsync(workflow);

        Assert.Equal("""[{"name":"a","tags":["x","y"],"copy":1},{"name":"b","tags":["z","w"],"copy":2}]""", run.Output("set", "result").Json());
        // The run shows what the input got, not the item it was taken from.
        Assert.Equal("a", run.Nodes["set"].Inputs!["item"][0].Json!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("body.tags[-1]", """["y","w"]""")]
    [InlineData("""["body"].name""", """["a","b"]""")]
    public async Task Fields_use_the_json_nodes_paths(string field, string expected)
    {
        using var host = new TestHost();
        var workflow = WithField(Manual(Requests).Node("wait", "flow.wait", parameters: Params(("durationMs", 0)))
            .Link("trigger", "fired", "wait", "value").Build(), field);

        Assert.Equal(expected, (await host.RunAsync(workflow)).Output("wait", "output").Json());
    }

    [Fact]
    public async Task Two_fields_of_one_item_fill_two_inputs_and_lineage_still_works()
    {
        using var host = new TestHost();
        var workflow = Manual(Requests)
            .Node("set", "items.set-field", "Set", Params(("field", "id")))
            .Node("text", "text.template", inputs: new() { ["template"] = Expr("{{ $('Manual').item.json.body.name }}={{ $json.id }}") })
            .Link("trigger", "fired", "set", "item").Link("trigger", "fired", "set", "value").Link("set", "result", "text", "trigger").Build();
        workflow = workflow with { Connections = [workflow.Connections[0] with { Field = "body" }, workflow.Connections[1] with { Field = "id" }, workflow.Connections[2]] };

        Assert.Equal("""["a=1","b=2"]""", (await host.RunAsync(workflow)).Output("text", "text").Json());
    }

    [Fact]
    public async Task A_list_field_can_be_split_into_items()
    {
        using var host = new TestHost();
        var workflow = WithField(Manual(Requests).Node("split", "items.split-out").Link("trigger", "fired", "split", "list").Build(), "body.tags");

        Assert.Equal("""["x","y","z","w"]""", (await host.RunAsync(workflow)).Output("split", "item").Json());
    }

    [Fact]
    public async Task A_missing_field_fails_a_required_input_and_says_which()
    {
        using var host = new TestHost();
        var workflow = WithField(Manual(new object[] { new { body = new { list = new[] { 1 } } }, new { body = new { } } })
            .Node("split", "items.split-out").Link("trigger", "fired", "split", "list").Build(), "body.list");

        var run = await host.RunAsync(workflow);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("Input 'List' is required, but 'body.list' from 'Manual' is missing or empty.", run.Error!.Message);
        Assert.Equal((1, "list"), (run.Error.ItemIndex, run.Error.Port));
    }

    [Theory]
    [InlineData("body[*].id", "can match several values")]
    [InlineData(" ", "The field is empty.")]
    [InlineData("body[", "Missing ']'")]
    public void A_path_that_isnt_one_field_is_an_error(string field, string message)
    {
        using var host = new TestHost();
        var workflow = WithField(Manual().Node("split", "items.split-out").Link("trigger", "fired", "split", "list").Build(), field);

        var issue = Assert.Single(new WorkflowValidator(host.Registry).Validate(workflow));
        Assert.Equal(("invalid-field", "split", "list"), (issue.Code, issue.NodeId, issue.Port));
        Assert.Contains(message, issue.Message);
    }

    [Theory]
    [InlineData(null, "incompatible-types")] // an object isn't text
    [InlineData("status", null)] // a number becomes text
    [InlineData("headers", "incompatible-types")] // known to be an object
    [InlineData("body.anything", null)] // only the run can tell
    public void A_known_fields_type_is_checked_against_the_input(string? field, string? code)
    {
        using var host = new TestHost();
        var workflow = WithField(Manual()
            .Node("http", "http.request", inputs: new() { ["url"] = Value("http://localhost") })
            .Node("text", "text.template")
            .Link("http", "response", "text", "template").Link("trigger", "fired", "http", "trigger").Build(), field);

        Assert.Equal(code, new WorkflowValidator(host.Registry).Validate(workflow).SingleOrDefault()?.Code);
    }

    [Fact]
    public async Task A_field_on_trigger_is_a_warning_and_passes_whole_items()
    {
        using var host = new TestHost();
        var workflow = WithField(Manual(Requests)
            .Node("text", "text.template", inputs: new() { ["template"] = Expr("{{ $json.id }}") })
            .Link("trigger", "fired", "text", "trigger").Build(), "body");

        var issue = Assert.Single(new WorkflowValidator(host.Registry).Validate(workflow));
        Assert.Equal(("unused-field", IssueSeverity.Warning), (issue.Code, issue.Severity));
        Assert.Equal("""["1","2"]""", (await host.RunAsync(workflow)).Output("text", "text").Json());
    }

    [Fact]
    public void Outputs_list_the_fields_their_class_and_the_webhook_have()
    {
        using var host = new TestHost();

        var response = host.Registry.Find("http.request", 1)!.Outputs.Single(o => o.Name == "response").Fields!;
        Assert.Contains(response, f => f is { Path: "status", Type.Kind: PortKind.Integer });
        Assert.Equal(["body", "query", "headers", "method", "path"], host.Registry.Find("core.webhook", 1)!.Outputs[0].Fields!.Select(f => f.Path));
        Assert.Null(host.Registry.Find("flow.wait", 1)!.Outputs[0].Fields);
    }

    // Puts the field on the first connection.
    private static WorkflowDefinition WithField(WorkflowDefinition workflow, string? field) =>
        workflow with { Connections = [workflow.Connections[0] with { Field = field }, .. workflow.Connections.Skip(1)] };
}
