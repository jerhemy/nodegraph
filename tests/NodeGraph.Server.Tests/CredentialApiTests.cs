using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using NodeGraph.Engine;
using NodeGraph.Nodes.Core;
using Microsoft.Extensions.DependencyInjection;

namespace NodeGraph.Server.Tests;

public sealed class CredentialApiTests(ApiTests.Factory factory) : IClassFixture<ApiTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Credential_types_come_from_installed_nodes()
    {
        var types = (await _client.GetFromJsonAsync<JsonArray>("/api/credential-types"))!;

        var basic = types.Single(t => t!["type"]!.GetValue<string>() == "http.basic")!;
        Assert.Equal("Username and password", basic["displayName"]!.GetValue<string>());
        var password = basic["fields"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "password")!;
        Assert.True(password["secret"]!.GetValue<bool>());
        var user = basic["fields"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "username")!;
        Assert.True(user["required"]!.GetValue<bool>());
        Assert.False(user["secret"]!.GetValue<bool>());

        Assert.Contains(types, t => t!["type"]!.GetValue<string>() == "http.bearer");
    }

    [Fact]
    public async Task Secrets_are_encrypted_never_returned_and_kept_unless_replaced()
    {
        var created = await _client.PostAsJsonAsync("/api/credentials", new
        {
            name = "API user",
            type = "http.basic",
            fields = new { username = "svc", password = "hunter2-secret" },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("hunter2", body);

        var summary = JsonNode.Parse(body)!;
        var id = summary["id"]!.GetValue<string>();
        Assert.StartsWith("cred_", id);
        Assert.Equal("svc", summary["fields"]!["username"]!.GetValue<string>());
        Assert.Equal(["password"], summary["secretsSet"]!.AsArray().Select(s => s!.GetValue<string>()));

        // On disk the secret is ciphertext.
        var file = await File.ReadAllTextAsync(Path.Combine(factory.DataPath, "credentials", id + ".json"));
        Assert.DoesNotContain("hunter2", file);

        // Nodes get the decrypted values.
        var provider = factory.Services.GetRequiredService<ICredentialProvider>();
        var login = await provider.GetAsync<BasicLogin>(id, CancellationToken.None);
        Assert.Equal(("svc", "hunter2-secret"), (login!.Username, login.Password));

        // Changing other fields without sending the secret keeps it; "" clears it.
        var renamed = await _client.PutAsJsonAsync($"/api/credentials/{id}", new { name = "API admin", type = "http.basic", fields = new { username = "admin" } });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        login = await provider.GetAsync<BasicLogin>(id, CancellationToken.None);
        Assert.Equal(("admin", "hunter2-secret"), (login!.Username, login.Password));

        var cleared = await _client.PutAsJsonAsync($"/api/credentials/{id}", new { name = "API admin", type = "http.basic", fields = new { password = "" } });
        Assert.Empty((await cleared.Content.ReadFromJsonAsync<JsonObject>())!["secretsSet"]!.AsArray());
        login = await provider.GetAsync<BasicLogin>(id, CancellationToken.None);
        Assert.Null(login!.Password);
        Assert.Equal("admin", login.Username);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/credentials/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/credentials/{id}")).StatusCode);
        Assert.Null(await provider.GetAsync<BasicLogin>(id, CancellationToken.None));
    }

    [Fact]
    public async Task Saved_secrets_are_shown_only_when_asked_for_by_credential()
    {
        var created = (await (await _client.PostAsJsonAsync("/api/credentials", new
        {
            name = "Shown",
            type = "http.basic",
            fields = new { username = "svc", password = "open-sesame" },
        })).Content.ReadFromJsonAsync<JsonObject>())!;
        var id = created["id"]!.GetValue<string>();

        // Neither the list nor the credential itself carries the value.
        Assert.DoesNotContain("open-sesame", await _client.GetStringAsync("/api/credentials"));
        Assert.DoesNotContain("open-sesame", await _client.GetStringAsync($"/api/credentials/{id}"));

        var response = await _client.GetAsync($"/api/credentials/{id}/secrets");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var secrets = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("open-sesame", secrets["password"]!.GetValue<string>());
        Assert.Single(secrets); // secret fields only: the username is in the summary

        // A cleared secret is gone from the answer too.
        await _client.PutAsJsonAsync($"/api/credentials/{id}", new { name = "Shown", type = "http.basic", fields = new { username = "svc", password = "" } });
        Assert.Empty((await _client.GetFromJsonAsync<JsonObject>($"/api/credentials/{id}/secrets"))!);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/credentials/cred_doesnotexist/secrets")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/credentials/..%2Fkeys/secrets")).StatusCode);
    }

    [Theory]
    [InlineData("""{ "name": "x", "type": "http.basic", "fields": { "password": "p" } }""", "Fill in Username")]
    [InlineData("""{ "name": "", "type": "http.basic", "fields": { "username": "u" } }""", "Give the credential a name")]
    [InlineData("""{ "name": "x", "type": "made.up", "fields": {} }""", "No installed node uses credential type 'made.up'")]
    [InlineData("""{ "name": "x", "type": "http.bearer", "fields": { "token": "t", "extra": "e" } }""", "has no field 'extra'")]
    public async Task Invalid_credentials_are_refused(string json, string message)
    {
        var response = await _client.PostAsync("/api/credentials", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(message, (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Listing_shows_which_workflows_use_a_credential_and_type_is_fixed()
    {
        var created = (await (await _client.PostAsJsonAsync("/api/credentials", new
        {
            name = "API user",
            type = "http.basic",
            fields = new { username = "svc", password = "pw" },
        })).Content.ReadFromJsonAsync<JsonObject>())!;
        var id = created["id"]!.GetValue<string>();

        var workflow = new JsonObject
        {
            ["name"] = "Uses API user",
            ["nodes"] = new JsonArray(new JsonObject
            {
                ["id"] = "h",
                ["type"] = "http.request",
                ["name"] = "Call",
                ["credentials"] = new JsonObject { ["basic"] = id },
            }),
        };
        await _client.PostAsJsonAsync("/api/workflows", workflow);

        var list = (await _client.GetFromJsonAsync<JsonArray>("/api/credentials"))!;
        var row = list.Single(c => c!["id"]!.GetValue<string>() == id)!;
        Assert.Equal("store", row["source"]!.GetValue<string>());
        Assert.Equal(["Uses API user"], row["usedBy"]!.AsArray().Select(u => u!.GetValue<string>()));

        var changed = await _client.PutAsJsonAsync($"/api/credentials/{id}", new { name = "API user", type = "http.bearer", fields = new { } });
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
    }
}
