using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace NodeGraph.Server.Tests;

public sealed class DashboardApiTests(ApiTests.Factory factory) : IClassFixture<ApiTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Dashboard_lists_every_workflow_with_triggers_runs_and_schedule()
    {
        var manualId = await Create(Workflow("Manual one", "core.manual-trigger", new JsonObject()));
        var scheduledId = await Create(Workflow("Hourly", "core.schedule", new JsonObject { ["cron"] = "0 * * * *", ["timezone"] = "UTC" }));

        var runId = (await (await _client.PostAsync($"/api/workflows/{manualId}/runs", null)).Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>();
        await WaitForRun(runId);

        var activated = await _client.PostAsync($"/api/workflows/{scheduledId}/activate", null);
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
        Assert.True((await activated.Content.ReadFromJsonAsync<JsonObject>())!["workflow"]!["active"]!.GetValue<bool>());

        var dashboard = await PollDashboard(d => Row(d, scheduledId)["nextRunAt"] is not null);
        var manual = Row(dashboard, manualId);
        var scheduled = Row(dashboard, scheduledId);

        Assert.Equal("succeeded", manual["lastRun"]!["status"]!.GetValue<string>());
        Assert.Equal(1, manual["runsLast24h"]!.GetValue<int>());
        Assert.Single(manual["recentRuns"]!.AsArray());
        Assert.False(manual["active"]!.GetValue<bool>());
        Assert.Equal("core.manual-trigger", manual["triggers"]![0]!["type"]!.GetValue<string>());

        Assert.True(scheduled["active"]!.GetValue<bool>());
        Assert.Equal("0 * * * *", scheduled["triggers"]![0]!["detail"]!.GetValue<string>());
        Assert.Null(scheduled["lastRun"]);

        var totals = dashboard["totals"]!;
        Assert.Equal(dashboard["workflows"]!.AsArray().Count, totals["workflows"]!.GetValue<int>());
        Assert.Equal(1, totals["active"]!.GetValue<int>());
        Assert.Equal(0, totals["failing"]!.GetValue<int>());

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/workflows/{scheduledId}/deactivate", null)).StatusCode);
        dashboard = await PollDashboard(d => Row(d, scheduledId)["nextRunAt"] is null);
        Assert.False(Row(dashboard, scheduledId)["active"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Workflows_with_errors_cannot_be_activated()
    {
        var workflow = Workflow("Broken", "core.manual-trigger", new JsonObject());
        // Split Out's List input is required and has neither a connection nor a value.
        workflow["nodes"]!.AsArray().Add(new JsonObject { ["id"] = "n_split", ["type"] = "items.split-out", ["name"] = "Split" });
        var id = await Create(workflow);

        var response = await _client.PostAsync($"/api/workflows/{id}/activate", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Contains(body["issues"]!.AsArray(), i => i!["code"]!.GetValue<string>() == "required-input");
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/workflows/wf_missing/activate", null)).StatusCode);
    }

    private async Task<string> Create(JsonObject workflow)
    {
        var response = await _client.PostAsJsonAsync("/api/workflows", workflow);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["workflow"]!["id"]!.GetValue<string>();
    }

    private static JsonNode Row(JsonObject dashboard, string id) =>
        dashboard["workflows"]!.AsArray().Single(w => w!["id"]!.GetValue<string>() == id)!;

    private async Task<JsonObject> PollDashboard(Func<JsonObject, bool> until)
    {
        for (var i = 0; i < 60; i++)
        {
            var dashboard = (await _client.GetFromJsonAsync<JsonObject>("/api/dashboard"))!;
            if (until(dashboard))
            {
                return dashboard;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The dashboard never reached the expected state.");
    }

    private async Task WaitForRun(string runId)
    {
        for (var i = 0; i < 100; i++)
        {
            var run = (await _client.GetFromJsonAsync<JsonObject>($"/api/runs/{runId}"))!;
            if (run["status"]!.GetValue<string>() is not ("running" or "queued"))
            {
                return;
            }

            await Task.Delay(50);
        }
    }

    private static JsonObject Workflow(string name, string trigger, JsonObject parameters) => new()
    {
        ["name"] = name,
        ["nodes"] = new JsonArray(
            new JsonObject { ["id"] = "n_trigger", ["type"] = trigger, ["name"] = "Start", ["parameters"] = parameters },
            new JsonObject
            {
                ["id"] = "n_set",
                ["type"] = "items.set-field",
                ["name"] = "Mark",
                ["parameters"] = new JsonObject { ["field"] = "seen" },
                ["inputs"] = new JsonObject { ["value"] = new JsonObject { ["value"] = true } },
            }),
        ["connections"] = new JsonArray(new JsonObject
        {
            ["id"] = "c1",
            ["from"] = new JsonObject { ["node"] = "n_trigger", ["port"] = "fired" },
            ["to"] = new JsonObject { ["node"] = "n_set", ["port"] = "item" },
        }),
    };
}
