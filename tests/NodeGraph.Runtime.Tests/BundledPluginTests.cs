using System.Text.Json.Nodes;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace NodeGraph.Runtime.Tests;

/// <summary>The plugin repository's llm.cs and file-read.cs, installed and loaded by a running NodeGraph.</summary>
public sealed class BundledPluginTests(RepositoryPluginsFixture nodegraph) : IClassFixture<RepositoryPluginsFixture>
{
    [PluginsRepositoryFact]
    public async Task Read_file_trim_json_and_ask_an_openai_compatible_model()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "file-read");
        await PluginWait.LoadedAsync(nodegraph.Service, "llm");

        Assert.Equal("AI/LLM", nodegraph.Service.NodeTypes().Single(t => t.Type == "llm.chat").Category);

        // A fake OpenAI-compatible server that records what it was sent.
        JsonNode? sent = null;
        string? auth = null;
        await using var fake = await StartFakeLlmAsync(async context =>
        {
            auth = context.Request.Headers.Authorization;
            sent = await JsonNode.ParseAsync(context.Request.Body);
            await context.Response.WriteAsJsonAsync(new JsonObject
            {
                ["model"] = "fake-1",
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "```json\n{ \"busiest\": \"pi-a\" }\n```" },
                    ["finish_reason"] = "stop",
                }),
                ["usage"] = new JsonObject { ["total_tokens"] = 42 },
            });
        });

        var file = Path.Combine(nodegraph.DataPath, "leases.json");
        await File.WriteAllTextAsync(file, """{ "data": [ { "ip": "10.0.0.1", "hostname": "pi-a", "mac": "aa" } ], "noise": true }""");

        var credential = (await nodegraph.Service.CreateCredentialAsync(new SaveCredentialRequest("Fake LLM", "llm.openai", new()
        {
            ["baseUrl"] = fake.BaseUrl + "/v1/",
            ["apiKey"] = "test-key",
            ["defaultModel"] = "fake-1",
        }))).Id;

        var workflow = NodeGraphFixture.Workflow($$$"""
            {
              "name": "LLM",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "read", "type": "file.read", "name": "Read", "inputs": { "path": { "value": {{{JsonValue.Create(file).ToJsonString()}}} } } },
                { "id": "trim", "type": "json.fields", "name": "Trim", "parameters": { "fields": "data[*].hostname\ndata[*].ip" } },
                { "id": "llm", "type": "llm.chat", "name": "Ask",
                  "parameters": { "responseFormat": "json", "temperature": 0 },
                  "inputs": {
                    "systemPrompt": { "value": "Answer in JSON." },
                    "prompt": { "expression": "Which host is busiest? {{ JSON.stringify($json) }}" }
                  },
                  "credentials": { "endpoint": "{{{credential}}}" } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "read", "port": "trigger" } },
                { "id": "c2", "from": { "node": "read", "port": "data" }, "to": { "node": "trim", "port": "data" } },
                { "id": "c3", "from": { "node": "trim", "port": "result" }, "to": { "node": "llm", "port": "trigger" } }
              ]
            }
            """);

        var run = await nodegraph.RunAsync(workflow);

        var result = run.Nodes["llm"];
        Assert.True(result.Status == NodeRunStatus.Succeeded, result.Error?.Message);
        var output = result.Outputs!["result"][0].Json!;
        Assert.Equal("pi-a", output["json"]!["busiest"]!.GetValue<string>());
        Assert.Equal("fake-1", output["model"]!.GetValue<string>());
        Assert.Equal(42, output["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(3, output["messages"]!.AsArray().Count); // system, user, assistant

        Assert.Equal("Bearer test-key", auth);
        Assert.Equal("fake-1", sent!["model"]!.GetValue<string>());
        Assert.Equal("json_object", sent["response_format"]!["type"]!.GetValue<string>());
        Assert.Equal("system", sent["messages"]![0]!["role"]!.GetValue<string>());
        Assert.Equal("""Which host is busiest? {"data":[{"ip":"10.0.0.1","hostname":"pi-a"}]}""", sent["messages"]![1]!["content"]!.GetValue<string>());
    }

    [PluginsRepositoryFact]
    public async Task Slack_post_as_me_takes_a_user_token_and_refuses_a_bot_token()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "slack");

        var node = nodegraph.Service.NodeTypes().Single(t => t.Type == "slack.post-as-me");
        Assert.Equal("Chat/Slack", node.Category);
        var credentialType = nodegraph.Service.CredentialTypes().Single(t => t.Type == "slack.user");
        Assert.Equal("userToken", Assert.Single(credentialType.Fields).Name);

        // A bot token is caught before anything is sent to Slack.
        var credential = (await nodegraph.Service.CreateCredentialAsync(new SaveCredentialRequest("Me", "slack.user", new()
        {
            ["userToken"] = "xoxb-not-a-user-token",
        }))).Id;

        var workflow = NodeGraphFixture.Workflow($$$"""
            {
              "name": "Post as me",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "post", "type": "slack.post-as-me", "name": "Post",
                  "inputs": { "channel": { "value": "C0123ABCDE" }, "text": { "value": "hi" } },
                  "credentials": { "user": "{{{credential}}}" } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "post", "port": "trigger" } }
              ]
            }
            """);

        var run = await nodegraph.RunAsync(workflow);

        var result = run.Nodes["post"];
        Assert.Equal(NodeRunStatus.Failed, result.Status);
        Assert.Contains("bot token (xoxb-", result.Error!.Message);
    }

    private static async Task<FakeServer> StartFakeLlmAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/v1/chat/completions", handler);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new FakeServer(app, address.TrimEnd('/'));
    }

    private sealed record FakeServer(WebApplication App, string BaseUrl) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }
}

internal static class PluginWait
{
    /// <summary>Waits for a plugin to load, approving its packages when it asks.</summary>
    public static async Task LoadedAsync(NodeGraphService service, string name)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            var status = service.Plugins.Get(name);
            switch (status?.State)
            {
                case "loaded":
                    return;
                case "needsApproval":
                    service.Plugins.Approve(name);
                    break;
                case "building" or "queued" or null:
                    break;
                default:
                    Assert.Fail($"Plugin {name} didn't load: {status.State} {status.Message} {string.Join("; ", status.Diagnostics)}");
                    break;
            }

            await Task.Delay(250);
        }

        Assert.Fail($"Plugin {name} didn't load in time: {service.Plugins.Get(name)?.State}");
    }
}
