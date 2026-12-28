using System.Text.Json.Nodes;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using static NodeGraph.Engine.Tests.Flow;

namespace NodeGraph.Engine.Tests;

public sealed class WorkflowInputTests
{
    private static readonly JsonArray Declared = (JsonArray)JsonNode.Parse("""
        [
          { "name": "url", "label": "Video URL", "required": true },
          { "name": "format", "type": "select", "options": ["mp4", "mp3"], "default": "mp4" },
          { "name": "count", "type": "number", "default": 4 },
          { "name": "loud", "type": "boolean" }
        ]
        """)!;

    private static WorkflowNode Form(JsonNode? inputs) => new()
    {
        Id = "form",
        Type = WorkflowInputs.FormType,
        Name = "Form",
        Parameters = new() { [WorkflowInputs.Parameter] = inputs?.DeepClone() },
    };

    private static Dictionary<string, JsonNode?> Fields(JsonNode inputs) => new() { [WorkflowInputs.Parameter] = inputs.DeepClone() };

    private static Flow WithInputs(JsonNode inputs) => Manual()
        .Node("form", WorkflowInputs.FormType, "Form", Fields(inputs))
        .Node("set", "items.set-field", parameters: Params(("field", "seen")), inputs: new() { ["value"] = Expr("{{ $json.url + '|' + $inputs.format + '|' + $json.count + '|' + $inputs.loud }}") })
        .Link("trigger", "fired", "form", "trigger")
        .Link("form", "values", "set", "item");

    [Fact]
    public void Parse_reads_the_declared_inputs()
    {
        var inputs = WorkflowInputs.Parse(Form(Declared), out var problems);

        Assert.Empty(problems);
        Assert.Equal(["url", "format", "count", "loud"], inputs.Select(i => i.Name));
        Assert.Equal("Video URL", inputs[0].DisplayName);
        Assert.True(inputs[0].Required);
        Assert.Equal(WorkflowInputType.Select, inputs[1].Type);
        Assert.Equal(["mp4", "mp3"], inputs[1].Options);
        Assert.Equal(WorkflowInputType.Number, inputs[2].Type);
        Assert.Equal("count", inputs[2].DisplayName);
    }

    [Fact]
    public void Parse_reports_bad_names_duplicates_and_choices_without_options()
    {
        var inputs = WorkflowInputs.Parse(Form(JsonNode.Parse("""
            [ { "name": "1st" }, { "name": "a" }, { "name": "A" }, { "label": "nameless" }, { "name": "pick", "type": "select" } ]
            """)), out var problems);

        Assert.Equal(["a", "pick"], inputs.Select(i => i.Name));
        Assert.Equal(4, problems.Count);
        Assert.Contains(problems, p => p.Contains("'1st'"));
        Assert.Contains(problems, p => p.Contains("more than one input named 'A'"));
        Assert.Contains(problems, p => p.Contains("needs a name"));
        Assert.Contains(problems, p => p.Contains("'pick' is a choice but has no options"));

        WorkflowInputs.Parse(Form(JsonValue.Create("nope")), out problems);
        Assert.Equal(["Inputs must be a list."], problems);
        Assert.Empty(WorkflowInputs.Of(Form(null)));
    }

    [Fact]
    public void Bind_converts_values_fills_defaults_and_keeps_extra_properties()
    {
        var inputs = WorkflowInputs.Of(Form(Declared));

        var bound = WorkflowInputs.Bind(inputs, JsonNode.Parse("""{ "URL": " https://example.com/v ", "format": "MP3", "count": "10", "loud": "true", "extra": 1 }"""), out var problems);

        Assert.Empty(problems);
        Assert.Equal("""{"format":"mp3","count":10,"loud":true,"extra":1,"url":"https://example.com/v"}""", bound!.ToJsonString());

        bound = WorkflowInputs.Bind(inputs, JsonNode.Parse("""{ "url": "x", "format": "" }"""), out problems);
        Assert.Empty(problems);
        Assert.Equal("""{"url":"x","format":"mp4","count":4,"loud":false}""", bound!.ToJsonString());
    }

    [Fact]
    public void Bind_refuses_missing_required_values_and_values_that_dont_fit()
    {
        var inputs = WorkflowInputs.Of(Form(Declared));

        Assert.Null(WorkflowInputs.Bind(inputs, null, out var problems));
        Assert.Equal(["Fill in 'Video URL'."], problems);

        Assert.Null(WorkflowInputs.Bind(inputs, JsonNode.Parse("""{ "url": "x", "format": "avi", "count": "lots", "loud": "maybe" }"""), out problems));
        Assert.Equal(["'format' must be one of: mp4, mp3.", "'count' must be a number.", "'loud' must be true or false."], problems);

        Assert.Null(WorkflowInputs.Bind(inputs, JsonNode.Parse("[1]"), out problems));
        Assert.Single(problems);
    }

    [Fact]
    public void Defaults_give_each_input_its_default()
    {
        Assert.Equal("""{"url":null,"format":"mp4","count":4,"loud":false}""",
            WorkflowInputs.Defaults(WorkflowInputs.Of(Form(Declared))).ToJsonString());
    }

    [Fact]
    public void Validator_reports_bad_input_declarations_and_names_two_forms_share()
    {
        using var host = new TestHost();
        var validator = new WorkflowValidator(host.Registry);

        var issue = Assert.Single(validator.Validate(WithInputs(JsonNode.Parse("""[ { "name": "bad name" } ]""")!).Build()), i => i.Code == "invalid-input");
        Assert.Equal(IssueSeverity.Error, issue.Severity);
        Assert.Equal("form", issue.NodeId);
        Assert.DoesNotContain(validator.Validate(WithInputs(Declared).Build()), i => i.Code == "invalid-input");

        var twoForms = WithInputs(Declared)
            .Node("form2", WorkflowInputs.FormType, "Form 2", Fields(JsonNode.Parse("""[ { "name": "URL" }, { "name": "other" } ]""")!))
            .Link("trigger", "fired", "form2", "trigger")
            .Build();
        issue = Assert.Single(validator.Validate(twoForms), i => i.Code == "invalid-input");
        Assert.Equal("form2", issue.NodeId);
        Assert.Contains("'Form' already asks for 'URL'", issue.Message);
        Assert.Equal(["url", "format", "count", "loud", "other"], WorkflowInputs.ForManualRun(twoForms).Select(i => i.Name));
    }

    [Fact]
    public async Task Run_binds_its_payload_to_the_forms_fields_for_the_form_item_and_inputs_variable()
    {
        using var host = new TestHost();
        var workflow = WithInputs(Declared).Build();

        var run = await host.RunAsync(workflow, new RunRequest { Payload = JsonNode.Parse("""{ "url": "https://example.com/v", "format": "mp3" }""") });

        Assert.Equal("""[{"url":"https://example.com/v","format":"mp3","count":4,"loud":false}]""", run.Output("form", "values").Json());
        Assert.Equal("https://example.com/v|mp3|4|false", run.Output("set", "result")[0]!["seen"]!.GetValue<string>());
    }

    [Fact]
    public async Task Each_form_passes_on_only_its_own_fields()
    {
        using var host = new TestHost();
        var workflow = WithInputs(Declared)
            .Node("form2", WorkflowInputs.FormType, "Form 2", Fields(JsonNode.Parse("""[ { "name": "folder", "default": "/data" } ]""")!))
            .Link("trigger", "fired", "form2", "trigger")
            .Build();

        var run = await host.RunAsync(workflow, new RunRequest { Payload = JsonNode.Parse("""{ "url": "x" }""") });

        Assert.Equal("""[{"folder":"/data"}]""", run.Output("form2", "values").Json());
        Assert.Equal("x|mp4|4|false", run.Output("set", "result")[0]!["seen"]!.GetValue<string>());
    }

    [Fact]
    public async Task Run_missing_a_required_input_is_refused()
    {
        using var host = new TestHost();
        var workflow = WithInputs(Declared).Build();

        var started = await host.Runs.StartAsync(workflow, new RunRequest { Payload = JsonNode.Parse("""{ "format": "mp3" }""") }, CancellationToken.None);

        Assert.Equal(StartRunStatus.Invalid, started.Status);
        Assert.Null(started.RunId);
        var issue = Assert.Single(started.Issues);
        Assert.Equal("input", issue.Code);
        Assert.Equal("form", issue.NodeId);
        Assert.Equal("Fill in 'Video URL'.", issue.Message);
    }

    [Fact]
    public async Task Run_fired_by_another_trigger_gets_the_forms_defaults()
    {
        using var host = new TestHost();
        var workflow = new Flow()
            .Node("schedule", "core.schedule", parameters: Params(("cron", "0 * * * *")))
            .Node("form", WorkflowInputs.FormType, "Form", Fields(JsonNode.Parse("""[ { "name": "format", "default": "mp4" }, { "name": "url", "required": true } ]""")!))
            .Node("set", "items.set-field", parameters: Params(("field", "seen")), inputs: new() { ["value"] = Expr("{{ $json.format + '|' + $inputs.url }}") })
            .Link("schedule", "fired", "form", "trigger")
            .Link("form", "values", "set", "item")
            .Build();

        var run = await host.RunAsync(workflow, new RunRequest { TriggerNodeId = "schedule" });

        Assert.Equal("mp4|", run.Output("set", "result")[0]!["seen"]!.GetValue<string>());
    }
}