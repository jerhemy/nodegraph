using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine;
using NodeGraph.Engine.Runs;
using NodeGraph.Nodes.Core;
using NodeGraph.Runtime.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace NodeGraph.Runtime.Tests;

/// <summary>A backup of a whole install, and its restore into another one.</summary>
public sealed class InstallBackupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nodegraph-backup-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Loaded plugins keep their build output locked until the test process exits (Windows).
        }
    }

    [Fact]
    public async Task A_backup_of_a_running_install_restores_into_another_with_everything_working()
    {
        // The install that is backed up: a plugin, a credential, an active workflow that uses both, and a run of it.
        var first = Folders("first");
        // Its own name: plugins of one name are compiled in one shared folder, and other tests build shout.cs meanwhile.
        File.WriteAllText(Path.Combine(first.Plugins, "carried.cs"), SamplePlugins.Shout.Replace("sample.shout", "sample.carried"));
        var backup = new MemoryStream();
        string workflowId, credentialId, runId;
        await using (var source = await StartAsync(first))
        {
            var service = source.Services.GetRequiredService<NodeGraphService>();
            Assert.Equal("loaded", service.Plugins.Get("carried")!.State);
            service.Plugins.Approvals.Approve([new("Humanizer.Core", "2.14.1")]);

            credentialId = (await service.CreateCredentialAsync(new("Shop", "http.bearer", new() { ["token"] = "tok-backed-up-secret" }))).Id;
            var saved = (await service.SaveWorkflowAsync(Shouter(service, credentialId))).Workflow;
            workflowId = (await service.SetActiveAsync(saved.Id, true)).Workflow.Id;
            runId = await service.StartRunAsync((await service.GetWorkflowAsync(workflowId))!);
            Assert.Equal(RunStatus.Succeeded, (await service.WaitForRunAsync(runId))!.Status);

            source.Services.GetRequiredService<InstallBackup>().Write(backup, new BackupOptions());
        }

        using (var zip = new ZipArchive(new MemoryStream(backup.ToArray())))
        {
            var names = zip.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("backup.json", names);
            Assert.Contains($"data/workflows/{workflowId}.json", names);
            Assert.Contains($"data/credentials/{credentialId}.json", names);
            Assert.Contains($"data/runs/{workflowId}/{runId}.json", names);
            Assert.Contains("data/plugin-approvals.json", names);
            Assert.Contains("plugins/carried.cs", names);
            Assert.Contains(names, n => n.StartsWith("data/keys/", StringComparison.Ordinal));
            // What can be built again stays behind.
            Assert.DoesNotContain(names, n => n.Contains("plugin-builds", StringComparison.Ordinal));
        }

        // Another install, with things of its own that the restore replaces.
        var second = Folders("second");
        File.WriteAllText(Path.Combine(second.Plugins, "old.txt"), "was here");
        Directory.CreateDirectory(Path.Combine(second.Plugins, ".git"));
        string replacedId;
        await using (var target = await StartAsync(second))
        {
            var service = target.Services.GetRequiredService<NodeGraphService>();
            replacedId = (await service.SaveWorkflowAsync(NodeGraphFixture.Workflow("""{ "name": "Only here" }"""))).Workflow.Id;
            await service.CreateCredentialAsync(new("Only here", "http.bearer", new() { ["token"] = "tok-other" }));

            var install = target.Services.GetRequiredService<InstallBackup>();
            Assert.Null(install.Staged());
            backup.Position = 0;
            var staged = await install.StageAsync(backup);
            Assert.Equal(new BackupContents(1, 1, 1, 1), staged.Backup.Contents);
            Assert.Equal(new BackupContents(1, 1, 0, 0), staged.Current);
            Assert.False(staged.Applying);

            // Nothing has changed yet.
            Assert.NotNull(await service.GetWorkflowAsync(replacedId));
            Assert.Null(await service.GetWorkflowAsync(workflowId));

            Assert.True(install.Confirm(inactive: false).Applying);
            await Assert.ThrowsAsync<BackupException>(() => install.StageAsync(new MemoryStream(backup.ToArray())));
        }

        // It starts again, as the first install.
        await using (var restored = await StartAsync(second))
        {
            var service = restored.Services.GetRequiredService<NodeGraphService>();
            var workflow = Assert.Single(await service.ListWorkflowsAsync());
            Assert.Equal((workflowId, "Shouter", true), (workflow.Id, workflow.Name, workflow.Active));

            var credential = Assert.Single(await service.ListCredentialsAsync());
            Assert.Equal((credentialId, "Shop"), (credential.Id, credential.Name));
            var bearer = await restored.Services.GetRequiredService<ICredentialProvider>().GetAsync<BearerToken>(credentialId, default);
            Assert.Equal("tok-backed-up-secret", bearer!.Token);

            Assert.Equal(runId, Assert.Single(await service.ListRunsAsync(workflowId)).Id);
            Assert.Equal(RunStatus.Succeeded, (await service.GetRunAsync(runId))!.Status);

            Assert.True(service.Plugins.Approvals.IsApproved(new NodeGraph.Runtime.Plugins.PackageRequest("Humanizer.Core", "2.14.1")));
            var shout = service.Plugins.Get("carried")!;
            Assert.True(shout.State == "loaded", $"{shout.State}: {shout.Message} {string.Join("; ", shout.Diagnostics)} {shout.LogTail}");
            var again = await service.WaitForRunAsync(await service.StartRunAsync((await service.GetWorkflowAsync(workflowId))!));
            Assert.Equal(RunStatus.Succeeded, again!.Status);
            Assert.Contains("HELLO!", JsonSerializer.Serialize(again, NodeJson.Options));

            // What was there is kept aside; the upload is gone; what starts with a dot in the plugins folder is left alone.
            Assert.Null(restored.Services.GetRequiredService<InstallBackup>().Staged());
            var aside = Assert.Single(Directory.GetDirectories(second.Data, "replaced-by-restore-*"));
            Assert.True(File.Exists(Path.Combine(aside, "data", "workflows", replacedId + ".json")));
            Assert.True(File.Exists(Path.Combine(aside, "plugins", "old.txt")));
            Assert.False(File.Exists(Path.Combine(second.Plugins, "old.txt")));
            Assert.True(Directory.Exists(Path.Combine(second.Plugins, ".git")));
        }
    }

    [Fact]
    public async Task An_upload_that_was_never_confirmed_is_thrown_away_and_changes_nothing()
    {
        var (data, plugins) = Folders("install");
        Write(data, "workflows/wf_here.json", """{ "id": "wf_here", "name": "Here", "active": true }""");
        var install = new InstallBackup(data, plugins, null, TimeProvider.System);

        var staged = await install.StageAsync(Backup(("data/workflows/wf_other.json", """{ "id": "wf_other", "name": "Other" }""")));
        Assert.Equal(1, staged.Backup.Contents.Workflows);
        Assert.NotNull(install.Staged());

        var log = InstallBackup.ApplyPending(data, plugins, null, TimeProvider.System);

        Assert.Contains("discarded", Assert.Single(log).Message);
        Assert.Null(install.Staged());
        Assert.True(File.Exists(Path.Combine(data, "workflows", "wf_here.json")));
        Assert.False(File.Exists(Path.Combine(data, "workflows", "wf_other.json")));
        Assert.Empty(Directory.GetDirectories(data, "replaced-by-restore-*"));

        // Cancelling does the same without a restart.
        await install.StageAsync(Backup());
        Assert.True(install.Cancel());
        Assert.False(install.Cancel());
        Assert.Throws<BackupException>(() => install.Confirm(inactive: false));
    }

    [Fact]
    public async Task A_restore_replaces_what_the_backup_covers_and_can_switch_every_workflow_off()
    {
        var (data, plugins) = Folders("install");
        var files = Path.Combine(_root, "install-files");
        Write(data, "workflows/wf_gone.json", """{ "id": "wf_gone", "name": "Gone" }""");
        Write(data, "credentials.json", """{ "old": { } }""");
        Write(data, "runs/wf_kept/run_kept.json", "{}");
        Write(data, "plugin-builds/cache.bin", "built");
        Write(files, "report.txt", "old");
        var install = new InstallBackup(data, plugins, files, TimeProvider.System);

        // Made without run history, and with nothing in credentials.json's place.
        var staged = await install.StageAsync(Backup(
            new JsonObject { ["runs"] = false, ["files"] = true },
            ("data/workflows/wf_back.json", """{ "id": "wf_back", "name": "Back", "active": true }"""),
            ("data/runs/wf_back/run_stray.json", "{}"),
            ("data/plugin-builds/evil.bin", "not part of a backup"),
            ("plugins/folder-plugin/plugin.dll", "bytes"),
            ("files/report.txt", "new")));
        Assert.Contains(staged.Warnings, w => w.Contains("run history", StringComparison.Ordinal));
        install.Confirm(inactive: true);

        var log = InstallBackup.ApplyPending(data, plugins, files, TimeProvider.System);

        Assert.Contains("every workflow inactive", Assert.Single(log).Message);
        Assert.Equal(["wf_back.json"], Directory.GetFiles(Path.Combine(data, "workflows")).Select(Path.GetFileName));
        Assert.False(JsonNode.Parse(File.ReadAllText(Path.Combine(data, "workflows", "wf_back.json")))!["active"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(data, "credentials.json")));
        Assert.True(File.Exists(Path.Combine(data, "runs", "wf_kept", "run_kept.json")));
        Assert.False(Directory.Exists(Path.Combine(data, "runs", "wf_back")));
        Assert.Equal("built", File.ReadAllText(Path.Combine(data, "plugin-builds", "cache.bin")));
        Assert.False(File.Exists(Path.Combine(data, "plugin-builds", "evil.bin")));
        Assert.True(File.Exists(Path.Combine(plugins, "folder-plugin", "plugin.dll")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(files, "report.txt")));

        var aside = Assert.Single(Directory.GetDirectories(data, "replaced-by-restore-*"));
        Assert.True(File.Exists(Path.Combine(aside, "data", "workflows", "wf_gone.json")));
        Assert.True(File.Exists(Path.Combine(aside, "data", "credentials.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(aside, "files", "report.txt")));

        // Starting once more changes nothing.
        Assert.Empty(InstallBackup.ApplyPending(data, plugins, files, TimeProvider.System));
        Assert.Equal(["wf_back.json"], Directory.GetFiles(Path.Combine(data, "workflows")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task What_is_no_backup_is_refused_and_nothing_is_unpacked()
    {
        var (data, plugins) = Folders("install");
        var install = new InstallBackup(data, plugins, null, TimeProvider.System);

        async Task<string> RefusedAsync(Stream upload)
        {
            var refused = await Assert.ThrowsAsync<BackupException>(() => install.StageAsync(upload));
            Assert.Null(install.Staged());
            Assert.Empty(Directory.GetFileSystemEntries(data));
            return refused.Message;
        }

        Assert.Contains("isn't a zip", await RefusedAsync(new MemoryStream("hello"u8.ToArray())));
        Assert.Contains("isn't a NodeGraph backup", await RefusedAsync(Zip(("Price-watch.workflow.json", "{}"))));
        Assert.Contains("isn't a NodeGraph backup", await RefusedAsync(Zip(("backup.json", """{ "format": "something.else", "formatVersion": 1 }"""))));
        Assert.Contains("newer NodeGraph", await RefusedAsync(Backup(new JsonObject { ["formatVersion"] = 99 })));
        Assert.Contains("leads outside", await RefusedAsync(Backup(("data/workflows/../../../escaped.json", "{}"))));
        Assert.Contains("leads outside", await RefusedAsync(Backup(("plugins/../../escaped.cs", "class A {}"))));
        Assert.False(File.Exists(Path.Combine(_root, "escaped.json")));
    }

    private (string Data, string Plugins) Folders(string name)
    {
        var data = Path.Combine(_root, name, "data");
        var plugins = Path.Combine(_root, name, "plugins");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(plugins);
        return (data, plugins);
    }

    // NodeGraph as the desktop app runs it, on the given folders.
    private static async Task<WebApplication> StartAsync((string Data, string Plugins) folders)
    {
        var app = NodeGraphHost.Create(["--urls", "http://127.0.0.1:0"], defaults: new Dictionary<string, string?>
        {
            ["NodeGraph:DataPath"] = folders.Data,
            ["NodeGraph:PluginsPath"] = folders.Plugins,
            ["NodeGraph:Plugins:EditorSupport"] = "false",
        });
        await app.StartAsync();
        return app;
    }

    private static NodeGraph.Workflows.WorkflowDefinition Shouter(NodeGraphService service, string credentialId)
    {
        var shout = service.NodeTypes().Single(t => t.Type == "sample.carried");
        var text = shout.Inputs.Single(i => i.DisplayName == "Text").Name;
        return NodeGraphFixture.Workflow($$"""
            {
              "name": "Shouter",
              "nodes": [
                { "id": "n1", "type": "core.schedule", "name": "Yearly", "parameters": { "cron": "0 0 1 1 *" } },
                { "id": "n2", "type": "sample.carried", "name": "Shout", "inputs": { "{{text}}": { "value": "hello" } } },
                { "id": "n3", "type": "http.request", "name": "Never reached", "disabled": true,
                  "inputs": { "url": { "value": "https://example.test/" } }, "credentials": { "auth": "{{credentialId}}" } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "n1", "port": "fired" }, "to": { "node": "n2", "port": "trigger" } }
              ]
            }
            """);
    }

    private static void Write(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static MemoryStream Backup(params (string Name, string Text)[] entries) => Backup(new JsonObject(), entries);

    // A backup made by hand: a manifest (with the given values in place of the usual ones) and the entries.
    private static MemoryStream Backup(JsonObject manifest, params (string Name, string Text)[] entries)
    {
        var described = new JsonObject
        {
            ["format"] = "nodegraph.backup", ["formatVersion"] = 1, ["createdAt"] = "2026-12-01T08:00:00Z", ["runs"] = true,
        };
        foreach (var (key, value) in manifest)
        {
            described[key] = value?.DeepClone();
        }

        return Zip([("backup.json", described.ToJsonString()), .. entries]);
    }

    private static MemoryStream Zip(params (string Name, string Text)[] entries)
    {
        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }

        buffer.Position = 0;
        return buffer;
    }
}
