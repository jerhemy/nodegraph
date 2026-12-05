using System.Text.Json;
using Nodecraft.Abstractions;
using Nodecraft.Engine;
using Nodecraft.Nodes.Core;
using Nodecraft.Runtime.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Nodecraft.Runtime.Tests;

public sealed class CredentialTests(NodecraftFixture nodecraft) : IClassFixture<NodecraftFixture>
{
    private NodecraftService Service => nodecraft.Service;

    [Fact]
    public void Credential_types_come_from_installed_nodes()
    {
        var types = Service.CredentialTypes();

        var basic = types.Single(t => t.Type == "http.basic");
        Assert.Equal("Username and password", basic.DisplayName);
        Assert.True(basic.Fields.Single(f => f.Name == "password").Secret);
        var user = basic.Fields.Single(f => f.Name == "username");
        Assert.True(user.Required);
        Assert.False(user.Secret);

        Assert.Contains(types, t => t.Type == "http.bearer");
    }

    [Fact]
    public async Task Secrets_are_encrypted_never_returned_and_kept_unless_replaced()
    {
        var created = await Service.CreateCredentialAsync(Request("API user", "http.basic", ("username", "svc"), ("password", "hunter2-secret")));
        Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(created, NodeJson.Options));

        var id = created.Id;
        Assert.StartsWith("cred_", id);
        Assert.Equal("svc", created.Fields["username"]);
        Assert.Equal(["password"], created.SecretsSet);

        // On disk the secret is ciphertext.
        var file = await File.ReadAllTextAsync(Path.Combine(nodecraft.DataPath, "credentials", id + ".json"));
        Assert.DoesNotContain("hunter2", file);

        // Nodes get the decrypted values.
        var provider = nodecraft.Services.GetRequiredService<ICredentialProvider>();
        var login = await provider.GetAsync<BasicLogin>(id, CancellationToken.None);
        Assert.Equal(("svc", "hunter2-secret"), (login!.Username, login.Password));

        // Changing other fields without sending the secret keeps it; "" clears it.
        await Service.UpdateCredentialAsync(id, Request("API admin", "http.basic", ("username", "admin")));
        login = await provider.GetAsync<BasicLogin>(id, CancellationToken.None);
        Assert.Equal(("admin", "hunter2-secret"), (login!.Username, login.Password));

        var cleared = await Service.UpdateCredentialAsync(id, Request("API admin", "http.basic", ("password", "")));
        Assert.Empty(cleared!.SecretsSet);
        login = await provider.GetAsync<BasicLogin>(id, CancellationToken.None);
        Assert.Null(login!.Password);
        Assert.Equal("admin", login.Username);

        Assert.True(await Service.DeleteCredentialAsync(id));
        Assert.Null(await Service.GetCredentialAsync(id));
        Assert.Null(await provider.GetAsync<BasicLogin>(id, CancellationToken.None));
        Assert.Null(await Service.UpdateCredentialAsync(id, Request("Gone", "http.basic", ("username", "x"))));
    }

    [Theory]
    [InlineData("""{ "name": "x", "type": "http.basic", "fields": { "password": "p" } }""", "Fill in Username")]
    [InlineData("""{ "name": "", "type": "http.basic", "fields": { "username": "u" } }""", "Give the credential a name")]
    [InlineData("""{ "name": "x", "type": "made.up", "fields": {} }""", "No installed node uses credential type 'made.up'")]
    [InlineData("""{ "name": "x", "type": "http.bearer", "fields": { "token": "t", "extra": "e" } }""", "has no field 'extra'")]
    public async Task Invalid_credentials_are_refused(string json, string message)
    {
        var request = JsonSerializer.Deserialize<SaveCredentialRequest>(json, NodeJson.Options)!;

        var refused = await Assert.ThrowsAsync<CredentialValidationException>(() => Service.CreateCredentialAsync(request));

        Assert.Contains(message, refused.Message);
    }

    [Fact]
    public async Task Listing_shows_which_workflows_use_a_credential_and_type_is_fixed()
    {
        var id = (await Service.CreateCredentialAsync(Request("API user", "http.basic", ("username", "svc"), ("password", "pw")))).Id;
        await Service.SaveWorkflowAsync(NodecraftFixture.Workflow($$"""
            {
              "name": "Uses API user",
              "nodes": [ { "id": "h", "type": "http.request", "name": "Call", "credentials": { "basic": "{{id}}" } } ]
            }
            """));

        var row = (await Service.ListCredentialsAsync()).Single(c => c.Id == id);
        Assert.Equal("store", row.Source);
        Assert.Equal(["Uses API user"], row.UsedBy);

        await Assert.ThrowsAsync<CredentialValidationException>(() =>
            Service.UpdateCredentialAsync(id, Request("API user", "http.bearer")));
    }

    private static SaveCredentialRequest Request(string name, string type, params (string Field, string? Value)[] fields) =>
        new(name, type, fields.ToDictionary(f => f.Field, f => f.Value));
}
