using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace NodeGraph.Server.Tests;

/// <summary>Export and import over the REST API, as the editor and other programs use them.</summary>
public sealed class WorkflowFileApiTests(ApiTests.Factory factory) : IClassFixture<ApiTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task A_workflow_is_exported_as_a_file_and_imported_as_a_new_inactive_one()
    {
        var credential = await PostAsync("/api/credentials", """
            { "name": "Shop", "type": "http.bearer", "fields": { "token": "tok-api-secret-value" } }
            """, HttpStatusCode.Created);
        var credentialId = credential["id"]!.GetValue<string>();
        var created = await PostAsync("/api/workflows", Sample("Price watch", credentialId), HttpStatusCode.Created);
        var id = created["workflow"]!["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/workflows/{id}/activate", null)).StatusCode);

        var export = await _client.GetAsync($"/api/workflows/{id}/export?download=true");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal("attachment", export.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("Price-watch.workflow.json", export.Content.Headers.ContentDisposition.FileName!.Trim('"'));
        var text = await export.Content.ReadAsStringAsync();
        Assert.DoesNotContain(id, text);
        Assert.DoesNotContain(credentialId, text);
        Assert.DoesNotContain("tok-api-secret-value", text);
        var file = JsonNode.Parse(text)!.AsObject();
        Assert.Equal("nodegraph.workflow", file["format"]!.GetValue<string>());
        Assert.Equal("Shop", file["credentials"]![0]!["label"]!.GetValue<string>());
        Assert.Null(file["workflow"]!["active"]);
        Assert.Null((await _client.GetAsync($"/api/workflows/{id}/export")).Content.Headers.ContentDisposition);

        // Another program's own part of the file is accepted and ignored.
        file["extensions"] = new JsonObject { ["cortex"] = new JsonObject { ["description"] = "Watches a price." } };

        var check = (await (await _client.PostAsJsonAsync("/api/workflows/import/check", file)).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(check["canImport"]!.GetValue<bool>());
        Assert.Equal(credentialId, check["credentials"]![0]!["suggested"]!.GetValue<string>());

        var body = new JsonObject
        {
            ["file"] = file.DeepClone(),
            ["credentials"] = new JsonObject { ["n2"] = new JsonObject { ["auth"] = credentialId } },
        };
        var imported = await PostAsync("/api/workflows/import", body.ToJsonString(), HttpStatusCode.Created);
        var copy = imported["workflow"]!;
        Assert.NotEqual(id, copy["id"]!.GetValue<string>());
        Assert.Equal("Price watch (imported)", copy["name"]!.GetValue<string>());
        Assert.False(copy["active"]?.GetValue<bool>() ?? false);
        Assert.Equal("import", copy["origin"]!["kind"]!.GetValue<string>());
        Assert.Equal(credentialId, copy["nodes"]![1]!["credentials"]!["auth"]!.GetValue<string>());
        Assert.Empty(imported["issues"]!.AsArray());

        // A program handing over a draft says so; a plain save through the API can't.
        body["origin"] = new JsonObject { ["kind"] = "draft", ["by"] = "Cortex", ["note"] = "Asked for: watch a price." };
        var draft = (await PostAsync("/api/workflows/import", body.ToJsonString(), HttpStatusCode.Created))["workflow"]!;
        Assert.Equal(("draft", "Cortex"), (draft["origin"]!["kind"]!.GetValue<string>(), draft["origin"]!["by"]!.GetValue<string>()));
        Assert.False(draft["active"]?.GetValue<bool>() ?? false);

        var forged = Sample("Forged", credentialId);
        var claims = JsonNode.Parse(forged)!.AsObject();
        claims["origin"] = new JsonObject { ["kind"] = "draft", ["by"] = "Nobody", ["at"] = "2026-01-01T00:00:00Z" };
        Assert.Null((await PostAsync("/api/workflows", claims.ToJsonString(), HttpStatusCode.Created))["workflow"]!["origin"]);

        var list = (await _client.GetFromJsonAsync<JsonArray>("/api/workflows"))!;
        Assert.Equal("draft", list.Single(w => w!["id"]!.GetValue<string>() == draft["id"]!.GetValue<string>())!["origin"]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_file_that_needs_a_plugin_or_is_no_workflow_file_is_refused_with_the_reason()
    {
        var file = JsonNode.Parse("""
            {
              "format": "nodegraph.workflow", "formatVersion": 1,
              "workflow": { "name": "Needs SSH", "nodes": [ { "id": "n1", "type": "ssh.command", "name": "Disk space" } ] },
              "requires": [ { "type": "ssh.command", "typeVersion": 1, "plugin": "ssh", "pluginVersion": "0.1.0" } ]
            }
            """)!;

        var refused = await _client.PostAsJsonAsync("/api/workflows/import", new JsonObject { ["file"] = file });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var why = (await refused.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Contains("plugin ssh 0.1.0", why["error"]!.GetValue<string>());
        Assert.Equal("ssh", why["missing"]![0]!["plugin"]!.GetValue<string>());

        var notOne = await _client.PostAsJsonAsync("/api/workflows/import", new JsonObject { ["file"] = new JsonObject { ["name"] = "Bare" } });
        Assert.Equal(HttpStatusCode.BadRequest, notOne.StatusCode);
        Assert.Contains("isn't a NodeGraph workflow file", (await notOne.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/workflows/wf_nope/export")).StatusCode);
        Assert.DoesNotContain((await _client.GetFromJsonAsync<JsonArray>("/api/workflows"))!, w => w!["name"]!.GetValue<string>() is "Needs SSH" or "Bare");
    }

    [Fact]
    public async Task Several_workflows_are_exported_as_a_zip_that_unpacks_into_their_files()
    {
        var one = (await PostAsync("/api/workflows", Sample("Zip one", null), HttpStatusCode.Created))["workflow"]!["id"]!.GetValue<string>();
        var two = (await PostAsync("/api/workflows", Sample("Zip two", null), HttpStatusCode.Created))["workflow"]!["id"]!.GetValue<string>();

        var zip = await _client.GetAsync($"/api/workflows/export?ids={one},{two}");
        Assert.Equal(HttpStatusCode.OK, zip.StatusCode);
        Assert.Equal("application/zip", zip.Content.Headers.ContentType!.MediaType);

        var upload = new ByteArrayContent(await zip.Content.ReadAsByteArrayAsync());
        upload.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        var unpacked = (await (await _client.PostAsync("/api/workflows/import/unpack", upload)).Content.ReadFromJsonAsync<JsonArray>())!;
        Assert.Equal(["Zip one", "Zip two"], unpacked.Select(f => f!["file"]!["workflow"]!["name"]!.GetValue<string>()).Order());

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/workflows/export")).StatusCode);
        var notZip = await _client.PostAsync("/api/workflows/import/unpack", new StringContent("hello"));
        Assert.Equal(HttpStatusCode.BadRequest, notZip.StatusCode);
    }

    private async Task<JsonObject> PostAsync(string url, string json, HttpStatusCode expected)
    {
        var response = await _client.PostAsync(url, new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private static string Sample(string name, string? credentialId) => $$"""
        {
          "name": "{{name}}",
          "nodes": [
            { "id": "n1", "type": "core.manual-trigger", "name": "Start", "position": [80, 200] },
            { "id": "n2", "type": "http.request", "name": "Get price", "position": [320, 200],
              "inputs": { "url": { "value": "https://example.test/price" } },
              "credentials": { {{(credentialId is null ? "" : $"\"auth\": \"{credentialId}\"")}} } }
          ],
          "connections": [
            { "id": "c1", "from": { "node": "n1", "port": "fired" }, "to": { "node": "n2", "port": "trigger" } }
          ]
        }
        """;
}
