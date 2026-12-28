using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NodeGraph.Generators
{
    /// <summary>
    /// Generates, for every class marked [Node]: its static NodeDescriptor, implementations of its partial
    /// port properties, and the INode binding that maps items to properties. Also emits one NodeCatalog per assembly,
    /// which lists the nodes and the classes marked [RunListener].
    /// </summary>
    [Generator(LanguageNames.CSharp)]
    public sealed class NodeGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var nodes = context.SyntaxProvider
                .ForAttributeWithMetadataName(
                    "NodeGraph.Abstractions.NodeAttribute",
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

            var listeners = context.SyntaxProvider
                .ForAttributeWithMetadataName(
                    "NodeGraph.Abstractions.RunListenerAttribute",
                    predicate: static (node, _) => node is ClassDeclarationSyntax,
                    transform: static (ctx, ct) => NodeParser.ParseListener(ctx, ct))
                .Where(static model => model is not null)
                .Select(static (model, _) => model!);

            context.RegisterSourceOutput(listeners, static (spc, listener) =>
            {
                foreach (var diagnostic in listener.Diagnostics)
                {
                    spc.ReportDiagnostic(Diagnostics.ToDiagnostic(diagnostic));
                }
            });

            var valid = nodes.Where(static n => n.Diagnostics.Count == 0).Collect();
            var validListeners = listeners.Where(static l => l.Diagnostics.Count == 0).Collect();
            context.RegisterSourceOutput(valid.Combine(validListeners), static (spc, all) =>
            {
                if (all.Left.Length == 0 && all.Right.Length == 0)
                {
                    return;
                }

                var ordered = all.Left.OrderBy(n => n.TypeId, System.StringComparer.Ordinal)
                    .ThenBy(n => n.Version)
                    .ToList();
                var orderedListeners = all.Right.OrderBy(l => l.TypeId, System.StringComparer.Ordinal).ToList();
                spc.AddSource("NodeGraph.NodeCatalog.g.cs", NodeEmitter.EmitCatalog(ordered, orderedListeners));
            });
        }
    }
}
