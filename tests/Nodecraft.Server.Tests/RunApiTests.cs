using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Nodecraft.Server.Tests;

public sealed class RunApiTests(ApiTests.Factory factory) : IClassFixture<ApiTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Manual_run_of_an_unsaved_workflow_records_every_node()
    {
        var response = await _client.PostAsJsonAsync("/api/runs", new JsonObject { ["workflow"] = Workflow(active: false) });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var runId = (await response.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>();

        var run = await WaitForRun(runId);

        Assert.Equal("succeeded", run["status"]!.GetValue<string>());
        Assert.Equal("manual", run["mode"]!.GetValue<string>());
        var set = run["nodes"]!["n_set"]!;
        Assert.Equal("succeeded", set["status"]!.GetValue<string>());
        Assert.Equal("""{"name":"Ada","greeting":"Hi Ada"}""", set["outputs"]!["result"]![0]!["json"]!.ToJsonString());
        Assert.Equal(0, set["outputs"]!["result"]![0]!["pairedItem"]!["indexes"]![0]!.GetValue<int>());
    }

    [Fact]
    public async Task Saved_workflows_run_and_appear_in_history()
    {
        var created = await (await _client.PostAsJsonAsync("/api/workflows", Workflow(active: false))).Content.ReadFromJsonAsync<JsonObject>();
        var id = created!["workflow"]!["id"]!.GetValue<string>();

        var response = await _client.PostAsJsonAsync($"/api/workflows/{id}/runs", new JsonObject
        {
            ["payload"] = new JsonArray(new JsonObject { ["name"] = "A" }, new JsonObject { ["name"] = "B" }),
        });
        var runId = (await response.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>();
        var run = await WaitForRun(runId);
        Assert.Equal(2, run["nodes"]!["n_set"]!["outputCounts"]!["result"]!.GetValue<int>());

        var history = (await _client.GetFromJsonAsync<JsonArray>($"/api/workflows/{id}/runs"))!;
        Assert.Equal(runId, Assert.Single(history)!["id"]!.GetValue<string>());

        // Saved runs survive outside the in-memory tracker.
        var saved = (await _client.GetFromJsonAsync<JsonObject>($"/api/runs/{runId}"))!;
        Assert.Equal("succeeded", saved["status"]!.GetValue<string>());

        // Deleting the workflow deletes its run history.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/workflows/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/runs/{runId}")).StatusCode);
    }

    [Fact]
    public async Task A_run_that_names_a_revision_starts_only_while_the_workflow_is_at_it()
    {
        var created = await (await _client.PostAsJsonAsync("/api/workflows", Workflow(active: false))).Content.ReadFromJsonAsync<JsonObject>();
        var id = created!["workflow"]!["id"]!.GetValue<string>();

        var atOne = await _client.PostAsJsonAsync($"/api/workflows/{id}/runs", new JsonObject { ["ifRevision"] = 1 });
        Assert.Equal(HttpStatusCode.Accepted, atOne.StatusCode);
        await WaitForRun((await atOne.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>());

        // Saved again: the caller's revision is stale, so nothing runs and it is told where the workflow is.
        var changed = Workflow(active: false);
        changed["revision"] = 1;
        changed["name"] = "Changed since";
        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync($"/api/workflows/{id}", changed)).StatusCode);

        var stale = await _client.PostAsJsonAsync($"/api/workflows/{id}/runs", new JsonObject { ["ifRevision"] = 1 });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var why = (await stale.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(2, why["currentRevision"]!.GetValue<int>());
        Assert.Contains("Nothing was run", why["error"]!.GetValue<string>());
        Assert.Single((await _client.GetFromJsonAsync<JsonArray>($"/api/workflows/{id}/runs"))!);

        // Naming the revision it is at, or none, runs it.
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync($"/api/workflows/{id}/runs", new JsonObject { ["ifRevision"] = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync($"/api/workflows/{id}/runs", new JsonObject())).StatusCode);
    }

    [Fact]
    public async Task Invalid_workflows_are_refused_with_issues()
    {
        var workflow = Workflow(active: false);
        workflow["nodes"]!.AsArray().RemoveAt(0); // drop the trigger: the connection now dangles

        var response = await _client.PostAsJsonAsync("/api/runs", new JsonObject { ["workflow"] = workflow });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.NotEmpty(body["issues"]!.AsArray());
    }

    [Fact]
    public async Task Webhooks_start_runs_of_active_workflows()
    {
        var workflow = Workflow(active: true, trigger: "core.webhook");
        workflow["nodes"]![0]!["parameters"] = new JsonObject { ["path"] = "greet", ["method"] = "post", ["respond"] = "whenFinished" };
        workflow["nodes"]![1]!["inputs"]!["value"] = new JsonObject { ["expression"] = "Hi {{ $json.body.name }}" };
        var created = await (await _client.PostAsJsonAsync("/api/workflows", workflow)).Content.ReadFromJsonAsync<JsonObject>();
        var id = created!["workflow"]!["id"]!.GetValue<string>();

        var response = await _client.PostAsJsonAsync($"/hooks/{id}/greet", new JsonObject { ["name"] = "Grace" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("Hi Grace", body["greeting"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync($"/hooks/{id}/other", new JsonObject())).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _client.GetAsync($"/hooks/{id}/greet")).StatusCode);
    }

    [Fact]
    public async Task Result_waits_for_the_run_and_returns_what_the_output_node_received()
    {
        var response = await _client.PostAsJsonAsync("/api/runs", new JsonObject { ["workflow"] = WithOutput(Workflow(active: false)) });
        var runId = (await response.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>();

        var body = (await _client.GetFromJsonAsync<JsonObject>($"/api/runs/{runId}/result?wait=10"))!;

        Assert.Equal(runId, body["runId"]!.GetValue<string>());
        Assert.Equal("succeeded", body["status"]!.GetValue<string>());
        Assert.Equal("""{"name":"Ada","greeting":"Hi Ada"}""", body["result"]!.ToJsonString());
    }

    [Fact]
    public async Task Result_without_wait_reports_a_run_still_in_progress()
    {
        var workflow = WithOutput(Workflow(active: false));
        workflow["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "n_wait",
            ["type"] = "flow.wait",
            ["name"] = "Wait",
            ["parameters"] = new JsonObject { ["durationMs"] = 2000 },
        });
        workflow["connections"]!.AsArray().Add(Link("c_wait", "n_trigger", "fired", "n_wait", "value"));
        var response = await _client.PostAsJsonAsync("/api/runs", new JsonObject { ["workflow"] = workflow });
        var runId = (await response.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>();

        var now = (await _client.GetFromJsonAsync<JsonObject>($"/api/runs/{runId}/result"))!;
        Assert.Equal("running", now["status"]!.GetValue<string>());
        Assert.Null(now["result"]);

        var later = (await _client.GetFromJsonAsync<JsonObject>($"/api/runs/{runId}/result?wait=1"))!;
        Assert.Equal("running", later["status"]!.GetValue<string>());

        await _client.PostAsync($"/api/runs/{runId}/cancel", null);
        var cancelled = (await _client.GetFromJsonAsync<JsonObject>($"/api/runs/{runId}/result?wait=10"))!;
        Assert.Equal("cancelled", cancelled["status"]!.GetValue<string>());
        Assert.NotNull(cancelled["error"]);
    }

    [Fact]
    public async Task Webhooks_that_respond_when_finished_return_the_workflow_output()
    {
        var workflow = WithOutput(Workflow(active: true, trigger: "core.webhook"), alwaysList: true);
        workflow["nodes"]![0]!["parameters"] = new JsonObject { ["path"] = "listed", ["method"] = "post", ["respond"] = "whenFinished" };
        workflow["nodes"]![1]!["inputs"]!["value"] = new JsonObject { ["expression"] = "Hi {{ $json.body.name }}" };
        var created = await (await _client.PostAsJsonAsync("/api/workflows", workflow)).Content.ReadFromJsonAsync<JsonObject>();
        var id = created!["workflow"]!["id"]!.GetValue<string>();

        var response = await _client.PostAsJsonAsync($"/hooks/{id}/listed", new JsonObject { ["name"] = "Grace" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonArray>())!;
        Assert.Equal("Hi Grace", Assert.Single(body)!["greeting"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unknown_runs_are_not_found()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/runs/run_nope/result?wait=1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/runs/run_nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/runs/..%2F..%2Fsecrets")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/runs/run_nope/cancel", null)).StatusCode);
    }

    private async Task<JsonObject> WaitForRun(string runId)
    {
        for (var i = 0; i < 100; i++)
        {
            var run = (await _client.GetFromJsonAsync<JsonObject>($"/api/runs/{runId}"))!;
            if (run["status"]!.GetValue<string>() is not ("running" or "queued"))
            {
                return run;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Run {runId} didn't finish.");
    }

    // Adds a Workflow Output node after the Greet node.
    private static JsonObject WithOutput(JsonObject workflow, bool alwaysList = false)
    {
        workflow["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "n_out",
            ["type"] = "core.output",
            ["name"] = "Output",
            ["parameters"] = new JsonObject { ["alwaysList"] = alwaysList },
        });
        workflow["connections"]!.AsArray().Add(Link("c_out", "n_set", "result", "n_out", "value"));
        return workflow;
    }

    private static JsonObject Link(string id, string from, string fromPort, string to, string toPort) => new()
    {
        ["id"] = id,
        ["from"] = new JsonObject { ["node"] = from, ["port"] = fromPort },
        ["to"] = new JsonObject { ["node"] = to, ["port"] = toPort },
    };

    private static JsonObject Workflow(bool active, string trigger = "core.manual-trigger") => new()
    {
        ["name"] = "Greeter",
        ["active"] = active,
        ["nodes"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "n_trigger",
                ["type"] = trigger,
                ["name"] = "Start",
                ["parameters"] = new JsonObject { ["testPayload"] = new JsonObject { ["name"] = "Ada" } },
            },
            new JsonObject
            {
                ["id"] = "n_set",
                ["type"] = "items.set-field",
                ["name"] = "Greet",
                ["parameters"] = new JsonObject { ["field"] = "greeting" },
                ["inputs"] = new JsonObject { ["value"] = new JsonObject { ["expression"] = "Hi {{ $json.name }}" } },
            }),
        ["connections"] = new JsonArray(new JsonObject
        {
            ["id"] = "c1",
            ["from"] = new JsonObject { ["node"] = "n_trigger", ["port"] = "fired" },
            ["to"] = new JsonObject { ["node"] = "n_set", ["port"] = "item" },
        }),
    };
}
