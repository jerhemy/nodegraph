using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Nodecraft.Engine.Runs;
using Nodecraft.Workflows;

namespace Nodecraft.Runtime.Tests;

public sealed class RunTests(NodecraftFixture nodecraft) : IClassFixture<NodecraftFixture>
{
    private NodecraftService Service => nodecraft.Service;

    [Fact]
    public async Task Manual_run_of_an_unsaved_workflow_records_every_node()
    {
        var run = await nodecraft.RunAsync(Greeter(active: false));

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(RunMode.Manual, run.Mode);
        var set = run.Nodes["n_set"];
        Assert.Equal(NodeRunStatus.Succeeded, set.Status);
        Assert.Equal("""{"name":"Ada","greeting":"Hi Ada"}""", set.Outputs!["result"][0].Json!.ToJsonString());
        Assert.Equal(0, set.Outputs["result"][0].PairedItem!.Indexes[0]);
    }

    [Fact]
    public async Task Saved_workflows_run_appear_in_history_and_go_with_the_workflow()
    {
        var saved = (await Service.SaveWorkflowAsync(Greeter(active: false))).Workflow;

        var run = await nodecraft.RunAsync(saved, new RunRequest
        {
            Payload = new JsonArray(new JsonObject { ["name"] = "A" }, new JsonObject { ["name"] = "B" }),
        });
        Assert.Equal(2, run.Nodes["n_set"].OutputCounts!["result"]);

        Assert.Equal(run.Id, Assert.Single(await Service.ListRunsAsync(saved.Id)).Id);
        Assert.Equal(RunStatus.Succeeded, (await Service.GetRunAsync(run.Id))!.Status);

        // Deleting the workflow deletes its run history.
        Assert.True(await Service.DeleteWorkflowAsync(saved.Id));
        Assert.Null(await Service.GetRunAsync(run.Id));
    }

    [Fact]
    public async Task Invalid_workflows_are_refused_with_issues()
    {
        var workflow = Greeter(active: false);
        workflow = workflow with { Nodes = workflow.Nodes.Skip(1).ToList() }; // drop the trigger: the connection now dangles

        var refused = await Assert.ThrowsAsync<RunRefusedException>(() => Service.StartRunAsync(workflow));

        Assert.NotEmpty(refused.Issues);
    }

    [Fact]
    public async Task Webhooks_start_runs_of_active_workflows()
    {
        var workflow = NodecraftFixture.Workflow("""
            {
              "name": "Webhook greeter",
              "active": true,
              "nodes": [
                { "id": "n_trigger", "type": "core.webhook", "name": "Hook",
                  "parameters": { "path": "greet", "method": "post", "respond": "whenFinished" } },
                { "id": "n_set", "type": "items.set-field", "name": "Greet", "parameters": { "field": "greeting" },
                  "inputs": { "value": { "expression": "Hi {{ $json.body.name }}" } } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "n_trigger", "port": "fired" }, "to": { "node": "n_set", "port": "item" } }
              ]
            }
            """);
        var id = (await Service.SaveWorkflowAsync(workflow)).Workflow.Id;

        var response = await nodecraft.Http.PostAsJsonAsync($"/hooks/{id}/greet", new JsonObject { ["name"] = "Grace" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Hi Grace", (await response.Content.ReadFromJsonAsync<JsonObject>())!["greeting"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await nodecraft.Http.PostAsJsonAsync($"/hooks/{id}/other", new JsonObject())).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await nodecraft.Http.GetAsync($"/hooks/{id}/greet")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await nodecraft.Http.PostAsync("/hooks/wf_nope/greet", null)).StatusCode);
    }

    [Fact]
    public async Task Nothing_but_webhooks_listens_on_the_network()
    {
        foreach (var path in new[] { "/", "/api/workflows", "/api/health", "/api/node-types", "/index.html" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await nodecraft.Http.GetAsync(path)).StatusCode);
        }
    }

    private static WorkflowDefinition Greeter(bool active) => NodecraftFixture.Workflow($$$"""
        {
          "name": "Greeter",
          "active": {{{(active ? "true" : "false")}}},
          "nodes": [
            { "id": "n_trigger", "type": "core.manual-trigger", "name": "Start",
              "parameters": { "testPayload": { "name": "Ada" } } },
            { "id": "n_set", "type": "items.set-field", "name": "Greet", "parameters": { "field": "greeting" },
              "inputs": { "value": { "expression": "Hi {{ $json.name }}" } } }
          ],
          "connections": [
            { "id": "c1", "from": { "node": "n_trigger", "port": "fired" }, "to": { "node": "n_set", "port": "item" } }
          ]
        }
        """);
}
