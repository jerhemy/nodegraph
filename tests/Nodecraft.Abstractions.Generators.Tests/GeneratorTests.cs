using System.Collections.Immutable;
using Nodecraft.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Nodecraft.Abstractions.Generators.Tests;

public class GeneratorTests
{
    private const string Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Nodecraft.Abstractions;
        namespace Plugin;

        """;

    private const string Execute =
        "public override ValueTask ExecuteAsync(INodeContext c, CancellationToken ct) => ValueTask.CompletedTask;";

    [Fact]
    public void Valid_node_generates_and_compiles_cleanly()
    {
        var result = Run($$"""
            [Node("plugin.echo", "Echo")]
            public sealed partial class EchoNode : NodeBase
            {
                [Input(Required = true)] public partial string Text { get; set; }
                [Output] public partial string Echo { get; private set; }
                {{Execute}}
            }
            """);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        Assert.Contains(result.GeneratedFiles, f => f.EndsWith("Plugin.EchoNode.Node.g.cs", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedFiles, f => f.EndsWith("Nodecraft.NodeCatalog.g.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DN0001", """
        [Node("plugin.a", "A")]
        public sealed class A : NodeBase { EXECUTE }
        """)]
    [InlineData("DN0002", """
        [Node("plugin.a", "A")]
        public sealed partial class A { }
        """)]
    [InlineData("DN0003", """
        [Node("plugin.a", "A")]
        public sealed partial class A : NodeBase
        {
            [Input] public string Text { get; set; } = "";
            EXECUTE
        }
        """)]
    [InlineData("DN0004", """
        [Node("plugin.a", "A")]
        public sealed partial class A : NodeBase
        {
            [Input] public partial string Text { get; set; }
            [Input(Name = "text")] public partial string Other { get; set; }
            EXECUTE
        }
        """)]
    [InlineData("DN0005", """
        [Node("plugin.a", "A")]
        public sealed partial class A : NodeBase
        {
            [Input(Primary = true)] public partial string X { get; set; }
            [Input(Primary = true)] public partial string Y { get; set; }
            EXECUTE
        }
        """)]
    [InlineData("DN0006", """
        [Node("Not Valid", "A")]
        public sealed partial class A : NodeBase { EXECUTE }
        """)]
    [InlineData("DN0007", """
        [Node("plugin.a", "A")]
        public abstract partial class A : NodeBase { }
        """)]
    [InlineData("DN0008", """
        [Node("plugin.t", "T")]
        public sealed partial class T : TriggerBase
        {
            [Input] public partial string X { get; set; }
            public override Task RunAsync(ITriggerContext c, CancellationToken ct) => Task.CompletedTask;
        }
        """)]
    [InlineData("DN0009", """
        [Node("plugin.a", "A")]
        public sealed partial class A : NodeBase
        {
            [Parameter] public int Size { get; init; }
            EXECUTE
        }
        """)]
    public void Invalid_nodes_report_diagnostics(string id, string source)
    {
        var result = Run(source.Replace("EXECUTE", Execute));

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == id);
    }

    private sealed record Result(
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        IReadOnlyList<Diagnostic> CompilationErrors,
        IReadOnlyList<string> GeneratedFiles);

    private static Result Run(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "Plugin",
            [CSharpSyntaxTree.ParseText(Usings + source, parseOptions)],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create([new NodeGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        var files = driver.GetRunResult().GeneratedTrees.Select(t => t.FilePath).ToList();
        return new Result(diagnostics, errors, files);
    }

    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
    {
        var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        return trusted
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(NodeBase).Assembly.Location))
            .ToList();
    });
}
