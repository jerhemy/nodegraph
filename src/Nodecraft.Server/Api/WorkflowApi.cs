using Nodecraft.Engine.Scheduling;
using Nodecraft.Runtime;
using Nodecraft.Workflows;
using Microsoft.Net.Http.Headers;

namespace Nodecraft.Server.Api;

public sealed record SaveWorkflowResponse(WorkflowDefinition Workflow, IReadOnlyList<ValidationIssue> Issues);

public sealed record ConflictResponse(string Error, int CurrentRevision);

public sealed record RunRefusedResponse(string Error, IReadOnlyList<ValidationIssue> Issues);

/// <summary>Why a workflow file wasn't imported, with the node types it needs that aren't installed.</summary>
public sealed record ImportRefusedResponse(string Error, IReadOnlyList<MissingNodeType> Missing);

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

        // The saved workflow as a file for another Nodecraft: no credential ids or secrets, no plugin code.
        // ?download=true names the file, so a browser saves it.
        workflows.MapGet("/{id}/export", async (string id, bool? download, WorkflowTransfer transfer, HttpContext http, CancellationToken ct) =>
        {
            if (await transfer.ExportAsync(id, ct) is not { } file)
            {
                return Results.NotFound();
            }

            if (download == true)
            {
                Attachment(http, WorkflowTransfer.FileNameFor(file.Workflow!.Name));
            }

            return Results.Ok(file);
        });

        // Several at once, as a zip of those files: ?ids=wf_a,wf_b.
        workflows.MapGet("/export", async (string? ids, WorkflowTransfer transfer, CancellationToken ct) =>
        {
            var wanted = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return wanted.Length == 0
                ? Results.BadRequest(new { error = "Name the workflows to export: ?ids=wf_a,wf_b." })
                : Results.File(await transfer.ExportZipAsync(wanted, ct), "application/zip", "nodecraft-workflows.zip");
        });

        // What importing a file would do (what is missing, which credentials to pick); saves nothing.
        workflows.MapPost("/import/check", (WorkflowFile file, WorkflowTransfer transfer, CancellationToken ct) => transfer.CheckAsync(file, ct));

        // The workflow files inside a zip (the request's body), read and handed back; saves nothing.
        workflows.MapPost("/import/unpack", (HttpRequest request, WorkflowTransfer transfer, CancellationToken ct) =>
            ImportAsync(async () => Results.Ok(await transfer.UnpackAsync(request.Body, ct))));

        // Saves a file as a new workflow: always inactive, never over an existing one, marked with where it came from.
        workflows.MapPost("/import", (ImportRequest request, WorkflowTransfer transfer, CancellationToken ct) =>
            ImportAsync(async () =>
            {
                var saved = await transfer.ImportAsync(request, ct);
                return Results.Created($"/api/workflows/{saved.Workflow.Id}", new SaveWorkflowResponse(saved.Workflow, saved.Issues));
            }));

        workflows.MapPost("/{id}/activate", (string id, NodecraftService nodecraft, CancellationToken ct) =>
            SaveAsync(() => nodecraft.SetActiveAsync(id, true, ct)));

        workflows.MapPost("/{id}/deactivate", (string id, NodecraftService nodecraft, CancellationToken ct) =>
            SaveAsync(() => nodecraft.SetActiveAsync(id, false, ct)));

        // What the scheduler has loaded: the next fire time of every active schedule trigger.
        api.MapGet("/schedules", (WorkflowScheduler scheduler) =>
            scheduler.Entries.Select(e => new { workflowId = e.Workflow.Id, nodeId = e.NodeId, cron = e.Cron, timezone = e.TimeZone.Id, next = e.Next }));

        return app;
    }

    private static void Attachment(HttpContext http, string fileName)
    {
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(fileName);
        http.Response.Headers.ContentDisposition = disposition.ToString();
    }

    private static async Task<IResult> ImportAsync(Func<Task<IResult>> import)
    {
        try
        {
            return await import();
        }
        catch (WorkflowImportException e)
        {
            return Results.BadRequest(new ImportRefusedResponse(e.Message, e.Missing));
        }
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
