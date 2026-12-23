using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nodecraft.Generators
{
    /// <summary>Turns a [Node] class symbol into a <see cref="NodeModel"/>, collecting diagnostics.</summary>
    internal static class NodeParser
    {
        private const string Ns = "Nodecraft.Abstractions";
        private const string A = "global::Nodecraft.Abstractions.";

        private static readonly Regex TypeIdPattern =
            new("^[a-z][a-z0-9-]*(\\.[a-z0-9][a-z0-9-]*)+$", RegexOptions.CultureInvariant);

        private static readonly string[] EditorKinds =
        {
            "Auto", "Text", "Multiline", "Number", "Toggle", "Select", "KeyValue", "Json", "Code", "DateTime", "Fields",
        };

        internal static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        public static NodeModel? Parse(GeneratorAttributeSyntaxContext context, CancellationToken ct)
        {
            if (context.TargetSymbol is not INamedTypeSymbol type || context.Attributes.Length == 0)
            {
                return null;
            }

            var diagnostics = new List<DiagnosticInfo>();
            var location = type.Locations.FirstOrDefault();
            var attribute = context.Attributes[0];

            var syntax = (ClassDeclarationSyntax)context.TargetNode;
            if (!syntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.NodeMustBePartial, location, type.Name));
            }

            if (type.ContainingType is not null || type.IsGenericType || type.IsAbstract)
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedClassShape, location, type.Name));
            }

            var isAction = InheritsFrom(type, "NodeBase");
            var isTrigger = InheritsFrom(type, "TriggerBase");
            if (!isAction && !isTrigger)
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.InvalidBaseType, location, type.Name));
            }

            var typeId = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";
            var displayName = attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value as string ?? typeId : typeId;
            var version = Named<int?>(attribute, "Version") ?? 1;
            if (!TypeIdPattern.IsMatch(typeId) || version < 1)
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.InvalidTypeId, location, typeId));
            }

            var properties = type.GetMembers().OfType<IPropertySymbol>().ToList();

            // Pre-pass: parameter property name → parameter name, for [ShowWhen(nameof(Prop), ...)].
            var parameterNames = new Dictionary<string, string>();
            foreach (var property in properties)
            {
                var parameterAttribute = FindAttribute(property, "ParameterAttribute");
                if (parameterAttribute is not null)
                {
                    parameterNames[property.Name] = Named<string>(parameterAttribute, "Name") ?? Names.CamelCase(property.Name);
                }
            }

            var inputs = new List<PortModel>();
            var outputs = new List<PortModel>();
            var parameters = new List<ParameterModel>();
            var credentials = new List<CredentialModel>();

            foreach (var property in properties)
            {
                ct.ThrowIfCancellationRequested();
                var propertyLocation = property.Locations.FirstOrDefault();

                var input = FindAttribute(property, "InputAttribute");
                var output = FindAttribute(property, "OutputAttribute");
                var parameter = FindAttribute(property, "ParameterAttribute");
                var credential = FindAttribute(property, "CredentialAttribute");
                var showWhen = BuildShowWhen(property, parameterNames);
                var editorAttribute = FindAttribute(property, "EditorAttribute");

                if (input is not null || output is not null)
                {
                    if (isTrigger)
                    {
                        diagnostics.Add(Diagnostics.Create(Diagnostics.TriggerPorts, propertyLocation, type.Name));
                        continue;
                    }

                    if (property.IsStatic || !property.IsPartialDefinition || property.PartialImplementationPart is not null)
                    {
                        diagnostics.Add(Diagnostics.Create(Diagnostics.PortMustBePartial, propertyLocation, property.Name));
                        continue;
                    }

                    var portAttribute = (input ?? output)!;
                    var (portType, isMany, valueType) = MapPortType(property.Type);
                    var port = new PortModel(
                        PropertyName: property.Name,
                        PortName: Named<string>(portAttribute, "Name") ?? Names.CamelCase(property.Name),
                        DisplayName: CtorString(portAttribute) ?? Names.Humanize(property.Name),
                        Description: Named<string>(portAttribute, "Description"),
                        DeclaredType: property.Type.ToDisplayString(TypeFormat),
                        ValueType: valueType,
                        IsMany: isMany,
                        PortTypeExpr: portType,
                        Required: input is not null && (Named<bool?>(input, "Required") ?? false),
                        Primary: input is not null && (Named<bool?>(input, "Primary") ?? false),
                        RunOnEmpty: input is not null && (Named<bool?>(input, "RunOnEmpty") ?? false),
                        EditorExpr: input is not null && !isMany ? BuildEditor(property.Type, editorAttribute) : null,
                        ShowWhenExpr: showWhen,
                        Shape: GetShape(property));

                    (input is not null ? inputs : outputs).Add(port);
                    continue;
                }

                if (parameter is not null || credential is not null)
                {
                    if (property.IsStatic || property.IsPartialDefinition || property.SetMethod is null || property.SetMethod.IsInitOnly)
                    {
                        diagnostics.Add(Diagnostics.Create(Diagnostics.NeedsSetter, propertyLocation, property.Name));
                        continue;
                    }
                }

                if (parameter is not null)
                {
                    var (portType, _, _) = MapPortType(property.Type);
                    parameters.Add(new ParameterModel(
                        PropertyName: property.Name,
                        Name: parameterNames[property.Name],
                        DisplayName: CtorString(parameter) ?? Names.Humanize(property.Name),
                        Description: Named<string>(parameter, "Description"),
                        DeclaredType: property.Type.ToDisplayString(TypeFormat),
                        PortTypeExpr: portType,
                        Required: Named<bool?>(parameter, "Required") ?? false,
                        DefaultExpr: BuildDefault(property, context.SemanticModel.Compilation, ct),
                        EditorExpr: BuildEditor(property.Type, editorAttribute),
                        ShowWhenExpr: showWhen));
                }
                else if (credential is not null)
                {
                    credentials.Add(new CredentialModel(
                        PropertyName: property.Name,
                        Slot: Named<string>(credential, "Name") ?? Names.CamelCase(property.Name),
                        CredentialType: CtorString(credential) ?? "",
                        ValueType: property.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat),
                        Required: Named<bool?>(credential, "Required") ?? false));
                }
            }

            // Primary input: explicit, else the first declared input.
            var explicitPrimaries = inputs.Count(i => i.Primary);
            if (explicitPrimaries > 1)
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.MultiplePrimary, location, type.Name));
            }
            else if (explicitPrimaries == 0 && inputs.Count > 0)
            {
                inputs[0] = inputs[0] with { Primary = true };
            }

            CheckDuplicates("Input", inputs.Select(i => i.PortName), typeId, location, diagnostics);
            CheckDuplicates("Output", outputs.Select(o => o.PortName), typeId, location, diagnostics);
            CheckDuplicates("Parameter", parameters.Select(p => p.Name), typeId, location, diagnostics);
            CheckDuplicates("Credential", credentials.Select(c => c.Slot), typeId, location, diagnostics);

            var ns = type.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : null;

            return new NodeModel(
                Namespace: ns,
                ClassName: type.Name,
                FullyQualifiedName: type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                IsTrigger: isTrigger,
                IsDynamic: type.AllInterfaces.Any(i => i.Name == "IDynamicPorts" && i.ContainingNamespace.ToDisplayString() == Ns),
                TypeId: typeId,
                Version: version,
                DisplayName: displayName,
                Category: Named<string>(attribute, "Category"),
                Icon: Named<string>(attribute, "Icon"),
                Description: Named<string>(attribute, "Description"),
                Idempotent: Named<bool?>(attribute, "Idempotent") ?? true,
                Inputs: inputs.ToEquatableArray(),
                Outputs: outputs.ToEquatableArray(),
                Parameters: parameters.ToEquatableArray(),
                Credentials: credentials.ToEquatableArray(),
                Diagnostics: diagnostics.ToEquatableArray());
        }

        private static void CheckDuplicates(string kind, IEnumerable<string> names, string typeId, Location? location, List<DiagnosticInfo> diagnostics)
        {
            foreach (var duplicate in names.GroupBy(n => n).Where(g => g.Count() > 1))
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.DuplicateName, location, kind, duplicate.Key, typeId));
            }
        }

        /// <summary>Returns the PortType C# expression, whether this is an Items&lt;T&gt; (Many) port, and the value type.</summary>
        private static (string PortTypeExpr, bool IsMany, string ValueType) MapPortType(ITypeSymbol type)
        {
            var unwrapped = Unwrap(type);
            if (unwrapped is INamedTypeSymbol { IsGenericType: true } named
                && named.ConstructedFrom.Name == "Items"
                && named.ContainingNamespace.ToDisplayString() == Ns)
            {
                var element = named.TypeArguments[0];
                return (MapItemType(element), true, element.ToDisplayString(TypeFormat));
            }

            return (MapItemType(type), false, type.ToDisplayString(TypeFormat));
        }

        private static string MapItemType(ITypeSymbol type)
        {
            type = Unwrap(type);

            var portTypeAttribute = FindAttribute(type, "PortTypeAttribute");
            if (portTypeAttribute is not null)
            {
                return $"{A}PortType.Named({Names.Literal(CtorString(portTypeAttribute) ?? type.Name)})";
            }

            switch (type.SpecialType)
            {
                case SpecialType.System_String:
                case SpecialType.System_Char:
                    return $"{A}PortType.String";
                case SpecialType.System_Byte:
                case SpecialType.System_SByte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                    return $"{A}PortType.Integer";
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                case SpecialType.System_Decimal:
                    return $"{A}PortType.Number";
                case SpecialType.System_Boolean:
                    return $"{A}PortType.Boolean";
                case SpecialType.System_DateTime:
                    return $"{A}PortType.DateTime";
                case SpecialType.System_Object:
                    return $"{A}PortType.Json";
            }

            if (type.TypeKind == TypeKind.Enum)
            {
                return $"{A}PortType.String";
            }

            if (type is IArrayTypeSymbol array)
            {
                return $"{A}PortType.ListOf({MapItemType(array.ElementType)})";
            }

            var fullName = type.OriginalDefinition.ToDisplayString();
            switch (fullName)
            {
                case "System.DateTimeOffset":
                case "System.DateOnly":
                case "System.TimeOnly":
                    return $"{A}PortType.DateTime";
                case "System.TimeSpan":
                    return $"{A}PortType.Duration";
                case "System.Text.Json.Nodes.JsonNode":
                case "System.Text.Json.Nodes.JsonValue":
                case "System.Text.Json.Nodes.JsonArray":
                case "System.Text.Json.JsonElement":
                    return $"{A}PortType.Json";
                case "System.Text.Json.Nodes.JsonObject":
                    return $"{A}PortType.ObjectOf()";
                case "Nodecraft.Abstractions.BlobRef":
                    return $"{A}PortType.Binary";
            }

            if (type is INamedTypeSymbol { IsGenericType: true } generic)
            {
                var definition = generic.ConstructedFrom.ToDisplayString();
                if (IsDictionary(definition))
                {
                    return $"{A}PortType.ObjectOf()";
                }

                if (IsSequence(definition))
                {
                    return $"{A}PortType.ListOf({MapItemType(generic.TypeArguments[0])})";
                }
            }

            // Any other class/struct/record: an object described by its CLR type (schema generation is a TODO).
            return $"{A}PortType.ObjectOf({Names.Literal(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString())})";
        }

        private static bool IsDictionary(string definition) =>
            definition.StartsWith("System.Collections.Generic.IDictionary<", System.StringComparison.Ordinal)
            || definition.StartsWith("System.Collections.Generic.IReadOnlyDictionary<", System.StringComparison.Ordinal)
            || definition.StartsWith("System.Collections.Generic.Dictionary<", System.StringComparison.Ordinal);

        private static bool IsSequence(string definition) =>
            definition.StartsWith("System.Collections.Generic.IEnumerable<", System.StringComparison.Ordinal)
            || definition.StartsWith("System.Collections.Generic.IReadOnlyList<", System.StringComparison.Ordinal)
            || definition.StartsWith("System.Collections.Generic.IReadOnlyCollection<", System.StringComparison.Ordinal)
            || definition.StartsWith("System.Collections.Generic.IList<", System.StringComparison.Ordinal)
            || definition.StartsWith("System.Collections.Generic.ICollection<", System.StringComparison.Ordinal)
            || definition.StartsWith("System.Collections.Generic.List<", System.StringComparison.Ordinal)
            || definition.StartsWith("System.Collections.Immutable.ImmutableArray<", System.StringComparison.Ordinal);

        private static ITypeSymbol Unwrap(ITypeSymbol type) =>
            type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                ? nullable.TypeArguments[0]
                : type;

        private static string? BuildEditor(ITypeSymbol type, AttributeData? editorAttribute)
        {
            var kind = "Auto";
            string? language = null;
            if (editorAttribute is not null && editorAttribute.ConstructorArguments.Length > 0
                && editorAttribute.ConstructorArguments[0].Value is int k && k >= 0 && k < EditorKinds.Length)
            {
                kind = EditorKinds[k];
                language = Named<string>(editorAttribute, "Language");
            }

            var unwrapped = Unwrap(type);
            string? options = null;
            if (unwrapped.TypeKind == TypeKind.Enum)
            {
                var names = unwrapped.GetMembers().OfType<IFieldSymbol>()
                    .Where(f => f.HasConstantValue)
                    .Select(f => Names.Literal(Names.CamelCase(f.Name)));
                options = $"new string[] {{ {string.Join(", ", names)} }}";
            }

            if (kind == "Auto")
            {
                kind = InferEditor(unwrapped);
                if (kind is null)
                {
                    return null;
                }
            }

            var sb = new StringBuilder($"new {A}EditorHint({A}EditorKind.{kind})");
            var inits = new List<string>();
            if (language is not null)
            {
                inits.Add($"Language = {Names.Literal(language)}");
            }

            if (options is not null)
            {
                inits.Add($"Options = {options}");
            }

            if (inits.Count > 0)
            {
                sb.Append(" { ").Append(string.Join(", ", inits)).Append(" }");
            }

            return sb.ToString();
        }

        private static string? InferEditor(ITypeSymbol type)
        {
            if (type.TypeKind == TypeKind.Enum)
            {
                return "Select";
            }

            var portType = MapItemType(type);
            if (portType.EndsWith(".Boolean", System.StringComparison.Ordinal)) return "Toggle";
            if (portType.EndsWith(".Integer", System.StringComparison.Ordinal) || portType.EndsWith(".Number", System.StringComparison.Ordinal)) return "Number";
            if (portType.EndsWith(".DateTime", System.StringComparison.Ordinal)) return "DateTime";
            if (portType.EndsWith(".String", System.StringComparison.Ordinal) || portType.EndsWith(".Duration", System.StringComparison.Ordinal)) return "Text";
            if (portType.EndsWith(".Binary", System.StringComparison.Ordinal)) return null;
            if (type is INamedTypeSymbol { IsGenericType: true } g && IsDictionary(g.ConstructedFrom.ToDisplayString())) return "KeyValue";
            return "Json";
        }

        private static string? BuildShowWhen(IPropertySymbol property, Dictionary<string, string> parameterNames)
        {
            var attribute = FindAttribute(property, "ShowWhenAttribute");
            if (attribute is null || attribute.ConstructorArguments.Length == 0)
            {
                return null;
            }

            var raw = attribute.ConstructorArguments[0].Value as string ?? "";
            var parameter = parameterNames.TryGetValue(raw, out var mapped) ? mapped : raw;

            var values = new List<string>();
            if (attribute.ConstructorArguments.Length > 1 && attribute.ConstructorArguments[1].Kind == TypedConstantKind.Array)
            {
                foreach (var value in attribute.ConstructorArguments[1].Values)
                {
                    values.Add(Names.Literal(ConstantToString(value.Type, value.Value)));
                }
            }

            return $"new {A}ShowWhenCondition({Names.Literal(parameter)}, new string[] {{ {string.Join(", ", values)} }})";
        }

        /// <summary>The JSON-facing string form of a constant (enum members camelCased, like the enum converter).</summary>
        private static string ConstantToString(ITypeSymbol? type, object? value)
        {
            if (type is { TypeKind: TypeKind.Enum })
            {
                var member = type.GetMembers().OfType<IFieldSymbol>()
                    .FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, value));
                if (member is not null)
                {
                    return Names.CamelCase(member.Name);
                }
            }

            return value switch
            {
                null => "null",
                bool b => b ? "true" : "false",
                System.IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? "",
            };
        }

        private static string? BuildDefault(IPropertySymbol property, Compilation compilation, CancellationToken ct)
        {
            foreach (var reference in property.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(ct) is not PropertyDeclarationSyntax { Initializer: { } initializer })
                {
                    continue;
                }

                var model = compilation.GetSemanticModel(initializer.SyntaxTree);
                var constant = model.GetConstantValue(initializer.Value, ct);
                if (!constant.HasValue || constant.Value is null)
                {
                    return null;
                }

                var type = Unwrap(property.Type);
                if (type.TypeKind == TypeKind.Enum || constant.Value is string or char)
                {
                    return $"global::System.Text.Json.Nodes.JsonValue.Create({Names.Literal(ConstantToString(type, constant.Value))})";
                }

                if (constant.Value is bool b)
                {
                    return $"global::System.Text.Json.Nodes.JsonValue.Create({(b ? "true" : "false")})";
                }

                var literal = SymbolDisplay.FormatPrimitive(constant.Value, quoteStrings: false, useHexadecimalNumbers: false);
                var suffix = constant.Value switch
                {
                    float => "f",
                    decimal => "m",
                    long => "L",
                    ulong => "UL",
                    uint => "U",
                    _ => "",
                };
                return $"global::System.Text.Json.Nodes.JsonValue.Create({literal}{suffix})";
            }

            return null;
        }

        private static AccessorShape GetShape(IPropertySymbol property)
        {
            var modifiers = Accessibility(property.DeclaredAccessibility);
            if (property.IsRequired)
            {
                modifiers += " required";
            }

            string AccessorModifier(IMethodSymbol? accessor) =>
                accessor is null || accessor.DeclaredAccessibility == property.DeclaredAccessibility
                    ? ""
                    : Accessibility(accessor.DeclaredAccessibility) + " ";

            return new AccessorShape(
                PropertyModifiers: modifiers,
                HasGetter: property.GetMethod is not null,
                GetterModifier: AccessorModifier(property.GetMethod),
                HasSetter: property.SetMethod is not null,
                SetterIsInit: property.SetMethod?.IsInitOnly ?? false,
                SetterModifier: AccessorModifier(property.SetMethod));
        }

        private static string Accessibility(Accessibility accessibility) => accessibility switch
        {
            Microsoft.CodeAnalysis.Accessibility.Public => "public",
            Microsoft.CodeAnalysis.Accessibility.Internal => "internal",
            Microsoft.CodeAnalysis.Accessibility.Protected => "protected",
            Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => "protected internal",
            Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => "private protected",
            _ => "private",
        };

        /// <summary>Turns a [RunListener] class symbol into a <see cref="ListenerModel"/>, collecting diagnostics.</summary>
        public static ListenerModel? ParseListener(GeneratorAttributeSyntaxContext context, CancellationToken ct)
        {
            if (context.TargetSymbol is not INamedTypeSymbol type || context.Attributes.Length == 0)
            {
                return null;
            }

            ct.ThrowIfCancellationRequested();
            var diagnostics = new List<DiagnosticInfo>();
            var location = type.Locations.FirstOrDefault();
            var attribute = context.Attributes[0];

            var listens = type.AllInterfaces.Any(i => i.Name == "IRunListener" && i.ContainingNamespace.ToDisplayString() == Ns);
            if (!listens || type.ContainingType is not null || type.IsGenericType || type.IsAbstract)
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.ListenerShape, location, type.Name));
            }

            var typeId = CtorString(attribute) ?? "";
            var displayName = attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value as string ?? typeId : typeId;
            if (!TypeIdPattern.IsMatch(typeId))
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.InvalidListenerId, location, typeId));
            }

            return new ListenerModel(
                FullyQualifiedName: type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                TypeId: typeId,
                DisplayName: displayName,
                Description: Named<string>(attribute, "Description"),
                Diagnostics: diagnostics.ToEquatableArray());
        }

        private static bool InheritsFrom(INamedTypeSymbol type, string baseName)
        {
            for (var current = type.BaseType; current is not null; current = current.BaseType)
            {
                if (current.Name == baseName && current.ContainingNamespace.ToDisplayString() == Ns)
                {
                    return true;
                }
            }

            return false;
        }

        private static AttributeData? FindAttribute(ISymbol symbol, string name) =>
            symbol.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass is { } c && c.Name == name && c.ContainingNamespace.ToDisplayString() == Ns);

        private static string? CtorString(AttributeData attribute) =>
            attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;

        private static T? Named<T>(AttributeData attribute, string name)
        {
            foreach (var pair in attribute.NamedArguments)
            {
                if (pair.Key == name && pair.Value.Value is T value)
                {
                    return value;
                }
            }

            return default;
        }
    }
}
