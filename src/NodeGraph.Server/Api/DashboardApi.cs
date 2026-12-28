using NodeGraph.Runtime;

namespace NodeGraph.Server.Api;

public static class DashboardApi
{
    public static IEndpointRouteBuilder MapDashboardApi(this IEndpointRouteBuilder app)
    {
        // Every workflow with its triggers, recent runs, last-24-hour counts and next scheduled run.
        app.MapGet("/api/dashboard", (NodeGraphService nodegraph, CancellationToken ct) => nodegraph.DashboardAsync(ct));
        return app;
    }
}
