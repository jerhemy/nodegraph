using System.Text.Json.Nodes;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime.Storage;

namespace NodeGraph.Runtime.Tests;

/// <summary>The plugin repository's email.cs (MailKit), against in-process SMTP, POP3 and IMAP servers.</summary>
public sealed class EmailPluginTests(RepositoryPluginsFixture nodegraph) : IClassFixture<RepositoryPluginsFixture>
{
    private const string Invoice = """
        From: Alice <alice@example.com>
        To: bot@example.com
        Subject: Invoice 42
        Date: Mon, 07 Dec 2026 10:00:00 +0000
        Message-ID: <invoice-42@example.com>
        MIME-Version: 1.0
        Content-Type: multipart/mixed; boundary="b1"

        --b1
        Content-Type: text/plain; charset=utf-8

        Please find the invoice attached.
        --b1
        Content-Type: text/csv; name="invoice.csv"
        Content-Disposition: attachment; filename="invoice.csv"
        Content-Transfer-Encoding: base64

        aWQsdG90YWwKNDIsOS45OQo=
        --b1--

        """;

    [PluginsRepositoryFact]
    public async Task Email_plugin_registers_its_nodes_and_credentials()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");

        var types = nodegraph.Service.NodeTypes().Where(t => t.Type.StartsWith("email.", StringComparison.Ordinal)).ToDictionary(t => t.Type);
        Assert.Equal(["email.flag", "email.move", "email.read", "email.received", "email.send", "email.state"], types.Keys.Order());
        Assert.All(types.Values, t => Assert.Equal("Email", t.Category));

        var smtp = nodegraph.Service.CredentialTypes().Single(t => t.Type == "email.smtp");
        Assert.Equal(["host", "port", "username", "password", "accessToken", "from"], smtp.Fields.Select(f => f.Name));
        var mailbox = nodegraph.Service.CredentialTypes().Single(t => t.Type == "email.mailbox");
        Assert.Equal(["host", "port", "username", "password", "accessToken"], mailbox.Fields.Select(f => f.Name));
    }

    [PluginsRepositoryFact]
    public async Task Send_email_logs_in_and_sends_text_html_and_an_attachment_over_smtp()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var smtp = new FakeSmtpServer();
        var credential = await CredentialAsync("email.smtp", smtp.Port, new() { ["from"] = "Build bot <bot@example.com>" });

        var run = await nodegraph.RunAsync(NodeGraphFixture.Workflow($$$"""
            {
              "name": "Send",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "send", "type": "email.send", "name": "Send",
                  "parameters": { "security": "none" },
                  "inputs": {
                    "to": { "value": "Bo <bo@example.com>; carol@example.com" },
                    "cc": { "value": [ { "address": "dan@example.com", "name": "Dan" } ] },
                    "subject": { "value": "Build finished" },
                    "text": { "value": "All green." },
                    "html": { "value": "<p>All <b>green</b>.</p>" },
                    "attachments": { "value": [ { "fileName": "report.txt", "text": "42 tests passed" } ] },
                    "inReplyTo": { "value": "<thread-1@example.com>" }
                  },
                  "credentials": { "server": "{{{credential}}}" } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "send", "port": "trigger" } }
              ]
            }
            """));

        var result = run.Nodes["send"];
        Assert.True(result.Status == NodeRunStatus.Succeeded, result.Error?.Message);
        var sent = result.Outputs!["sent"][0].Json!;
        Assert.Equal("bot@example.com", sent["from"]!["address"]!.GetValue<string>());
        Assert.Equal(["bo@example.com", "carol@example.com"], sent["to"]!.AsArray().Select(a => a!["address"]!.GetValue<string>()));
        Assert.Equal("Dan", sent["cc"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(["report.txt"], sent["attachments"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Contains("queued as Q1", sent["response"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(sent["messageId"]!.GetValue<string>()));

        Assert.Equal("bot@example.com", smtp.Authenticated);
        var mail = Assert.Single(smtp.Received);
        Assert.Equal("bot@example.com", mail.From);
        Assert.Equal(["bo@example.com", "carol@example.com", "dan@example.com"], mail.To);
        Assert.Contains("Subject: Build finished", mail.Data);
        Assert.Contains("In-Reply-To: <thread-1@example.com>", mail.Data);
        Assert.Contains("text/html", mail.Data);
        Assert.Contains("filename=report.txt", mail.Data.Replace("\"", ""));
    }

    [PluginsRepositoryFact]
    public async Task Send_email_reports_a_rejected_login()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var smtp = new FakeSmtpServer { Password = "other" };
        var credential = await CredentialAsync("email.smtp", smtp.Port);

        var run = await nodegraph.RunAsync(SendWorkflow(credential));

        var result = run.Nodes["send"];
        Assert.Equal(NodeRunStatus.Failed, result.Status);
        Assert.Contains("rejected the SMTP login", result.Error!.Message);
        Assert.Empty(smtp.Received);
    }

    [PluginsRepositoryFact]
    public async Task Read_emails_over_imap_saves_attachments_and_marks_messages_read()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var imap = new FakeImapServer();
        var invoice = imap.Add(Invoice);
        imap.Add(Plain("Old news", "carol@example.com"), seen: true);
        var question = imap.Add(Plain("Quick question", "bob@example.com"));
        var credential = await CredentialAsync("email.mailbox", imap.Port);
        var folder = Path.Combine(nodegraph.DataPath, "imap-attachments");

        var run = await nodegraph.RunAsync(ReadWorkflow(credential, $$"""
            { "protocol": "imap", "security": "none", "unreadOnly": true, "oldestFirst": true, "afterRead": "markAsRead",
              "attachmentMode": "saveToFolder", "attachmentsFolder": {{JsonValue.Create(folder).ToJsonString()}} }
            """));

        var result = run.Nodes["read"];
        Assert.True(result.Status == NodeRunStatus.Succeeded, result.Error?.Message);
        var messages = result.Outputs!["message"].Select(i => i.Json!).ToList();
        Assert.Equal(["Invoice 42", "Quick question"], messages.Select(m => m["subject"]!.GetValue<string>()));

        var first = messages[0];
        Assert.Equal(invoice.Uid.ToString(), first["id"]!.GetValue<string>());
        Assert.Equal(invoice.Uid, first["uid"]!.GetValue<long>());
        Assert.Equal("invoice-42@example.com", first["messageId"]!.GetValue<string>());
        Assert.Equal("alice@example.com", first["from"]!["address"]!.GetValue<string>());
        Assert.Equal("Alice", first["from"]!["name"]!.GetValue<string>());
        Assert.Equal("Please find the invoice attached.", first["text"]!.GetValue<string>().Trim());
        Assert.False(first["seen"]!.GetValue<bool>());
        var attachment = Assert.Single(first["attachments"]!.AsArray())!;
        Assert.Equal("invoice.csv", attachment["fileName"]!.GetValue<string>());
        Assert.Equal("text/csv", attachment["contentType"]!.GetValue<string>());
        var path = attachment["path"]!.GetValue<string>();
        Assert.StartsWith(folder, path);
        Assert.Equal("id,total\n42,9.99\n", await File.ReadAllTextAsync(path));

        // Both are marked read on the server; the one that was already read stays as it was.
        Assert.Contains(@"\Seen", invoice.Flags);
        Assert.Contains(@"\Seen", question.Flags);
        Assert.Equal(3, imap.Messages().Count);
    }

    [PluginsRepositoryFact]
    public async Task Read_emails_over_imap_filters_on_the_server_and_moves_messages()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var imap = new FakeImapServer();
        imap.Add(Invoice);
        imap.Add(Plain("Quick question", "bob@example.com"));
        var credential = await CredentialAsync("email.mailbox", imap.Port);

        var run = await nodegraph.RunAsync(ReadWorkflow(credential,
            """{ "protocol": "imap", "security": "none", "afterRead": "move", "moveToFolder": "Processed" }""",
            fromContains: "bob@"));

        var result = run.Nodes["read"];
        Assert.True(result.Status == NodeRunStatus.Succeeded, result.Error?.Message);
        var message = Assert.Single(result.Outputs!["message"]).Json!;
        Assert.Equal("Quick question", message["subject"]!.GetValue<string>());
        Assert.Contains(imap.Commands, c => c.Contains("UID SEARCH", StringComparison.Ordinal) && c.Contains("FROM", StringComparison.Ordinal));

        Assert.Equal("Invoice 42", Subject(Assert.Single(imap.Messages()).Raw));
        Assert.Equal("Quick question", Subject(Assert.Single(imap.Messages("Processed")).Raw));
    }

    [PluginsRepositoryFact]
    public async Task Read_emails_over_pop3_filters_on_headers_attaches_binaries_and_deletes()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var pop3 = new FakePop3Server();
        pop3.Messages.Add(("uid-invoice", Invoice));
        pop3.Messages.Add(("uid-question", Plain("Quick question", "bob@example.com")));
        var credential = await CredentialAsync("email.mailbox", pop3.Port);

        var run = await nodegraph.RunAsync(ReadWorkflow(credential,
            """{ "protocol": "pop3", "security": "none", "afterRead": "delete", "attachmentMode": "binary" }""",
            subjectContains: "invoice"));

        var result = run.Nodes["read"];
        Assert.True(result.Status == NodeRunStatus.Succeeded, result.Error?.Message);
        var item = Assert.Single(result.Outputs!["message"]);
        Assert.Equal("uid-invoice", item.Json!["id"]!.GetValue<string>());
        Assert.Equal("pop3", item.Json!["protocol"]!.GetValue<string>());
        Assert.Equal("invoice.csv", item.Json!["attachments"]![0]!["binary"]!.GetValue<string>());
        var blob = item.Binary!["invoice.csv"];
        Assert.Equal("text/csv", blob.MimeType);
        Assert.Equal(17, blob.Size); // "id,total\n42,9.99\n"

        // Only the message that was read is deleted; the question wasn't downloaded at all.
        Assert.Equal("uid-question", Assert.Single(pop3.Messages).Uidl);
        Assert.DoesNotContain(pop3.Commands, c => c == "RETR 2");
    }

    [PluginsRepositoryFact]
    public async Task Pop3_refuses_marking_messages_read()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var pop3 = new FakePop3Server();
        var credential = await CredentialAsync("email.mailbox", pop3.Port);

        var run = await nodegraph.RunAsync(ReadWorkflow(credential, """{ "protocol": "pop3", "security": "none", "afterRead": "markAsRead" }"""));

        var result = run.Nodes["read"];
        Assert.Equal(NodeRunStatus.Failed, result.Status);
        Assert.Contains("needs IMAP", result.Error!.Message);
    }

    [PluginsRepositoryFact]
    public async Task Email_received_starts_one_run_per_new_message_and_none_twice()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var imap = new FakeImapServer();
        imap.Add(Invoice);
        imap.Add(Plain("Already read", "carol@example.com"), seen: true);
        var credential = await CredentialAsync("email.mailbox", imap.Port);

        var saved = await nodegraph.Service.SaveWorkflowAsync(NodeGraphFixture.Workflow($$$"""
            {
              "name": "Inbox",
              "nodes": [
                { "id": "mail", "type": "email.received", "name": "Mail",
                  "parameters": { "protocol": "imap", "security": "none", "intervalSeconds": 10, "includeExisting": true, "afterRead": "markAsRead" },
                  "credentials": { "server": "{{{credential}}}" } },
                { "id": "get", "type": "json.get", "name": "Subject", "inputs": { "path": { "value": "subject" } } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "mail", "port": "fired" }, "to": { "node": "get", "port": "data" } }
              ]
            }
            """));
        var id = saved.Workflow.Id;
        Assert.Empty(saved.Issues.Where(i => i.Severity == Workflows.IssueSeverity.Error));

        await nodegraph.Service.SetActiveAsync(id, true);
        try
        {
            // The first check includes the unread message already there, and marks it read.
            var first = await WaitForRunsAsync(id, 1);
            Assert.Equal(["Invoice 42"], await SubjectsAsync(first));
            Assert.Contains(@"\Seen", imap.Messages()[0].Flags);

            // A message that arrives later starts exactly one more run.
            imap.Add(Plain("Fresh one", "bob@example.com"));
            var runs = await WaitForRunsAsync(id, 2);
            Assert.Equal(["Fresh one", "Invoice 42"], (await SubjectsAsync(runs)).Order());

            await Task.Delay(TimeSpan.FromSeconds(11));
            Assert.Equal(2, (await nodegraph.Service.ListRunsAsync(id)).Count);
        }
        finally
        {
            await nodegraph.Service.SetActiveAsync(id, false);
        }
    }

    [PluginsRepositoryFact]
    public async Task Move_email_moves_read_messages_by_uid_into_a_new_nested_folder()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var imap = new FakeImapServer();
        imap.Add(Invoice);
        var news = imap.Add(Plain("Weekly deals", "shop@example.com"));
        var credential = await CredentialAsync("email.mailbox", imap.Port);

        // Read Emails finds the newsletter (left unread), Move Email takes it by its uid.
        var run = await nodegraph.RunAsync(NodeGraphFixture.Workflow($$$"""
            {
              "name": "Move",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "read", "type": "email.read", "name": "Read", "parameters": { "protocol": "imap", "security": "none", "unreadOnly": false },
                  "inputs": { "fromContains": { "value": "shop@" } }, "credentials": { "server": "{{{credential}}}" } },
                { "id": "move", "type": "email.move", "name": "Move", "parameters": { "security": "none" },
                  "inputs": { "toFolder": { "value": "Cortex/Newsletters" } }, "credentials": { "server": "{{{credential}}}" } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "read", "port": "trigger" } },
                { "id": "c2", "from": { "node": "read", "port": "message" }, "to": { "node": "move", "port": "uids" } }
              ]
            }
            """));

        var result = run.Nodes["move"];
        Assert.True(result.Status == NodeRunStatus.Succeeded, result.Error?.Message);
        var moved = Assert.Single(result.Outputs!["moved"]).Json!;
        Assert.Equal([news.Uid], moved["moved"]!.AsArray().Select(u => u!.GetValue<long>()));
        Assert.Empty(moved["missing"]!.AsArray());
        Assert.Equal("Invoice 42", Subject(Assert.Single(imap.Messages()).Raw));
        Assert.Equal("Weekly deals", Subject(Assert.Single(imap.Messages("Cortex/Newsletters")).Raw));
        Assert.True(imap.Folders.ContainsKey("Cortex"));
    }

    [PluginsRepositoryFact]
    public async Task Move_email_reports_uids_it_cant_find_and_never_deletes()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var imap = new FakeImapServer();
        var invoice = imap.Add(Invoice);
        var credential = await CredentialAsync("email.mailbox", imap.Port);

        var run = await nodegraph.RunAsync(UidWorkflow(credential, "email.move", $"\"{invoice.Uid}, 999\"",
            """{ "security": "none" }""", """, "toFolder": { "value": "Archive" }"""));

        var result = run.Nodes["n"];
        Assert.True(result.Status == NodeRunStatus.Succeeded, result.Error?.Message);
        var moved = Assert.Single(result.Outputs!["moved"]).Json!;
        Assert.Equal(["999"], moved["missing"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.Empty(imap.Messages());
        Assert.Single(imap.Messages("Archive"));
    }

    [PluginsRepositoryFact]
    public async Task Move_email_finds_a_moved_message_again_by_its_message_id()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var imap = new FakeImapServer();
        imap.Folders["Cortex/Junk"] = [];
        imap.Add(Plain("Weekly deals", "shop@example.com"), folder: "Cortex/Junk");
        imap.Add(Invoice, folder: "Cortex/Junk");
        var credential = await CredentialAsync("email.mailbox", imap.Port);

        // Moving it back: its UID changed when it was moved, its Message-ID didn't.
        var run = await nodegraph.RunAsync(NodeGraphFixture.Workflow($$$"""
            {
              "name": "Back",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "n", "type": "email.move", "name": "Move", "parameters": { "security": "none" },
                  "inputs": { "messageIds": { "value": ["<invoice-42@example.com>", "gone@example.com"] },
                              "folder": { "value": "Cortex/Junk" }, "toFolder": { "value": "INBOX" } },
                  "credentials": { "server": "{{{credential}}}" } }
              ],
              "connections": [ { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "n", "port": "trigger" } } ]
            }
            """));

        var result = run.Nodes["n"];
        Assert.True(result.Status == NodeRunStatus.Succeeded, result.Error?.Message);
        Assert.Equal(["gone@example.com"], Assert.Single(result.Outputs!["moved"]).Json!["missing"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.Equal("Invoice 42", Subject(Assert.Single(imap.Messages()).Raw));
        Assert.Equal("Weekly deals", Subject(Assert.Single(imap.Messages("Cortex/Junk")).Raw));
    }

    [PluginsRepositoryFact]
    public async Task Flag_email_flags_and_marks_read_by_uid()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var imap = new FakeImapServer();
        var invoice = imap.Add(Invoice);
        var other = imap.Add(Plain("Hello", "bob@example.com"), seen: true);
        var credential = await CredentialAsync("email.mailbox", imap.Port);

        var flag = await nodegraph.RunAsync(UidWorkflow(credential, "email.flag", invoice.Uid.ToString(),
            """{ "security": "none", "read": "markRead", "flag": "flag" }"""));
        var unread = await nodegraph.RunAsync(UidWorkflow(credential, "email.flag", $"[{other.Uid}]",
            """{ "security": "none", "read": "markUnread", "flag": "leave" }"""));

        Assert.True(flag.Nodes["n"].Status == NodeRunStatus.Succeeded, flag.Nodes["n"].Error?.Message);
        Assert.True(unread.Nodes["n"].Status == NodeRunStatus.Succeeded, unread.Nodes["n"].Error?.Message);
        Assert.Contains(@"\Flagged", invoice.Flags);
        Assert.Contains(@"\Seen", invoice.Flags);
        Assert.DoesNotContain(@"\Seen", other.Flags);
        Assert.DoesNotContain(@"\Flagged", other.Flags);
        Assert.Equal(2, imap.Messages().Count);
    }

    [PluginsRepositoryFact]
    public async Task Email_state_says_which_messages_are_read_and_changes_nothing()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "email");
        await using var imap = new FakeImapServer();
        var invoice = imap.Add(Invoice);
        var hello = imap.Add(Plain("Hello", "bob@example.com"), seen: true);
        var credential = await CredentialAsync("email.mailbox", imap.Port);

        var byUid = await nodegraph.RunAsync(UidWorkflow(credential, "email.state", $"[{invoice.Uid}, {hello.Uid}, 999]", """{ "security": "none" }"""));
        var byId = await nodegraph.RunAsync(NodeGraphFixture.Workflow($$$"""
            {
              "name": "State",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "n", "type": "email.state", "name": "State", "parameters": { "security": "none" },
                  "inputs": { "messageIds": { "value": ["<invoice-42@example.com>", "gone@example.com"] }, "folder": { "value": "INBOX" } },
                  "credentials": { "server": "{{{credential}}}" } }
              ],
              "connections": [ { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "n", "port": "trigger" } } ]
            }
            """));

        Assert.True(byUid.Nodes["n"].Status == NodeRunStatus.Succeeded, byUid.Nodes["n"].Error?.Message);
        Assert.True(byId.Nodes["n"].Status == NodeRunStatus.Succeeded, byId.Nodes["n"].Error?.Message);
        var uids = Assert.Single(byUid.Nodes["n"].Outputs!["state"]).Json!;
        Assert.Equal([hello.Uid.ToString()], uids["read"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.Equal([invoice.Uid.ToString()], uids["unread"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.Equal(["999"], uids["missing"]!.AsArray().Select(u => u!.GetValue<string>()));
        var ids = Assert.Single(byId.Nodes["n"].Outputs!["state"]).Json!;
        Assert.Empty(ids["read"]!.AsArray());
        Assert.Equal(["invoice-42@example.com"], ids["unread"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.Equal(["gone@example.com"], ids["missing"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.DoesNotContain(@"\Seen", invoice.Flags); // looking didn't mark it read
        Assert.Equal(2, imap.Messages().Count);
    }

    private static Workflows.WorkflowDefinition UidWorkflow(string credential, string type, string uids, string parameters, string extraInputs = "") =>
        NodeGraphFixture.Workflow($$$"""
            {
              "name": "Uids",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "n", "type": "{{{type}}}", "name": "Node", "parameters": {{{parameters}}},
                  "inputs": { "uids": { "value": {{{uids}}} }{{{extraInputs}}} }, "credentials": { "server": "{{{credential}}}" } }
              ],
              "connections": [ { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "n", "port": "trigger" } } ]
            }
            """);

    private async Task<string> CredentialAsync(string type, int port, Dictionary<string, string?>? extra = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["host"] = "127.0.0.1",
            ["port"] = port.ToString(),
            ["username"] = "bot@example.com",
            ["password"] = "secret",
        };
        foreach (var (key, value) in extra ?? [])
        {
            values[key] = value;
        }

        return (await nodegraph.Service.CreateCredentialAsync(new SaveCredentialRequest($"Fake {type} {port}", type, values))).Id;
    }

    private static Workflows.WorkflowDefinition SendWorkflow(string credential) => NodeGraphFixture.Workflow($$$"""
        {
          "name": "Send",
          "nodes": [
            { "id": "t", "type": "core.manual-trigger", "name": "Start" },
            { "id": "send", "type": "email.send", "name": "Send",
              "parameters": { "security": "none" },
              "inputs": { "to": { "value": "bo@example.com" }, "subject": { "value": "Hi" }, "text": { "value": "Hello" } },
              "credentials": { "server": "{{{credential}}}" } }
          ],
          "connections": [
            { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "send", "port": "trigger" } }
          ]
        }
        """);

    private static Workflows.WorkflowDefinition ReadWorkflow(string credential, string parameters, string? fromContains = null, string? subjectContains = null)
    {
        var inputs = new JsonObject();
        if (fromContains is not null)
        {
            inputs["fromContains"] = new JsonObject { ["value"] = fromContains };
        }

        if (subjectContains is not null)
        {
            inputs["subjectContains"] = new JsonObject { ["value"] = subjectContains };
        }

        return NodeGraphFixture.Workflow($$$"""
            {
              "name": "Read",
              "nodes": [
                { "id": "t", "type": "core.manual-trigger", "name": "Start" },
                { "id": "read", "type": "email.read", "name": "Read", "parameters": {{{parameters}}}, "inputs": {{{inputs.ToJsonString()}}},
                  "credentials": { "server": "{{{credential}}}" } }
              ],
              "connections": [
                { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "read", "port": "trigger" } }
              ]
            }
            """);
    }

    private async Task<IReadOnlyList<RunRecord>> WaitForRunsAsync(string workflowId, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var summaries = await nodegraph.Service.ListRunsAsync(workflowId);
            if (summaries.Count >= count)
            {
                var runs = new List<RunRecord>();
                foreach (var summary in summaries)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    runs.Add((await nodegraph.Service.WaitForRunAsync(summary.Id, timeout.Token))!);
                }

                return runs;
            }

            await Task.Delay(200);
        }

        Assert.Fail($"Expected {count} run(s) of {workflowId} within 30 s.");
        return [];
    }

    private static Task<List<string>> SubjectsAsync(IEnumerable<RunRecord> runs) =>
        Task.FromResult(runs.Select(r => r.Nodes["mail"].Outputs!["fired"][0].Json!["subject"]!.GetValue<string>()).ToList());

    private static string Plain(string subject, string from) => $"""
        From: {from}
        To: bot@example.com
        Subject: {subject}
        Date: Tue, 08 Dec 2026 09:30:00 +0000
        Message-ID: <{subject.Replace(' ', '-').ToLowerInvariant()}@example.com>
        Content-Type: text/plain; charset=utf-8

        {subject}, body text.

        """;

    private static string Subject(string raw) =>
        raw.Split("\r\n").First(l => l.StartsWith("Subject:", StringComparison.Ordinal))["Subject:".Length..].Trim();
}
