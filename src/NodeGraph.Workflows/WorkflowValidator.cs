using NodeGraph.Abstractions;

namespace NodeGraph.Workflows;

public enum IssueSeverity
{
    Error,
    Warning,
}

/// <summary>A problem found in a workflow. Errors block activation and runs; warnings don't.</summary>
public sealed record ValidationIssue(IssueSeverity Severity, string Code, string Message)
{
    public string? NodeId { get; init; }

    public string? ConnectionId { get; init; }

    public string? Port { get; init; }
}

/// <summary>Checks a workflow against the registered node types (contracts design, section 5.2).</summary>
public sealed class WorkflowValidator(NodeTypeRegistry registry)
{
    public IReadOnlyList<ValidationIssue> Validate(WorkflowDefinition workflow)
    {
        var issues = new List<ValidationIssue>();
        var nodes = new Dictionary<string, (WorkflowNode Node, NodeDescriptor? Descriptor)>();
        var formInputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in workflow.Nodes)
        {
            if (!nodes.TryAdd(node.Id, (node, registry.Find(node.Type, node.TypeVersion))))
            {
                issues.Add(new(IssueSeverity.Error, "duplicate-node-id", $"Node id '{node.Id}' is used more than once.") { NodeId = node.Id });
                continue;
            }

            if (nodes[node.Id].Descriptor is null)
            {
                issues.Add(new(IssueSeverity.Error, "unknown-node-type",
                    $"Node '{node.Name}' uses '{node.Type}' v{node.TypeVersion}, which isn't installed.") { NodeId = node.Id });
            }
        }

        foreach (var group in workflow.Nodes.GroupBy(n => n.Name).Where(g => g.Count() > 1))
        {
            issues.Add(new(IssueSeverity.Error, "duplicate-node-name", $"More than one node is named '{group.Key}'.")
            {
                NodeId = group.Last().Id,
            });
        }

        var connectedInputs = new HashSet<(string Node, string Port)>();
        foreach (var connection in workflow.Connections)
        {
            ValidateConnection(connection, nodes, issues);
            connectedInputs.Add((connection.To.Node, connection.To.Port));
        }

        foreach (var (node, descriptor) in nodes.Values)
        {
            if (descriptor is null || node.Disabled)
            {
                continue;
            }

            foreach (var input in descriptor.Inputs.Where(i => i.Required))
            {
                var hasInline = node.Inputs.TryGetValue(input.Name, out var inline) && inline.IsSet;
                if (!connectedInputs.Contains((node.Id, input.Name)) && !hasInline)
                {
                    issues.Add(new(IssueSeverity.Error, "required-input",
                        $"'{node.Name}': input '{input.DisplayName}' needs a connection or a value.") { NodeId = node.Id, Port = input.Name });
                }
            }

            foreach (var parameter in descriptor.Parameters.Where(p => p.Required && p.Default is null))
            {
                if (!node.Parameters.TryGetValue(parameter.Name, out var value) || value is null)
                {
                    issues.Add(new(IssueSeverity.Error, "required-parameter",
                        $"'{node.Name}': parameter '{parameter.DisplayName}' is required.") { NodeId = node.Id, Port = parameter.Name });
                }
            }

            if (node.Type == WorkflowInputs.FormType && !node.Disabled)
            {
                var declared = WorkflowInputs.Parse(node, out var problems);
                foreach (var problem in problems)
                {
                    issues.Add(new(IssueSeverity.Error, "invalid-input", $"'{node.Name}': {problem}") { NodeId = node.Id, Port = WorkflowInputs.Parameter });
                }

                foreach (var input in declared)
                {
                    if (formInputs.TryGetValue(input.Name, out var owner))
                    {
                        issues.Add(new(IssueSeverity.Error, "invalid-input",
                            $"'{node.Name}': '{owner}' already asks for '{input.Name}'. Give this input another name.") { NodeId = node.Id, Port = WorkflowInputs.Parameter });
                    }
                    else
                    {
                        formInputs[input.Name] = node.Name;
                    }
                }
            }

            foreach (var credential in descriptor.Credentials.Where(c => c.Required))
            {
                if (!node.Credentials.TryGetValue(credential.Slot, out var id) || string.IsNullOrWhiteSpace(id))
                {
                    issues.Add(new(IssueSeverity.Error, "required-credential",
                        $"'{node.Name}': credential '{credential.Slot}' ({credential.CredentialType}) is required.") { NodeId = node.Id, Port = credential.Slot });
                }
            }
        }

        if (HasCycle(workflow))
        {
            issues.Add(new(IssueSeverity.Error, "cycle", "The workflow contains a cycle. Use Loop Over Batches for iteration."));
        }

        var hasTrigger = nodes.Values.Any(n => n.Descriptor?.Kind == NodeKind.Trigger && !n.Node.Disabled);
        if (!hasTrigger)
        {
            issues.Add(new(workflow.Active ? IssueSeverity.Error : IssueSeverity.Warning, "no-trigger",
                "The workflow has no trigger, so it can't start. Add a Manual Trigger or Schedule."));
        }

        return issues;
    }

    private static void ValidateConnection(
        WorkflowConnection connection,
        Dictionary<string, (WorkflowNode Node, NodeDescriptor? Descriptor)> nodes,
        List<ValidationIssue> issues)
    {
        if (!nodes.TryGetValue(connection.From.Node, out var from) || !nodes.TryGetValue(connection.To.Node, out var to))
        {
            issues.Add(new(IssueSeverity.Error, "dangling-connection", "A connection points to a node that doesn't exist.")
            {
                ConnectionId = connection.Id,
            });
            return;
        }

        if (from.Descriptor is null || to.Descriptor is null)
        {
            return; // Already reported as unknown-node-type.
        }

        var output = from.Descriptor.Outputs.FirstOrDefault(o => o.Name == connection.From.Port);
        var input = to.Descriptor.Inputs.FirstOrDefault(i => i.Name == connection.To.Port);
        if (output is null || input is null)
        {
            issues.Add(new(IssueSeverity.Error, "unknown-port",
                $"Connection {from.Node.Name}.{connection.From.Port} → {to.Node.Name}.{connection.To.Port} uses a port that doesn't exist.")
            {
                ConnectionId = connection.Id,
            });
            return;
        }

        if (connection.From.Node == connection.To.Node)
        {
            issues.Add(new(IssueSeverity.Error, "self-connection", $"'{from.Node.Name}' is connected to itself.") { ConnectionId = connection.Id });
            return;
        }

        var type = output.Type;
        if (connection.Field is { } field)
        {
            if (input.Implicit)
            {
                issues.Add(new(IssueSeverity.Warning, "unused-field",
                    $"'{to.Node.Name}': {input.DisplayName} only sets the order, so the field '{field}' isn't used. Connect it to another input.")
                {
                    ConnectionId = connection.Id,
                    NodeId = to.Node.Id,
                });
                return;
            }

            var problem = JsonPaths.FieldProblem(field)
                ?? (OutputFields.CanHaveFields(output.Type) ? null : $"{from.Node.Name}.{output.DisplayName} is {Describe(output.Type)}, which has no fields.");
            if (problem is not null)
            {
                issues.Add(new(IssueSeverity.Error, "invalid-field", $"'{to.Node.Name}': input '{input.DisplayName}': {problem}")
                {
                    ConnectionId = connection.Id,
                    NodeId = to.Node.Id,
                    Port = input.Name,
                });
                return;
            }

            // A field nobody described is only checked when the workflow runs.
            type = output.Fields?.FirstOrDefault(f => f.Path == field)?.Type ?? PortType.Any;
        }

        switch (PortType.Check(type, input.Type))
        {
            case ConnectionCompatibility.Incompatible:
                issues.Add(new(IssueSeverity.Error, "incompatible-types",
                    $"{from.Node.Name}.{output.DisplayName}{(connection.Field is null ? "" : $".{connection.Field}")} ({Describe(type)}) can't connect to {to.Node.Name}.{input.DisplayName} ({Describe(input.Type)}).")
                {
                    ConnectionId = connection.Id,
                });
                break;
            case ConnectionCompatibility.Warning:
                issues.Add(new(IssueSeverity.Warning, "schema-mismatch",
                    $"{from.Node.Name}.{output.DisplayName} and {to.Node.Name}.{input.DisplayName} have different object shapes.")
                {
                    ConnectionId = connection.Id,
                });
                break;
        }
    }

    private static bool HasCycle(WorkflowDefinition workflow)
    {
        var edges = workflow.Connections
            .GroupBy(c => c.From.Node)
            .ToDictionary(g => g.Key, g => g.Select(c => c.To.Node).Distinct().ToList());
        var state = new Dictionary<string, int>(); // 1 = visiting, 2 = done

        bool Visit(string node)
        {
            if (state.TryGetValue(node, out var s))
            {
                return s == 1;
            }

            state[node] = 1;
            foreach (var next in edges.GetValueOrDefault(node) ?? [])
            {
                if (Visit(next))
                {
                    return true;
                }
            }

            state[node] = 2;
            return false;
        }

        return workflow.Nodes.Any(n => Visit(n.Id));
    }

    private static string Describe(PortType type) => type.Kind switch
    {
        PortKind.List => $"list of {Describe(type.Element ?? PortType.Any)}",
        PortKind.Object when type.SchemaRef is not null => type.SchemaRef.Split('.')[^1],
        PortKind.Named => type.Id ?? "named",
        _ => type.Kind.ToString().ToLowerInvariant(),
    };
}
