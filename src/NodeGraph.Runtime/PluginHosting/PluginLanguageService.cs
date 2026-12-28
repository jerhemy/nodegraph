using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.QuickInfo;
using Microsoft.CodeAnalysis.Tags;
using Microsoft.CodeAnalysis.Text;

namespace NodeGraph.Runtime.Plugins;

/// <summary>A compiler error or warning in the editor's text, with its span (0-based offsets, 1-based lines and columns).</summary>
public sealed record CodeDiagnostic(
    string Severity, string? Code, string Message, int Start, int Length, int Line, int Column, int EndLine, int EndColumn);

/// <summary>One completion: <see cref="InsertText"/> replaces the list's span.</summary>
public sealed record CodeCompletionItem(string Label, string Kind, string? Detail, string FilterText, string SortText, string InsertText);

/// <summary>Completions at a position, all replacing the same span (the word being typed).</summary>
public sealed record CodeCompletions(int Start, int Length, IReadOnlyList<CodeCompletionItem> Items);

/// <summary>What the symbol under the pointer is, with its documentation.</summary>
public sealed record CodeHover(string Text, int Start, int Length);

/// <summary>
/// Understands single-file plugins as NodeGraph builds them, without building them: errors and warnings as you type
/// (including the node generator's DN diagnostics), completion and hover. It compiles against this app's own
/// NodeGraph SDK and source generator, the .NET reference assemblies, and the NuGet packages of the plugin's last
/// build, which is what IDEs can't find for a lone plugin file.
/// </summary>
/// <remarks>Requests are served one at a time; each plugin keeps its compilation so the next request is incremental.</remarks>
public sealed class PluginLanguageService : IDisposable
{
    /// <summary>The usings every file-based app gets (Microsoft.NET.Sdk's implicit usings).</summary>
    private const string ImplicitUsings = """
        global using global::System;
        global using global::System.Collections.Generic;
        global using global::System.IO;
        global using global::System.Linq;
        global using global::System.Net.Http;
        global using global::System.Threading;
        global using global::System.Threading.Tasks;
        """;

    private const int MaxCompletions = 4000;

    private static readonly CSharpParseOptions ParseOptions = new CSharpParseOptions(LanguageVersion.Preview)
        .WithFeatures([new KeyValuePair<string, string>("FileBasedProgram", "true")]);

    private static readonly CSharpCompilationOptions CompilationOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        .WithNullableContextOptions(NullableContextOptions.Enable)
        .WithAllowUnsafe(true)
        .WithWarningLevel(10)
        .WithSpecificDiagnosticOptions([new KeyValuePair<string, ReportDiagnostic>("CS1591", ReportDiagnostic.Suppress)]);

    private readonly PluginSdk _sdk;
    private readonly Func<string, PluginLibraries> _libraries;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, PluginState> _plugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime Written, MetadataReference Reference)> _referenceCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<IReadOnlyList<MetadataReference>> _hostReferences;
    private readonly Lazy<AnalyzerFileReference?> _generator;
    private readonly AdhocWorkspace _workspace = new(MefHostServices.DefaultHost);

    /// <param name="sdk">This app's SDK: the NodeGraph.Abstractions it compiles against, and its source generator.</param>
    /// <param name="libraries">For a plugin name, the packages its last build resolved and where their DLLs are.</param>
    public PluginLanguageService(PluginSdk sdk, Func<string, PluginLibraries> libraries)
    {
        _sdk = sdk;
        _libraries = libraries;
        _hostReferences = new Lazy<IReadOnlyList<MetadataReference>>(HostReferences);
        _generator = new Lazy<AnalyzerFileReference?>(() =>
            File.Exists(sdk.GeneratorPath) ? new AnalyzerFileReference(sdk.GeneratorPath, GeneratorLoader.Instance) : null);
    }

    /// <summary>Errors and warnings in <paramref name="text"/>, errors first, then by position.</summary>
    public async Task<IReadOnlyList<CodeDiagnostic>> DiagnosticsAsync(string name, string text, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = State(name);
            var sourceText = SourceText.From(text);
            var tree = CSharpSyntaxTree.ParseText(sourceText, ParseOptions, path: name + ".cs", cancellationToken: cancellationToken);
            state.Compilation = state.Compilation.ReplaceSyntaxTree(state.Tree, tree);
            state.Tree = tree;

            var generators = _generator.Value?.GetGenerators(LanguageNames.CSharp) ?? [];
            state.Driver ??= CSharpGeneratorDriver.Create(generators, parseOptions: ParseOptions);
            state.Driver = state.Driver.RunGeneratorsAndUpdateCompilation(state.Compilation, out var generated, out var generatorDiagnostics, cancellationToken);

            var results = new List<CodeDiagnostic>();
            foreach (var diagnostic in generated.GetDiagnostics(cancellationToken).Concat(generatorDiagnostics))
            {
                if (diagnostic.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning) || diagnostic.IsSuppressed)
                {
                    continue;
                }

                if (diagnostic.Location.SourceTree is { FilePath: "ImplicitUsings.g.cs" })
                {
                    continue;
                }

                // Problems inside generated code are reported against the plugin's first line: the cause is in the plugin.
                var location = diagnostic.Location.SourceTree == tree ? diagnostic.Location.SourceSpan : new TextSpan(0, 0);

                results.Add(Diagnostic(sourceText, location, diagnostic.Severity == DiagnosticSeverity.Error ? "error" : "warning",
                    diagnostic.Id, diagnostic.GetMessage()));
            }

            results.AddRange(DirectiveDiagnostics(name, text, sourceText, state.Libraries));
            return results
                .DistinctBy(d => (d.Code, d.Start, d.Length, d.Message))
                .OrderBy(d => d.Severity == "error" ? 0 : 1).ThenBy(d => d.Start)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Completions at <paramref name="position"/>, or null where there are none.</summary>
    public async Task<CodeCompletions?> CompletionsAsync(string name, string text, int position, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = Document(name, text);
            position = Math.Clamp(position, 0, text.Length);
            if (CompletionService.GetService(document) is not { } service)
            {
                return null;
            }

            var list = await service.GetCompletionsAsync(document, position, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (list.ItemsList.Count == 0)
            {
                return null;
            }

            var items = list.ItemsList
                .Where(i => !i.Tags.Contains(WellKnownTags.Warning))
                .OrderBy(i => i.SortText, StringComparer.OrdinalIgnoreCase)
                .Take(MaxCompletions)
                .Select(i => new CodeCompletionItem(
                    i.DisplayTextPrefix + i.DisplayText + i.DisplayTextSuffix,
                    Kind(i.Tags),
                    i.InlineDescription is { Length: > 0 } inline ? inline : null,
                    i.FilterText,
                    i.SortText,
                    i.Properties.TryGetValue("InsertionText", out var insertion) && !string.IsNullOrEmpty(insertion) ? insertion : i.DisplayText))
                .ToList();
            return new CodeCompletions(list.Span.Start, list.Span.Length, items);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The signature and documentation of what's at <paramref name="position"/>, or null.</summary>
    public async Task<CodeHover?> HoverAsync(string name, string text, int position, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = Document(name, text);
            if (position < 0 || position > text.Length || QuickInfoService.GetService(document) is not { } service)
            {
                return null;
            }

            var info = await service.GetQuickInfoAsync(document, position, cancellationToken).ConfigureAwait(false);
            if (info is null || info.Sections.Length == 0)
            {
                return null;
            }

            // The signature first, then its documentation and the rest, each its own paragraph.
            var sections = info.Sections
                .OrderBy(s => s.Kind == QuickInfoSectionKinds.Description ? 0 : s.Kind == QuickInfoSectionKinds.DocumentationComments ? 1 : 2)
                .Select(s => s.Text.Trim())
                .Where(s => s.Length > 0);
            var hover = string.Join("\n\n", sections);
            return hover.Length == 0 ? null : new CodeHover(hover, info.Span.Start, info.Span.Length);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets a plugin's compilation, e.g. after a build brings new packages.</summary>
    public void Invalidate(string name)
    {
        _gate.Wait();
        try
        {
            if (_plugins.Remove(name, out var state))
            {
                _workspace.TryApplyChanges(_workspace.CurrentSolution.RemoveProject(state.ProjectId));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _workspace.Dispose();
        _gate.Dispose();
    }

    private PluginState State(string name)
    {
        var libraries = _libraries(name);
        if (_plugins.TryGetValue(name, out var state) && state.Libraries.Key == libraries.Key)
        {
            return state;
        }

        if (state is not null)
        {
            _workspace.TryApplyChanges(_workspace.CurrentSolution.RemoveProject(state.ProjectId));
        }

        var references = _hostReferences.Value.Concat(libraries.Assemblies.Select(Reference).OfType<MetadataReference>()).ToList();
        var usings = CSharpSyntaxTree.ParseText(ImplicitUsings, ParseOptions, path: "ImplicitUsings.g.cs");
        var tree = CSharpSyntaxTree.ParseText("", ParseOptions, path: name + ".cs");
        var compilation = CSharpCompilation.Create("NodeGraph.Plugin." + name, [usings, tree], references, CompilationOptions);

        // The workspace project serves completion and hover; it runs the generator itself.
        var projectId = ProjectId.CreateNewId(name);
        var documentId = DocumentId.CreateNewId(projectId, name + ".cs");
        var solution = _workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), name, "NodeGraph.Plugin." + name, LanguageNames.CSharp,
                compilationOptions: CompilationOptions, parseOptions: ParseOptions, metadataReferences: references,
                analyzerReferences: _generator.Value is { } generator ? [generator] : []))
            .AddDocument(DocumentId.CreateNewId(projectId, "ImplicitUsings.g.cs"), "ImplicitUsings.g.cs", SourceText.From(ImplicitUsings))
            .AddDocument(documentId, name + ".cs", SourceText.From(""), filePath: name + ".cs");
        _workspace.TryApplyChanges(solution);

        state = new PluginState(projectId, documentId, libraries, compilation, tree);
        _plugins[name] = state;
        return state;
    }

    /// <summary>The plugin's document holding <paramref name="text"/>; the workspace keeps it so the next request is incremental.</summary>
    private Document Document(string name, string text)
    {
        var state = State(name);
        var solution = _workspace.CurrentSolution.WithDocumentText(state.DocumentId, SourceText.From(text));
        if (_workspace.TryApplyChanges(solution))
        {
            solution = _workspace.CurrentSolution;
        }

        return solution.GetDocument(state.DocumentId)!;
    }

    /// <summary>Directive problems (as NodeGraph's build reports them), and packages the editor can't see yet.</summary>
    private IEnumerable<CodeDiagnostic> DirectiveDiagnostics(string name, string text, SourceText sourceText, PluginLibraries libraries)
    {
        var source = PluginSource.Parse(PluginSource.IsValidName(name) ? name : "plugin", name + ".cs", text);
        foreach (var problem in source.Problems.Where(p => p.Line is not null))
        {
            yield return LineDiagnostic(sourceText, problem.Line!.Value, "error", "DN9000", problem.Message);
        }

        var lines = text.Split('\n');
        int LineOf(string prefix) => Array.FindIndex(lines, l => l.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) + 1;

        if (source.SdkVersion is { } wanted && !_sdk.IsCompatible(wanted) && LineOf("#:package " + PluginSource.SdkPackage) is > 0 and var sdkLine)
        {
            yield return LineDiagnostic(sourceText, sdkLine, "error", "DN9000",
                $"Written for NodeGraph SDK {wanted}, but this NodeGraph has SDK {_sdk.SdkVersion}.");
        }

        foreach (var package in source.Packages)
        {
            if (libraries.Packages is { } known && !known.Contains(package.Id) && LineOf($"#:package {package.Id}") is > 0 and var line)
            {
                yield return LineDiagnostic(sourceText, line, "warning", "DN9001",
                    $"{package.Id} isn't downloaded yet, so the editor can't see its types. Save (and approve the package) to build the plugin; then they resolve.");
            }
        }
    }

    private static CodeDiagnostic LineDiagnostic(SourceText text, int line, string severity, string code, string message)
    {
        var index = Math.Clamp(line - 1, 0, text.Lines.Count - 1);
        var span = text.Lines[index].Span;
        return Diagnostic(text, span, severity, code, message);
    }

    private static CodeDiagnostic Diagnostic(SourceText text, TextSpan span, string severity, string? code, string message)
    {
        var start = text.Lines.GetLinePosition(Math.Min(span.Start, text.Length));
        var end = text.Lines.GetLinePosition(Math.Min(span.End, text.Length));
        return new CodeDiagnostic(severity, code, message, span.Start, span.Length,
            start.Line + 1, start.Character + 1, end.Line + 1, end.Character + 1);
    }

    private static string Kind(ImmutableArray<string> tags)
    {
        foreach (var tag in tags)
        {
            switch (tag)
            {
                case WellKnownTags.Class: return "class";
                case WellKnownTags.Structure: return "struct";
                case WellKnownTags.Interface: return "interface";
                case WellKnownTags.Enum: return "enum";
                case WellKnownTags.EnumMember: return "enumMember";
                case WellKnownTags.Delegate: return "delegate";
                case WellKnownTags.Method: return "method";
                case WellKnownTags.ExtensionMethod: return "method";
                case WellKnownTags.Property: return "property";
                case WellKnownTags.Field: return "field";
                case WellKnownTags.Event: return "event";
                case WellKnownTags.Constant: return "constant";
                case WellKnownTags.Local: return "variable";
                case WellKnownTags.Parameter: return "variable";
                case WellKnownTags.RangeVariable: return "variable";
                case WellKnownTags.Namespace: return "namespace";
                case WellKnownTags.TypeParameter: return "typeParameter";
                case WellKnownTags.Keyword: return "keyword";
                case WellKnownTags.Snippet: return "snippet";
            }
        }

        return "text";
    }

    private MetadataReference? Reference(string path)
    {
        try
        {
            var written = File.GetLastWriteTimeUtc(path);
            if (_referenceCache.TryGetValue(path, out var cached) && cached.Written == written)
            {
                return cached.Reference;
            }

            var xml = Path.ChangeExtension(path, ".xml");
            var reference = MetadataReference.CreateFromFile(path,
                documentation: File.Exists(xml) ? XmlDocumentationProvider.CreateFromFile(xml) : null);
            _referenceCache[path] = (written, reference);
            return reference;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    /// <summary>.NET's reference assemblies (with their docs), the NodeGraph SDK, and the logging contract it uses.</summary>
    private IReadOnlyList<MetadataReference> HostReferences()
    {
        var paths = FrameworkReferencePaths().ToList();
        paths.Add(_sdk.AbstractionsPath);
        paths.Add(typeof(Microsoft.Extensions.Logging.ILogger).Assembly.Location);
        paths.Add(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection).Assembly.Location);
        return paths.Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Select(Reference).OfType<MetadataReference>().ToList();
    }

    /// <summary>
    /// The reference pack the .NET SDK builds against (packs/Microsoft.NETCore.App.Ref), which carries the API docs;
    /// or, without an SDK next to this runtime, the runtime's own assemblies.
    /// </summary>
    private static IEnumerable<string> FrameworkReferencePaths()
    {
        var runtime = RuntimeEnvironment.GetRuntimeDirectory();
        var version = Environment.Version;
        var dotnetRoots = new[]
        {
            Path.GetFullPath(Path.Combine(runtime, "..", "..", "..")),
            Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "",
        };

        foreach (var root in dotnetRoots.Where(r => r.Length > 0))
        {
            var packs = Path.Combine(root, "packs", "Microsoft.NETCore.App.Ref");
            if (!Directory.Exists(packs))
            {
                continue;
            }

            var pack = Directory.EnumerateDirectories(packs)
                .Select(d => (Path: d, Version: System.Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null))
                .Where(p => p.Version is { } v && v.Major == version.Major && v.Minor == version.Minor)
                .OrderByDescending(p => p.Version)
                .Select(p => Path.Combine(p.Path, "ref", $"net{version.Major}.{version.Minor}"))
                .FirstOrDefault(Directory.Exists);
            if (pack is not null)
            {
                return Directory.EnumerateFiles(pack, "*.dll");
            }
        }

        return Directory.EnumerateFiles(runtime, "*.dll").Where(f =>
        {
            var file = Path.GetFileName(f);
            return file.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
                || file.StartsWith("Microsoft.Win32.", StringComparison.OrdinalIgnoreCase)
                || file is "netstandard.dll" or "mscorlib.dll" or "Microsoft.CSharp.dll" or "Microsoft.VisualBasic.dll";
        }).Where(f => !f.EndsWith(".Native.dll", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class PluginState(ProjectId projectId, DocumentId documentId, PluginLibraries libraries, CSharpCompilation compilation, SyntaxTree tree)
    {
        public ProjectId ProjectId { get; } = projectId;

        public DocumentId DocumentId { get; } = documentId;

        public PluginLibraries Libraries { get; } = libraries;

        public CSharpCompilation Compilation { get; set; } = compilation;

        public SyntaxTree Tree { get; set; } = tree;

        public GeneratorDriver? Driver { get; set; }
    }

    /// <summary>Loads the node generator into the app (it was built against an older Roslyn; the app's newer one serves it).</summary>
    private sealed class GeneratorLoader : IAnalyzerAssemblyLoader
    {
        public static readonly GeneratorLoader Instance = new();

        public void AddDependencyLocation(string fullPath)
        {
        }

        public Assembly LoadFromPath(string fullPath)
        {
            var name = AssemblyName.GetAssemblyName(fullPath);
            return AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name) && a.Location == fullPath)
                ?? AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
        }
    }
}

/// <summary>
/// A plugin's NuGet packages as its last build resolved them (null when that isn't known), and their DLLs.
/// </summary>
public sealed record PluginLibraries(IReadOnlySet<string>? Packages, IReadOnlyList<string> Assemblies)
{
    /// <summary>Never built: none of its packages are downloaded.</summary>
    public static readonly PluginLibraries None = new(new HashSet<string>(), []);

    /// <summary>Changes when the DLLs do, so the plugin's compilation is rebuilt.</summary>
    public string Key { get; } = string.Join('|', Assemblies.Order(StringComparer.OrdinalIgnoreCase));
}
