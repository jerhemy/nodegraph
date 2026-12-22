using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nodecraft.Engine.Runs;
using Nodecraft.Runtime.Storage;

namespace Nodecraft.Runtime.Tests;

/// <summary>The plugin repository's cortex.cs, against a stand-in Cortex that answers its mail routes.</summary>
public sealed class CortexPluginTests(RepositoryPluginsFixture nodecraft) : IClassFixture<RepositoryPluginsFixture>
{
    private const string Token = "ctx_test-device-token";

    private const string Mail = """
        { "id": "42", "messageId": "<bill-42@water.test>", "protocol": "imap", "folder": "INBOX", "subject": "Your bill",
          "from": { "address": "bills@water.test", "name": "Water Co" }, "to": [ { "address": "me@example.test", "name": null } ],
          "date": "2026-12-22T08:00:00+00:00", "text": "42.10 due Friday.", "seen": false, "attachments": [] }
        """;

    [PluginsRepositoryFact]
    public async Task Cortex_plugin_registers_its_nodes_and_credential()
    {
        await PluginWait.LoadedAsync(nodecraft.Service, "cortex");

        var types = nodecraft.Service.NodeTypes().Where(t => t.Type.StartsWith("cortex.", StringComparison.Ordinal)).ToDictionary(t => t.Type);
        Assert.Equal(["cortex.ask", "cortex.classify", "cortex.keep", "cortex.update"], types.Keys.Order());
        Assert.All(types.Values, t => Assert.Equal("Cortex", t.Category));
        var device = nodecraft.Service.CredentialTypes().Single(t => t.Type == "cortex.device");
        Assert.Equal(["address", "token"], device.Fields.Select(f => f.Name));
    }

    [PluginsRepositoryFact]
    public async Task Classify_then_keep_sends_the_mail_with_the_device_token()
    {
        await PluginWait.LoadedAsync(nodecraft.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync();
        var credential = await CredentialAsync(cortex.Address, Token);

        var run = await nodecraft.RunAsync(NodecraftFixture.Workflow($$$"""
            {
              "name": "Triage",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "c", "type": "cortex.classify", "name": "Classify",
                  "inputs": { "message": { "value": {{{Mail}}} } }, "credentials": { "device": "{{{credential}}}" } },
                { "id": "k", "type": "cortex.keep", "name": "Keep",
                  "inputs": { "account": { "value": "me@example.test" },
                              "action": { "value": "suggested" }, "movedTo": { "value": "Cortex/Junk" } },
                  "credentials": { "device": "{{{credential}}}" } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "c", "port": "trigger" } },
                { "id": "c2", "from": { "node": "c", "port": "classified" }, "to": { "node": "k", "port": "message" } }
              ]
            }
            """));

        Assert.True(run.Status == RunStatus.Succeeded, run.Error?.Message + string.Join("; ", run.Nodes.Values.Select(n => n.Error?.Message)));
        Assert.All(cortex.Seen, r => Assert.Equal($"Bearer {Token}", r.Authorization));
        Assert.Equal(["POST /api/v1/mail/classify", "POST /api/v1/mail"], cortex.Seen.Select(r => r.Route));

        var classify = JsonNode.Parse(cortex.Seen[0].Body)!;
        Assert.Equal(("Water Co <bills@water.test>", "me@example.test", "Your bill"),
            (classify["from"]!.GetValue<string>(), classify["to"]!.GetValue<string>(), classify["subject"]!.GetValue<string>()));
        var keep = JsonNode.Parse(cortex.Seen[1].Body)!;
        Assert.Equal((42L, "INBOX", "action", "suggested", "Cortex/Junk", "me@example.test"),
            (keep["uid"]!.GetValue<long>(), keep["folder"]!.GetValue<string>(), keep["category"]!.GetValue<string>(),
             keep["action"]!.GetValue<string>(), keep["movedTo"]!.GetValue<string>(), keep["account"]!.GetValue<string>()));
        Assert.Equal("Friday", keep["deadline"]!.GetValue<string>());
    }

    [PluginsRepositoryFact]
    public async Task Ask_waits_for_the_owner_and_goes_on_to_yes()
    {
        await PluginWait.LoadedAsync(nodecraft.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync(answer: "yes");
        var credential = await CredentialAsync(cortex.Address, Token);

        var run = await nodecraft.RunAsync(AskWorkflow(credential));

        Assert.True(run.Status == RunStatus.Succeeded, run.Error?.Message);
        var ask = run.Nodes["a"];
        Assert.Equal(1, ask.OutputCounts!.GetValueOrDefault("yes"));
        Assert.Equal(0, ask.OutputCounts!.GetValueOrDefault("no"));
        Assert.Equal(["POST /api/v1/mail/asks", "GET /api/v1/mail/asks/q-1"], cortex.Seen.Select(r => r.Route));
        Assert.Equal("Move 3 newsletters?", JsonNode.Parse(cortex.Seen[0].Body)!["question"]!.GetValue<string>());
    }

    [PluginsRepositoryFact]
    public async Task An_expired_question_is_a_no()
    {
        await PluginWait.LoadedAsync(nodecraft.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync(answer: "expired");
        var credential = await CredentialAsync(cortex.Address, Token);

        var run = await nodecraft.RunAsync(AskWorkflow(credential));

        Assert.Equal(1, run.Nodes["a"].OutputCounts!.GetValueOrDefault("no"));
    }

    [PluginsRepositoryFact]
    public async Task A_refused_token_says_to_pair_again()
    {
        await PluginWait.LoadedAsync(nodecraft.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync();
        var credential = await CredentialAsync(cortex.Address, "ctx_revoked");

        var run = await nodecraft.RunAsync(NodecraftFixture.Workflow($$$"""
            {
              "name": "Update",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "u", "type": "cortex.update", "name": "Update", "credentials": { "device": "{{{credential}}}" } }
              ],
              "connections": [ { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "u", "port": "trigger" } } ]
            }
            """));

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("pair Nodecraft again", run.Nodes["u"].Error!.Message, StringComparison.Ordinal);
    }

    private static Workflows.WorkflowDefinition AskWorkflow(string credential) => NodecraftFixture.Workflow($$$"""
        {
          "name": "Ask",
          "nodes": [
            { "id": "t", "type": "core.manual-trigger", "name": "Start" },
            { "id": "a", "type": "cortex.ask", "name": "Ask",
              "parameters": { "checkEverySeconds": 5, "workflowName": "Mail triage" },
              "inputs": { "question": { "value": "Move 3 newsletters?" }, "value": { "value": { "uids": [1, 2, 3] } } },
              "credentials": { "device": "{{{credential}}}" } }
          ],
          "connections": [ { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "a", "port": "trigger" } } ]
        }
        """);

    private async Task<string> CredentialAsync(string address, string token) =>
        (await nodecraft.Service.CreateCredentialAsync(new SaveCredentialRequest($"Cortex {Guid.NewGuid():N}", "cortex.device",
            new Dictionary<string, string?> { ["address"] = address, ["token"] = token }))).Id;

    /// <summary>A Cortex that answers the mail routes to the test token only, and remembers what it was sent.</summary>
    private sealed class StandInCortex : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private StandInCortex(WebApplication app) => _app = app;

        public string Address { get; private set; } = "";

        public List<(string Route, string? Authorization, string Body)> Seen { get; } = [];

        public static async Task<StandInCortex> StartAsync(string answer = "yes")
        {
            var builder = WebApplication.CreateSlimBuilder();
            var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            var cortex = new StandInCortex(app);
            app.Run(async context =>
            {
                using var reader = new StreamReader(context.Request.Body);
                var body = await reader.ReadToEndAsync();
                var authorization = context.Request.Headers.Authorization.ToString();
                lock (cortex.Seen)
                {
                    cortex.Seen.Add(($"{context.Request.Method} {context.Request.Path}", authorization, body));
                }

                if (authorization != $"Bearer {Token}")
                {
                    context.Response.StatusCode = 401;
                    return;
                }

                var (status, json) = (context.Request.Method, context.Request.Path.Value) switch
                {
                    ("POST", "/api/v1/mail/classify") => (200, """{"category":"action","summary":"Water bill of 42.10 due Friday.","why":"a bill","deadline":"Friday","confidence":0.9}"""),
                    ("POST", "/api/v1/mail") => (200, """{"id":"0193f0a0-0000-7000-8000-000000000001","created":true}"""),
                    ("POST", "/api/v1/mail/asks") => (200, """{"id":"q-1","question":"Move 3 newsletters?","status":"waiting","answer":null}"""),
                    ("GET", "/api/v1/mail/asks/q-1") => (200, $$"""{"id":"q-1","status":"{{answer}}","answer":"{{(answer == "yes" ? "yes" : "no")}}"}"""),
                    ("POST", "/api/v1/mail/update") => (200, """{"said":true,"messageId":"m-1","covered":3}"""),
                    _ => (404, """{"detail":"No such route."}"""),
                };
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(json);
            });
            await app.StartAsync();
            cortex.Address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return cortex;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}
