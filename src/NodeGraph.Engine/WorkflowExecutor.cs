using System.Diagnostics;
using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine.Dispatch;
using NodeGraph.Engine.Expressions;
using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Engine;

public sealed class EngineOptions
{
    /// <summary>How many independent nodes of one run may execute at the same time.</summary>
    public int MaxDegreeOfParallelism { get; set; } = Math.Max(2, Environment.ProcessorCount);

    /// <summary>Run records kept per workflow.</summary>
    public int RunHistoryPerWorkflow { get; set; } = 100;
}

/// <summary>Everything the executor needs for one run.</summary>
public sealed class RunContext
{
    public required string RunId { get; init; }

    public required WorkflowDefinition Workflow { get; init; }

    public required string TriggerNodeId { get; init; }

    public required IReadOnlyList<Item> TriggerItems { get; init; }

    /// <summary><c>$inputs</c>: the values of the workflow's inputs for this run.</summary>
    public JsonObject Inputs { get; init; } = [];

    public RunMode Mode { get; init; } = RunMode.Manual;

    public string? TargetNodeId { get; init; }

    /// <summary>Called whenever a node's record changes (started, finished, skipped).</summary>
    public Action<NodeRunRecord>? OnNodeUpdated { get; init; }
}

/// <param name="Result">What the run's Workflow Output nodes returned; null when none ran or the run didn't succeed.</param>
public sealed record RunOutcome(RunStatus Status, RunError? Error, JsonNode? Result = null);

/// <summary>
/// Runs one firing of a workflow (design §5.3): plans the subgraph reachable from the trigger, activates nodes
/// once their upstream nodes finish, pairs inputs, evaluates expressions, and hands each node to the
/// <see cref="INodeDispatcher"/> as a self-contained job.
/// </summary>
public sealed class WorkflowExecutor(
    NodeTypeRegistry registry,
    INodeDispatcher dispatcher,
    TimeProvider time,
    EngineOptions options,
    ILogger<WorkflowExecutor> logger)
{
    public async Task<RunOutcome> ExecuteAsync(RunContext run, CancellationToken cancellationToken)
    {
        var state = new RunState(run, registry);
        if (state.PlanError is { } planError)
        {
            return new RunOutcome(RunStatus.Failed, planError);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var trigger = state.Nodes[run.TriggerNodeId];
        CompleteTrigger(state, trigger);

        var ready = new Queue<NodeRun>(state.ReadyAfter(trigger));
        var running = new Dictionary<Task<NodeOutcome>, NodeRun>();
        RunError? failure = null;

        while (ready.Count > 0 || running.Count > 0)
        {
            while (failure is null && ready.Count > 0 && running.Count < Math.Max(1, options.MaxDegreeOfParallelism))
            {
                var next = ready.Dequeue();
                running[Task.Run(() => ExecuteNodeAsync(state, next, stop.Token), CancellationToken.None)] = next;
            }

            if (running.Count == 0)
            {
                break;
            }

            var done = await Task.WhenAny(running.Keys).ConfigureAwait(false);
            var node = running[done];
            running.Remove(done);
            var outcome = await done.ConfigureAwait(false);

            if (outcome.StopsRun && failure is null)
            {
                failure = outcome.Error;
                await stop.CancelAsync().ConfigureAwait(false);
                ready.Clear();
                continue;
            }

            if (failure is null)
            {
                foreach (var downstream in state.ReadyAfter(node))
                {
                    ready.Enqueue(downstream);
                }
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new RunOutcome(RunStatus.Cancelled, new RunError("The run was cancelled."));
        }

        return failure is null ? new RunOutcome(RunStatus.Succeeded, null, state.Result()) : new RunOutcome(RunStatus.Failed, failure);
    }

    private void CompleteTrigger(RunState state, NodeRun trigger)
    {
        var now = time.GetUtcNow();
        var port = trigger.Descriptor.Outputs.FirstOrDefault()?.Name ?? "fired";
        trigger.Outputs[port] = state.Run.TriggerItems.ToList();
        trigger.Finished = true;
        Publish(state, new NodeRunRecord
        {
            NodeId = trigger.Id,
            Name = trigger.Node.Name,
            Type = trigger.Node.Type,
            Status = NodeRunStatus.Succeeded,
            StartedAt = now,
            FinishedAt = now,
            DurationMs = 0,
            Attempts = 1,
            Outputs = Cap(trigger.Outputs),
            OutputCounts = Counts(trigger.Outputs),
            Logs =
            [
                new NodeLogEntry(now, "information",
                    $"Fired ({state.Run.Mode.ToString().ToLowerInvariant()} run) with {Plural(state.Run.TriggerItems.Count, "item")}.", "engine"),
            ],
        });
    }

    private async Task<NodeOutcome> ExecuteNodeAsync(RunState state, NodeRun node, CancellationToken cancellationToken)
    {
        var started = time.GetUtcNow();
        var clock = Stopwatch.StartNew();
        var record = new NodeRunRecord
        {
            NodeId = node.Id,
            Name = node.Node.Name,
            Type = node.Node.Type,
            Status = NodeRunStatus.Running,
            StartedAt = started,
        };

        // Engine-written log lines for this node; the node's own log lines are merged in as they arrive.
        var logs = new List<NodeLogEntry>();
        void Log(string level, string message)
        {
            if (logs.Count < RunLimits.MaxLogEntries)
            {
                logs.Add(new NodeLogEntry(time.GetUtcNow(), level, message, "engine"));
            }
        }

        List<NodeLogEntry>? Logs() => logs.Count > 0 ? [.. logs] : null;

        string PortName(string port) =>
            node.Descriptor.Inputs.Concat(node.Descriptor.Outputs).FirstOrDefault(p => p.Name == port)?.DisplayName ?? port;

        NodeOutcome Finish(NodeRunRecord final, bool stopsRun = false)
        {
            node.Finished = true;
            Publish(state, final with { FinishedAt = time.GetUtcNow(), DurationMs = clock.Elapsed.TotalMilliseconds, Logs = Logs() });
            return new NodeOutcome(stopsRun, final.Error);
        }

        NodeOutcome Skip(NodeRunRecord current, string reason, string detail)
        {
            Log("information", $"Skipped: {detail}");
            return Finish(current with { Status = NodeRunStatus.Skipped, SkipReason = reason });
        }

        NodeOutcome Fail(NodeRunRecord current, RunError error)
        {
            error = error with { NodeId = node.Id };
            var onError = node.Node.Policy?.OnError ?? OnErrorPolicy.Fail;
            Log("error", error.ItemIndex is { } index ? $"Failed on item {index}: {error.Message}" : $"Failed: {error.Message}");
            if (onError != OnErrorPolicy.Fail)
            {
                Log("information", "The node's error policy lets the run continue; downstream nodes get no items from it.");
            }

            // Continue and Route both let the run go on; Route will get an error output once ports support it.
            return Finish(current with { Status = NodeRunStatus.Failed, Error = error }, stopsRun: onError == OnErrorPolicy.Fail);
        }

        // ---- gather inputs from finished upstream nodes, in connection order
        var inputs = new Dictionary<string, List<Item>>(StringComparer.Ordinal);
        var origins = new Dictionary<string, List<ItemRef>>(StringComparer.Ordinal);

        // The items as the source node emitted them, whatever field the connection passes on: $json is always the whole item.
        var sources = new Dictionary<string, List<Item>>(StringComparer.Ordinal);
        foreach (var connection in node.Incoming)
        {
            var source = state.Nodes[connection.From.Node];
            var items = source.Outputs.TryGetValue(connection.From.Port, out var emitted) ? emitted : [];
            if (!inputs.TryGetValue(connection.To.Port, out var list))
            {
                inputs[connection.To.Port] = list = [];
                origins[connection.To.Port] = [];
                sources[connection.To.Port] = [];
            }

            // Trigger only sets the order: it takes whole items.
            var field = connection.To.Port == PortDescriptor.TriggerInput.Name ? null : connection.Field;

            for (var k = 0; k < items.Count; k++)
            {
                list.Add(field is null ? items[k] : items[k] with { Json = JsonPaths.First(items[k].Json, field, out _)?.DeepClone() });
                sources[connection.To.Port].Add(items[k]);
                origins[connection.To.Port].Add(new ItemRef(source.Id, connection.From.Port, k));
            }
        }

        record = record with { Inputs = Cap(inputs) };
        Log("debug", inputs.Count == 0
            ? "No inputs are connected from nodes in this run."
            : "Received " + string.Join(", ", inputs.Select(p => $"{Plural(p.Value.Count, "item")} on '{PortName(p.Key)}'")) + ".");

        if (node.Node.Disabled)
        {
            return Skip(record, "Disabled", "the node is disabled.");
        }

        var descriptor = node.Descriptor;
        var primary = descriptor.Inputs.FirstOrDefault(p => p.Primary);
        var driver = primary is not null && inputs.ContainsKey(primary.Name)
            ? primary.Name
            : descriptor.Inputs.Where(p => !p.Implicit).Select(p => p.Name).FirstOrDefault(inputs.ContainsKey)
              ?? (inputs.ContainsKey(PortDescriptor.TriggerInput.Name) ? PortDescriptor.TriggerInput.Name : null);

        if (driver is null)
        {
            return Skip(record, "No connected inputs", "none of its inputs are connected to nodes in this run.");
        }

        var runOnEmpty = primary is not null && driver == primary.Name && primary.RunOnEmpty;
        if (inputs[driver].Count == 0 && !runOnEmpty)
        {
            var upstream = string.Join(", ", node.Incoming.Where(c => c.To.Port == driver)
                .Select(c => $"'{state.Nodes[c.From.Node].Node.Name}' ({state.Nodes[c.From.Node].Descriptor.Outputs.FirstOrDefault(o => o.Name == c.From.Port)?.DisplayName ?? c.From.Port})"));
            return Skip(record, "No input items", $"'{PortName(driver)}' received no items" + (upstream.Length > 0 ? $" from {upstream}." : "."));
        }

        if (node.Node.Settings.ExecuteOnce && inputs[driver].Count > 1)
        {
            Log("information", $"Execute once is on: using the first of {inputs[driver].Count} items.");
            inputs[driver] = inputs[driver].Take(1).ToList();
            origins[driver] = origins[driver].Take(1).ToList();
            sources[driver] = sources[driver].Take(1).ToList();
        }

        var driverItems = inputs[driver];
        var driverSources = sources[driver];
        var driverOrigins = origins[driver];
        var perItem = descriptor.RunsPer == RunsPer.Item;
        var count = perItem ? driverItems.Count : 1;
        Log("information", perItem
            ? $"Runs once per item: {Plural(count, "item")} from '{PortName(driver)}'."
            : $"Runs once with all items ({Plural(driverItems.Count, "item")} on '{PortName(driver)}').");

        // ---- build the job: Many inputs as item lists, Single inputs paired or evaluated per item
        var jobInputs = inputs.ToDictionary(p => p.Key, p => (IReadOnlyList<Item>)p.Value, StringComparer.Ordinal);
        var values = new Dictionary<string, IReadOnlyList<JsonNode?>>(StringComparer.Ordinal);

        if (primary is { Cardinality: PortCardinality.Single } && !inputs.ContainsKey(primary.Name))
        {
            // The primary isn't connected (e.g. HTTP Request with an inline URL): run once per driver item, and
            // let lineage through the primary port point at the driver's items.
            jobInputs[primary.Name] = driverItems;
            origins[primary.Name] = driverOrigins;
        }

        try
        {
            foreach (var port in descriptor.Inputs.Where(p => !p.Implicit))
            {
                if (inputs.TryGetValue(port.Name, out var connected))
                {
                    if (port.Cardinality == PortCardinality.Single && connected.Count > 0)
                    {
                        var paired = Pair(port, connected, driver, count, perItem);
                        if (port.Required && Array.FindIndex(paired, v => v is null) is var missing and >= 0
                            && node.Incoming.FirstOrDefault(c => c.To.Port == port.Name && c.Field is not null) is { } wired)
                        {
                            throw new InputException(new RunError(
                                $"Input '{port.DisplayName}' is required, but '{wired.Field}' from '{state.Nodes[wired.From.Node].Node.Name}' is missing or empty.")
                            {
                                Port = port.Name,
                                ItemIndex = missing,
                                Type = "required-input",
                            });
                        }

                        values[port.Name] = paired;
                    }

                    continue;
                }

                if (!node.Node.Inputs.TryGetValue(port.Name, out var inline) || !inline.IsSet)
                {
                    continue;
                }

                if (port.Cardinality == PortCardinality.Many)
                {
                    var value = Resolve(state, node, inline, port, driverSources, driverOrigins, 0);
                    jobInputs[port.Name] = value is JsonArray array
                        ? array.Select(e => new Item(e?.DeepClone())).ToArray()
                        : [new Item(value)];
                }
                else if (inline.Expression is null)
                {
                    values[port.Name] = [inline.Value];
                }
                else
                {
                    var resolved = new JsonNode?[Math.Max(count, 1)];
                    for (var i = 0; i < resolved.Length; i++)
                    {
                        resolved[i] = Resolve(state, node, inline, port, driverSources, driverOrigins, i);
                        if (i < MaxLoggedValues)
                        {
                            Log("debug", $"{port.DisplayName} = {Preview(resolved[i])}" + (resolved.Length > 1 ? $" (item {i})" : ""));
                        }
                        else if (i == MaxLoggedValues)
                        {
                            Log("debug", $"{port.DisplayName}: {resolved.Length - MaxLoggedValues} more values not logged.");
                        }

                        if (resolved[i] is null && port.Required)
                        {
                            throw new InputException(new RunError($"Input '{port.DisplayName}' is required, but its expression returned nothing.")
                            {
                                Port = port.Name,
                                ItemIndex = i,
                                Type = "required-input",
                            });
                        }
                    }

                    values[port.Name] = resolved;
                }
            }
        }
        catch (InputException e)
        {
            return Fail(record, e.Error);
        }

        node.Origins = origins;

        var job = new NodeJob
        {
            RunId = state.Run.RunId,
            WorkflowId = state.Run.Workflow.Id,
            NodeId = node.Id,
            NodeType = node.Node.Type,
            TypeVersion = node.Node.TypeVersion,
            Parameters = WithDefaults(node.Node.Parameters, node.Registration.Descriptor),
            Credentials = node.Node.Credentials,
            Inputs = jobInputs,
            Values = values,
            RunInputs = (JsonObject)state.Run.Inputs.DeepClone(),
            Registration = node.Registration,
        };

        Publish(state, record);

        // ---- dispatch, with the node's retry and timeout policy
        var policy = node.Node.Policy;
        var maxAttempts = 1 + Math.Max(0, policy?.Retry?.Max ?? 0);
        for (var attempt = 1; ; attempt++)
        {
            RunError error;
            var retryable = false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (policy?.TimeoutMs is int ms && ms > 0)
            {
                timeout.CancelAfter(TimeSpan.FromMilliseconds(ms));
            }

            try
            {
                var result = await dispatcher.DispatchAsync(job with { Attempt = attempt }, timeout.Token).ConfigureAwait(false);
                logs.AddRange(result.Logs);
                var outputs = result.Outputs.ToDictionary(p => p.Key, p => p.Value.ToList(), StringComparer.Ordinal);
                if (node.Node.Settings.AlwaysOutputData && outputs.Values.All(v => v.Count == 0) && descriptor.Outputs.Count > 0)
                {
                    outputs[descriptor.Outputs[0].Name] = [new Item(new JsonObject())];
                }

                foreach (var (port, items) in outputs)
                {
                    node.Outputs[port] = items;
                }

                if (node.Node.Type == WorkflowOutputs.OutputType)
                {
                    state.AddResult(node, descriptor.Outputs.Count > 0 && node.Outputs.TryGetValue(descriptor.Outputs[0].Name, out var returned) ? returned : []);
                }

                var emitted = descriptor.Outputs.Select(o => o.Name).Union(node.Outputs.Keys)
                    .Select(p => $"{Plural(node.Outputs.TryGetValue(p, out var list) ? list.Count : 0, "item")} on '{PortName(p)}'");
                Log("information", $"Succeeded{(attempt > 1 ? $" on attempt {attempt}" : "")} in {clock.Elapsed.TotalMilliseconds:0} ms. Emitted {string.Join(", ", emitted)}.");

                return Finish(record with
                {
                    Status = NodeRunStatus.Succeeded,
                    Attempts = attempt,
                    Outputs = Cap(node.Outputs),
                    OutputCounts = Counts(node.Outputs),
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Log("warning", "Cancelled while running.");
                return Finish(record with
                {
                    Status = NodeRunStatus.Failed,
                    Attempts = attempt,
                    Error = new RunError("Cancelled.") { NodeId = node.Id, Type = "cancelled" },
                });
            }
            catch (OperationCanceledException)
            {
                error = new RunError($"Timed out after {policy!.TimeoutMs} ms.") { Type = "timeout" };
                retryable = true;
            }
            catch (NodeJobException e)
            {
                logs.AddRange(e.Logs);
                var cause = e.InnerException;
                error = new RunError(e.Message)
                {
                    Port = e.Port,
                    ItemIndex = e.ItemIndex,
                    Type = cause?.GetType().Name,

                    // A NodeExecutionException is a node reporting a known problem; anything else is worth a stack trace.
                    Details = cause is null or NodeExecutionException { InnerException: null } ? null : cause.ToString(),
                };
                retryable = e.Retryable;
            }
            catch (Exception e)
            {
                error = new RunError(e.Message) { Type = e.GetType().Name, Details = e.ToString() };
                retryable = true;
            }

            if (retryable && attempt < maxAttempts)
            {
                var delay = Backoff(policy!.Retry!, attempt);
                logger.LogInformation("Node {NodeId} failed (attempt {Attempt}/{Max}): {Error}. Retrying.", node.Id, attempt, maxAttempts, error.Message);
                Log("warning", $"Attempt {attempt} of {maxAttempts} failed: {error.Message} Retrying in {delay.TotalMilliseconds:0} ms.");
                Publish(state, record with { Attempts = attempt, Logs = Logs() });
                try
                {
                    await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return Fail(record with { Attempts = attempt }, new RunError("Cancelled.") { Type = "cancelled" });
                }

                continue;
            }

            return Fail(record with { Attempts = attempt }, error);
        }
    }

    private const int MaxLoggedValues = 3;

    /// <summary>
    /// The node's parameters with descriptor defaults filled in for any it doesn't set. The validator accepts a
    /// required parameter that has a default, so the node has to receive that default when it runs.
    /// </summary>
    internal static IReadOnlyDictionary<string, JsonNode?> WithDefaults(IReadOnlyDictionary<string, JsonNode?> parameters, NodeDescriptor descriptor)
    {
        Dictionary<string, JsonNode?>? filled = null;
        foreach (var parameter in descriptor.Parameters)
        {
            if (parameter.Default is not null && (!parameters.TryGetValue(parameter.Name, out var value) || value is null))
            {
                filled ??= new Dictionary<string, JsonNode?>(parameters);
                filled[parameter.Name] = parameter.Default.DeepClone();
            }
        }

        return filled ?? parameters;
    }

    private static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

    // A short, single-line rendering of a value for log lines.
    private static readonly System.Text.Json.JsonSerializerOptions PreviewJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Preview(JsonNode? value)
    {
        var text = value?.ToJsonString(PreviewJson) ?? "null";
        return text.Length <= 160 ? text : text[..157] + "...";
    }

    private static TimeSpan Backoff(RetryPolicy retry, int attempt)
    {
        var delay = retry.Backoff == BackoffKind.Exponential
            ? retry.DelayMs * Math.Pow(2, attempt - 1)
            : retry.DelayMs;
        return TimeSpan.FromMilliseconds(Math.Min(Math.Max(0, delay), TimeSpan.FromMinutes(10).TotalMilliseconds));
    }

    // Single-input pairing (design §5.4): broadcast one item, zip equal counts, otherwise fail the node.
    private static JsonNode?[] Pair(PortDescriptor port, List<Item> items, string driver, int count, bool perItem)
    {
        if (items.Count == 1)
        {
            return [items[0].Json];
        }

        if (!perItem)
        {
            throw new InputException(new RunError(
                $"Input '{port.DisplayName}' takes one value but received {items.Count} items. Make it a list input, or use Aggregate first.")
            {
                Port = port.Name,
                Type = "pairing",
            });
        }

        if (port.Name == driver || items.Count == count)
        {
            return items.Select(i => i.Json).ToArray();
        }

        throw new InputException(new RunError(
            $"Inputs '{driver}' ({count} items) and '{port.Name}' ({items.Count} items) can't be paired. Use Merge, or make '{port.Name}' a list input.")
        {
            Port = port.Name,
            Type = "pairing",
        });
    }

    private JsonNode? Resolve(RunState state, NodeRun node, InputValue inline, PortDescriptor port,
        List<Item> driverItems, List<ItemRef> driverOrigins, int index)
    {
        if (inline.Expression is null)
        {
            return inline.Value?.DeepClone();
        }

        try
        {
            return Template.Evaluate(inline.Expression, new ItemScope(state, node, driverItems, driverOrigins, index, time.GetUtcNow()));
        }
        catch (ExpressionException e)
        {
            throw new InputException(new RunError($"Expression for '{port.DisplayName}': {e.Message}")
            {
                Port = port.Name,
                ItemIndex = index,
                Type = "expression",
            });
        }
    }

    private static void Publish(RunState state, NodeRunRecord record) => state.Run.OnNodeUpdated?.Invoke(record);

    private static Dictionary<string, List<Item>> Cap(Dictionary<string, List<Item>> ports) =>
        ports.ToDictionary(p => p.Key, p => p.Value.Count <= RunLimits.MaxRecordedItems ? p.Value.ToList() : p.Value.Take(RunLimits.MaxRecordedItems).ToList());

    private static Dictionary<string, int> Counts(Dictionary<string, List<Item>> ports) =>
        ports.ToDictionary(p => p.Key, p => p.Value.Count);

    private sealed record NodeOutcome(bool StopsRun, RunError? Error);

    private sealed class InputException(RunError error) : Exception(error.Message)
    {
        public RunError Error { get; } = error;
    }

    internal readonly record struct ItemRef(string NodeId, string Port, int Index);

    internal sealed class NodeRun(WorkflowNode node, NodeRegistration registration)
    {
        public string Id => Node.Id;

        public WorkflowNode Node { get; } = node;

        /// <summary>The implementation this run was planned with (plugins can change while it runs).</summary>
        public NodeRegistration Registration { get; } = registration;

        public NodeDescriptor Descriptor => Registration.Descriptor;

        public List<WorkflowConnection> Incoming { get; } = [];

        public HashSet<string> Upstream { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Downstream { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, List<Item>> Outputs { get; } = new(StringComparer.Ordinal);

        /// <summary>Where each input item came from, per input port. Used to follow lineage.</summary>
        public Dictionary<string, List<ItemRef>> Origins { get; set; } = new(StringComparer.Ordinal);

        public volatile bool Finished;

        public int RemainingUpstream;
    }

    internal sealed class RunState
    {
        public RunState(RunContext run, NodeTypeRegistry registry)
        {
            Run = run;
            var workflow = run.Workflow;
            var definitions = workflow.Nodes.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            if (!definitions.ContainsKey(run.TriggerNodeId))
            {
                PlanError = new RunError($"Trigger node '{run.TriggerNodeId}' doesn't exist.");
                return;
            }

            var valid = workflow.Connections
                .Where(c => definitions.ContainsKey(c.From.Node) && definitions.ContainsKey(c.To.Node) && c.From.Node != c.To.Node)
                .ToList();

            // Plan: nodes reachable from the trigger (and, for a partial run, that the target depends on).
            var plan = Reach(run.TriggerNodeId, valid, forward: true);
            if (run.TargetNodeId is { } target)
            {
                if (!plan.Contains(target))
                {
                    PlanError = new RunError($"Node '{target}' isn't reachable from the trigger.") { NodeId = target };
                    return;
                }

                plan.IntersectWith(Reach(target, valid, forward: false));
            }

            foreach (var id in plan)
            {
                var definition = definitions[id];
                var registration = registry.FindRegistration(definition.Type, definition.TypeVersion);
                if (registration is null)
                {
                    PlanError = new RunError($"Node type {definition.Type} v{definition.TypeVersion} isn't installed.") { NodeId = id };
                    return;
                }

                Nodes[id] = new NodeRun(definition, registration);
                ByName.TryAdd(definition.Name, Nodes[id]);
            }

            foreach (var connection in valid.Where(c => plan.Contains(c.From.Node) && plan.Contains(c.To.Node)))
            {
                var to = Nodes[connection.To.Node];
                to.Incoming.Add(connection);
                to.Upstream.Add(connection.From.Node);
                Nodes[connection.From.Node].Downstream.Add(connection.To.Node);
            }

            foreach (var node in Nodes.Values)
            {
                node.RemainingUpstream = node.Upstream.Count;
            }
        }

        public RunContext Run { get; }

        public RunError? PlanError { get; }

        public Dictionary<string, NodeRun> Nodes { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, NodeRun> ByName { get; } = new(StringComparer.Ordinal);

        private readonly Lock _resultLock = new();
        private List<JsonNode?>? _result;
        private bool _alwaysList;

        /// <summary>Adds the items a Workflow Output node returned, in the order those nodes finish.</summary>
        public void AddResult(NodeRun output, List<Item> items)
        {
            lock (_resultLock)
            {
                _result ??= [];
                _result.AddRange(items.Select(i => i.Json));
                _alwaysList |= WorkflowOutputs.AlwaysList(output.Node);
            }
        }

        /// <summary>The run's result, or null when no Workflow Output node ran.</summary>
        public JsonNode? Result()
        {
            lock (_resultLock)
            {
                return _result is null ? null : WorkflowOutputs.Shape(_result, _alwaysList);
            }
        }

        /// <summary>Marks <paramref name="finished"/> done and returns the downstream nodes that became ready.</summary>
        public IEnumerable<NodeRun> ReadyAfter(NodeRun finished)
        {
            var ready = new List<NodeRun>();
            foreach (var id in finished.Downstream)
            {
                var node = Nodes[id];
                if (--node.RemainingUpstream == 0)
                {
                    ready.Add(node);
                }
            }

            return ready;
        }

        private static HashSet<string> Reach(string start, List<WorkflowConnection> connections, bool forward)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { start };
            var queue = new Queue<string>([start]);
            var edges = connections.ToLookup(c => forward ? c.From.Node : c.To.Node, c => forward ? c.To.Node : c.From.Node);
            while (queue.TryDequeue(out var current))
            {
                foreach (var next in edges[current])
                {
                    if (seen.Add(next))
                    {
                        queue.Enqueue(next);
                    }
                }
            }

            return seen;
        }
    }

    /// <summary>Expression scope for one item of one node.</summary>
    private sealed class ItemScope(RunState state, NodeRun node, List<Item> driverItems, List<ItemRef> driverOrigins, int index, DateTimeOffset now)
        : IExpressionScope
    {
        public JsonNode? Json => index < driverItems.Count ? driverItems[index].Json : null;

        public int ItemIndex => index;

        public IReadOnlyList<JsonNode?> InputItems => driverItems.Select(i => i.Json).ToArray();

        public JsonObject Workflow => new() { ["id"] = state.Run.Workflow.Id, ["name"] = state.Run.Workflow.Name };

        public JsonObject Execution => new() { ["id"] = state.Run.RunId, ["mode"] = state.Run.Mode.ToString().ToLowerInvariant() };

        public JsonObject Inputs => (JsonObject)state.Run.Inputs.DeepClone();

        public DateTimeOffset Now => now;

        public IReadOnlyList<JsonNode?> NodeItems(string nodeName)
        {
            var target = Find(nodeName);
            var port = target.Descriptor.Outputs.Select(o => o.Name).FirstOrDefault(p => target.Outputs.TryGetValue(p, out var items) && items.Count > 0)
                ?? target.Outputs.Keys.FirstOrDefault();
            return port is null ? [] : target.Outputs[port].Select(i => i.Json).ToArray();
        }

        public JsonNode? PairedItem(string nodeName)
        {
            var target = Find(nodeName);
            if (index >= driverOrigins.Count)
            {
                throw new ExpressionException($"$('{nodeName}').item: this node has no input item to follow back.");
            }

            var current = driverOrigins[index];
            for (var hops = 0; hops < 10_000; hops++)
            {
                var source = state.Nodes[current.NodeId];
                var item = source.Outputs[current.Port][current.Index];
                if (source == target)
                {
                    return item.Json;
                }

                if (item.PairedItem is not { Indexes.Count: > 0 } lineage
                    || !source.Origins.TryGetValue(lineage.InputPort, out var upstream)
                    || lineage.Indexes[0] >= upstream.Count)
                {
                    throw new ExpressionException(
                        $"$('{nodeName}').item can't be resolved: '{source.Node.Name}' doesn't say which input item its output came from. Use $('{nodeName}').first() or .all().");
                }

                current = upstream[lineage.Indexes[0]];
            }

            throw new ExpressionException($"$('{nodeName}').item: lineage is too deep.");
        }

        private NodeRun Find(string nodeName)
        {
            if (!state.ByName.TryGetValue(nodeName, out var target))
            {
                throw new ExpressionException($"No node named '{nodeName}' is part of this run.");
            }

            if (target == node)
            {
                throw new ExpressionException($"'{nodeName}' is this node; use $json instead.");
            }

            if (!target.Finished)
            {
                throw new ExpressionException($"'{nodeName}' hasn't run before this node. Connect it upstream.");
            }

            return target;
        }
    }
}
