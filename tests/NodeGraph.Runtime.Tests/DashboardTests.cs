using NodeGraph.Engine.Runs;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime.Tests;

public sealed class DashboardTests(NodeGraphFixture nodegraph) : IClassFixture<NodeGraphFixture>
{
    private NodeGraphService Service => nodegraph.Service;

    [Fact]
    public async Task Dashboard_lists_every_workflow_with_triggers_runs_and_schedule()
    {
        var manual = (await Service.SaveWorkflowAsync(Workflow("Manual one", "core.manual-trigger", "{}"))).Workflow;
        var hourly = (await Service.SaveWorkflowAsync(Workflow("Hourly", "core.schedule", """{ "cron": "0 * * * *", "timezone": "UTC" }"""))).Workflow;

        await nodegraph.RunAsync(manual);

        var activated = await Service.SetActiveAsync(hourly.Id, true);
        Assert.True(activated.Workflow.Active);

        var dashboard = await PollDashboard(d => Row(d, hourly.Id).NextRunAt is not null);
        var manualRow = Row(dashboard, manual.Id);
        var hourlyRow = Row(dashboard, hourly.Id);

        Assert.Equal(RunStatus.Succeeded, manualRow.LastRun!.Status);
        Assert.Equal(1, manualRow.RunsLast24h);
        Assert.Single(manualRow.RecentRuns);
        Assert.False(manualRow.Active);
        Assert.Equal("core.manual-trigger", manualRow.Triggers[0].Type);

        Assert.True(hourlyRow.Active);
        Assert.Equal("0 * * * *", hourlyRow.Triggers[0].Detail);
        Assert.Null(hourlyRow.LastRun);

        Assert.Equal(dashboard.Workflows.Count, dashboard.Totals.Workflows);
        Assert.Equal(1, dashboard.Totals.Active);
        Assert.Equal(0, dashboard.Totals.Failing);

        await Service.SetActiveAsync(hourly.Id, false);
        dashboard = await PollDashboard(d => Row(d, hourly.Id).NextRunAt is null);
        Assert.False(Row(dashboard, hourly.Id).Active);
    }

    [Fact]
    public async Task Workflows_with_errors_cannot_be_activated()
    {
        var workflow = Workflow("Broken", "core.manual-trigger", "{}");
        // Split Out's List input is required and has neither a connection nor a value.
        workflow = workflow with
        {
            Nodes = [.. workflow.Nodes, new WorkflowNode { Id = "n_split", Type = "items.split-out", Name = "Split" }],
        };
        var id = (await Service.SaveWorkflowAsync(workflow)).Workflow.Id;

        var refused = await Assert.ThrowsAsync<RunRefusedException>(() => Service.SetActiveAsync(id, true));

        Assert.Contains(refused.Issues, i => i.Code == "required-input");
        Assert.False((await Service.GetWorkflowAsync(id))!.Active);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Service.SetActiveAsync("wf_missing", true));
    }

    private static DashboardWorkflow Row(Dashboard dashboard, string id) => dashboard.Workflows.Single(w => w.Id == id);

    private async Task<Dashboard> PollDashboard(Func<Dashboard, bool> until)
    {
        for (var i = 0; i < 60; i++)
        {
            var dashboard = await Service.DashboardAsync();
            if (until(dashboard))
            {
                return dashboard;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The dashboard never reached the expected state.");
    }

    private static WorkflowDefinition Workflow(string name, string trigger, string parameters) => NodeGraphFixture.Workflow($$"""
        {
          "name": "{{name}}",
          "nodes": [
            { "id": "n_trigger", "type": "{{trigger}}", "name": "Start", "parameters": {{parameters}} },
            { "id": "n_set", "type": "items.set-field", "name": "Mark", "parameters": { "field": "seen" },
              "inputs": { "value": { "value": true } } }
          ],
          "connections": [
            { "id": "c1", "from": { "node": "n_trigger", "port": "fired" }, "to": { "node": "n_set", "port": "item" } }
          ]
        }
        """);
}
