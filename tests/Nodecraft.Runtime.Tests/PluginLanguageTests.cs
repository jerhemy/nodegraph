using Nodecraft.Runtime.Plugins;

namespace Nodecraft.Runtime.Tests;

/// <summary>The plugin editor's language service: errors, completion and hover against the app's own SDK, no build.</summary>
public sealed class PluginLanguageTests : IDisposable
{
    private readonly PluginLanguageService _language = new(PluginSdk.FromHost(), _ => PluginLibraries.None);

    public void Dispose() => _language.Dispose();

    [Fact]
    public async Task A_working_plugin_has_no_errors()
    {
        // Partial ports only compile once the node generator has run, so this also checks it's used.
        var diagnostics = await _language.DiagnosticsAsync("shout", SamplePlugins.Shout);

        Assert.DoesNotContain(diagnostics, d => d.Severity == "error");
    }

    [PluginsRepositoryTheory]
    [InlineData("llm")]
    [InlineData("file-read")]
    [InlineData("file-write")]
    public async Task The_repository_plugins_without_packages_have_no_errors(string name)
    {
        var text = await File.ReadAllTextAsync(PluginsRepository.File(name));

        var diagnostics = await _language.DiagnosticsAsync(name, text);

        Assert.DoesNotContain(diagnostics, d => d.Severity == "error");
    }

    [Fact]
    public async Task Errors_point_at_their_span()
    {
        var text = SamplePlugins.Shout.Replace("Text.ToUpperInvariant()", "Text.ToUpperInvariantt()");

        var diagnostics = await _language.DiagnosticsAsync("shout", text);

        var error = Assert.Single(diagnostics, d => d.Severity == "error");
        Assert.Equal("CS1061", error.Code);
        Assert.Equal("ToUpperInvariantt", text.Substring(error.Start, error.Length));
        var line = text.Split('\n')[error.Line - 1];
        Assert.Contains("ToUpperInvariantt", line);
        Assert.Equal(line.IndexOf("ToUpperInvariantt", StringComparison.Ordinal) + 1, error.Column);
    }

    [Fact]
    public async Task Generator_diagnostics_are_reported()
    {
        // DN diagnostics come from the node generator: a port property that isn't partial.
        var text = SamplePlugins.Shout.Replace("public partial string Text { get; set; }", "public string Text { get; set; } = \"\";");

        var diagnostics = await _language.DiagnosticsAsync("shout", text);

        Assert.Contains(diagnostics, d => d.Code?.StartsWith("DN", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Packages_that_were_never_downloaded_are_flagged_on_their_line()
    {
        var text = SamplePlugins.Shout.Replace("#:property Version", "#:package Humanizer.Core@2.14.1\n#:property Version");

        var diagnostics = await _language.DiagnosticsAsync("shout", text);

        var hint = Assert.Single(diagnostics, d => d.Code == "DN9001");
        Assert.Equal("warning", hint.Severity);
        Assert.StartsWith("#:package Humanizer.Core", text.Substring(hint.Start, hint.Length));
    }

    [Fact]
    public async Task Bad_directives_are_errors()
    {
        var text = SamplePlugins.Shout.Replace("#:property Version=1.2.3", "#:package Broken");

        var diagnostics = await _language.DiagnosticsAsync("shout", text);

        Assert.Contains(diagnostics, d => d is { Severity: "error", Code: "DN9000", Line: 3 });
    }

    [Fact]
    public async Task Completes_members_of_the_sdk()
    {
        var text = SamplePlugins.Shout.Replace("return ValueTask.CompletedTask;", "context.\n                return ValueTask.CompletedTask;");
        var position = text.IndexOf("context.", StringComparison.Ordinal) + "context.".Length;

        var completions = await _language.CompletionsAsync("shout", text, position);

        Assert.NotNull(completions);
        Assert.Equal(position, completions.Start);
        Assert.Contains(completions.Items, i => i.Label == "Logger" && i.Kind == "property");
    }

    [Fact]
    public async Task Completes_the_partial_word_being_typed()
    {
        var text = SamplePlugins.Shout.Replace("Result = Text.ToUpperInvariant()", "Result = Text.ToUpp");
        var position = text.IndexOf("ToUpp", StringComparison.Ordinal) + "ToUpp".Length;

        var completions = await _language.CompletionsAsync("shout", text, position);

        Assert.NotNull(completions);
        Assert.Equal(position - "ToUpp".Length, completions.Start);
        Assert.Equal("ToUpp".Length, completions.Length);
        Assert.Contains(completions.Items, i => i.InsertText == "ToUpperInvariant");
    }

    [Fact]
    public async Task Hover_shows_signatures_and_docs()
    {
        var text = SamplePlugins.Shout;
        var position = text.IndexOf("NodeBase", StringComparison.Ordinal) + 2;

        var hover = await _language.HoverAsync("shout", text, position);

        Assert.NotNull(hover);
        Assert.Contains("NodeBase", hover.Text);
        Assert.Equal(text.IndexOf("NodeBase", StringComparison.Ordinal), hover.Start);
    }

    [Fact]
    public async Task Each_request_sees_the_latest_text()
    {
        Assert.DoesNotContain(await _language.DiagnosticsAsync("shout", SamplePlugins.Shout), d => d.Severity == "error");
        Assert.Contains(await _language.DiagnosticsAsync("shout", SamplePlugins.Shout + "\nclass {"), d => d.Severity == "error");
        Assert.DoesNotContain(await _language.DiagnosticsAsync("shout", SamplePlugins.Shout), d => d.Severity == "error");
    }
}
