using NodeGraph.Abstractions;
using NodeGraph.Desktop.Canvas;
using NodeGraph.Workflows;

namespace NodeGraph.Desktop.Tests;

public sealed class EditorGraphTests
{
    [Fact]
    public void A_connections_field_survives_opening_and_saving()
    {
        var workflow = new WorkflowDefinition
        {
            Connections =
            [
                new WorkflowConnection("c1", new PortRef("a", "out"), new PortRef("b", "in")) { Field = "body.host" },
                new WorkflowConnection("c2", new PortRef("a", "out"), new PortRef("b", "other")),
            ],
        };

        var saved = EditorGraph.Load(workflow, new NodeRegistry([])).ToDefinition();

        Assert.Equal(workflow.Connections, saved.Connections);
    }
}
