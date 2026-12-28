using System.Security;
using System.Text;

namespace NodeGraph.Runtime.Plugins;

/// <summary>Reading, writing and creating single-file plugins, for the app's plugin editor and for IDEs.</summary>
public sealed partial class PluginManager
{
    private const string EditorSupportMarker = "Written by NodeGraph";
    private const string LegacyEditorSupportMarker = "Written by " + LegacyNames.Name;

    private readonly Lazy<PluginLanguageService> _language;

    /// <summary>
    /// Whether <see cref="LoadAll"/> writes the Directory.* files that let IDEs build the plugins folder against this
    /// NodeGraph's SDK (<c>NodeGraph:Plugins:EditorSupport</c>). Tests that load the repository's plugins turn it
    /// off, so the files there keep pointing at the app's SDK, not at a test's build output.
    /// </summary>
    public bool WriteEditorFiles { get; init; } = true;

    /// <summary>The plugin editor's errors, completion and hover; created the first time it's used.</summary>
    public PluginLanguageService Language => _language.Value;

    /// <summary>What a plugin's last build downloaded: its packages, and the DLLs the editor compiles against.</summary>
    private PluginLibraries Libraries(string name)
    {
        var build = Builder.LastBuild(name);
        if (build is { Succeeded: true, OutputPath: { } output } && Directory.Exists(output))
        {
            var packages = build.Resolved.Select(p => p.Id).Concat(build.Packages.Select(p => p.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new PluginLibraries(packages, PackageAssemblies(output));
        }

        // The last build failed: its packages may still be in an earlier build's output.
        var builds = Path.Combine(Builder.WorkDirectory(name), "builds");
        var latest = Directory.Exists(builds)
            ? Directory.EnumerateDirectories(builds).OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
        return latest is null
            ? build is null ? PluginLibraries.None : new PluginLibraries(null, [])
            : new PluginLibraries(null, PackageAssemblies(latest));
    }

    private static List<string> PackageAssemblies(string folder) =>
        Directory.EnumerateFiles(folder, "*.dll")
            .Where(f => !Path.GetFileName(f).StartsWith("NodeGraph.", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(f).StartsWith("Microsoft.Extensions.Logging.Abstractions", StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>Where a single-file plugin's source lives: <c>{plugins}/{name}.cs</c>.</summary>
    public string SourcePath(string name) => Path.Combine(PluginsDirectory, name + ".cs");

    /// <summary>A single-file plugin's source, or null when there is no such file.</summary>
    public string? ReadSource(string name)
    {
        var path = SourcePath(name);
        return PluginSource.IsValidName(name) && File.Exists(path) ? File.ReadAllText(path) : null;
    }

    /// <summary>
    /// Saves a single-file plugin's source (creating the file when it's new) and rebuilds it straight away, without
    /// waiting for the folder watcher. Line endings are kept as given.
    /// </summary>
    public PluginStatus? SaveSource(string name, string text)
    {
        if (!PluginSource.IsValidName(name))
        {
            throw new ArgumentException($"'{name}' isn't a valid plugin name: use letters, digits, '-', '_' and '.'.", nameof(name));
        }

        Directory.CreateDirectory(PluginsDirectory);
        var path = SourcePath(name);
        var temp = path + ".saving";
        File.WriteAllText(temp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        Replace(temp, path);

        if (_entries.TryGetValue(FileKey(name), out var entry))
        {
            entry.Pending = true;
        }

        Enqueue(() => ReloadFileAsync(name, refreshLock: false, null));
        return Get(name);
    }

    // On Windows a file can't be replaced while something has it open, and a plugin's source is opened briefly by the
    // rebuild the previous save started (and by editors and virus scanners), so a refusal is tried again for a moment.
    private static void Replace(string temp, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>Deletes a single-file plugin's source; its nodes are unloaded straight away.</summary>
    public void DeleteSource(string name)
    {
        var path = SourcePath(name);
        if (PluginSource.IsValidName(name) && File.Exists(path))
        {
            File.Delete(path);
            Enqueue(() => ReloadFileAsync(name, refreshLock: false, null));
        }
    }

    /// <summary>A plugin name not used yet: <paramref name="stem"/>, then stem-2, stem-3 and so on.</summary>
    public string UnusedName(string stem)
    {
        for (var i = 1; ; i++)
        {
            var name = i == 1 ? stem : $"{stem}-{i}";
            if (!File.Exists(SourcePath(name)) && !Directory.Exists(Path.Combine(PluginsDirectory, name)) && Get(name) is null)
            {
                return name;
            }
        }
    }

    /// <summary>The source a new plugin starts from: one working node to change.</summary>
    public string Template(string name)
    {
        var id = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        var type = id.Length == 0 ? "plugin" : id;
        return $$$"""
            // NodeGraph plugin: {{{name}}}. NodeGraph builds this file (a .NET 10 file-based app) and loads its [Node] classes.
            // Save to rebuild: the new version replaces the old one straight away. Add NuGet packages with #:package lines.
            #:package {{{PluginSource.SdkPackage}}}@{{{Builder.Options.Sdk.SdkVersion}}}
            #:property Title={{{PluginSource.TitleFrom(name)}}}
            #:property Version=0.1.0
            #:property Description=What this plugin's nodes do.
            using NodeGraph.Abstractions;

            namespace NodeGraph.Plugins;

            [Node("{{{type}}}.greet", "Greet", Category = "Text", Description = "Says hello to someone.")]
            public sealed partial class GreetNode : NodeBase
            {
                [Input("Name", Required = true, Description = "Who to greet, e.g. {{ $json.name }}.")]
                public partial string Name { get; set; }

                [Parameter("Greeting")]
                public string Greeting { get; set; } = "Hello";

                [Output("Message")]
                public partial string Message { get; set; }

                public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
                {
                    Message = $"{Greeting}, {Name}!";
                    return ValueTask.CompletedTask;
                }
            }

            """;
    }

    /// <summary>
    /// Writes Directory.Build.props/targets and Directory.Packages.props into the plugins folder so editors and IDEs
    /// (VS Code, Rider, Visual Studio, <c>dotnet build file.cs</c>) can resolve a plugin's imports: the
    /// NodeGraph.Abstractions package isn't on NuGet, so they're pointed at this host's SDK instead, as NodeGraph's own
    /// builds are. Files without NodeGraph's marker are the user's and are left alone.
    /// </summary>
    public void WriteEditorSupport()
    {
        static string Xml(string value) => SecurityElement.Escape(value);
        var sdk = Builder.Options.Sdk;
        var comment = $"<!-- {EditorSupportMarker} so editors can build the plugins here against this NodeGraph's SDK. "
            + "NodeGraph rewrites it when it starts; remove this line to keep your own version. -->";

        Write("Directory.Build.props", $"<Project>\n  {comment}\n</Project>\n");
        Write("Directory.Packages.props", $"""
            <Project>
              {comment}
              <PropertyGroup>
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>

            """);
        Write("Directory.Build.targets", $"""
            <Project>
              {comment}
              <PropertyGroup>
                <!-- As NodeGraph builds them: a loadable library, not an app. -->
                <OutputType>Library</OutputType>
                <EnableDynamicLoading>true</EnableDynamicLoading>
                <PublishAot>false</PublishAot>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Remove="{PluginSource.SdkPackage}" />
                <Reference Include="NodeGraph.Abstractions" HintPath="{Xml(sdk.AbstractionsPath)}" Private="false" />
                <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="{Xml(sdk.LoggingVersion)}" ExcludeAssets="runtime" PrivateAssets="all" />
                <Analyzer Include="{Xml(sdk.GeneratorPath)}" Condition="Exists('{Xml(sdk.GeneratorPath)}')" />
              </ItemGroup>
            </Project>

            """);

        void Write(string file, string content)
        {
            var path = Path.Combine(PluginsDirectory, file);
            try
            {
                if (File.Exists(path))
                {
                    var existing = File.ReadAllText(path);
                    if (existing == content
                        || !(existing.Contains(EditorSupportMarker, StringComparison.Ordinal) || existing.Contains(LegacyEditorSupportMarker, StringComparison.Ordinal)))
                    {
                        return;
                    }
                }

                Directory.CreateDirectory(PluginsDirectory);
                File.WriteAllText(path, content);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                StartupLog.Add((Microsoft.Extensions.Logging.LogLevel.Debug, $"Couldn't write {path} for editors: {e.Message}"));
            }
        }
    }
}
