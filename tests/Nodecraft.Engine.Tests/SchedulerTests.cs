using Nodecraft.Engine.Runs;
using Nodecraft.Engine.Scheduling;
using Nodecraft.Workflows;
using Microsoft.Extensions.Logging.Abstractions;
using static Nodecraft.Engine.Tests.Flow;

namespace Nodecraft.Engine.Tests;

public sealed class SchedulerTests
{
    [Fact]
    public void Next_occurrence_follows_the_timezone()
    {
        var workflow = Scheduled("30 9 * * *", "America/New_York");
        Assert.True(ScheduleEntry.TryCreate(workflow, workflow.Nodes[0], out var entry, out _));

        // 2026-07-01 12:00 UTC is 08:00 in New York (EDT, UTC-4): next 09:30 local is 13:30 UTC.
        var next = entry.NextAfter(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 13, 30, 0, TimeSpan.Zero), next);
    }

    [Theory]
    [InlineData("not a cron", null, "invalid cron")]
    [InlineData("0 * * * *", "Mars/Olympus", "unknown timezone")]
    public void Bad_schedules_are_reported(string cron, string? zone, string problem)
    {
        var workflow = Scheduled(cron, zone);
        Assert.False(ScheduleEntry.TryCreate(workflow, workflow.Nodes[0], out _, out var message));
        Assert.Contains(problem, message);
    }

    [Fact]
    public async Task Due_schedules_start_runs_of_active_workflows()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 7, 1, 11, 59, 30, TimeSpan.Zero));
        using var host = new TestHost();
        var source = new Source([Scheduled("0 * * * *", "UTC") with { Active = true }, Scheduled("* * * * *", "UTC")]);
        var scheduler = new WorkflowScheduler(source, host.Runs, time, NullLogger<WorkflowScheduler>.Instance);

        await scheduler.ReloadAsync(CancellationToken.None);
        var entry = Assert.Single(scheduler.Entries); // the inactive workflow is ignored
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero), entry.Next);

        await scheduler.FireDueAsync(time.GetUtcNow(), CancellationToken.None);
        Assert.Empty(await host.Runs.ListAsync("wf_test", 10, CancellationToken.None));

        time.Now = time.Now.AddSeconds(31);
        await scheduler.FireDueAsync(time.GetUtcNow(), CancellationToken.None);
        var summary = Assert.Single(await host.Runs.ListAsync("wf_test", 10, CancellationToken.None));
        var run = await host.Runs.WaitAsync(summary.Id, CancellationToken.None);

        Assert.Equal(RunMode.Schedule, run!.Mode);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal("2026-07-01T12:00:00.0000000+00:00", run.Output("set", "result")[0]!["scheduledFor"]!.GetValue<string>());
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 13, 0, 0, TimeSpan.Zero), Assert.Single(scheduler.Entries).Next);
    }

    private static WorkflowDefinition Scheduled(string cron, string? zone)
    {
        var flow = new Flow()
            .Node("schedule", "core.schedule", parameters: zone is null ? Params(("cron", cron)) : Params(("cron", cron), ("timezone", zone)))
            .Node("set", "items.set-field", parameters: Params(("field", "seen")), inputs: new() { ["value"] = Value(true) })
            .Link("schedule", "fired", "set", "item");
        return flow.Build();
    }

    private sealed class Source(IReadOnlyList<WorkflowDefinition> workflows) : IWorkflowSource
    {
        public Task<IReadOnlyList<WorkflowDefinition>> ListActiveAsync(CancellationToken cancellationToken) => Task.FromResult(workflows);
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
