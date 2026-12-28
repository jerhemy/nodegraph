using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace NodeGraph.Server.Tests;

public sealed class RunListenerApiTests(ApiTests.Factory factory) : IClassFixture<ApiTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Run_listeners_are_listed_and_none_is_on_by_default()
    {
        var answer = (await _client.GetFromJsonAsync<JsonObject>("/api/run-listeners"))!;

        Assert.All(answer["listeners"]!.AsArray(), l => Assert.False(l!["enabled"]!.GetValue<bool>()));
        Assert.Equal(0, answer["pending"]!.GetValue<long>());
        Assert.Equal(0, answer["dropped"]!.GetValue<long>());
    }
}
