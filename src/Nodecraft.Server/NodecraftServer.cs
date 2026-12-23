using Nodecraft.Runtime;
using Nodecraft.Server.Api;
using Microsoft.Extensions.FileProviders;

namespace Nodecraft.Server;

/// <summary>
/// Nodecraft as a web server: the shared runtime (<see cref="NodecraftHost"/>, which also maps webhooks), plus the REST API
/// and the browser editor built from web/.
/// </summary>
public static class NodecraftServer
{
    /// <param name="args">Command-line arguments (configuration overrides such as --urls).</param>
    /// <param name="contentRoot">Where relative paths resolve from; the current directory when null.</param>
    /// <param name="defaults">Configuration defaults that appsettings.json, environment variables and arguments override.</param>
    public static WebApplication Create(string[] args, string? contentRoot = null, IDictionary<string, string?>? defaults = null)
    {
        var app = NodecraftHost.Create(args, contentRoot, defaults);

        app.MapWorkflowApi();
        app.MapRunApi();
        app.MapDashboardApi();
        app.MapPluginApi();
        app.MapRunListenerApi();
        app.MapCredentialApi();

        // Serve the built editor when present: wwwroot/ in a release, web/dist when running from source (appsettings.Development.json).
        // During development the Vite dev server can proxy /api here instead. An empty WebRoot serves no editor.
        var webRoot = app.Configuration["Nodecraft:WebRoot"] ?? "wwwroot";
        if (!string.IsNullOrEmpty(webRoot))
        {
            webRoot = Path.GetFullPath(webRoot, app.Environment.ContentRootPath);
            if (Directory.Exists(webRoot))
            {
                var files = new PhysicalFileProvider(webRoot);
                app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
                app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
                app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
            }
        }

        return app;
    }
}
