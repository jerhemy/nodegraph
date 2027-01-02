using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using NodeGraph.Desktop.Canvas;
using NodeGraph.Desktop.Views;
using NodeGraph.Runtime.Storage;

[assembly: AvaloniaTestApplication(typeof(NodeGraph.Desktop.Tests.TestApp))]

namespace NodeGraph.Desktop.Tests;

/// <summary>The real app (its styles included) on Avalonia's headless platform: no window appears.</summary>
public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

/// <summary>
/// The Credentials and Plugins screens, the inspector's credential pickers and page switching, driven against a real
/// NodeGraph in a temp folder.
/// </summary>
public sealed class ScreenTests
{
    private const string NeedsApprovalPlugin = """
        #:package NodeGraph.Abstractions@0.1.0
        #:package Humanizer.Core@2.14.1
        #:property Version=1.0.0
        #:property Description=Waits for approval in the tests.

        using NodeGraph.Abstractions;

        [Node("sample.wait", "Wait For Me", Category = "Text")]
        public sealed partial class WaitNode : NodeBase
        {
            public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        }
        """;

    [AvaloniaFact]
    public async Task Credentials_screen_creates_a_credential_and_hides_its_secret_until_asked()
    {
        using var home = new TempHome();
        await using var backend = await home.StartAsync();
        var page = new CredentialsPage(backend.Service);
        var window = Show(page);
        Runtime.Storage.CredentialSummary? created = null;
        page.Created += c => created = c;

        await page.RefreshAsync();
        Assert.NotNull(FindText(page, "No credentials yet"));

        page.OpenNew("http.basic");
        var boxes = page.GetLogicalDescendants().OfType<TextBox>().ToList();
        boxes.Single(b => b.PlaceholderText == "e.g. Pi cluster").Text = "API user";
        boxes.Single(b => b.PasswordChar == default && b.PlaceholderText is null).Text = "svc";
        boxes.Single(b => b.PasswordChar != default).Text = "hunter2";
        Click(FindButton(page, "Create credential")!);
        await Until(() => created is not null);

        Assert.Equal("API user", created!.Name);
        Assert.Equal(["password"], created.SecretsSet);
        Assert.NotNull(FindText(page, "API user"));

        // Editing shows the saved secret as "Saved and encrypted", not its value, until Show is clicked.
        Click(page.GetLogicalDescendants().OfType<Button>().First(b => b.Classes.Contains("row") && FindText(b, "API user") is not null));
        Assert.NotNull(FindText(page, "Saved and encrypted"));
        Assert.DoesNotContain(page.GetLogicalDescendants().OfType<TextBox>(), b => b.Text == "hunter2");

        Click(FindButton(page, "Show")!);
        await Until(() => page.GetLogicalDescendants().OfType<TextBox>().Any(b => b.Text == "hunter2"));
        Assert.True(page.GetLogicalDescendants().OfType<TextBox>().Single(b => b.Text == "hunter2").IsReadOnly);

        Click(FindButton(page, "Hide")!);
        Assert.DoesNotContain(page.GetLogicalDescendants().OfType<TextBox>(), b => b.Text == "hunter2");
    }

    [AvaloniaFact]
    public async Task Plugins_screen_shows_a_plugin_waiting_for_approval_and_its_packages()
    {
        using var home = new TempHome();
        File.WriteAllText(Path.Combine(home.Plugins, "waiting.cs"), NeedsApprovalPlugin);
        await using var backend = await home.StartAsync();

        var page = new PluginsPage(backend.Service);
        var window = Show(page);

        Assert.NotNull(FindText(page, "waiting"));
        Assert.NotNull(FindText(page, "Needs approval"));
        Assert.NotNull(FindText(page, "Humanizer.Core 2.14.1"));
        Assert.NotNull(FindButton(page, "Approve & build"));
    }

    [AvaloniaFact]
    public async Task Plugin_editor_creates_a_plugin_from_the_template_and_it_builds()
    {
        using var home = new TempHome();
        await using var backend = await home.StartAsync();
        var plugins = backend.Service.Plugins;

        // The plugins folder gets the files that let IDEs resolve NodeGraph.Abstractions.
        Assert.Contains("NodeGraph.Abstractions", File.ReadAllText(Path.Combine(home.Plugins, "Directory.Build.targets")));
        Assert.True(File.Exists(Path.Combine(home.Plugins, "Directory.Packages.props")));

        var page = new PluginsPage(backend.Service);
        var window = Show(page);
        Click(FindButton(page, "New plugin")!);
        var editor = page.Editor!;
        Assert.True(editor.IsNew);

        // Errors show up as you type, before anything is saved or built.
        await Until(() => FindText(page, "No problems found as you type.") is not null, seconds: 60);
        var template = editor.Text;
        editor.Text = template.Replace("Message = $\"{Greeting}, {Name}!\";", "Message = Greeting.Nope;");
        await Until(() => page.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("CS1061") == true), seconds: 60);
        Assert.NotNull(FindText(page, "As you type: 1 error."));
        editor.Text = template;
        page.GetLogicalDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "plugin-name").Text = "greeter";

        await editor.SaveAsync();
        Assert.False(editor.IsNew);
        Assert.Equal(editor.Text, File.ReadAllText(Path.Combine(home.Plugins, "greeter.cs")));

        // The template is a working plugin: it builds, loads, and the editor says so.
        await Until(() => plugins.Get("greeter")?.State is "loaded" or "failed", seconds: 180);
        var status = plugins.Get("greeter")!;
        Assert.True(status.State == "loaded", string.Join("\n", status.Diagnostics.Select(d => d.ToString())) + status.Message);
        Assert.True(status.NodeTypes.Contains("greeter.greet@1"), $"{status.State} {status.Message} [{string.Join(", ", status.NodeTypes)}]");
        await Until(() => FindText(page, "Loaded") is not null);

        // A broken edit shows its error with the line, and Go to line works.
        editor.Text = editor.Text.Replace("Message = $\"{Greeting}, {Name}!\";", "Message = 42;");
        await editor.SaveAsync();
        await Until(() => plugins.Get("greeter")?.State == "failed", seconds: 180);
        await Until(() => page.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("Line ", StringComparison.Ordinal) == true));

        // The editor goes back to the list, where the plugin has an Edit button.
        Click(FindButton(page, "Plugins")!);
        Assert.Null(page.Editor);
        Assert.NotNull(FindButton(page, "Edit"));
    }

    [AvaloniaFact]
    public async Task Inspector_picks_a_credential_for_a_node_and_offers_to_create_one()
    {
        using var home = new TempHome();
        await using var backend = await home.StartAsync();
        var service = backend.Service;
        var credential = await service.CreateCredentialAsync(new SaveCredentialRequest("API user", "http.basic", new() { ["username"] = "svc", ["password"] = "pw" }));

        var registry = new NodeRegistry(service.NodeTypes());
        var graph = EditorGraph.Empty(registry);
        var http = graph.AddNode(registry.All.Single(d => d.Type == "http.request"), new Point(0, 0));
        var slot = http.Descriptor!.Credentials.Single(c => c.CredentialType == "http.basic").Slot;

        var inspector = new Inspector();
        var window = Show(inspector);
        inspector.SetCredentials(await service.ListCredentialsAsync(), service.CredentialTypes());
        inspector.Show(graph, http);

        var picker = inspector.GetLogicalDescendants().OfType<ComboBox>()
            .Single(c => c.ItemsSource is IEnumerable<ComboBoxItem> items && items.Any(i => (string?)i.Tag == credential.Id));
        picker.SelectedItem = ((IEnumerable<ComboBoxItem>)picker.ItemsSource!).Single(i => (string?)i.Tag == credential.Id);
        Assert.Equal(credential.Id, http.Config.Credentials[slot]);

        (string Node, string Slot, string Type)? asked = null;
        inspector.NewCredentialRequested += (node, s, type) => asked = (node, s, type);
        Click(inspector.GetLogicalDescendants().OfType<Button>().First(b => b.Content as string == "+ New"));
        Assert.Equal(http.Id, asked?.Node);
    }

    [AvaloniaFact]
    public async Task Main_window_starts_on_the_dashboard_and_switches_between_pages()
    {
        using var home = new TempHome();
        home.UseEnvironment();
        var settings = AppSettings.Load();
        settings.CloseAction = "quit";
        var window = new MainWindow(settings, []);
        window.Show();

        await Until(() => window.GetLogicalDescendants().OfType<DashboardPage>().Any(), seconds: 60);

        // Settings holds Credentials (shown first) and Plugins.
        Click(FindButton(window, "Settings")!);
        Assert.Single(window.GetLogicalDescendants().OfType<SettingsPage>());
        Assert.Single(window.GetLogicalDescendants().OfType<CredentialsPage>());

        Click(FindButton(window, "Plugins")!);
        Assert.Single(window.GetLogicalDescendants().OfType<PluginsPage>());
        Assert.Empty(window.GetLogicalDescendants().OfType<CredentialsPage>());

        Click(FindButton(window, "Editor")!);
        Assert.Single(window.GetLogicalDescendants().OfType<GraphCanvas>());

        // The status bar has moved the status message and data folder out of the header.
        Assert.NotNull(FindText(window, "Ready"));
        Assert.NotNull(FindButton(window, "Data"));

        Click(FindButton(window, "Dashboard")!);
        Assert.Single(window.GetLogicalDescendants().OfType<DashboardPage>());

        // Set to quit on close: closing stops NodeGraph (no unsaved changes, so no question).
        window.Close();
        await Until(() => !window.IsVisible, seconds: 30);
    }

    [AvaloniaFact]
    public async Task Workflows_open_in_tabs()
    {
        using var home = new TempHome();
        home.UseEnvironment();
        var settings = AppSettings.Load();
        settings.CloseAction = "quit";
        var window = new MainWindow(settings, []);
        window.Show();
        await Until(() => window.GetLogicalDescendants().OfType<DashboardPage>().Any() && window.TabNames.Count > 0, seconds: 60);

        // No saved workflows: one new, unsaved tab.
        Assert.Single(window.TabNames);
        var service = window.Backend!.Service;
        var hourly = (await service.SaveWorkflowAsync(EverySecond() with { Name = "Hourly report" })).Workflow;

        // Opening it from the dashboard adds a tab and shows it; opening it again switches to that tab.
        var dashboard = window.GetLogicalDescendants().OfType<DashboardPage>().Single();
        await dashboard.RefreshAsync();
        Click(FindButton(dashboard, "Hourly report")!);
        await Until(() => window.CurrentTabName == "Hourly report");
        Assert.Equal(2, window.TabNames.Count);

        Click(FindButton(window, "Dashboard")!);
        dashboard = window.GetLogicalDescendants().OfType<DashboardPage>().Single();
        Click(FindButton(dashboard, "Hourly report")!);
        await Until(() => window.CurrentTabName == "Hourly report");
        Assert.Equal(2, window.TabNames.Count);

        // + opens another new tab next to it.
        var newTab = window.GetLogicalDescendants().OfType<Button>().Single(b => b.Classes.Contains("tab-action") && b.Classes.Contains("icon"));
        Click(newTab);
        Assert.Equal(3, window.TabNames.Count);
        Assert.Equal("Hourly report", window.TabNames[1]);
        Assert.NotEqual("Hourly report", window.CurrentTabName);

        // Closing the showing tab (no unsaved changes) shows its neighbour.
        Click(window.GetLogicalDescendants().OfType<Button>().Single(b => b.Classes.Contains("tab-close") && b.FindLogicalAncestorOfType<Button>()!.Classes.Contains("current")));
        Assert.Equal(2, window.TabNames.Count);
        Assert.Equal("Hourly report", window.CurrentTabName);

        // The saved one is remembered for next time.
        Assert.Equal(new[] { hourly.Id }, AppSettings.Load().OpenWorkflowIds);
        await window.QuitAsync();
    }

    [AvaloniaFact]
    public void Timezone_dropdown_lists_IANA_zones()
    {
        Assert.Equal("UTC", TimezonePicker.Zones[0].Id);
        Assert.Contains(TimezonePicker.Zones, z => z.Id == "America/Chicago");

        string? chosen = "unset";
        var combo = TimezonePicker.Create("Mars/Olympus_Mons", "Default", value => chosen = value);
        var items = (IEnumerable<ComboBoxItem>)combo.ItemsSource!;
        Assert.Equal("Mars/Olympus_Mons", (string?)((ComboBoxItem)combo.SelectedItem!).Tag); // kept, though unknown here
        combo.SelectedItem = items.Single(i => (string?)i.Tag == "America/Chicago");
        Assert.Equal("America/Chicago", chosen);
        combo.SelectedItem = items.First();
        Assert.Null(chosen);
    }

    [AvaloniaFact]
    public async Task NodeGraph_starts_without_the_window_being_shown()
    {
        // Started at sign-in, the window stays hidden in the tray, but schedules and webhooks still need NodeGraph.
        using var home = new TempHome();
        home.UseEnvironment();
        var window = new MainWindow(AppSettings.Load(), []);

        await Until(() => window.Backend is not null, seconds: 60);

        Assert.False(window.IsVisible);
        Assert.NotNull(await window.Backend!.Service.ListWorkflowsAsync());
        await window.QuitAsync();
    }

    [AvaloniaFact]
    public async Task Closing_to_the_tray_keeps_schedules_running_until_quit()
    {
        using var home = new TempHome();
        home.UseEnvironment();
        var settings = AppSettings.Load();
        settings.CloseAction = "tray";
        var window = new MainWindow(settings, []);
        window.Show();
        await Until(() => window.Backend is not null && window.GetLogicalDescendants().OfType<DashboardPage>().Any(), seconds: 60);

        // A workflow that fires every second.
        var service = window.Backend!.Service;
        var saved = (await service.SaveWorkflowAsync(EverySecond())).Workflow;
        await service.SetActiveAsync(saved.Id, true);

        window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.IsVisible);

        // Hidden, NodeGraph keeps running the schedule.
        await Until(async () => (await service.ListRunsAsync(saved.Id)).Count >= 2, seconds: 30);

        window.ShowFromTray();
        Assert.True(window.IsVisible);

        await window.QuitAsync();
        Assert.False(window.IsVisible);
        var count = (await service.ListRunsAsync(saved.Id)).Count;
        await Task.Delay(2500);
        Assert.Equal(count, (await service.ListRunsAsync(saved.Id)).Count); // stopped: no more runs
    }

    [AvaloniaFact]
    public async Task Dashboard_lists_workflows_and_activates_them()
    {
        using var home = new TempHome();
        await using var backend = await home.StartAsync();
        var service = backend.Service;
        var hourly = (await service.SaveWorkflowAsync(EverySecond() with { Name = "Hourly report" })).Workflow;

        var page = new DashboardPage(service);
        var window = Show(page);
        string? opened = null;
        page.OpenWorkflowRequested += id => opened = id;
        await Until(() => FindText(page, "Hourly report") is not null);

        Assert.NotNull(FindText(page, "Runs, last 24 h"));
        Assert.NotNull(FindText(page, "Never run"));

        // The Active switch activates it.
        page.GetLogicalDescendants().OfType<ToggleSwitch>().Single().IsChecked = true;
        await Until(async () => (await service.GetWorkflowAsync(hourly.Id))!.Active);
        await Until(() => FindText(page, "Hourly report is now active.") is not null);

        // Its name opens it in the editor.
        Click(FindButton(page, "Hourly report")!);
        Assert.Equal(hourly.Id, opened);
    }

    [AvaloniaFact]
    public async Task Input_form_fields_are_edited_in_the_inspector_and_asked_for_on_run()
    {
        using var home = new TempHome();
        await using var backend = await home.StartAsync();
        var registry = new NodeRegistry(backend.Service.NodeTypes());
        var graph = EditorGraph.Empty(registry);
        var form = graph.AddNode(registry.All.Single(d => d.Type == "core.input-form"), new Point(0, 0));

        // The inspector edits the Input Form's fields as a list.
        var inspector = new Inspector();
        Show(inspector);
        inspector.Show(graph, form);
        Click(FindButton(inspector, "Add input")!);
        var input = Assert.Single(Workflows.WorkflowInputs.Of(form.Config));
        Assert.Equal("url", input.Name);

        var label = inspector.GetLogicalDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "Label (url)");
        label.Focus();
        label.Text = "Video URL";
        var required = inspector.GetLogicalDescendants().OfType<CheckBox>().Single(c => c.Content as string == "Required");
        required.Focus(); // the label saves when it loses focus
        Dispatcher.UIThread.RunJobs();
        required = inspector.GetLogicalDescendants().OfType<CheckBox>().Single(c => c.Content as string == "Required");
        required.IsChecked = true;
        input = Assert.Single(Workflows.WorkflowInputs.ForManualRun(graph.ToDefinition()));
        Assert.Equal("Video URL", input.Label);
        Assert.True(input.Required);

        // Run asks for them, and won't start without the required one.
        var owner = Show(new Border());
        var asking = RunInputs.AskAsync(owner, "wf_test", "Downloader", [input]);
        await Until(() => owner.OwnedWindows.Count == 1);
        var dialog = owner.OwnedWindows.Single();
        Click(FindButton(dialog, "Run")!);
        Assert.True(FindText(dialog, "Fill this in to run.")!.IsVisible);
        Assert.False(asking.IsCompleted);

        dialog.GetLogicalDescendants().OfType<TextBox>().Single().Text = "https://example.com/v";
        Click(FindButton(dialog, "Run")!);
        await Until(() => asking.IsCompleted);
        var values = await asking;
        Assert.Equal("https://example.com/v", values!["url"]!.GetValue<string>());
    }

    private static Workflows.WorkflowDefinition EverySecond() => new()
    {
        Name = "Every second",
        Nodes =
        [
            new Workflows.WorkflowNode
            {
                Id = "t",
                Type = "core.schedule",
                Name = "Every second",
                Parameters = new() { ["cron"] = System.Text.Json.Nodes.JsonValue.Create("* * * * * *"), ["timezone"] = System.Text.Json.Nodes.JsonValue.Create("UTC") },
            },
        ],
    };

    private static Window Show(Control content)
    {
        var window = new Window { Content = content, Width = 1280, Height = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static TextBlock? FindText(ILogical root, string text) =>
        root.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == text);

    private static Button? FindButton(ILogical root, string text) =>
        root.GetLogicalDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Content as string == text || FindText(b, text) is not null);

    private static Task Until(Func<bool> condition, int seconds = 10) => Until(() => Task.FromResult(condition()), seconds);

    private static async Task Until(Func<Task<bool>> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the UI.");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
        }
    }
}

/// <summary>A temp folder for NodeGraph's data, plugins and the app's own settings, removed afterwards.</summary>
internal sealed class TempHome : IDisposable
{
    public TempHome()
    {
        Directory.CreateDirectory(Plugins);
        AppSettings.FilePath = Path.Combine(Root, "desktop.json");
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "nodegraph-desktop-tests-" + Guid.NewGuid().ToString("N"));

    public string Data => Path.Combine(Root, "data");

    public string Plugins => Path.Combine(Root, "plugins");

    /// <summary>Points the app's settings (read when NodeGraph starts) at this folder, with webhooks on a free port.</summary>
    public void UseEnvironment()
    {
        Environment.SetEnvironmentVariable("NodeGraph__DataPath", Data);
        Environment.SetEnvironmentVariable("NodeGraph__PluginsPath", Plugins);
        Environment.SetEnvironmentVariable("Urls", "http://127.0.0.1:0");
    }

    public Task<Backend> StartAsync()
    {
        UseEnvironment();
        return Backend.StartAsync([]);
    }

    public void Dispose()
    {
        foreach (var name in new[] { "NodeGraph__DataPath", "NodeGraph__PluginsPath", "Urls" })
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}
