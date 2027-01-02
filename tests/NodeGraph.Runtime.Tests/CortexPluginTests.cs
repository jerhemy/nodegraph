using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime.Storage;

namespace NodeGraph.Runtime.Tests;

/// <summary>The plugin repository's cortex.cs, against a stand-in Cortex that answers the routes its nodes call.</summary>
public sealed class CortexPluginTests(RepositoryPluginsFixture nodegraph) : IClassFixture<RepositoryPluginsFixture>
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
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");

        var types = nodegraph.Service.NodeTypes().Where(t => t.Type.StartsWith("cortex.", StringComparison.Ordinal)).ToDictionary(t => t.Type);
        Assert.Equal(["cortex.ask", "cortex.classify", "cortex.keep", "cortex.read", "cortex.say", "cortex.update"], types.Keys.Order());
        Assert.All(types.Values, t => Assert.Equal("Cortex", t.Category));
        var device = nodegraph.Service.CredentialTypes().Single(t => t.Type == "cortex.device");
        Assert.Equal(["address", "token"], device.Fields.Select(f => f.Name));
    }

    [PluginsRepositoryFact]
    public async Task Classify_then_keep_sends_the_mail_with_the_device_token()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync();
        var credential = await CredentialAsync(cortex.Address, Token);

        var run = await nodegraph.RunAsync(NodeGraphFixture.Workflow($$$"""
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
    public async Task Classify_passes_over_an_item_that_is_no_mail_and_skips_what_follows()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync();
        var credential = await CredentialAsync(cortex.Address, Token);

        var run = await nodegraph.RunAsync(NodeGraphFixture.Workflow($$$"""
            {
              "name": "Triage",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "c", "type": "cortex.classify", "name": "Classify",
                  "inputs": { "message": { "value": { "subject": " ", "text": "" } } }, "credentials": { "device": "{{{credential}}}" } },
                { "id": "k", "type": "cortex.keep", "name": "Keep",
                  "inputs": { "account": { "value": "me@example.test" } }, "credentials": { "device": "{{{credential}}}" } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "c", "port": "trigger" } },
                { "id": "c2", "from": { "node": "c", "port": "classified" }, "to": { "node": "k", "port": "message" } }
              ]
            }
            """));

        Assert.True(run.Status == RunStatus.Succeeded, run.Error?.Message + string.Join("; ", run.Nodes.Values.Select(n => n.Error?.Message)));
        Assert.Equal(NodeRunStatus.Succeeded, run.Nodes["c"].Status);
        Assert.Equal(0, run.Nodes["c"].OutputCounts!.GetValueOrDefault("classified"));
        Assert.Equal(NodeRunStatus.Skipped, run.Nodes["k"].Status);
        Assert.Empty(cortex.Seen); // Cortex isn't asked about nothing
    }

    [PluginsRepositoryFact]
    public async Task Ask_waits_for_the_owner_and_goes_on_to_yes()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync(answer: "yes");
        var credential = await CredentialAsync(cortex.Address, Token);

        var run = await nodegraph.RunAsync(AskWorkflow(credential));

        Assert.True(run.Status == RunStatus.Succeeded, run.Error?.Message);
        var ask = run.Nodes["a"];
        Assert.Equal(1, ask.OutputCounts!.GetValueOrDefault("yes"));
        Assert.Equal(0, ask.OutputCounts!.GetValueOrDefault("no"));
        Assert.Equal(["POST /api/v1/workflows/asks", "GET /api/v1/workflows/asks/q-1"], cortex.Seen.Select(r => r.Route));
        var sent = JsonNode.Parse(cortex.Seen[0].Body)!;
        Assert.Equal(("Move 3 newsletters?", "Mail triage"), (sent["question"]!.GetValue<string>(), sent["workflow"]!.GetValue<string>()));
        Assert.Null(sent["personaId"]); // none named: Cortex's own choice
    }

    [PluginsRepositoryFact]
    public async Task Ask_the_model_sends_the_instruction_and_the_item_and_gives_text_or_json()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync();
        var credential = await CredentialAsync(cortex.Address, Token);

        var run = await nodegraph.RunAsync(NodeGraphFixture.Workflow($$$"""
            {
              "name": "Prices",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "a", "type": "cortex.read", "name": "In words",
                  "parameters": { "instruction": "Which prices changed?" },
                  "inputs": { "item": { "value": [ { "sku": "A1", "price": 4.77 } ] } }, "credentials": { "device": "{{{credential}}}" } },
                { "id": "b", "type": "cortex.read", "name": "As JSON",
                  "parameters": { "instruction": "Is it urgent?", "shape": { "type": "object", "properties": { "urgent": { "type": "boolean" } } }, "maxTokens": 100 },
                  "credentials": { "device": "{{{credential}}}" } },
                { "id": "o", "type": "core.output", "name": "Out" }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "a", "port": "trigger" } },
                { "id": "c2", "from": { "node": "a", "port": "answer" }, "to": { "node": "b", "port": "item" } },
                { "id": "c3", "from": { "node": "b", "port": "answer" }, "to": { "node": "o", "port": "value" } }
              ]
            }
            """));

        Assert.True(run.Status == RunStatus.Succeeded, run.Error?.Message + string.Join("; ", run.Nodes.Values.Select(n => n.Error?.Message)));
        Assert.Equal(["POST /api/v1/workflows/read", "POST /api/v1/workflows/read"], cortex.Seen.Select(r => r.Route));
        var first = JsonNode.Parse(cortex.Seen[0].Body)!;
        Assert.Equal(("Which prices changed?", """[{"sku":"A1","price":4.77}]""", 600), (first["instruction"]!.GetValue<string>(), first["item"]!.GetValue<string>(), first["maxTokens"]!.GetValue<int>()));
        Assert.Null(first["shape"]);
        var second = JsonNode.Parse(cortex.Seen[1].Body)!;
        // The first answer is text, and goes on as text (not as JSON in quotes).
        Assert.Equal(("A1 went up 6%.", 100), (second["item"]!.GetValue<string>(), second["maxTokens"]!.GetValue<int>()));
        Assert.Equal("object", JsonNode.Parse(second["shape"]!.GetValue<string>())!["type"]!.GetValue<string>());
        Assert.True((run.Result as JsonArray is { } items ? items[0] : run.Result)!["urgent"]!.GetValue<bool>()); // the answer is an object to route on
    }

    [PluginsRepositoryFact]
    public async Task Say_in_chat_hands_a_persona_the_text_and_a_bad_persona_id_is_refused_here()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync();
        var credential = await CredentialAsync(cortex.Address, Token);
        const string persona = "0193f0a0-0000-7000-8000-0000000000b1";

        var said = await nodegraph.RunAsync(SayWorkflow(credential, persona));
        var refused = await nodegraph.RunAsync(SayWorkflow(credential, "Aria"));

        Assert.True(said.Status == RunStatus.Succeeded, said.Error?.Message + string.Join("; ", said.Nodes.Values.Select(n => n.Error?.Message)));
        var sent = JsonNode.Parse(Assert.Single(cortex.Seen).Body)!;
        Assert.Equal("POST /api/v1/workflows/tell", cortex.Seen[0].Route);
        Assert.Equal(("The backup finished: 120 files copied.", persona, "Backup"),
            (sent["text"]!.GetValue<string>(), sent["personaId"]!.GetValue<string>(), sent["workflow"]!.GetValue<string>()));
        Assert.Equal(RunStatus.Failed, refused.Status);
        Assert.Contains("Persona must be a persona's id", refused.Nodes["s"].Error!.Message, StringComparison.Ordinal);
    }

    private static Workflows.WorkflowDefinition SayWorkflow(string credential, string persona) => NodeGraphFixture.Workflow($$$"""
        {
          "name": "Say",
          "nodes": [
            { "id": "t", "type": "core.manual-trigger", "name": "Start" },
            { "id": "s", "type": "cortex.say", "name": "Say",
              "parameters": { "persona": "{{{persona}}}", "workflowName": "Backup" },
              "inputs": { "text": { "value": "The backup finished: 120 files copied." } }, "credentials": { "device": "{{{credential}}}" } }
          ],
          "connections": [ { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "s", "port": "trigger" } } ]
        }
        """);

    [PluginsRepositoryFact]
    public async Task An_expired_question_is_a_no()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync(answer: "expired");
        var credential = await CredentialAsync(cortex.Address, Token);

        var run = await nodegraph.RunAsync(AskWorkflow(credential));

        Assert.Equal(1, run.Nodes["a"].OutputCounts!.GetValueOrDefault("no"));
    }

    [PluginsRepositoryFact]
    public async Task With_no_token_a_node_calls_a_Cortex_whose_sign_in_is_off_and_one_that_asks_says_so()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");
        await using var open = await StandInCortex.StartAsync();
        open.SignIn = false;
        await using var asking = await StandInCortex.StartAsync();

        var told = await nodegraph.RunAsync(SayWorkflow(await CredentialAsync(open.Address, null), ""));
        var refused = await nodegraph.RunAsync(SayWorkflow(await CredentialAsync(asking.Address, null), ""));

        Assert.True(told.Status == RunStatus.Succeeded, told.Error?.Message + string.Join("; ", told.Nodes.Values.Select(n => n.Error?.Message)));
        Assert.Equal("", Assert.Single(open.Seen).Authorization); // no token, no header
        Assert.Equal(RunStatus.Failed, refused.Status);
        Assert.Contains("its sign-in is on", refused.Nodes["s"].Error!.Message, StringComparison.Ordinal);
    }

    [PluginsRepositoryFact]
    public async Task A_refused_token_says_to_pair_again()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "cortex");
        await using var cortex = await StandInCortex.StartAsync();
        var credential = await CredentialAsync(cortex.Address, "ctx_revoked");

        var run = await nodegraph.RunAsync(NodeGraphFixture.Workflow($$$"""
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
        Assert.Contains("pair NodeGraph again", run.Nodes["u"].Error!.Message, StringComparison.Ordinal);
    }

    private static Workflows.WorkflowDefinition AskWorkflow(string credential) => NodeGraphFixture.Workflow($$$"""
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

    private async Task<string> CredentialAsync(string address, string? token) =>
        (await nodegraph.Service.CreateCredentialAsync(new SaveCredentialRequest($"Cortex {Guid.NewGuid():N}", "cortex.device",
            new Dictionary<string, string?> { ["address"] = address, ["token"] = token }))).Id;

    /// <summary>A Cortex that answers the nodes' routes to the test token only, and remembers what it was sent.</summary>
    private sealed class StandInCortex : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private StandInCortex(WebApplication app) => _app = app;

        public string Address { get; private set; } = "";

        public List<(string Route, string? Authorization, string Body)> Seen { get; } = [];

        /// <summary>False: a Cortex whose sign-in is off, which answers a caller with no token.</summary>
        public bool SignIn { get; set; } = true;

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

                if (cortex.SignIn && authorization != $"Bearer {Token}")
                {
                    context.Response.StatusCode = 401;
                    return;
                }

                var (status, json) = (context.Request.Method, context.Request.Path.Value) switch
                {
                    ("POST", "/api/v1/mail/classify") => (200, """{"category":"action","summary":"Water bill of 42.10 due Friday.","why":"a bill","deadline":"Friday","confidence":0.9}"""),
                    ("POST", "/api/v1/mail") => (200, """{"id":"0193f0a0-0000-7000-8000-000000000001","created":true}"""),
                    ("POST", "/api/v1/workflows/asks") => (200, """{"id":"q-1","question":"Move 3 newsletters?","status":"waiting","answer":null}"""),
                    ("GET", "/api/v1/workflows/asks/q-1") => (200, $$"""{"id":"q-1","status":"{{answer}}","answer":"{{(answer == "yes" ? "yes" : "no")}}"}"""),
                    ("POST", "/api/v1/workflows/read") => (200, JsonNode.Parse(body)!["shape"] is null
                        ? """{"text":"A1 went up 6%.","cut":false}"""
                        : """{"text":"{\"urgent\":true}","cut":false}"""),
                    ("POST", "/api/v1/workflows/tell") => (200, """{"messageId":"m-9","personaId":"0193f0a0-0000-7000-8000-0000000000b1"}"""),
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
