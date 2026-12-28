using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace NodeGraph.Runtime.Tests;

/// <summary>What a <see cref="StandInApi"/> answers a request with.</summary>
internal sealed record StandInReply(int Status, string Body = "", string ContentType = "application/json", string? Location = null);

/// <summary>
/// A local HTTP server that stands in for a service a plugin reads (Jira, Bitbucket): the test says what each request
/// is answered with, and the server remembers what it was asked and with which Authorization header.
/// </summary>
internal sealed class StandInApi : IAsyncDisposable
{
    private readonly WebApplication _app;

    private StandInApi(WebApplication app) => _app = app;

    /// <summary>http://127.0.0.1:port, without a trailing slash.</summary>
    public string Address { get; private set; } = "";

    /// <summary>Each request as "GET /path?query", with its Authorization header ("" when it had none).</summary>
    public List<(string Request, string Authorization)> Seen { get; } = [];

    public IEnumerable<string> Requests => Seen.Select(s => s.Request);

    public static async Task<StandInApi> StartAsync(Func<StandInApi, HttpRequest, StandInReply> answer)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        app.Urls.Add("http://127.0.0.1:0");
        var api = new StandInApi(app);
        app.Run(async context =>
        {
            lock (api.Seen)
            {
                api.Seen.Add(($"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}", context.Request.Headers.Authorization.ToString()));
            }

            var reply = answer(api, context.Request);
            context.Response.StatusCode = reply.Status;
            if (reply.Location is not null)
            {
                context.Response.Headers.Location = reply.Location;
            }

            context.Response.ContentType = reply.ContentType;
            await context.Response.WriteAsync(reply.Body);
        });
        await app.StartAsync();
        api.Address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        return api;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
