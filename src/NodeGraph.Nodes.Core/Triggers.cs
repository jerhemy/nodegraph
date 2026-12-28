using System.Text.Json.Nodes;
using NodeGraph.Abstractions;

namespace NodeGraph.Nodes.Core;

/// <summary>
/// Starts a run when the user clicks Run. When the workflow has Input Form nodes, Run first asks for their fields and
/// the engine fires the trigger with the values; otherwise with the test payload.
/// </summary>
[Node("core.manual-trigger", "Manual Trigger", Category = "Triggers", Icon = "play",
      Description = "Starts the workflow when you click Run in the editor or call the run API.")]
public sealed partial class ManualTrigger : TriggerBase
{
    [Parameter("Test payload", Description = "Items emitted on a manual run when the workflow has no Input Form. An array emits one item per element.")]
    public JsonNode? TestPayload { get; set; }

    // Manual runs are fired by the engine, so there is nothing to listen for.
    public override Task RunAsync(ITriggerContext context, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.Infinite, cancellationToken);
}

/// <summary>Fires on a cron schedule. Hosted by the engine's scheduler.</summary>
[Node("core.schedule", "Schedule", Category = "Triggers", Icon = "clock",
      Description = "Starts the workflow on a cron schedule.")]
public sealed partial class ScheduleTrigger : TriggerBase
{
    [Parameter("Cron expression", Required = true, Description = "Standard 5-field cron, e.g. '0 * * * *' for hourly.")]
    public string Cron { get; set; } = "0 * * * *";

    [Parameter("Timezone", Description = "IANA timezone. Defaults to the workflow's timezone.")]
    public string? Timezone { get; set; }

    [Parameter("Misfire policy")]
    public MisfirePolicy Misfire { get; set; } = MisfirePolicy.Skip;

    // Engine-hosted: the scheduler fires this trigger, so the node itself only waits.
    public override Task RunAsync(ITriggerContext context, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.Infinite, cancellationToken);
}

public enum MisfirePolicy
{
    Skip,
    CatchUp,
}

/// <summary>Fires when an HTTP request arrives at /hooks/{workflowId}/{path}. Hosted by the server.</summary>
[Node("core.webhook", "Webhook", Category = "Triggers", Icon = "webhook",
      Description = "Starts the workflow when an HTTP request arrives.")]
public sealed partial class WebhookTrigger : TriggerBase
{
    [Parameter("Path", Required = true)]
    public string Path { get; set; } = "my-hook";

    [Parameter("Method")]
    public HttpVerb Method { get; set; } = HttpVerb.Post;

    [Parameter("Respond")]
    public WebhookResponseMode Respond { get; set; } = WebhookResponseMode.Immediately;

    public override Task RunAsync(ITriggerContext context, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.Infinite, cancellationToken);
}

public enum WebhookResponseMode
{
    Immediately,
    WhenFinished,
}
