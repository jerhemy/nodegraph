using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NodeGraph.Abstractions;
using NodeGraph.Runtime.Storage;
using NodeGraph.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace NodeGraph.Runtime.Tests;

/// <summary>Workflows out as files and in from files: what travels, what never does, and how an import arrives.</summary>
public sealed class WorkflowTransferTests(NodeGraphFixture nodegraph) : IClassFixture<NodeGraphFixture>
{
    private NodeGraphService Service => nodegraph.Service;

    private WorkflowTransfer Transfer => nodegraph.Services.GetRequiredService<WorkflowTransfer>();

    [Fact]
    public async Task An_export_holds_the_graph_and_what_it_needs_but_no_id_credential_or_secret()
    {
        var credential = await Service.CreateCredentialAsync(new SaveCredentialRequest("Price API", "http.bearer",
            new Dictionary<string, string?> { ["token"] = "tok-very-secret-value" }));
        var saved = (await Service.SaveWorkflowAsync(Sample("Exported") with
        {
            Settings = new WorkflowSettings { Timezone = "Europe/Paris", ErrorWorkflowId = "wf_someother" },
        })).Workflow;
        saved = (await Service.SaveWorkflowAsync(WithCredential(saved, "n2", "auth", credential.Id))).Workflow;

        var file = (await Transfer.ExportAsync(saved.Id))!;
        var text = JsonSerializer.Serialize(file, NodeJson.Options);

        Assert.Equal(WorkflowFile.FormatName, file.Format);
        Assert.Equal(WorkflowFile.CurrentVersion, file.FormatVersion);
        Assert.Equal("Exported", file.Workflow!.Name);
        Assert.Equal(2, file.Workflow.Nodes.Count);
        Assert.Single(file.Workflow.Connections);
        Assert.Equal("Europe/Paris", file.Workflow.Settings.Timezone);

        // Nothing that names this server's things: its id, the credential's id or secret, the error workflow.
        Assert.DoesNotContain(saved.Id, text);
        Assert.DoesNotContain(credential.Id, text);
        Assert.DoesNotContain("tok-very-secret-value", text);
        Assert.DoesNotContain("wf_someother", text);
        Assert.All(file.Workflow.Nodes, n => Assert.Empty(n.Credentials));

        // The credential travels as its kind and name only.
        var named = Assert.Single(file.Credentials);
        Assert.Equal(("n2", "auth", "http.bearer", "Price API"), (named.Node, named.Slot, named.Type, named.Label));

        // Built-in node types name no plugin.
        Assert.Equal(["core.manual-trigger", "http.request"], file.Requires.Select(r => r.Type));
        Assert.All(file.Requires, r => Assert.Null(r.Plugin));

        Assert.Null(await Transfer.ExportAsync("wf_nope"));
    }

    [Fact]
    public async Task The_field_a_connection_carries_is_saved_exported_and_imported()
    {
        var sample = Sample("With a field");
        var saved = (await Service.SaveWorkflowAsync(sample with { Connections = [.. sample.Connections.Select(c => c with { Field = "body.host" })] })).Workflow;

        var file = (await Transfer.ExportAsync(saved.Id))!;
        var imported = (await Transfer.ImportAsync(new ImportRequest { File = file })).Workflow;

        Assert.NotEmpty(saved.Connections);
        Assert.All((await Service.GetWorkflowAsync(saved.Id))!.Connections, c => Assert.Equal("body.host", c.Field));
        Assert.All(imported.Connections, c => Assert.Equal("body.host", c.Field));
    }

    [Fact]
    public async Task An_import_is_a_new_inactive_workflow_marked_as_imported_and_the_original_stays()
    {
        var original = (await Service.SaveWorkflowAsync(Sample("Round trip") with { Active = true })).Workflow;
        var file = (await Transfer.ExportAsync(original.Id))!;

        var imported = (await Transfer.ImportAsync(new ImportRequest { File = file })).Workflow;

        Assert.NotEqual(original.Id, imported.Id);
        Assert.Equal("Round trip (imported)", imported.Name);   // the name was taken
        Assert.False(imported.Active);
        Assert.Equal(1, imported.Revision);
        Assert.Equal(WorkflowOriginKind.Import, imported.Origin!.Kind);
        Assert.Null(imported.Origin.By);
        Assert.Equal(original.Nodes.Select(n => (n.Id, n.Type, n.Name)), imported.Nodes.Select(n => (n.Id, n.Type, n.Name)));
        Assert.Equal(original.Connections, imported.Connections);

        var again = (await Transfer.ImportAsync(new ImportRequest { File = file })).Workflow;
        Assert.Equal("Round trip (imported 2)", again.Name);

        var untouched = (await Service.GetWorkflowAsync(original.Id))!;
        Assert.True(untouched.Active);
        Assert.Equal(original.Revision, untouched.Revision);
        Assert.Null(untouched.Origin);

        var listed = (await Service.ListWorkflowsAsync()).Single(w => w.Id == imported.Id);
        Assert.Equal(WorkflowOriginKind.Import, listed.Origin!.Kind);
        var row = (await Service.DashboardAsync()).Workflows.Single(w => w.Id == imported.Id);
        Assert.Equal(WorkflowOriginKind.Import, row.Origin!.Kind);
    }

    [Fact]
    public async Task Credential_ids_planted_in_a_file_are_dropped_and_only_checked_picks_go_in()
    {
        var bearer = await Service.CreateCredentialAsync(new SaveCredentialRequest("Mine", "http.bearer",
            new Dictionary<string, string?> { ["token"] = "t" }));
        var basic = await Service.CreateCredentialAsync(new SaveCredentialRequest("Login", "http.basic",
            new Dictionary<string, string?> { ["username"] = "u", ["password"] = "p" }));

        // A file made by hand that points a node at one of this server's credentials.
        var planted = File(Sample("Planted")) with { };
        planted = planted with
        {
            Workflow = planted.Workflow! with
            {
                Nodes = planted.Workflow.Nodes.Select(n => n.Id == "n2" ? n with { Credentials = new() { ["auth"] = bearer.Id } } : n).ToList(),
            },
        };

        var none = (await Transfer.ImportAsync(new ImportRequest { File = planted })).Workflow;
        Assert.All(none.Nodes, n => Assert.Empty(n.Credentials));

        var picked = (await Transfer.ImportAsync(new ImportRequest
        {
            File = planted,
            Credentials = new() { ["n2"] = new() { ["auth"] = bearer.Id } },
        })).Workflow;
        Assert.Equal(bearer.Id, picked.Nodes.Single(n => n.Id == "n2").Credentials["auth"]);

        var wrongType = await Assert.ThrowsAsync<WorkflowImportException>(() => Transfer.ImportAsync(new ImportRequest
        {
            File = planted,
            Credentials = new() { ["n2"] = new() { ["auth"] = basic.Id } },
        }));
        Assert.Contains("needs a http.bearer credential", wrongType.Message);

        await Assert.ThrowsAsync<WorkflowImportException>(() => Transfer.ImportAsync(new ImportRequest
        {
            File = planted,
            Credentials = new() { ["n2"] = new() { ["auth"] = "cred_nope" } },
        }));
        await Assert.ThrowsAsync<WorkflowImportException>(() => Transfer.ImportAsync(new ImportRequest
        {
            File = planted,
            Credentials = new() { ["n9"] = new() { ["auth"] = bearer.Id } },
        }));
        await Assert.ThrowsAsync<WorkflowImportException>(() => Transfer.ImportAsync(new ImportRequest
        {
            File = planted,
            Credentials = new() { ["n2"] = new() { ["made-up"] = bearer.Id } },
        }));
    }

    [Fact]
    public async Task The_check_says_what_is_missing_and_suggests_a_credential_of_the_same_name_without_saving()
    {
        var before = (await Service.ListWorkflowsAsync()).Count;
        var mine = await Service.CreateCredentialAsync(new SaveCredentialRequest("Shop token", "http.bearer",
            new Dictionary<string, string?> { ["token"] = "t" }));

        var file = File(Sample("Checked")) with
        {
            Credentials = [new WorkflowFileCredential("n2", "auth", "http.bearer", "Shop token")],
        };
        var check = await Transfer.CheckAsync(file);

        Assert.True(check.CanImport);
        Assert.Equal(("Checked", 2), (check.Name, check.NodeCount));
        var wanted = Assert.Single(check.Credentials);
        Assert.Equal(("n2", "Get price", "auth", "http.bearer", "Shop token", mine.Id),
            (wanted.Node, wanted.NodeName, wanted.Slot, wanted.Type, wanted.Label, wanted.Suggested));

        var needsPlugin = file with
        {
            Workflow = file.Workflow! with
            {
                Nodes = [.. file.Workflow.Nodes, new WorkflowNode { Id = "n3", Type = "ssh.command", TypeVersion = 1, Name = "Disk space" }],
            },
            Requires = [new WorkflowFileNodeType("ssh.command", 1, "ssh", "0.1.0")],
        };
        var refused = await Transfer.CheckAsync(needsPlugin);
        Assert.False(refused.CanImport);
        var missing = Assert.Single(refused.Missing);
        Assert.Equal(("ssh.command", 1, "ssh", "0.1.0"), (missing.Type, missing.TypeVersion, missing.Plugin, missing.PluginVersion));
        Assert.Equal(["Disk space"], missing.Nodes);
        Assert.Contains("plugin ssh 0.1.0", refused.Error);

        var thrown = await Assert.ThrowsAsync<WorkflowImportException>(() => Transfer.ImportAsync(new ImportRequest { File = needsPlugin }));
        Assert.Single(thrown.Missing);

        Assert.Equal(before, (await Service.ListWorkflowsAsync()).Count);
    }

    [Theory]
    [InlineData("""{ "format": "something.else", "formatVersion": 1, "workflow": { "name": "x" } }""", "isn't a NodeGraph workflow file")]
    [InlineData("""{ "format": "nodegraph.workflow", "formatVersion": 1 }""", "isn't a NodeGraph workflow file")]
    [InlineData("""{ "format": "nodegraph.workflow", "formatVersion": 0, "workflow": { "name": "x" } }""", "isn't a NodeGraph workflow file")]
    [InlineData("""{ "format": "nodegraph.workflow", "formatVersion": 7, "workflow": { "name": "x" } }""", "newer NodeGraph")]
    [InlineData("""{ "name": "A bare workflow", "nodes": [] }""", "isn't a NodeGraph workflow file")]
    public async Task What_is_not_a_workflow_file_is_refused(string json, string why)
    {
        var file = JsonSerializer.Deserialize<WorkflowFile>(json, NodeJson.Options);

        var check = await Transfer.CheckAsync(file);
        Assert.False(check.CanImport);
        Assert.Contains(why, check.Error);

        var thrown = await Assert.ThrowsAsync<WorkflowImportException>(() => Transfer.ImportAsync(new ImportRequest { File = file }));
        Assert.Contains(why, thrown.Message);
        await Assert.ThrowsAsync<WorkflowImportException>(() => Transfer.ImportAsync(new ImportRequest()));
    }

    [Fact]
    public async Task A_file_exported_before_the_rename_still_imports()
    {
        var file = JsonSerializer.Deserialize<WorkflowFile>(
            """{ "format": "nodecraft.workflow", "formatVersion": 1, "workflow": { "name": "From Nodecraft", "nodes": [] } }""", NodeJson.Options);

        Assert.True((await Transfer.CheckAsync(file)).CanImport);
    }

    [Fact]
    public async Task Where_a_workflow_came_from_is_set_by_the_import_alone_and_kept_across_saves()
    {
        // Made in the editor: a save can't claim an origin.
        var made = (await Service.SaveWorkflowAsync(Sample("Made here") with
        {
            Origin = new WorkflowOrigin { Kind = WorkflowOriginKind.Draft, By = "Someone" },
        })).Workflow;
        Assert.Null(made.Origin);
        var resaved = (await Service.SaveWorkflowAsync(made with { Origin = new WorkflowOrigin { Kind = WorkflowOriginKind.Import } })).Workflow;
        Assert.Null(resaved.Origin);

        // Handed over as a draft: marked, and a save can neither drop nor change the mark.
        var draft = (await Transfer.ImportAsync(new ImportRequest
        {
            File = File(Sample("A draft")),
            Name = "  Watch the price  ",
            Origin = new ImportOriginRequest(WorkflowOriginKind.Draft, " Cortex ", new string('x', 600)),
        })).Workflow;
        Assert.Equal("Watch the price", draft.Name);
        Assert.False(draft.Active);
        Assert.Equal((WorkflowOriginKind.Draft, "Cortex"), (draft.Origin!.Kind, draft.Origin.By));
        Assert.Equal(500, draft.Origin.Note!.Length);

        var edited = (await Service.SaveWorkflowAsync(draft with { Name = "Renamed", Origin = null })).Workflow;
        Assert.Equal(draft.Origin, edited.Origin);
        var activated = (await Service.SetActiveAsync(draft.Id, true)).Workflow;
        Assert.True(activated.Active);
        Assert.Equal(draft.Origin, activated.Origin);
    }

    [Fact]
    public async Task Several_workflows_travel_as_a_zip_of_their_files()
    {
        var first = (await Service.SaveWorkflowAsync(Sample("Zip: one/two"))).Workflow;
        var second = (await Service.SaveWorkflowAsync(Sample("Zip: one/two"))).Workflow;

        var zip = await Transfer.ExportZipAsync([first.Id, second.Id, "wf_nope", first.Id]);
        var found = await Transfer.UnpackAsync(new MemoryStream(zip));

        // Two entries with different file names, though the workflows share a name; the unknown id is left out.
        Assert.Equal(2, found.Count);
        Assert.Equal(2, found.Select(f => f.FileName).Distinct().Count());
        Assert.All(found, f => Assert.EndsWith(".workflow.json", f.FileName));
        Assert.All(found, f => Assert.Equal("Zip: one/two", f.File!.Workflow!.Name));
        Assert.All(found, f => Assert.DoesNotContain('/', f.FileName));

        // A file in the zip that isn't JSON is named, not fatal; something that isn't a zip is refused.
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var entry = archive.CreateEntry("broken.json").Open();
            await entry.WriteAsync(Encoding.UTF8.GetBytes("{ not json"));
        }

        var broken = Assert.Single(await Transfer.UnpackAsync(new MemoryStream(buffer.ToArray())));
        Assert.Null(broken.File);
        Assert.Contains("isn't readable JSON", broken.Error);

        var notZip = await Assert.ThrowsAsync<WorkflowImportException>(() => Transfer.UnpackAsync(new MemoryStream(Encoding.UTF8.GetBytes("hello"))));
        Assert.Contains("isn't a zip", notZip.Message);
    }

    [Theory]
    [InlineData("Hourly price check", "Hourly-price-check.workflow.json")]
    [InlineData("../../etc/passwd", "etc-passwd.workflow.json")]
    [InlineData("  ", "workflow.workflow.json")]
    [InlineData("a:b*c?d", "a-b-c-d.workflow.json")]
    public void An_export_file_name_is_the_workflow_name_made_safe(string name, string expected) =>
        Assert.Equal(expected, WorkflowTransfer.FileNameFor(name));

    private static WorkflowFile File(WorkflowDefinition workflow) => new()
    {
        Format = WorkflowFile.FormatName,
        FormatVersion = WorkflowFile.CurrentVersion,
        Workflow = new WorkflowFileBody { Name = workflow.Name, Settings = workflow.Settings, Nodes = workflow.Nodes, Connections = workflow.Connections },
    };

    private static WorkflowDefinition WithCredential(WorkflowDefinition workflow, string nodeId, string slot, string credentialId) =>
        workflow with
        {
            Nodes = workflow.Nodes.Select(n => n.Id == nodeId ? n with { Credentials = new() { [slot] = credentialId } } : n).ToList(),
        };

    private static WorkflowDefinition Sample(string name) => NodeGraphFixture.Workflow($$"""
        {
          "name": "{{name}}",
          "nodes": [
            { "id": "n1", "type": "core.manual-trigger", "name": "Start", "position": [80, 200] },
            { "id": "n2", "type": "http.request", "name": "Get price", "position": [320, 200],
              "inputs": { "url": { "value": "https://example.test/price" } } }
          ],
          "connections": [
            { "id": "c1", "from": { "node": "n1", "port": "fired" }, "to": { "node": "n2", "port": "trigger" } }
          ]
        }
        """);
}
