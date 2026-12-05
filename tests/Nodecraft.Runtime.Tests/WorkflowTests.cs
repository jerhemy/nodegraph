using Nodecraft.Abstractions;

namespace Nodecraft.Runtime.Tests;

public sealed class WorkflowTests(NodecraftFixture nodecraft) : IClassFixture<NodecraftFixture>
{
    private NodecraftService Service => nodecraft.Service;

    [Fact]
    public void Node_types_include_core_nodes_with_implicit_trigger_input()
    {
        var types = Service.NodeTypes();

        var http = types.Single(t => t.Type == "http.request");
        Assert.Equal("Network", http.Category);
        Assert.Equal(RunsPer.Item, http.RunsPer);
        Assert.Equal("trigger", http.Inputs[0].Name);
        Assert.True(http.Inputs[0].Implicit);
        Assert.Equal("url", http.Inputs[1].Name);

        var manual = types.Single(t => t.Type == "core.manual-trigger");
        Assert.Equal(NodeKind.Trigger, manual.Kind);
        Assert.Empty(manual.Inputs);
    }

    [Fact]
    public async Task Workflows_are_saved_with_revisions_and_stale_saves_conflict()
    {
        var created = await Service.SaveWorkflowAsync(Sample(revision: 0));
        var id = created.Workflow.Id;
        Assert.Equal(1, created.Workflow.Revision);
        Assert.Empty(created.Issues);

        var updated = await Service.SaveWorkflowAsync(Sample(revision: 1, name: "Renamed") with { Id = id });
        Assert.Equal(2, updated.Workflow.Revision);

        // Saving again from the stale revision 1 must conflict.
        var stale = await Assert.ThrowsAsync<WorkflowConflictException>(() => Service.SaveWorkflowAsync(Sample(revision: 1) with { Id = id }));
        Assert.Equal(2, stale.CurrentRevision);

        Assert.Contains(await Service.ListWorkflowsAsync(), w => w.Id == id && w.Name == "Renamed");

        Assert.True(await Service.DeleteWorkflowAsync(id));
        Assert.Null(await Service.GetWorkflowAsync(id));
        Assert.False(await Service.DeleteWorkflowAsync(id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Service.SaveWorkflowAsync(Sample(revision: 2) with { Id = id }));
    }

    [Fact]
    public async Task Unknown_or_malicious_ids_are_not_found()
    {
        Assert.Null(await Service.GetWorkflowAsync("wf_nope"));
        Assert.Null(await Service.GetWorkflowAsync("../../appsettings"));
        Assert.Null(await Service.GetRunAsync("run_nope"));
        Assert.Null(await Service.GetRunAsync("../../secrets"));
        Assert.False(Service.CancelRun("run_nope"));
    }

    [Fact]
    public void Validate_reports_missing_inputs_and_incompatible_links()
    {
        var workflow = NodecraftFixture.Workflow("""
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

        var codes = Service.Validate(workflow).Select(i => i.Code).ToList();

        Assert.Contains("required-input", codes);       // Fetch.url has no value
        Assert.Contains("incompatible-types", codes);   // an object can't feed a boolean
        Assert.DoesNotContain("no-trigger", codes);
    }

    private static Workflows.WorkflowDefinition Sample(int revision, string name = "Hourly price check") => NodecraftFixture.Workflow($$"""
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
        """);
}
