using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;

namespace NodeGraph.Server.Tests;

/// <summary>The web plugin editor's endpoints, against an empty plugins folder of its own.</summary>
public sealed class PluginEditorApiTests : IClassFixture<PluginEditorApiTests.Factory>
{
    private readonly HttpClient _client;

    public PluginEditorApiTests(Factory factory) => _client = factory.CreateClient();

    public sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "nodegraph-tests-" + Guid.NewGuid().ToString("N"));

        public string Plugins => Path.Combine(_root, "plugins");

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            Directory.CreateDirectory(Plugins);
            builder.UseSetting("NodeGraph:DataPath", Path.Combine(_root, "data"));
            builder.UseSetting("NodeGraph:PluginsPath", Plugins);
            builder.UseSetting("NodeGraph:WebRoot", "");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task Create_read_and_delete_a_plugin_from_the_template()
    {
        var template = (await _client.GetFromJsonAsync<JsonObject>("/api/plugin-template?name=greeter"))!;
        Assert.Equal("greeter", template["name"]!.GetValue<string>());
        Assert.False(template["exists"]!.GetValue<bool>());
        var text = template["text"]!.GetValue<string>();
        Assert.Contains("greeter.greet", text);

        var saved = await _client.PutAsJsonAsync("/api/plugins/greeter/source", new { text, create = true });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("greeter", (await saved.Content.ReadFromJsonAsync<JsonObject>())!["name"]!.GetValue<string>());

        // Creating it again is refused; saving over it is fine.
        var again = await _client.PutAsJsonAsync("/api/plugins/greeter/source", new { text, create = true });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var over = await _client.PutAsJsonAsync("/api/plugins/greeter/source", new { text });
        Assert.True(over.StatusCode == HttpStatusCode.OK, $"{(int)over.StatusCode}: {await over.Content.ReadAsStringAsync()}");

        var source = (await _client.GetFromJsonAsync<JsonObject>("/api/plugins/greeter/source"))!;
        Assert.Equal(text, source["text"]!.GetValue<string>());
        Assert.True(source["exists"]!.GetValue<bool>());

        // A fresh template picks a name that isn't taken.
        var next = (await _client.GetFromJsonAsync<JsonObject>("/api/plugin-template"))!;
        Assert.Equal("my-plugin", next["name"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync("/api/plugins/greeter/source")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/plugins/greeter/source")).StatusCode);
    }

    [Fact]
    public async Task Invalid_names_are_refused()
    {
        var response = await _client.PutAsJsonAsync("/api/plugins/-bad/source", new { text = "", create = true });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("valid plugin name", (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Errors_completion_and_hover_as_you_type()
    {
        var text = (await _client.GetFromJsonAsync<JsonObject>("/api/plugin-template?name=typing"))!["text"]!.GetValue<string>();

        var clean = await Post<JsonArray>("/api/plugins/typing/diagnostics", new { text });
        Assert.DoesNotContain(clean, d => d!["severity"]!.GetValue<string>() == "error");

        var broken = text.Replace("Message = $\"{Greeting}, {Name}!\";", "Message = Greeting.Nope;");
        var errors = await Post<JsonArray>("/api/plugins/typing/diagnostics", new { text = broken });
        var error = Assert.Single(errors, d => d!["severity"]!.GetValue<string>() == "error")!;
        Assert.Equal("CS1061", error["code"]!.GetValue<string>());
        Assert.Equal("Nope", broken.Substring(error["start"]!.GetValue<int>(), error["length"]!.GetValue<int>()));

        var typed = text.Replace("Message = $\"{Greeting}, {Name}!\";", "Message = Greeting.");
        var position = typed.IndexOf("Greeting.", StringComparison.Ordinal) + "Greeting.".Length;
        var completions = await Post<JsonObject>("/api/plugins/typing/completions", new { text = typed, position });
        Assert.Equal(position, completions["start"]!.GetValue<int>());
        Assert.Contains(completions["items"]!.AsArray(), i => i!["label"]!.GetValue<string>() == "ToUpperInvariant");

        var hover = await Post<JsonObject>("/api/plugins/typing/hover", new { text, position = text.IndexOf("NodeBase", StringComparison.Ordinal) + 1 });
        Assert.Contains("NodeBase", hover["text"]!.GetValue<string>());

        // Nothing to say about whitespace.
        var nothing = await _client.PostAsJsonAsync("/api/plugins/typing/hover", new { text, position = 0 });
        Assert.Equal(HttpStatusCode.NoContent, nothing.StatusCode);
    }

    private async Task<T> Post<T>(string url, object body) where T : JsonNode
    {
        var response = await _client.PostAsJsonAsync(url, body);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
