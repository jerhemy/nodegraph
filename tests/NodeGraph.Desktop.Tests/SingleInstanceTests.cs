namespace NodeGraph.Desktop.Tests;

public sealed class SingleInstanceTests
{
    [Fact]
    public async Task A_second_start_on_the_same_data_folder_shows_the_first_and_steps_aside()
    {
        var data = Path.Combine(Path.GetTempPath(), "nodegraph-single-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var first = SingleInstance.TryStart(data);
            Assert.NotNull(first);
            var activated = new TaskCompletionSource();
            first.Activated += () => activated.TrySetResult();

            Assert.Null(SingleInstance.TryStart(data));
            await activated.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            // Another data folder is another NodeGraph.
            using var other = SingleInstance.TryStart(data + "-other");
            Assert.NotNull(other);
        }
        finally
        {
            foreach (var dir in new[] { data, data + "-other" })
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    [Fact]
    public void After_the_first_stops_the_next_start_takes_over()
    {
        var data = Path.Combine(Path.GetTempPath(), "nodegraph-single-" + Guid.NewGuid().ToString("N"));
        SingleInstance.TryStart(data)!.Dispose();

        using var next = SingleInstance.TryStart(data);

        Assert.NotNull(next);
    }
}
