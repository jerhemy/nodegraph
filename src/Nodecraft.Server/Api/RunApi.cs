using System.Text.Json.Nodes;
using Nodecraft.Engine;
using Nodecraft.Engine.Runs;
using Nodecraft.Runtime;
using Nodecraft.Workflows;

namespace Nodecraft.Server.Api;

/// <summary>Body of <c>POST /api/runs</c>: run a workflow as sent (the editor's current, possibly unsaved, state).</summary>
public sealed record AdHocRunRequest(
    WorkflowDefinition Workflow,
    string? TriggerNodeId = null,
    JsonNode? Payload = null,
    string? TargetNodeId = null);

/// <summary>Body of <c>POST /api/workflows/{id}/runs</c>.</summary>
public sealed record SavedRunRequest(string? TriggerNodeId = null, JsonNode? Payload = null, string? TargetNodeId = null);

public sealed record RunStartedResponse(string RunId, IReadOnlyList<ValidationIssue> Issues);

public static class RunApi
{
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

        api.MapPost("/workflows/{id}/runs", async (string id, SavedRunRequest? body, NodecraftService nodecraft, RunService runs, CancellationToken ct) =>
        {
            var workflow = await nodecraft.GetWorkflowAsync(id, ct);
            if (workflow is null)
            {
                return Results.NotFound();
            }

            return await StartAsync(runs, workflow, new RunRequest
            {
                TriggerNodeId = body?.TriggerNodeId,
                Payload = body?.Payload,
                TargetNodeId = body?.TargetNodeId,
            }, ct);
        });

        api.MapGet("/workflows/{id}/runs", (string id, int? limit, NodecraftService nodecraft, CancellationToken ct) =>
            nodecraft.ListRunsAsync(id, limit ?? 20, ct));

        api.MapGet("/runs/{runId}", async (string runId, NodecraftService nodecraft, CancellationToken ct) =>
            await nodecraft.GetRunAsync(runId, ct) is { } run ? Results.Ok(run) : Results.NotFound());

        api.MapPost("/runs/{runId}/cancel", (string runId, NodecraftService nodecraft) =>
            nodecraft.CancelRun(runId) ? Results.Accepted() : Results.NotFound());

        return app;
    }

    // RunService directly (not NodecraftService) to tell a skipped run (409) from an invalid one (400).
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
