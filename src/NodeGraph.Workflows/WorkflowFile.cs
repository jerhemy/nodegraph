using System.Text.Json.Nodes;

namespace NodeGraph.Workflows;

/// <summary>How a workflow that wasn't made in this editor got here.</summary>
public enum WorkflowOriginKind
{
    /// <summary>Imported from a workflow file.</summary>
    Import,

    /// <summary>Written by a program (an assistant's draft) and handed over to be looked at.</summary>
    Draft,
}

/// <summary>
/// Where a workflow came from when it wasn't made here. Set once, when the workflow is created by an import, and kept
/// across saves; a workflow made in the editor has none.
/// </summary>
public sealed record WorkflowOrigin
{
    public WorkflowOriginKind Kind { get; init; }

    /// <summary>Who handed it over, e.g. "Cortex"; empty for a file the user imported.</summary>
    public string? By { get; init; }

    public DateTimeOffset At { get; init; }

    /// <summary>A line about it, e.g. what the draft was asked to do.</summary>
    public string? Note { get; init; }
}

/// <summary>
/// One workflow as a file, to carry it to another NodeGraph. It holds the graph and what it needs, never a
/// credential's id or secret, and never plugin code.
/// </summary>
public sealed record WorkflowFile
{
    public const string FormatName = "nodegraph.workflow";

    /// <summary>What files exported before the rename say; they import the same.</summary>
    public const string LegacyFormatName = "nodecraft.workflow";

    public const int CurrentVersion = 1;

    public string Format { get; init; } = "";

    public int FormatVersion { get; init; }

    public DateTimeOffset? ExportedAt { get; init; }

    public WorkflowFileBody? Workflow { get; init; }

    /// <summary>Every node type the workflow uses, with the plugin that provided it where it was exported.</summary>
    public IReadOnlyList<WorkflowFileNodeType> Requires { get; init; } = [];

    /// <summary>The credentials its nodes had picked: their kind and name only, so the importer can pick their own.</summary>
    public IReadOnlyList<WorkflowFileCredential> Credentials { get; init; } = [];

    /// <summary>Other programs' own additions, keyed by program. NodeGraph carries them in the file and ignores them.</summary>
    public JsonObject? Extensions { get; init; }
}

/// <summary>The part of a <see cref="WorkflowDefinition"/> that travels: no id, revision or active switch.</summary>
public sealed record WorkflowFileBody
{
    public string Name { get; init; } = "Untitled workflow";

    public WorkflowSettings Settings { get; init; } = new();

    public IReadOnlyList<WorkflowNode> Nodes { get; init; } = [];

    public IReadOnlyList<WorkflowConnection> Connections { get; init; } = [];
}

/// <param name="Plugin">The plugin that provided it; null for a built-in node.</param>
public sealed record WorkflowFileNodeType(string Type, int TypeVersion, string? Plugin = null, string? PluginVersion = null);

/// <param name="Node">The node's id in the file.</param>
/// <param name="Type">The credential type, e.g. <c>ssh.login</c>.</param>
/// <param name="Label">The name the credential had where the file was exported.</param>
public sealed record WorkflowFileCredential(string Node, string Slot, string Type, string? Label = null);
