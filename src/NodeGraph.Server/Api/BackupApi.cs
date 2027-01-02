using NodeGraph.Runtime;
using Microsoft.AspNetCore.Http.Features;

namespace NodeGraph.Server.Api;

/// <param name="Inactive">Restore every workflow switched off.</param>
/// <param name="Restart">False only confirms: the restore then happens whenever NodeGraph next starts.</param>
public sealed record ApplyRestoreRequest(bool Inactive = false, bool Restart = true);

public sealed record ApplyRestoreResponse(StagedRestore Restore, bool Restarting);

public static class BackupApi
{
    public static IEndpointRouteBuilder MapBackupApi(this IEndpointRouteBuilder app)
    {
        var backup = app.MapGroup("/api/backup");

        // The whole install as a zip: workflows, credentials WITH the keys that decrypt them, run history (?runs=false
        // leaves it out), plugin approvals and plugin sources; ?files=true adds the files folder. It holds secrets.
        backup.MapGet("/", async (bool? runs, bool? files, InstallBackup install, HttpContext http, CancellationToken ct) =>
        {
            // Built on disk first: a backup can be large, and a zip can't be written straight to the response.
            var file = new FileStream(Path.Combine(Path.GetTempPath(), $"nodegraph-backup-{Guid.NewGuid():N}.zip"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            try
            {
                await Task.Run(() => install.Write(file, new BackupOptions(runs ?? true, files ?? false)), ct);
            }
            catch
            {
                await file.DisposeAsync();
                throw;
            }

            file.Position = 0;
            http.Response.Headers.CacheControl = "no-store";
            return Results.File(file, "application/zip", install.FileName());
        });

        // Uploads a backup (the request's body, as application/zip), checks it and unpacks it beside the live data.
        // Nothing is replaced yet: the answer says what it holds and what is here.
        backup.MapPost("/restore", (HttpRequest request, InstallBackup install, CancellationToken ct) =>
            AnswerAsync(async () =>
            {
                // A page on another site can't send this content type without asking first, so it can't plant a restore.
                if (request.ContentType?.StartsWith("application/zip", StringComparison.OrdinalIgnoreCase) != true)
                {
                    return Results.Json(new { error = "Send the backup as the request's body, with Content-Type: application/zip." },
                        statusCode: StatusCodes.Status415UnsupportedMediaType);
                }

                if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                {
                    limit.MaxRequestBodySize = InstallBackup.MaxArchiveBytes;
                }

                return Results.Ok(await install.StageAsync(request.Body, ct));
            }));

        // The uploaded backup that is waiting, if there is one.
        backup.MapGet("/restore", (InstallBackup install) => install.Staged() is { } staged ? Results.Ok(staged) : Results.NoContent());

        backup.MapDelete("/restore", (InstallBackup install) => install.Cancel() ? Results.NoContent() : Results.NotFound());

        // Confirms the uploaded backup and restarts NodeGraph, which replaces its data with it as it starts. In Docker
        // the container comes back by itself (restart: unless-stopped); anywhere else, start NodeGraph again.
        backup.MapPost("/restore/apply", (ApplyRestoreRequest? request, InstallBackup install, IHostApplicationLifetime lifetime) =>
            AnswerAsync(() =>
            {
                var restore = install.Confirm(request?.Inactive ?? false);
                var restart = request?.Restart ?? true;
                if (restart)
                {
                    // After the answer has gone out.
                    _ = Task.Delay(TimeSpan.FromMilliseconds(500)).ContinueWith(_ => lifetime.StopApplication(), TaskScheduler.Default);
                }

                return Task.FromResult(Results.Ok(new ApplyRestoreResponse(restore, restart)));
            }));

        return app;
    }

    private static async Task<IResult> AnswerAsync(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (BackupException e)
        {
            return Results.BadRequest(new { error = e.Message });
        }
    }
}
