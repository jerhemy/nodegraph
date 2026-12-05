using Nodecraft.Runtime;
using Nodecraft.Runtime.Storage;

namespace Nodecraft.Server.Api;

public static class CredentialApi
{
    public static IEndpointRouteBuilder MapCredentialApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        // The forms: one per credential type that an installed node (or plugin) uses.
        api.MapGet("/credential-types", (NodecraftService nodecraft) => nodecraft.CredentialTypes());

        var credentials = api.MapGroup("/credentials");

        // Secret values are never included.
        credentials.MapGet("/", (NodecraftService nodecraft, CancellationToken ct) => nodecraft.ListCredentialsAsync(ct));

        credentials.MapGet("/{id}", async (string id, NodecraftService nodecraft, CancellationToken ct) =>
            await nodecraft.GetCredentialAsync(id, ct) is { } credential ? Results.Ok(credential) : Results.NotFound());

        credentials.MapPost("/", async (SaveCredentialRequest request, NodecraftService nodecraft, CancellationToken ct) =>
        {
            try
            {
                var created = await nodecraft.CreateCredentialAsync(request, ct);
                return Results.Created($"/api/credentials/{created.Id}", created);
            }
            catch (CredentialValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        credentials.MapPut("/{id}", async (string id, SaveCredentialRequest request, NodecraftService nodecraft, CancellationToken ct) =>
        {
            try
            {
                return await nodecraft.UpdateCredentialAsync(id, request, ct) is { } updated ? Results.Ok(updated) : Results.NotFound();
            }
            catch (CredentialValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        credentials.MapDelete("/{id}", async (string id, NodecraftService nodecraft, CancellationToken ct) =>
            await nodecraft.DeleteCredentialAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        return app;
    }
}
