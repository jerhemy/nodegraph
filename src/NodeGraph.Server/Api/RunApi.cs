using System.Text.Json.Nodes;
using NodeGraph.Engine;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime;
using NodeGraph.Workflows;

namespace NodeGraph.Server.Api;

/// <summary>Body of <c>POST /api/runs</c>: run a workflow as sent (the editor's current, possibly unsaved, state).</summary>
public sealed record AdHocRunRequest(
    WorkflowDefinition Workflow,
    string? TriggerNodeId = null,
    JsonNode? Payload = null,
    string? TargetNodeId = null);

/// <summary>Body of <c>POST /api/workflows/{id}/runs</c>.</summary>
/// <param name="IfRevision">
/// Run only if the saved workflow is at this revision; otherwise nothing runs and the answer is 409 with the revision
/// it is at. For a caller that looked at the workflow and means that one, not whatever was saved since.
/// </param>
public sealed record SavedRunRequest(string? TriggerNodeId = null, JsonNode? Payload = null, string? TargetNodeId = null, int? IfRevision = null);

public sealed record RunStartedResponse(string RunId, IReadOnlyList<ValidationIssue> Issues);

/// <summary>
/// Body of <c>GET /api/runs/{runId}/result</c>: where a run is, and once it succeeds, what its Workflow Output nodes
/// returned.
/// </summary>
public sealed record RunResultResponse(string RunId, RunStatus Status, JsonNode? Result, RunError? Error)
{
    public static RunResultResponse Of(RunRecord run) => new(run.Id, run.Status, run.Result, run.Error);
}

public static class RunApi
{
    /// <summary>The longest <c>?wait=</c> the result endpoint honours.</summary>
    public const int MaxWaitSeconds = 120;

    public static IEndpointRouteBuilder MapRunApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/runs", (AdHocRunRequest body, RunService runs, CancellationToken ct) =>
            StartAsync(runs, body.Workflow, new RunRequest
            {
                TriggerNodeId = body.TriggerNodeId,
                Payload = body.Payload,
                TargetNodeId = body.TargetNodeId,
            }, ct));

        api.MapPost("/workflows/{id}/runs", async (string id, SavedRunRequest? body, NodeGraphService nodegraph, RunService runs, CancellationToken ct) =>
        {
            var workflow = await nodegraph.GetWorkflowAsync(id, ct);
            if (workflow is null)
            {
                return Results.NotFound();
            }

            // The run below uses the workflow as read here, so what was checked is what runs.
            if (body?.IfRevision is { } wanted && wanted != workflow.Revision)
            {
                return Results.Conflict(new ConflictResponse(
                    $"The workflow is at revision {workflow.Revision}, not {wanted}: it was saved since. Nothing was run.", workflow.Revision));
            }

            return await StartAsync(runs, workflow, new RunRequest
            {
                TriggerNodeId = body?.TriggerNodeId,
                Payload = body?.Payload,
                TargetNodeId = body?.TargetNodeId,
            }, ct);
        });

        api.MapGet("/workflows/{id}/runs", (string id, int? limit, NodeGraphService nodegraph, CancellationToken ct) =>
            nodegraph.ListRunsAsync(id, limit ?? 20, ct));

        api.MapGet("/runs/{runId}", async (string runId, NodeGraphService nodegraph, CancellationToken ct) =>
            await nodegraph.GetRunAsync(runId, ct) is { } run ? Results.Ok(run) : Results.NotFound());

        // The run's status and result. ?wait=N holds the request until the run finishes or N seconds pass (at most
        // MaxWaitSeconds), then answers the same way either way: check status to tell which.
        api.MapGet("/runs/{runId}/result", async (string runId, int? wait, RunService runs, CancellationToken ct) =>
        {
            var run = await runs.GetAsync(runId, ct);
            if (run is null)
            {
                return Results.NotFound();
            }

            var seconds = Math.Clamp(wait ?? 0, 0, MaxWaitSeconds);
            if (seconds > 0 && run.Status is RunStatus.Queued or RunStatus.Running)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
                try
                {
                    run = await runs.WaitAsync(runId, timeout.Token) ?? run;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    run = await runs.GetAsync(runId, ct) ?? run;
                }
            }

            return Results.Ok(RunResultResponse.Of(run));
        });

        api.MapPost("/runs/{runId}/cancel", (string runId, NodeGraphService nodegraph) =>
            nodegraph.CancelRun(runId) ? Results.Accepted() : Results.NotFound());

        return app;
    }

    // RunService directly (not NodeGraphService) to tell a skipped run (409) from an invalid one (400).
    private static async Task<IResult> StartAsync(RunService runs, WorkflowDefinition workflow, RunRequest request, CancellationToken ct)
    {
        var result = await runs.StartAsync(workflow, request, ct);
        return result.Status switch
        {
            StartRunStatus.Started => Results.Accepted($"/api/runs/{result.RunId}", new RunStartedResponse(result.RunId!, result.Issues)),
            StartRunStatus.Skipped => Results.Conflict(new RunRefusedResponse(result.Message ?? "Skipped.", result.Issues)),
            _ => Results.BadRequest(new RunRefusedResponse(result.Message ?? "The workflow can't run.", result.Issues)),
        };
    }
}
