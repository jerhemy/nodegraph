using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nodecraft.Generators
{
    /// <summary>
    /// Generates, for every class marked [Node]: its static NodeDescriptor, implementations of its partial
    /// port properties, and the INode binding that maps items to properties. Also emits one NodeCatalog per assembly.
    /// </summary>
    [Generator(LanguageNames.CSharp)]
    public sealed class NodeGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var nodes = context.SyntaxProvider
                .ForAttributeWithMetadataName(
                    "Nodecraft.Abstractions.NodeAttribute",
                    predicate: static (node, _) => node is ClassDeclarationSyntax,
                    transform: static (ctx, ct) => NodeParser.Parse(ctx, ct))
                .Where(static model => model is not null)
                .Select(static (model, _) => model!);

            context.RegisterSourceOutput(nodes, static (spc, node) =>
            {
                foreach (var diagnostic in node.Diagnostics)
                {
                    spc.ReportDiagnostic(Diagnostics.ToDiagnostic(diagnostic));
                }

                if (node.Diagnostics.Count > 0)
                {
                    return;
                }

                var hint = node.FullyQualifiedName.Replace("global::", "") + ".Node.g.cs";
                spc.AddSource(hint, NodeEmitter.EmitNode(node));
            });

            var valid = nodes.Where(static n => n.Diagnostics.Count == 0).Collect();
            context.RegisterSourceOutput(valid, static (spc, all) =>
            {
                if (all.Length == 0)
                {
                    return;
                }

                var ordered = all.OrderBy(n => n.TypeId, System.StringComparer.Ordinal)
                    .ThenBy(n => n.Version)
                    .ToList();
                spc.AddSource("Nodecraft.NodeCatalog.g.cs", NodeEmitter.EmitCatalog(ordered));
            });
        }
    }
}
