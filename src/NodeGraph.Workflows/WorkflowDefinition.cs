using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace NodeGraph.Workflows;

/// <summary>The saved graph: node instances, their configuration, and the connections between ports.</summary>
public sealed record WorkflowDefinition
{
    public string Id { get; init; } = "";

    public string Name { get; init; } = "Untitled workflow";

    /// <summary>Incremented on every save; used for optimistic concurrency.</summary>
    public int Revision { get; init; }

    public bool Active { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Where it came from when it wasn't made here (an import, a draft); set at creation, kept across saves.</summary>
    public WorkflowOrigin? Origin { get; init; }

    public WorkflowSettings Settings { get; init; } = new();

    public IReadOnlyList<WorkflowNode> Nodes { get; init; } = [];

    public IReadOnlyList<WorkflowConnection> Connections { get; init; } = [];
}

public sealed record WorkflowSettings
{
    public string? Timezone { get; init; }

    public int MaxConcurrentRuns { get; init; } = 1;

    public ConcurrentRunPolicy OnConcurrentRun { get; init; } = ConcurrentRunPolicy.Queue;

    public string? ErrorWorkflowId { get; init; }

    public SaveExecutionData SaveExecutionData { get; init; } = SaveExecutionData.All;
}

public enum ConcurrentRunPolicy
{
    Queue,
    Skip,
    Allow,
}

public enum SaveExecutionData
{
    All,
    ErrorsOnly,
    None,
}

public sealed record WorkflowNode
{
    public string Id { get; init; } = "";

    public string Type { get; init; } = "";

    public int TypeVersion { get; init; } = 1;

    /// <summary>User-facing name, unique within the workflow (used by $('Name') in expressions).</summary>
    public string Name { get; init; } = "";

    /// <summary>Canvas position [x, y].</summary>
    public double[] Position { get; init; } = [0, 0];

    public Dictionary<string, JsonNode?> Parameters { get; init; } = [];

    /// <summary>Inline values for unconnected inputs.</summary>
    public Dictionary<string, InputValue> Inputs { get; init; } = [];

    /// <summary>Credential slot → credential id.</summary>
    public Dictionary<string, string> Credentials { get; init; } = [];

    public NodeSettings Settings { get; init; } = new();

    public NodePolicy? Policy { get; init; }

    public Placement? Placement { get; init; }

    public bool Disabled { get; init; }

    public string? Notes { get; init; }
}

/// <summary>A literal value or an expression (e.g. <c>{{ $json.price * 1.1 }}</c>) for an unconnected input.</summary>
public sealed record InputValue
{
    public JsonNode? Value { get; init; }

    public string? Expression { get; init; }

    [JsonIgnore]
    public bool IsSet => Expression is not null || Value is not null;
}

public sealed record NodeSettings
{
    public bool ExecuteOnce { get; init; }

    public bool AlwaysOutputData { get; init; }
}

public sealed record NodePolicy
{
    public RetryPolicy? Retry { get; init; }

    public int? TimeoutMs { get; init; }

    public OnErrorPolicy OnError { get; init; } = OnErrorPolicy.Fail;
}

public sealed record RetryPolicy(int Max = 3, BackoffKind Backoff = BackoffKind.Exponential, int DelayMs = 1000);

public enum BackoffKind
{
    Fixed,
    Exponential,
}

public enum OnErrorPolicy
{
    Fail,
    Continue,
    Route,
}

public sealed record Placement
{
    public PlacementStrategy Strategy { get; init; } = PlacementStrategy.Local;

    public string? Agent { get; init; }

    public Dictionary<string, string> Require { get; init; } = [];

    public Dictionary<string, string> Prefer { get; init; } = [];

    public int? ChunkSize { get; init; }
}

public enum PlacementStrategy
{
    Local,
    Any,
    LeastLoaded,
    Pinned,
    Spread,
}

public sealed record WorkflowConnection(string Id, PortRef From, PortRef To)
{
    /// <summary>
    /// The one field of each item to pass on, e.g. <c>body.host</c> or <c>items[0].id</c>; null passes the whole item.
    /// Expressions on the receiving node still see the whole item as <c>$json</c>.
    /// </summary>
    public string? Field { get; init; }
}

public sealed record PortRef(string Node, string Port);
