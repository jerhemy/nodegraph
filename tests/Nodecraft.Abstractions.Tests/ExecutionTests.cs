using System.Text.Json.Nodes;
using Nodecraft.Abstractions.Tests.Samples;

namespace Nodecraft.Abstractions.Tests;

public class ExecutionTests
{
    private static ValueTask Run(INode node, FakeExecution execution) =>
        node.ExecuteAsync(execution, CancellationToken.None);

    [Fact]
    public async Task Single_primary_runs_once_per_item_with_lineage()
    {
        var execution = new FakeExecution("name").Connect("name", "Ada", "Grace", "Linus");

        await Run(new GreetNode(), execution);

        var messages = execution.Output("message");
        Assert.Equal(["Hello, Ada!", "Hello, Grace!", "Hello, Linus!"], messages.Select(m => m.Json!.GetValue<string>()));
        Assert.Equal([0, 1, 2], messages.Select(m => m.PairedItem!.Indexes.Single()));
        Assert.All(messages, m => Assert.Equal("name", m.PairedItem!.InputPort));
    }

    [Fact]
    public async Task Unconnected_primary_with_inline_value_runs_once_without_lineage()
    {
        var execution = new FakeExecution("name").Set("name", "World");
        execution.ParameterValues["style"] = JsonValue.Create("goodMorning");

        await Run(new GreetNode(), execution);

        var message = Assert.Single(execution.Output("message"));
        Assert.Equal("Good morning, World!", message.Json!.GetValue<string>());
        Assert.Null(message.PairedItem);
    }

    [Fact]
    public async Task Missing_required_input_throws()
    {
        var ex = await Assert.ThrowsAsync<NodeExecutionException>(() => Run(new GreetNode(), new FakeExecution()).AsTask());
        Assert.Equal("name", ex.Port);
    }

    [Fact]
    public async Task If_routes_each_item_to_one_branch()
    {
        var execution = new FakeExecution("value")
            .Connect("value", 1, 2, 3, 4)
            .Connect("condition", false, true, false, true);

        await Run(new IfNode(), execution);

        Assert.Equal([2, 4], execution.Output("true").Select(i => i.Json!.GetValue<int>()));
        Assert.Equal([1, 3], execution.Output("false").Select(i => i.Json!.GetValue<int>()));
        Assert.Equal([1, 3], execution.Output("true").Select(i => i.PairedItem!.Indexes[0]));
    }

    [Fact]
    public async Task Many_primary_runs_once_with_the_whole_array()
    {
        var execution = new FakeExecution("values").Connect("values", 1.5, 2.5, 6);

        await Run(new SumNode(), execution);

        var total = Assert.Single(execution.Output("total"));
        Assert.Equal(10, total.Json!.GetValue<double>());
        Assert.Null(total.PairedItem);
    }

    [Fact]
    public async Task Many_input_that_is_not_connected_is_empty()
    {
        var execution = new FakeExecution("values");

        await Run(new SumNode(), execution);

        Assert.Equal(0, Assert.Single(execution.Output("total")).Json!.GetValue<double>());
    }

    [Fact]
    public async Task Emit_produces_several_items_per_call_paired_to_the_input()
    {
        var execution = new FakeExecution("list").Connect("list", new JsonArray(1, 2), new JsonArray(3));

        await Run(new SplitOutNode(), execution);

        var items = execution.Output("item");
        Assert.Equal([1, 2, 3], items.Select(i => i.Json!.GetValue<int>()));
        Assert.Equal([0, 0, 1], items.Select(i => i.PairedItem!.Indexes[0]));
    }

    [Fact]
    public async Task Many_secondary_is_seen_in_full_and_single_secondary_is_broadcast()
    {
        var execution = new FakeExecution("order")
            .Connect("order", new Order("A", 2), new Order("B", 1), new Order("Z", 1))
            .Connect("catalog", new Product("A", 10m), new Product("B", 3.5m))
            .Connect("discount", 1m);

        await Run(new PriceNode(), execution);

        Assert.Equal([19m, 2.5m], execution.Output("total").Select(i => i.Json!.GetValue<decimal>()));
        var missing = Assert.Single(execution.Output("missing"));
        Assert.Equal("Z", missing.Json!.GetValue<string>());
        Assert.Equal(2, missing.PairedItem!.Indexes[0]);
    }

    [Fact]
    public async Task Single_secondary_with_matching_count_is_zipped()
    {
        var execution = new FakeExecution("order")
            .Connect("order", new Order("A", 1), new Order("A", 1))
            .Connect("catalog", new Product("A", 10m))
            .Connect("discount", 1m, 2m);

        await Run(new PriceNode(), execution);

        Assert.Equal([9m, 8m], execution.Output("total").Select(i => i.Json!.GetValue<decimal>()));
    }

    [Fact]
    public async Task Parameters_and_credentials_are_bound()
    {
        var execution = new FakeExecution("url").Set("url", "https://example.test");
        execution.ParameterValues["method"] = JsonValue.Create("post");
        execution.ParameterValues["timeoutMs"] = JsonValue.Create(500);
        execution.Credentials["auth"] = new BearerToken { Token = "t0k" };

        await Run(new RequestNode(), execution);

        Assert.Equal("POST https://example.test (500ms) as t0k", execution.Output("summary").Single().Json!.GetValue<string>());
    }

    [Fact]
    public async Task Missing_required_credential_throws()
    {
        var execution = new FakeExecution("url").Set("url", "https://example.test");

        var ex = await Assert.ThrowsAsync<NodeExecutionException>(() => Run(new RequestNode(), execution).AsTask());
        Assert.Equal("auth", ex.Port);
    }

    [Fact]
    public async Task Trigger_binds_parameters_then_fires()
    {
        var context = new FakeTriggerContext();
        context.ParameterValues["count"] = JsonValue.Create(3);

        await ((ITriggerNode)new TickTrigger()).RunAsync(context, CancellationToken.None);

        var fired = Assert.Single(context.Fired);
        Assert.Equal(3, fired.Count);
        Assert.Equal(2, fired[2].Json!["tick"]!.GetValue<int>());
    }
}
