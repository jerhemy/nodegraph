using NodeGraph.Engine.Listening;

namespace NodeGraph.Server.Api;

public static class RunListenerApi
{
    public static IEndpointRouteBuilder MapRunListenerApi(this IEndpointRouteBuilder app)
    {
        // The run listeners plugins provide and the ones the settings name: on or off, and how their calls went.
        // Read only: a listener is switched on in the server's settings (NodeGraph:Listeners:<id>:Enabled).
        app.MapGet("/api/run-listeners", (RunListenerHost host) => new
        {
            listeners = host.Statuses(),
            pending = host.Pending,
            dropped = host.Dropped,
        });
        return app;
    }
}
