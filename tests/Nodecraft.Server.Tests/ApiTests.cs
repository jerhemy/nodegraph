using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Nodecraft.Server.Tests;

public sealed class ApiTests : IClassFixture<ApiTests.Factory>
{
    private readonly HttpClient _client;

    public ApiTests(Factory factory) => _client = factory.CreateClient();

    public sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly string _data = Path.Combine(Path.GetTempPath(), "nodecraft-tests-" + Guid.NewGuid().ToString("N"));

        /// <summary>The server's data folder for this test class.</summary>
        public string DataPath => _data;

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseSetting("Nodecraft:DataPath", _data);
            builder.UseSetting("Nodecraft:WebRoot", "");
            // The server loads the repository's plugins/: leave its IDE files pointing at the app's SDK, not this test's.
            builder.UseSetting("Nodecraft:Plugins:EditorSupport", "false");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try
            {
                if (Directory.Exists(_data))
                {
                    Directory.Delete(_data, recursive: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Plugins loaded from the repository's plugins/ folder keep their build output locked until the
                // test process exits (Windows), so a leftover temp folder is expected there.
            }
        }
    }

    [Fact]
    public async Task Node_types_include_core_nodes_with_implicit_trigger_input()
    {
        var types = (await _client.GetFromJsonAsync<JsonArray>("/api/node-types"))!;

        var http = types.Single(t => t!["type"]!.GetValue<string>() == "http.request")!;
        Assert.Equal("Network", http["category"]!.GetValue<string>());
        Assert.Equal("item", http["runsPer"]!.GetValue<string>());

        var inputs = http["inputs"]!.AsArray();
        Assert.Equal("trigger", inputs[0]!["name"]!.GetValue<string>());
        Assert.True(inputs[0]!["implicit"]!.GetValue<bool>());
        Assert.Equal("url", inputs[1]!["name"]!.GetValue<string>());

        var manual = types.Single(t => t!["type"]!.GetValue<string>() == "core.manual-trigger")!;
        Assert.Equal("trigger", manual["kind"]!.GetValue<string>());
        Assert.Empty(manual["inputs"]!.AsArray());
    }

    [Fact]
    public async Task Workflow_crud_with_revision_conflicts()
    {
        var created = await Save(HttpMethod.Post, "/api/workflows", SampleWorkflow(revision: 0), HttpStatusCode.Created);
        var id = created["workflow"]!["id"]!.GetValue<string>();
        Assert.Equal(1, created["workflow"]!["revision"]!.GetValue<int>());
        Assert.Empty(created["issues"]!.AsArray());

        var updated = await Save(HttpMethod.Put, $"/api/workflows/{id}", SampleWorkflow(revision: 1, name: "Renamed"), HttpStatusCode.OK);
        Assert.Equal(2, updated["workflow"]!["revision"]!.GetValue<int>());

        // Saving again from the stale revision 1 must conflict.
        var stale = await _client.PutAsJsonAsync($"/api/workflows/{id}", SampleWorkflow(revision: 1));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(2, (await stale.Content.ReadFromJsonAsync<JsonObject>())!["currentRevision"]!.GetValue<int>());

        var list = (await _client.GetFromJsonAsync<JsonArray>("/api/workflows"))!;
        Assert.Contains(list, w => w!["id"]!.GetValue<string>() == id && w["name"]!.GetValue<string>() == "Renamed");

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/workflows/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/workflows/{id}")).StatusCode);
    }

    [Fact]
    public async Task Unknown_or_malicious_ids_are_not_found()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/workflows/wf_nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/workflows/..%2F..%2Fappsettings")).StatusCode);
    }

    [Fact]
    public async Task Validate_reports_missing_inputs_and_incompatible_links()
    {
        var workflow = JsonNode.Parse("""
            {
              "name": "Broken",
              "nodes": [
                { "id": "n1", "type": "core.manual-trigger", "name": "Start" },
                { "id": "n2", "type": "http.request", "name": "Fetch" },
                { "id": "n3", "type": "flow.if", "name": "Check" }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "n1", "port": "fired" }, "to": { "node": "n2", "port": "trigger" } },
                { "id": "c2", "from": { "node": "n2", "port": "response" }, "to": { "node": "n3", "port": "condition" } }
              ]
            }
            """);

        var response = await _client.PostAsJsonAsync("/api/workflows/validate", workflow);
        var issues = (await response.Content.ReadFromJsonAsync<JsonArray>())!;
        var codes = issues.Select(i => i!["code"]!.GetValue<string>()).ToList();

        Assert.Contains("required-input", codes);       // Fetch.url has no value
        Assert.Contains("incompatible-types", codes);   // an object can't feed a boolean
        Assert.DoesNotContain("no-trigger", codes);
    }

    private async Task<JsonObject> Save(HttpMethod method, string url, JsonNode body, HttpStatusCode expected)
    {
        var response = await _client.SendAsync(new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) });
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private static JsonNode SampleWorkflow(int revision, string name = "Hourly price check") => JsonNode.Parse($$"""
        {
          "name": "{{name}}",
          "revision": {{revision}},
          "nodes": [
            { "id": "n1", "type": "core.schedule", "name": "Every hour", "position": [80, 200],
              "parameters": { "cron": "0 * * * *" } },
            { "id": "n2", "type": "http.request", "name": "Get price", "position": [320, 200],
              "inputs": { "url": { "value": "https://example.test/price" } } }
          ],
          "connections": [
            { "id": "c1", "from": { "node": "n1", "port": "fired" }, "to": { "node": "n2", "port": "trigger" } }
          ]
        }
        """)!;
}
