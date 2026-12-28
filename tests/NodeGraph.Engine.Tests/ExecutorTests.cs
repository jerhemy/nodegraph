using NodeGraph.Engine.Dispatch;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using static NodeGraph.Engine.Tests.Flow;

namespace NodeGraph.Engine.Tests;

public sealed class ExecutorTests
{
    [Fact]
    public async Task Required_parameter_left_at_its_default_gets_the_default()
    {
        // Set Field's Field is required with the default "field"; the validator accepts it unset, so the run must too.
        using var host = new TestHost();
        var workflow = Manual(new { a = 1 })
            .Node("set", "items.set-field", inputs: new() { ["value"] = Value("hello") })
            .Link("trigger", "fired", "set", "trigger")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal("""[{"field":"hello"}]""", run.Output("set", "result").Json());
    }

    [Fact]
    public async Task Linear_run_evaluates_expressions_per_item()
    {
        using var host = new TestHost();
        var workflow = Manual(new[] { new { n = 1 }, new { n = 2 } })
            .Node("set", "items.set-field", parameters: Params(("field", "double")),
                inputs: new() { ["value"] = Expr("{{ $json.n * 2 }}") })
            .Link("trigger", "fired", "set", "item")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal("""[{"n":1,"double":2},{"n":2,"double":4}]""", run.Output("set", "result").Json());
        Assert.Equal([0], run.Nodes["set"].Outputs!["result"][0].PairedItem!.Indexes);
    }

    [Fact]
    public async Task If_routes_items_and_empty_branches_are_skipped()
    {
        using var host = new TestHost();
        var workflow = Manual(new[] { new { n = 1 }, new { n = 5 } })
            .Node("if", "flow.if", inputs: new() { ["condition"] = Expr("{{ $json.n > 3 }}") })
            .Node("big", "items.set-field", parameters: Params(("field", "big")), inputs: new() { ["value"] = Value(true) })
            .Node("small", "items.set-field", parameters: Params(("field", "big")), inputs: new() { ["value"] = Value(false) })
            .Node("none", "items.limit")
            .Link("trigger", "fired", "if", "value")
            .Link("if", "true", "big", "item")
            .Link("if", "false", "small", "item")
            .Link("big", "result", "none", "items")
            .Build();

        var run = await host.RunAsync(workflow);
        Assert.Equal("""[{"n":5,"big":true}]""", run.Output("big", "result").Json());
        Assert.Equal("""[{"n":1,"big":false}]""", run.Output("small", "result").Json());

        // All items go false: the true branch and everything after it is skipped.
        var allSmall = workflow with
        {
            Nodes = workflow.Nodes.Select(n => n.Id == "trigger"
                ? n with { Parameters = Params(("testPayload", new[] { new { n = 1 } })) }
                : n).ToList(),
        };
        run = await host.RunAsync(allSmall);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(NodeRunStatus.Skipped, run.Nodes["big"].Status);
        Assert.Equal("No input items", run.Nodes["big"].SkipReason);
        Assert.Equal(NodeRunStatus.Skipped, run.Nodes["none"].Status);
    }

    [Fact]
    public async Task Inline_primary_runs_once_per_trigger_item_and_lineage_reaches_the_trigger()
    {
        using var host = new TestHost();
        var workflow = Manual(new { tag = "x", list = new[] { new { v = 1 }, new { v = 2 }, new { v = 3 } } }, name: "Start")
            .Node("split", "items.split-out", inputs: new() { ["list"] = Expr("{{ $json.list }}") })
            .Node("tag", "items.set-field", parameters: Params(("field", "tag")),
                inputs: new() { ["value"] = Expr("{{ $('Start').item.json.tag + '-' + $itemIndex }}") })
            .Link("trigger", "fired", "split", "trigger")
            .Link("split", "item", "tag", "item")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal("""[{"v":1,"tag":"x-0"},{"v":2,"tag":"x-1"},{"v":3,"tag":"x-2"}]""", run.Output("tag", "result").Json());
    }

    [Fact]
    public async Task Single_inputs_broadcast_one_item_and_reject_mismatched_counts()
    {
        using var host = new TestHost();
        Flow Build(int valueCount) => Manual(new { items = new[] { new { a = 1 }, new { a = 2 }, new { a = 3 } }, values = Enumerable.Range(1, valueCount).ToArray() })
            .Node("items", "items.split-out", inputs: new() { ["list"] = Expr("{{ $json.items }}") })
            .Node("values", "items.split-out", inputs: new() { ["list"] = Expr("{{ $json.values }}") })
            .Node("set", "items.set-field", parameters: Params(("field", "b")))
            .Link("trigger", "fired", "items", "trigger")
            .Link("trigger", "fired", "values", "trigger")
            .Link("items", "item", "set", "item")
            .Link("values", "item", "set", "value");

        var broadcast = await host.RunAsync(Build(1).Build());
        Assert.Equal("""[{"a":1,"b":1},{"a":2,"b":1},{"a":3,"b":1}]""", broadcast.Output("set", "result").Json());

        var zipped = await host.RunAsync(Build(3).Build());
        Assert.Equal("""[{"a":1,"b":1},{"a":2,"b":2},{"a":3,"b":3}]""", zipped.Output("set", "result").Json());

        var mismatched = await host.RunAsync(Build(2).Build());
        Assert.Equal(RunStatus.Failed, mismatched.Status);
        Assert.Equal("set", mismatched.Error!.NodeId);
        Assert.Contains("can't be paired", mismatched.Error.Message);
        Assert.Equal("pairing", mismatched.Nodes["set"].Error!.Type);
    }

    [Fact]
    public async Task Merge_rejoins_branches_and_aggregate_collects()
    {
        using var host = new TestHost();
        var workflow = Manual(new[] { new { n = 1 }, new { n = 5 }, new { n = 7 } })
            .Node("if", "flow.if", inputs: new() { ["condition"] = Expr("{{ $json.n > 3 }}") })
            .Node("merge", "flow.merge")
            .Node("all", "items.aggregate")
            .Link("trigger", "fired", "if", "value")
            .Link("if", "true", "merge", "a")
            .Link("if", "false", "merge", "b")
            .Link("merge", "merged", "all", "items")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal("""[[{"n":5},{"n":7},{"n":1}]]""", run.Output("all", "list").Json());
    }

    [Fact]
    public async Task Failures_stop_the_run_unless_the_node_continues_on_error()
    {
        using var host = new TestHost();
        Flow Build(OnErrorPolicy policy) => Manual()
            .Node("split", "items.split-out", policy: new NodePolicy { OnError = policy }) // List is required and missing
            .Node("after", "items.aggregate")
            .Node("other", "items.set-field", parameters: Params(("field", "ok")), inputs: new() { ["value"] = Value(1) })
            .Link("trigger", "fired", "split", "trigger")
            .Link("split", "item", "after", "items")
            .Link("trigger", "fired", "other", "item");

        // The validator also flags the missing input; skip it by running the executor's failure path directly
        // through a workflow whose input is set to an expression that yields nothing.
        var failing = Build(OnErrorPolicy.Fail).Build();
        failing = WithInput(failing, "split", "list", Expr("{{ $json.missing }}"));
        var run = await host.RunAsync(failing);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(NodeRunStatus.Failed, run.Nodes["split"].Status);
        Assert.Contains("List", run.Error!.Message);
        Assert.False(run.Nodes.ContainsKey("after"));

        var continuing = WithInput(Build(OnErrorPolicy.Continue).Build(), "split", "list", Expr("{{ $json.missing }}"));
        run = await host.RunAsync(continuing);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(NodeRunStatus.Failed, run.Nodes["split"].Status);
        Assert.Equal("""[[]]""", run.Output("after", "list").Json());
        Assert.Single(run.Output("other", "result"));
    }

    [Fact]
    public async Task Expression_errors_name_the_input_and_item()
    {
        using var host = new TestHost();
        var workflow = Manual(new[] { new { n = 1 } })
            .Node("set", "items.set-field", parameters: Params(("field", "x")), inputs: new() { ["value"] = Expr("{{ nope.x }}") })
            .Link("trigger", "fired", "set", "item")
            .Build();

        var run = await host.RunAsync(workflow);

        var error = run.Nodes["set"].Error!;
        Assert.Equal("expression", error.Type);
        Assert.Equal("value", error.Port);
        Assert.Equal(0, error.ItemIndex);
        Assert.Contains("Unknown name 'nope'", error.Message);
    }

    [Fact]
    public async Task Retryable_failures_are_retried_per_policy()
    {
        var attempts = 0;
        using var host = new TestHost((_, inner) => new FlakyDispatcher(inner, "set", failures: 2, () => attempts++));
        var workflow = Manual()
            .Node("set", "items.set-field", parameters: Params(("field", "x")), inputs: new() { ["value"] = Value(1) },
                policy: new NodePolicy { Retry = new RetryPolicy(Max: 3, Backoff: BackoffKind.Fixed, DelayMs: 1) })
            .Link("trigger", "fired", "set", "item")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(3, run.Nodes["set"].Attempts);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task Target_node_runs_only_what_it_depends_on()
    {
        using var host = new TestHost();
        var workflow = Manual(new { n = 1 })
            .Node("a", "items.set-field", parameters: Params(("field", "a")), inputs: new() { ["value"] = Value(1) })
            .Node("b", "items.set-field", parameters: Params(("field", "b")), inputs: new() { ["value"] = Value(2) })
            .Node("c", "items.set-field", parameters: Params(("field", "c")), inputs: new() { ["value"] = Value(3) })
            .Link("trigger", "fired", "a", "item")
            .Link("a", "result", "b", "item")
            .Link("trigger", "fired", "c", "item")
            .Build();

        var run = await host.RunAsync(workflow, new RunRequest { TargetNodeId = "b" });

        Assert.Equal(["a", "b", "trigger"], run.Nodes.Keys.Order());
        Assert.Equal("""[{"n":1,"a":1,"b":2}]""", run.Output("b", "result").Json());
    }

    [Fact]
    public async Task Disabled_nodes_are_skipped_and_execute_once_takes_the_first_item()
    {
        using var host = new TestHost();
        var workflow = Manual(new[] { new { n = 1 }, new { n = 2 } })
            .Node("off", "items.set-field", parameters: Params(("field", "x")), inputs: new() { ["value"] = Value(1) }, disabled: true)
            .Node("once", "items.set-field", parameters: Params(("field", "x")), inputs: new() { ["value"] = Value(1) },
                settings: new NodeSettings { ExecuteOnce = true })
            .Link("trigger", "fired", "off", "item")
            .Link("trigger", "fired", "once", "item")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Equal(NodeRunStatus.Skipped, run.Nodes["off"].Status);
        Assert.Equal("Disabled", run.Nodes["off"].SkipReason);
        Assert.Equal("""[{"n":1,"x":1}]""", run.Output("once", "result").Json());
    }

    [Fact]
    public async Task Invalid_workflows_do_not_start_and_runs_are_saved()
    {
        using var host = new TestHost();
        var invalid = Manual().Node("split", "items.split-out").Link("trigger", "fired", "split", "trigger").Build();

        var refused = await host.Runs.StartAsync(invalid, new RunRequest(), CancellationToken.None);
        Assert.Equal(StartRunStatus.Invalid, refused.Status);
        Assert.Contains(refused.Issues, i => i.Code == "required-input");

        var run = await host.RunAsync(Manual().Build());
        var saved = await host.Store.GetAsync(run.Id, CancellationToken.None);
        Assert.Equal(RunStatus.Succeeded, saved!.Status);
        Assert.Single(await host.Runs.ListAsync("wf_test", 10, CancellationToken.None));
    }

    [Fact]
    public async Task Cancelling_a_run_stops_waiting_nodes()
    {
        using var host = new TestHost();
        var workflow = Manual()
            .Node("wait", "flow.wait", parameters: Params(("durationMs", 30_000)))
            .Link("trigger", "fired", "wait", "value")
            .Build();

        var started = await host.Runs.StartAsync(workflow, new RunRequest(), CancellationToken.None);
        await Task.Delay(100);
        Assert.True(host.Runs.Cancel(started.RunId!));
        var run = await host.Runs.WaitAsync(started.RunId!, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Cancelled, run!.Status);
    }

    [Fact]
    public async Task Nodes_get_engine_logs_explaining_what_happened()
    {
        using var host = new TestHost();
        var workflow = Manual(new[] { new { n = 1 }, new { n = 2 } })
            .Node("set", "items.set-field", parameters: Params(("field", "double")),
                inputs: new() { ["value"] = Expr("{{ $json.n * 2 }}") })
            .Node("if", "flow.if", inputs: new() { ["condition"] = Expr("{{ $json.n > 5 }}") })
            .Node("big", "items.limit")
            .Link("trigger", "fired", "set", "item")
            .Link("set", "result", "if", "value")
            .Link("if", "true", "big", "items")
            .Build();

        var run = await host.RunAsync(workflow);

        Assert.Contains(run.Nodes["trigger"].Logs!, l => l.Message == "Fired (manual run) with 2 items.");

        var set = run.Nodes["set"].Logs!.Select(l => $"{l.Source}/{l.Level}: {l.Message}").ToList();
        Assert.Contains("engine/debug: Received 2 items on 'Item'.", set);
        Assert.Contains("engine/information: Runs once per item: 2 items from 'Item'.", set);
        Assert.Contains("engine/debug: Value = 2 (item 0)", set);
        Assert.Contains("engine/debug: Value = 4 (item 1)", set);
        Assert.Contains(set, l => l.StartsWith("engine/information: Succeeded in ") && l.EndsWith("Emitted 2 items on 'Item'."));

        Assert.Contains(run.Nodes["if"].Logs!, l => l.Message.EndsWith("Emitted 0 items on 'True', 2 items on 'False'."));
        Assert.Contains(run.Nodes["big"].Logs!, l => l.Message == "Skipped: 'Items' received no items from 'if' (True).");
    }

    [Fact]
    public async Task Unexpected_exceptions_keep_their_stack_trace_and_node_logs()
    {
        using var host = new TestHost((_, inner) => new ThrowingDispatcher(inner, "set"));
        var workflow = Manual()
            .Node("set", "items.set-field", parameters: Params(("field", "x")), inputs: new() { ["value"] = Value(1) })
            .Link("trigger", "fired", "set", "item")
            .Build();

        var run = await host.RunAsync(workflow);

        var node = run.Nodes["set"];
        Assert.Equal("InvalidOperationException", node.Error!.Type);
        Assert.Contains("System.InvalidOperationException: boom", node.Error.Details);
        Assert.Contains(nameof(ThrowingDispatcher), node.Error.Details);
        Assert.Contains(node.Logs!, l => l.Source == "node" && l.Message == "about to fail");
        Assert.Contains(node.Logs!, l => l.Source == "engine" && l.Level == "error" && l.Message == "Failed: boom");
    }

    private sealed class ThrowingDispatcher(INodeDispatcher inner, string nodeId) : INodeDispatcher
    {
        public ValueTask<NodeJobResult> DispatchAsync(NodeJob job, CancellationToken cancellationToken)
        {
            if (job.NodeId != nodeId)
            {
                return inner.DispatchAsync(job, cancellationToken);
            }

            try
            {
                throw new InvalidOperationException("boom");
            }
            catch (InvalidOperationException e)
            {
                throw new NodeJobException(e.Message, e, [new NodeLogEntry(DateTimeOffset.UtcNow, "information", "about to fail")]);
            }
        }
    }

    [Fact]
    public async Task Runs_keep_the_node_types_they_started_with()
    {
        using var host = new TestHost();
        var workflow = Manual(new { n = 1 })
            .Node("wait", "flow.wait", parameters: Params(("durationMs", 300)))
            .Node("set", "items.set-field", parameters: Params(("field", "done")), inputs: new() { ["value"] = Value(true) })
            .Link("trigger", "fired", "wait", "value")
            .Link("wait", "output", "set", "item")
            .Build();

        var started = await host.Runs.StartAsync(workflow, new RunRequest(), CancellationToken.None);
        await Task.Delay(100);

        // Mid-run, the node types disappear (as when a plugin is removed). The run planned with them finishes.
        host.Registry.RemoveSource(NodeTypeRegistry.BuiltInSource);
        var run = await host.Runs.WaitAsync(started.RunId!, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(RunStatus.Succeeded, run!.Status);
        Assert.Equal("""[{"n":1,"done":true}]""", run.Output("set", "result").Json());
    }

    private static WorkflowDefinition WithInput(WorkflowDefinition workflow, string nodeId, string port, InputValue value) =>
        workflow with
        {
            Nodes = workflow.Nodes.Select(n => n.Id == nodeId
                ? n with { Inputs = new Dictionary<string, InputValue>(n.Inputs) { [port] = value } }
                : n).ToList(),
        };

    private sealed class FlakyDispatcher(INodeDispatcher inner, string nodeId, int failures, Action onAttempt) : INodeDispatcher
    {
        public ValueTask<NodeJobResult> DispatchAsync(NodeJob job, CancellationToken cancellationToken)
        {
            if (job.NodeId == nodeId)
            {
                onAttempt();
                if (job.Attempt <= failures)
                {
                    throw new NodeJobException("Temporary failure", null, []) { Retryable = true };
                }
            }

            return inner.DispatchAsync(job, cancellationToken);
        }
    }
}
