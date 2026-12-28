using NodeGraph.Abstractions;
using NodeGraph.Runtime.Storage;

namespace NodeGraph.Runtime.Tests;

public class FileWorkflowStoreTests
{
    // The scheduler and the trigger host list the workflows in the background after every save.
    [Fact]
    public async Task A_workflow_is_saved_over_and_deleted_while_the_workflows_are_being_listed()
    {
        var directory = Directory.CreateTempSubdirectory("nodegraph-store-").FullName;
        var store = new FileWorkflowStore(directory, NodeJson.Options, TimeProvider.System);
        using var stop = new CancellationTokenSource();
        var listing = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await store.ListAsync(CancellationToken.None);
            }
        });

        try
        {
            for (var i = 0; i < 300; i++)
            {
                var created = await store.CreateAsync(NodeGraphFixture.Workflow("""{ "name": "Listed", "nodes": [] }"""), CancellationToken.None);
                var saved = await store.UpdateAsync(created with { Name = "Saved over" }, CancellationToken.None);
                Assert.Equal(SaveStatus.Saved, saved.Status);
                Assert.True(await store.DeleteAsync(created.Id, CancellationToken.None));
            }
        }
        finally
        {
            stop.Cancel();
            await listing;
            Directory.Delete(directory, recursive: true);
        }
    }
}
