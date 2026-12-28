namespace NodeGraph.Generators
{
    /// <summary>Everything the emitter needs, as plain equatable data (no symbols or syntax).</summary>
    internal sealed record NodeModel(
        string? Namespace,
        string ClassName,
        string FullyQualifiedName,
        bool IsTrigger,
        bool IsDynamic,
        string TypeId,
        int Version,
        string DisplayName,
        string? Category,
        string? Icon,
        string? Description,
        bool Idempotent,
        EquatableArray<PortModel> Inputs,
        EquatableArray<PortModel> Outputs,
        EquatableArray<ParameterModel> Parameters,
        EquatableArray<CredentialModel> Credentials,
        EquatableArray<DiagnosticInfo> Diagnostics)
    {
        public PortModel? Primary
        {
            get
            {
                foreach (var input in Inputs)
                {
                    if (input.Primary)
                    {
                        return input;
                    }
                }

                return null;
            }
        }

        /// <summary>The node code runs once per primary item only when the primary input is Single.</summary>
        public bool RunsPerItem => Primary is { IsMany: false };
    }

    /// <summary>Accessor shape of a partial property, so the implementation matches the declaration.</summary>
    internal sealed record AccessorShape(
        string PropertyModifiers,
        bool HasGetter,
        string GetterModifier,
        bool HasSetter,
        bool SetterIsInit,
        string SetterModifier);

    internal sealed record PortModel(
        string PropertyName,
        string PortName,
        string DisplayName,
        string? Description,
        string DeclaredType,
        string ValueType,
        bool IsMany,
        string PortTypeExpr,
        bool Required,
        bool Primary,
        bool RunOnEmpty,
        string? EditorExpr,
        string? ShowWhenExpr,
        AccessorShape Shape);

    internal sealed record ParameterModel(
        string PropertyName,
        string Name,
        string DisplayName,
        string? Description,
        string DeclaredType,
        string PortTypeExpr,
        bool Required,
        string? DefaultExpr,
        string? EditorExpr,
        string? ShowWhenExpr);

    /// <summary>A [RunListener] class, for the assembly's catalog.</summary>
    internal sealed record ListenerModel(
        string FullyQualifiedName,
        string TypeId,
        string DisplayName,
        string? Description,
        EquatableArray<DiagnosticInfo> Diagnostics);

    internal sealed record CredentialModel(
        string PropertyName,
        string Slot,
        string CredentialType,
        string ValueType,
        bool Required);
}
