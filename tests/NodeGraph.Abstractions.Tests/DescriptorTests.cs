using System.Text.Json;
using NodeGraph.Abstractions.Tests.Samples;

namespace NodeGraph.Abstractions.Tests;

public class DescriptorTests
{
    [Fact]
    public void Greet_descriptor_describes_ports_parameters_and_metadata()
    {
        var d = GreetNode.Descriptor;

        Assert.Equal("test.greet", d.Type);
        Assert.Equal(1, d.Version);
        Assert.Equal(NodeKind.Action, d.Kind);
        Assert.Equal(RunsPer.Item, d.RunsPer);
        Assert.Equal("Test", d.Category);
        Assert.Equal("hand", d.Icon);

        var name = Assert.Single(d.Inputs);
        Assert.Equal(("name", "Name", PortCardinality.Single), (name.Name, name.DisplayName, name.Cardinality));
        Assert.Equal(PortType.String, name.Type);
        Assert.True(name.Required);
        Assert.True(name.Primary);
        Assert.Equal(EditorKind.Text, name.Editor!.Kind);

        var style = Assert.Single(d.Parameters);
        Assert.Equal("style", style.Name);
        Assert.Equal("hello", style.Default!.GetValue<string>());
        Assert.Equal(EditorKind.Select, style.Editor!.Kind);
        Assert.Equal(["hello", "howdy", "goodMorning"], style.Editor.Options!);

        Assert.Equal("message", Assert.Single(d.Outputs).Name);
    }

    [Fact]
    public void Many_primary_runs_per_execution()
    {
        var values = Assert.Single(SumNode.Descriptor.Inputs);

        Assert.Equal(RunsPer.Execution, SumNode.Descriptor.RunsPer);
        Assert.Equal(PortCardinality.Many, values.Cardinality);
        Assert.Equal(PortType.Number, values.Type);
        Assert.True(values.RunOnEmpty);
        Assert.Null(values.Editor);
    }

    [Fact]
    public void Clr_types_map_to_port_types()
    {
        var price = PriceNode.Descriptor;
        Assert.Equal(PortType.ObjectOf("NodeGraph.Abstractions.Tests.Samples.Order"), price.Inputs[0].Type);
        Assert.Equal(PortCardinality.Many, price.Inputs[1].Cardinality);
        Assert.Equal(PortType.Number, price.Outputs[0].Type);

        var request = RequestNode.Descriptor;
        Assert.Equal(PortType.ObjectOf(), request.Inputs.Single(i => i.Name == "headers").Type);
        Assert.Equal(EditorKind.KeyValue, request.Inputs.Single(i => i.Name == "headers").Editor!.Kind);
        Assert.Equal(PortType.Json, request.Inputs.Single(i => i.Name == "body").Type);
    }

    [Fact]
    public void Request_descriptor_has_show_when_editor_and_credentials()
    {
        var d = RequestNode.Descriptor;

        Assert.Equal(2, d.Version);
        Assert.False(d.Idempotent);

        var body = d.Inputs.Single(i => i.Name == "body");
        Assert.Equal("method", body.ShowWhen!.Parameter);
        Assert.Equal(["post", "put"], body.ShowWhen.In);

        var script = d.Inputs.Single(i => i.Name == "script");
        Assert.Equal(EditorKind.Code, script.Editor!.Kind);
        Assert.Equal("csharp", script.Editor.Language);

        var timeout = d.Parameters.Single(p => p.Name == "timeoutMs");
        Assert.Equal("Timeout (ms)", timeout.DisplayName);
        Assert.Equal(30000, timeout.Default!.GetValue<int>());
        Assert.Equal(EditorKind.Number, timeout.Editor!.Kind);

        var auth = Assert.Single(d.Credentials);
        Assert.Equal(new CredentialDescriptor("auth", "http.bearer", true), auth);
    }

    [Fact]
    public void Trigger_descriptor_has_implicit_fired_output()
    {
        var d = TickTrigger.Descriptor;

        Assert.Equal(NodeKind.Trigger, d.Kind);
        Assert.Empty(d.Inputs);
        var fired = Assert.Single(d.Outputs);
        Assert.Equal(("fired", PortCardinality.Many), (fired.Name, fired.Cardinality));
        Assert.Equal(1, d.Parameters.Single().Default!.GetValue<int>());
    }

    [Fact]
    public void Catalog_lists_every_node_in_the_assembly()
    {
        var nodes = NodeCatalogs.Discover(typeof(GreetNode).Assembly);

        Assert.Equal(
            ["flow.if", "items.split-out", "math.sum", "test.greet", "test.price", "test.request", "test.tick"],
            nodes.Select(n => n.Descriptor.Type));
        Assert.Equal(typeof(GreetNode), nodes.Single(n => n.Descriptor.Type == "test.greet").NodeType);
    }

    [Fact]
    public void Descriptor_serializes_to_the_editor_json_shape()
    {
        var json = JsonSerializer.SerializeToNode(GreetNode.Descriptor, NodeJson.Options)!.AsObject();

        Assert.Equal("test.greet", json["type"]!.GetValue<string>());
        Assert.Equal("action", json["kind"]!.GetValue<string>());
        Assert.Equal("item", json["runsPer"]!.GetValue<string>());

        var input = json["inputs"]![0]!.AsObject();
        Assert.Equal("single", input["cardinality"]!.GetValue<string>());
        Assert.Equal("string", input["type"]!["kind"]!.GetValue<string>());
        Assert.False(input.ContainsKey("description"));
    }
}
