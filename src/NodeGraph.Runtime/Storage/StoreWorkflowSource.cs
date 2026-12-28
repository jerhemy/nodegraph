using NodeGraph.Engine.Scheduling;
using NodeGraph.Workflows;

namespace NodeGraph.Runtime.Storage;

/// <summary>Feeds the scheduler the active workflows from the workflow store.</summary>
public sealed class StoreWorkflowSource(IWorkflowStore store) : IWorkflowSource
{
    public async Task<IReadOnlyList<WorkflowDefinition>> ListActiveAsync(CancellationToken cancellationToken)
    {
        var active = new List<WorkflowDefinition>();
        foreach (var summary in (await store.ListAsync(cancellationToken)).Where(s => s.Active))
        {
            if (await store.GetAsync(summary.Id, cancellationToken) is { } workflow)
            {
                active.Add(workflow);
            }
        }

        return active;
    }
}
