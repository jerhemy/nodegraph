using Nodecraft.Engine.Scheduling;
using Nodecraft.Runtime;
using Nodecraft.Workflows;

namespace Nodecraft.Server.Api;

public sealed record SaveWorkflowResponse(WorkflowDefinition Workflow, IReadOnlyList<ValidationIssue> Issues);

public sealed record ConflictResponse(string Error, int CurrentRevision);

public sealed record RunRefusedResponse(string Error, IReadOnlyList<ValidationIssue> Issues);

public static class WorkflowApi
{
    public static IEndpointRouteBuilder MapWorkflowApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        api.MapGet("/node-types", (NodecraftService nodecraft) => nodecraft.NodeTypes());

        // Changes whenever plugins add, update or remove node types; the editor polls it to refresh its palette.
        api.MapGet("/node-types/version", (NodecraftService nodecraft) => new { version = nodecraft.Registry.Version });

        var workflows = api.MapGroup("/workflows");

        workflows.MapGet("/", (NodecraftService nodecraft, CancellationToken ct) => nodecraft.ListWorkflowsAsync(ct));

        workflows.MapGet("/{id}", async (string id, NodecraftService nodecraft, CancellationToken ct) =>
            await nodecraft.GetWorkflowAsync(id, ct) is { } workflow ? Results.Ok(workflow) : Results.NotFound());

        workflows.MapPost("/", async (WorkflowDefinition workflow, NodecraftService nodecraft, CancellationToken ct) =>
        {
            var saved = await nodecraft.SaveWorkflowAsync(workflow with { Id = "" }, ct);
            return Results.Created($"/api/workflows/{saved.Workflow.Id}", new SaveWorkflowResponse(saved.Workflow, saved.Issues));
        });

        workflows.MapPut("/{id}", (string id, WorkflowDefinition workflow, NodecraftService nodecraft, CancellationToken ct) =>
            SaveAsync(() => nodecraft.SaveWorkflowAsync(workflow with { Id = id }, ct)));

        workflows.MapDelete("/{id}", async (string id, NodecraftService nodecraft, CancellationToken ct) =>
            await nodecraft.DeleteWorkflowAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        workflows.MapPost("/validate", (WorkflowDefinition workflow, NodecraftService nodecraft) => nodecraft.Validate(workflow));

        workflows.MapPost("/{id}/activate", (string id, NodecraftService nodecraft, CancellationToken ct) =>
            SaveAsync(() => nodecraft.SetActiveAsync(id, true, ct)));

        workflows.MapPost("/{id}/deactivate", (string id, NodecraftService nodecraft, CancellationToken ct) =>
            SaveAsync(() => nodecraft.SetActiveAsync(id, false, ct)));

        // What the scheduler has loaded: the next fire time of every active schedule trigger.
        api.MapGet("/schedules", (WorkflowScheduler scheduler) =>
            scheduler.Entries.Select(e => new { workflowId = e.Workflow.Id, nodeId = e.NodeId, cron = e.Cron, timezone = e.TimeZone.Id, next = e.Next }));

        return app;
    }

    // The service's exceptions as HTTP answers.
    private static async Task<IResult> SaveAsync(Func<Task<SaveWorkflowResult>> save)
    {
        try
        {
            var result = await save();
            return Results.Ok(new SaveWorkflowResponse(result.Workflow, result.Issues));
        }
        catch (WorkflowConflictException e)
        {
            return Results.Conflict(new ConflictResponse(e.Message, e.CurrentRevision));
        }
        catch (RunRefusedException e)
        {
            return Results.BadRequest(new RunRefusedResponse(e.Message, e.Issues));
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
    }
}
