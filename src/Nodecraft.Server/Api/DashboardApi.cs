using Nodecraft.Runtime;

namespace Nodecraft.Server.Api;

public static class DashboardApi
{
    public static IEndpointRouteBuilder MapDashboardApi(this IEndpointRouteBuilder app)
    {
        // Every workflow with its triggers, recent runs, last-24-hour counts and next scheduled run.
        app.MapGet("/api/dashboard", (NodecraftService nodecraft, CancellationToken ct) => nodecraft.DashboardAsync(ct));
        return app;
    }
}
