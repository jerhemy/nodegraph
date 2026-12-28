using NodeGraph.Runtime;
using NodeGraph.Runtime.Storage;

namespace NodeGraph.Server.Api;

public static class CredentialApi
{
    public static IEndpointRouteBuilder MapCredentialApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        // The forms: one per credential type that an installed node (or plugin) uses.
        api.MapGet("/credential-types", (NodeGraphService nodegraph) => nodegraph.CredentialTypes());

        var credentials = api.MapGroup("/credentials");

        // Secret values are never included.
        credentials.MapGet("/", (NodeGraphService nodegraph, CancellationToken ct) => nodegraph.ListCredentialsAsync(ct));

        credentials.MapGet("/{id}", async (string id, NodeGraphService nodegraph, CancellationToken ct) =>
            await nodegraph.GetCredentialAsync(id, ct) is { } credential ? Results.Ok(credential) : Results.NotFound());

        credentials.MapPost("/", async (SaveCredentialRequest request, NodeGraphService nodegraph, CancellationToken ct) =>
        {
            try
            {
                var created = await nodegraph.CreateCredentialAsync(request, ct);
                return Results.Created($"/api/credentials/{created.Id}", created);
            }
            catch (CredentialValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        credentials.MapPut("/{id}", async (string id, SaveCredentialRequest request, NodeGraphService nodegraph, CancellationToken ct) =>
        {
            try
            {
                return await nodegraph.UpdateCredentialAsync(id, request, ct) is { } updated ? Results.Ok(updated) : Results.NotFound();
            }
            catch (CredentialValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        credentials.MapDelete("/{id}", async (string id, NodeGraphService nodegraph, CancellationToken ct) =>
            await nodegraph.DeleteCredentialAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        return app;
    }
}
