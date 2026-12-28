using NodeGraph.Runtime.Plugins;

namespace NodeGraph.Server.Api;

public static class PluginApi
{
    public static IEndpointRouteBuilder MapPluginApi(this IEndpointRouteBuilder app)
    {
        var plugins = app.MapGroup("/api/plugins");

        plugins.MapGet("/", (PluginManager manager) => manager.Statuses);

        plugins.MapGet("/{name}", (string name, PluginManager manager) =>
            manager.Get(name) is { } status ? Results.Ok(status) : Results.NotFound());

        // Approves the plugin's NuGet packages, then builds it in the background.
        plugins.MapPost("/{name}/approve", (string name, PluginManager manager) =>
            manager.Approve(name) is { } status ? Results.Accepted($"/api/plugins/{name}", status) : Results.NotFound());

        // Rebuilds from scratch, re-resolving packages (refreshes the lock file).
        plugins.MapPost("/{name}/rebuild", (string name, PluginManager manager) =>
            manager.Rebuild(name) is { } status ? Results.Accepted($"/api/plugins/{name}", status) : Results.NotFound());

        // Replaced or removed plugin versions that are unloaded but not yet freed (in use by a run, or being collected).
        plugins.MapGet("/retiring", (PluginManager manager) => manager.Retiring);

        // The approved-packages list (edit data/plugin-approvals.json to allow version patterns).
        app.MapGet("/api/plugin-approvals", (PluginManager manager) => manager.Approvals.All);

        MapEditor(app, plugins);
        MapCatalog(app);
        return app;
    }

    /// <summary>Plugin repositories: browse (search happens in the page) and install.</summary>
    private static void MapCatalog(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plugin-catalog", async (bool? refresh, string? q, PluginCatalog catalog, CancellationToken ct) =>
        {
            var result = await catalog.ListAsync(refresh ?? false, ct);
            return string.IsNullOrWhiteSpace(q) ? result : result with { Plugins = result.Plugins.Where(p => PluginCatalog.Matches(p, q)).ToList() };
        });

        // Writes the plugin into the plugins folder; it builds, or waits for approval, like any other.
        app.MapPost("/api/plugin-catalog/install", async (InstallPluginRequest body, PluginManager manager, PluginCatalog catalog, CancellationToken ct) =>
        {
            try
            {
                var status = await catalog.InstallAsync(body.Repository ?? "", body.Name ?? "", body.Replace, ct)
                    ?? new PluginStatus { Name = body.Name!, Kind = "file", Path = manager.SourcePath(body.Name!), State = "building" };
                return Results.Ok(status);
            }
            catch (PluginCatalogException e)
            {
                return Results.Conflict(new { error = e.Message });
            }
        });
    }

    /// <summary>The web editor's endpoints: a single-file plugin's source, and errors, completion and hover as you type.</summary>
    private static void MapEditor(IEndpointRouteBuilder app, RouteGroupBuilder plugins)
    {
        // A new plugin's starting point: an unused name (or the one asked for) and the template for it.
        app.MapGet("/api/plugin-template", (string? name, PluginManager manager) =>
        {
            var chosen = string.IsNullOrWhiteSpace(name) ? manager.UnusedName("my-plugin") : name.Trim();
            return PluginSource.IsValidName(chosen)
                ? Results.Ok(new PluginSourceResponse(chosen, manager.Template(chosen), manager.SourcePath(chosen), false))
                : InvalidName(chosen);
        });

        plugins.MapGet("/{name}/source", (string name, PluginManager manager) =>
            manager.ReadSource(name) is { } text
                ? Results.Ok(new PluginSourceResponse(name, text, manager.SourcePath(name), true))
                : Results.NotFound());

        // Saves and rebuilds straight away. With create, refuses to overwrite a plugin that already exists.
        plugins.MapPut("/{name}/source", (string name, SavePluginSourceRequest body, PluginManager manager) =>
        {
            if (!PluginSource.IsValidName(name))
            {
                return InvalidName(name);
            }

            if (body.Create && (File.Exists(manager.SourcePath(name)) || manager.Get(name) is not null))
            {
                return Results.Conflict(new { error = $"There's already a plugin called {name}. Pick another name." });
            }

            // A new plugin isn't known until its build starts (straight after this): report it as building.
            var status = manager.SaveSource(name, body.Text ?? "")
                ?? new PluginStatus { Name = name, Kind = "file", Path = manager.SourcePath(name), State = "building" };
            return Results.Ok(status);
        });

        plugins.MapDelete("/{name}/source", (string name, PluginManager manager) =>
        {
            if (manager.ReadSource(name) is null)
            {
                return Results.NotFound();
            }

            manager.DeleteSource(name);
            return Results.NoContent();
        });

        plugins.MapPost("/{name}/diagnostics", async (string name, PluginCodeRequest body, PluginManager manager, CancellationToken ct) =>
            Results.Ok(await manager.Language.DiagnosticsAsync(LanguageName(name), body.Text ?? "", ct)));

        plugins.MapPost("/{name}/completions", async (string name, PluginCodeRequest body, PluginManager manager, CancellationToken ct) =>
            await manager.Language.CompletionsAsync(LanguageName(name), body.Text ?? "", body.Position, ct) is { } completions
                ? Results.Ok(completions)
                : Results.NoContent());

        plugins.MapPost("/{name}/hover", async (string name, PluginCodeRequest body, PluginManager manager, CancellationToken ct) =>
            await manager.Language.HoverAsync(LanguageName(name), body.Text ?? "", body.Position, ct) is { } hover
                ? Results.Ok(hover)
                : Results.NoContent());
    }

    // A plugin being created may not have a valid name yet; it's checked like any other unsaved plugin.
    private static string LanguageName(string name) => PluginSource.IsValidName(name) ? name : "new-plugin";

    private static IResult InvalidName(string name) =>
        Results.BadRequest(new { error = $"'{name}' isn't a valid plugin name: use letters, digits, '-', '_' and '.', starting with a letter or digit." });
}

/// <summary>A single-file plugin's source; <see cref="Exists"/> is false for a new plugin's template.</summary>
public sealed record PluginSourceResponse(string Name, string Text, string Path, bool Exists);

public sealed record SavePluginSourceRequest(string? Text, bool Create = false);

/// <summary>A plugin to install from a repository; <see cref="Replace"/> updates an installed one.</summary>
public sealed record InstallPluginRequest(string? Repository, string? Name, bool Replace = false);

/// <summary>The editor's current text, and the caret position (UTF-16 offset) for completion and hover.</summary>
public sealed record PluginCodeRequest(string? Text, int Position = 0);
