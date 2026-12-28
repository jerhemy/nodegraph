using System.Text.Json.Nodes;
using NodeGraph.Nodes.Core;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime.Tests;

public class ValidatorTests
{
    private static readonly NodeTypeRegistry Registry = new([typeof(IfNode).Assembly]);
    private static readonly WorkflowValidator Validator = new(Registry);

    private static WorkflowNode Node(string id, string type, string? name = null) =>
        new() { Id = id, Type = type, Name = name ?? id };

    private static WorkflowConnection Link(string id, string from, string fromPort, string to, string toPort) =>
        new(id, new PortRef(from, fromPort), new PortRef(to, toPort));

    [Fact]
    public void Valid_workflow_has_no_issues()
    {
        var workflow = new WorkflowDefinition
        {
            Nodes =
            [
                Node("t", "core.manual-trigger"),
                Node("tpl", "text.template") with { Inputs = new() { ["template"] = new InputValue { Value = JsonValue.Create("Hi") } } },
            ],
            Connections = [Link("c1", "t", "fired", "tpl", "trigger")],
        };

        Assert.Empty(Validator.Validate(workflow));
    }

    [Fact]
    public void Expression_satisfies_a_required_input()
    {
        var workflow = new WorkflowDefinition
        {
            Nodes =
            [
                Node("t", "core.manual-trigger"),
                Node("if", "flow.if") with { Inputs = new() { ["condition"] = new InputValue { Expression = "{{ $json.ok }}" } } },
            ],
            Connections = [Link("c1", "t", "fired", "if", "value")],
        };

        Assert.Empty(Validator.Validate(workflow));
    }

    [Fact]
    public void Reports_cycles_unknown_types_ports_and_duplicates()
    {
        var workflow = new WorkflowDefinition
        {
            Nodes =
            [
                Node("a", "flow.wait", "Same"),
                Node("b", "flow.wait", "Same"),
                Node("x", "does.not-exist"),
            ],
            Connections =
            [
                Link("c1", "a", "output", "b", "value"),
                Link("c2", "b", "output", "a", "value"),
                Link("c3", "a", "nope", "b", "value"),
            ],
        };

        var codes = Validator.Validate(workflow).Select(i => i.Code).ToList();

        Assert.Contains("cycle", codes);
        Assert.Contains("unknown-node-type", codes);
        Assert.Contains("unknown-port", codes);
        Assert.Contains("duplicate-node-name", codes);
        Assert.Contains("no-trigger", codes);
    }

    [Fact]
    public void Active_workflow_without_trigger_is_an_error()
    {
        var issue = Assert.Single(Validator.Validate(new WorkflowDefinition { Active = true }));
        Assert.Equal(("no-trigger", IssueSeverity.Error), (issue.Code, issue.Severity));
    }
}
