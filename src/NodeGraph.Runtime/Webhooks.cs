using System.Text.Json;
using System.Text.Json.Nodes;
using NodeGraph.Engine;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime.Storage;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime;

/// <summary>
/// Webhook triggers: <c>/hooks/{workflowId}/{path}</c> starts the active workflow whose Webhook node has that path
/// and method. This is the only thing NodeGraph listens for on the network.
/// </summary>
public static class Webhooks
{
    public static IEndpointRouteBuilder MapWebhooks(this IEndpointRouteBuilder app)
    {
        app.Map("/hooks/{workflowId}/{**path}", HandleAsync);
        return app;
    }

    private static async Task<IResult> HandleAsync(HttpContext http, string workflowId, string? path,
        IWorkflowStore store, RunService runs, CancellationToken ct)
    {
        var workflow = await store.GetAsync(workflowId, ct);
        if (workflow is not { Active: true })
        {
            return Results.NotFound(new { error = "No active workflow has this webhook." });
        }

        var requested = (path ?? "").Trim('/');
        var candidates = workflow.Nodes
            .Where(n => n.Type == "core.webhook" && !n.Disabled
                && string.Equals(Parameter(n, "path", "my-hook").Trim('/'), requested, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0)
        {
            return Results.NotFound(new { error = $"This workflow has no webhook at '{requested}'." });
        }

        var node = candidates.FirstOrDefault(n => string.Equals(Parameter(n, "method", "post"), http.Request.Method, StringComparison.OrdinalIgnoreCase));
        if (node is null)
        {
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }

        var payload = new JsonObject
        {
            ["method"] = http.Request.Method,
            ["path"] = requested,
            ["query"] = new JsonObject(http.Request.Query.Select(q => KeyValuePair.Create(q.Key, (JsonNode?)JsonValue.Create(q.Value.ToString())))),
            ["headers"] = new JsonObject(http.Request.Headers.Select(h => KeyValuePair.Create(h.Key.ToLowerInvariant(), (JsonNode?)JsonValue.Create(h.Value.ToString())))),
            ["body"] = await ReadBodyAsync(http.Request, ct),
        };

        var started = await runs.StartAsync(workflow, new RunRequest { TriggerNodeId = node.Id, Mode = RunMode.Webhook, Payload = payload }, ct);
        if (started.Status != StartRunStatus.Started)
        {
            return Results.Json(new { error = started.Message ?? "The workflow can't run.", issues = started.Issues },
                statusCode: started.Status == StartRunStatus.Skipped ? StatusCodes.Status429TooManyRequests : StatusCodes.Status500InternalServerError);
        }

        if (!string.Equals(Parameter(node, "respond", "immediately"), "whenFinished", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Accepted(value: new { runId = started.RunId });
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        RunRecord? run;
        try
        {
            run = await runs.WaitAsync(started.RunId!, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Accepted(value: new { runId = started.RunId, status = "running" });
        }

        if (run is null || run.Status != RunStatus.Succeeded)
        {
            return Results.Json(new { runId = started.RunId, error = run?.Error?.Message ?? "The run failed." }, statusCode: StatusCodes.Status500InternalServerError);
        }

        // A workflow with a Workflow Output node returns what reached it; one without falls back to the output of the
        // node that finished last.
        return WorkflowOutputs.Declares(workflow)
            ? run.Result is null ? Results.NoContent() : Results.Json(run.Result)
            : Results.Json(LastOutput(run));
    }

    // The response of a "when finished" webhook without a Workflow Output node: the output of the node that finished last.
    private static JsonNode? LastOutput(RunRecord run)
    {
        var last = run.Nodes.Values
            .Where(n => n.Status == NodeRunStatus.Succeeded && n.NodeId != run.TriggerNodeId && n.Outputs is not null)
            .OrderByDescending(n => n.FinishedAt)
            .FirstOrDefault();
        var items = last?.Outputs!.Values.FirstOrDefault(v => v.Count > 0);
        return items switch
        {
            null => new JsonObject { ["runId"] = run.Id, ["status"] = "succeeded" },
            { Count: 1 } => items[0].Json?.DeepClone(),
            _ => new JsonArray(items.Select(i => i.Json?.DeepClone()).ToArray()),
        };
    }

    private static string Parameter(WorkflowNode node, string name, string fallback) =>
        node.Parameters.GetValueOrDefault(name) is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : fallback;

    private static async Task<JsonNode?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(ct);
            return new JsonObject(form.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)JsonValue.Create(f.Value.ToString()))));
        }

        using var reader = new StreamReader(request.Body);
        var text = await reader.ReadToEndAsync(ct);
        if (text.Length == 0)
        {
            return null;
        }

        if (request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                // Not valid JSON after all: keep it as text.
            }
        }

        return JsonValue.Create(text);
    }
}
