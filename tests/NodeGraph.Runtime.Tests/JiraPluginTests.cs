using System.Text;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime.Storage;

namespace NodeGraph.Runtime.Tests;

/// <summary>The plugin repository's jira.cs, against a stand-in Jira that answers the routes its nodes read.</summary>
public sealed class JiraPluginTests(RepositoryPluginsFixture nodegraph) : IClassFixture<RepositoryPluginsFixture>
{
    private const string Email = "sam@example.test";
    private const string Token = "jira-test-token";
    private static readonly string Basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Email}:{Token}"));

    private const string Web12 = """
        { "id": "10012", "key": "WEB-12", "fields": {
            "summary": "Checkout fails on Safari", "description": "Steps:\n1. Pay",
            "status": { "name": "In Review", "statusCategory": { "key": "indeterminate" } },
            "issuetype": { "name": "Bug" }, "priority": { "name": "High" }, "project": { "key": "WEB" },
            "assignee": { "displayName": "Sam Lee", "emailAddress": "sam@example.test", "accountId": "acc-1" },
            "reporter": { "displayName": "Bo Chen", "accountId": "acc-2" }, "labels": ["checkout"],
            "created": "2026-12-01T09:00:00.000+0000", "updated": "2026-12-20T10:30:00.000+0000",
            "resolutiondate": null, "duedate": "2026-12-31", "parent": { "key": "WEB-1" },
            "fixVersions": [ { "name": "2.4" } ] } }
        """;

    private const string Web13 = """
        { "id": "10013", "key": "WEB-13", "fields": { "summary": "Add Apple Pay", "status": { "name": "To Do", "statusCategory": { "key": "new" } },
            "issuetype": { "name": "Story" }, "project": { "key": "WEB" }, "assignee": null, "labels": [] } }
        """;

    private const string Comments = """
        [ { "id": "501", "author": { "displayName": "Bo Chen", "accountId": "acc-2" }, "body": "Seen on iOS 18 too.",
            "created": "2026-12-02T08:00:00.000+0000", "updated": "2026-12-02T08:00:00.000+0000" },
          { "id": "502", "author": { "displayName": "Sam Lee", "accountId": "acc-1" }, "body": "Fix is in review.",
            "created": "2026-12-19T15:00:00.000+0000", "updated": "2026-12-19T15:05:00.000+0000" } ]
        """;

    [PluginsRepositoryFact]
    public async Task Jira_plugin_registers_its_nodes_and_credential()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");

        var types = nodegraph.Service.NodeTypes().Where(t => t.Type.StartsWith("jira.", StringComparison.Ordinal)).ToDictionary(t => t.Type);
        Assert.Equal(["jira.activity", "jira.comments", "jira.issue", "jira.mine", "jira.projects", "jira.search"], types.Keys.Order());
        Assert.All(types.Values, t => Assert.Equal("Jira", t.Category));
        var site = nodegraph.Service.CredentialTypes().Single(t => t.Type == "jira.site");
        Assert.Equal(["url", "email", "token"], site.Fields.Select(f => f.Name));
    }

    [PluginsRepositoryFact]
    public async Task Search_reads_page_after_page_with_the_email_and_token_and_gives_issues_in_short_form()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await StandInApi.StartAsync((_, request) => (request.Path.Value, request.Query["nextPageToken"].ToString()) switch
        {
            _ when request.Headers.Authorization != Basic => new(401),
            ("/rest/api/2/search/jql", "") => new(200, $$"""{ "issues": [ {{Web12}} ], "nextPageToken": "page-2" }"""),
            ("/rest/api/2/search/jql", "page-2") => new(200, $$"""{ "issues": [ {{Web13}} ] }"""),
            _ => new(404, """{ "errorMessages": ["No such route."] }"""),
        });
        var credential = await CredentialAsync(jira.Address, Email, Token);

        var run = await nodegraph.RunAsync(Workflow("jira.search", credential,
            """{ "extraFields": "fixVersions" }""", """{ "jql": { "value": "project = WEB ORDER BY key" } }"""));

        var node = run.Nodes["n"];
        Assert.True(node.Status == NodeRunStatus.Succeeded, node.Error?.Message);
        Assert.Equal(2, jira.Seen.Count);
        Assert.Contains("jql=project%20%3D%20WEB%20ORDER%20BY%20key", jira.Seen[0].Request);
        Assert.Contains("fields=summary%2Cstatus", jira.Seen[0].Request);
        Assert.Contains("fixVersions", jira.Seen[0].Request);
        Assert.Contains("nextPageToken=page-2", jira.Seen[1].Request);

        var issues = node.Outputs!["issue"].Select(i => i.Json!).ToList();
        Assert.Equal(["WEB-12", "WEB-13"], issues.Select(i => i["key"]!.GetValue<string>()));
        var first = issues[0];
        Assert.Equal(("Checkout fails on Safari", "In Review", "indeterminate", "Bug", "High", "WEB", "WEB-1"),
            (first["summary"]!.GetValue<string>(), first["status"]!.GetValue<string>(), first["statusCategory"]!.GetValue<string>(),
             first["type"]!.GetValue<string>(), first["priority"]!.GetValue<string>(), first["project"]!.GetValue<string>(), first["parent"]!.GetValue<string>()));
        Assert.Equal($"{jira.Address}/browse/WEB-12", first["url"]!.GetValue<string>());
        Assert.Equal(("Sam Lee", "sam@example.test", "acc-1"),
            (first["assignee"]!["name"]!.GetValue<string>(), first["assignee"]!["email"]!.GetValue<string>(), first["assignee"]!["id"]!.GetValue<string>()));
        Assert.Equal("Steps:\n1. Pay", first["description"]!.GetValue<string>());
        Assert.Equal("2026-12-31", first["due"]!.GetValue<string>());
        // A field that was asked for and isn't part of the short form keeps Jira's own shape.
        Assert.Equal("2.4", first["fields"]!["fixVersions"]![0]!["name"]!.GetValue<string>());
        Assert.Null(issues[1]["assignee"]);
    }

    [PluginsRepositoryFact]
    public async Task Search_stops_at_the_limit()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await StandInApi.StartAsync((_, _) => new(200, $$"""{ "issues": [ {{Web12}}, {{Web13}} ], "nextPageToken": "more" }"""));
        var credential = await CredentialAsync(jira.Address, Email, Token);

        var run = await nodegraph.RunAsync(Workflow("jira.search", credential, """{ "limit": 1 }""", """{ "jql": { "value": "project = WEB" } }"""));

        Assert.Equal("WEB-12", Assert.Single(run.Nodes["n"].Outputs!["issue"]).Json!["key"]!.GetValue<string>());
        Assert.Contains("maxResults=1", Assert.Single(jira.Seen).Request);
    }

    [PluginsRepositoryFact]
    public async Task Get_issue_takes_the_issues_address_and_adds_its_comments()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await StandInApi.StartAsync((_, request) => request.Path.Value switch
        {
            "/rest/api/2/issue/WEB-12" => new(200, Web12.Replace("\"labels\": [\"checkout\"]", $$"""  "labels": [], "comment": { "comments": {{Comments}} }""")),
            _ => new(404, """{ "errorMessages": ["Issue does not exist or you do not have permission to see it."] }"""),
        });
        var credential = await CredentialAsync(jira.Address, Email, Token);

        var found = await nodegraph.RunAsync(Workflow("jira.issue", credential, """{ "includeComments": true }""",
            $$"""{ "issue": { "value": "{{jira.Address}}/browse/web-12?focusedCommentId=501" } }"""));
        var missing = await nodegraph.RunAsync(Workflow("jira.issue", credential, "{}", """{ "issue": { "value": "WEB-999" } }"""));

        var node = found.Nodes["n"];
        Assert.True(node.Status == NodeRunStatus.Succeeded, node.Error?.Message);
        Assert.Contains("comment", jira.Seen[0].Request);
        var issue = Assert.Single(node.Outputs!["issue"]).Json!;
        Assert.Equal("WEB-12", issue["key"]!.GetValue<string>());
        Assert.Equal(["Seen on iOS 18 too.", "Fix is in review."], issue["comments"]!.AsArray().Select(c => c!["body"]!.GetValue<string>()));
        Assert.Equal("Bo Chen", issue["comments"]![0]!["author"]!["name"]!.GetValue<string>());

        Assert.Equal(NodeRunStatus.Failed, missing.Nodes["n"].Status);
        Assert.Contains("does not exist or you do not have permission", missing.Nodes["n"].Error!.Message);
    }

    [PluginsRepositoryFact]
    public async Task Get_comments_gives_one_item_per_comment()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await StandInApi.StartAsync((_, request) => request.Path.Value switch
        {
            "/rest/api/2/issue/WEB-12/comment" => new(200, $$"""{ "startAt": 0, "maxResults": 100, "total": 2, "comments": {{Comments}} }"""),
            _ => new(404),
        });
        var credential = await CredentialAsync(jira.Address, Email, Token);

        var run = await nodegraph.RunAsync(Workflow("jira.comments", credential, """{ "newestFirst": true }""", """{ "issue": { "value": "WEB-12" } }"""));

        var node = run.Nodes["n"];
        Assert.True(node.Status == NodeRunStatus.Succeeded, node.Error?.Message);
        Assert.Contains("orderBy=-created", Assert.Single(jira.Seen).Request);
        var comments = node.Outputs!["comment"].Select(i => i.Json!).ToList();
        Assert.Equal(["501", "502"], comments.Select(c => c["id"]!.GetValue<string>()));
        Assert.All(comments, c => Assert.Equal("WEB-12", c["issue"]!.GetValue<string>()));
        Assert.Equal("2026-12-19T15:05:00.000+0000", comments[1]["updated"]!.GetValue<string>());
    }

    [PluginsRepositoryFact]
    public async Task With_no_email_it_reads_a_Data_Center_with_the_token_alone()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await StandInApi.StartAsync((_, request) => (request.Path.Value, request.Query["startAt"].ToString()) switch
        {
            _ when request.Headers.Authorization != $"Bearer {Token}" => new(401),
            ("/rest/api/2/search", "0") => new(200, $$"""{ "startAt": 0, "total": 2, "issues": [ {{Web12}} ] }"""),
            ("/rest/api/2/search", "1") => new(200, $$"""{ "startAt": 1, "total": 2, "issues": [ {{Web13}} ] }"""),
            ("/rest/api/2/project", _) => new(200, """
                [ { "id": "1", "key": "WEB", "name": "Website", "projectTypeKey": "software" },
                  { "id": "2", "key": "OPS", "name": "Operations", "projectTypeKey": "service_desk" } ]
                """),
            _ => new(404),
        });
        var credential = await CredentialAsync(jira.Address, null, Token);

        var search = await nodegraph.RunAsync(Workflow("jira.search", credential, "{}", """{ "jql": { "value": "project = WEB" } }"""));
        var projects = await nodegraph.RunAsync(Workflow("jira.projects", credential, "{}", """{ "nameContains": { "value": "web" } }"""));

        Assert.True(search.Nodes["n"].Status == NodeRunStatus.Succeeded, search.Nodes["n"].Error?.Message);
        Assert.Equal(["WEB-12", "WEB-13"], search.Nodes["n"].Outputs!["issue"].Select(i => i.Json!["key"]!.GetValue<string>()));
        Assert.True(projects.Nodes["n"].Status == NodeRunStatus.Succeeded, projects.Nodes["n"].Error?.Message);
        var project = Assert.Single(projects.Nodes["n"].Outputs!["project"]).Json!;
        Assert.Equal(("WEB", "Website", "software", $"{jira.Address}/browse/WEB"),
            (project["key"]!.GetValue<string>(), project["name"]!.GetValue<string>(), project["type"]!.GetValue<string>(), project["url"]!.GetValue<string>()));
    }

    [PluginsRepositoryFact]
    public async Task List_projects_asks_Jira_Cloud_to_search_and_raw_keeps_its_shape()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await StandInApi.StartAsync((_, request) => request.Path.Value switch
        {
            "/rest/api/2/project/search" => new(200, """{ "isLast": true, "values": [ { "id": "1", "key": "WEB", "name": "Website", "projectTypeKey": "software" } ] }"""),
            _ => new(404),
        });
        var credential = await CredentialAsync(jira.Address, Email, Token);

        var run = await nodegraph.RunAsync(Workflow("jira.projects", credential, """{ "raw": true }""", """{ "nameContains": { "value": "web" } }"""));

        Assert.True(run.Nodes["n"].Status == NodeRunStatus.Succeeded, run.Nodes["n"].Error?.Message);
        Assert.Contains("query=web", Assert.Single(jira.Seen).Request);
        Assert.Equal("software", Assert.Single(run.Nodes["n"].Outputs!["project"]).Json!["projectTypeKey"]!.GetValue<string>());
    }

    [PluginsRepositoryFact]
    public async Task A_refused_token_and_a_bad_query_say_what_is_wrong()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await StandInApi.StartAsync((_, request) => request.Headers.Authorization == Basic
            ? new(400, """{ "errorMessages": ["The value 'NOPE' does not exist for the field 'project'."], "errors": {} }""")
            : new(401));

        var refused = await nodegraph.RunAsync(Workflow("jira.search", await CredentialAsync(jira.Address, Email, "wrong"), "{}", """{ "jql": { "value": "project = WEB" } }"""));
        var bad = await nodegraph.RunAsync(Workflow("jira.search", await CredentialAsync(jira.Address, Email, Token), "{}", """{ "jql": { "value": "project = NOPE" } }"""));

        Assert.Equal(NodeRunStatus.Failed, refused.Nodes["n"].Status);
        Assert.Contains("Check the Jira site credential's email and API token", refused.Nodes["n"].Error!.Message);
        Assert.Equal(NodeRunStatus.Failed, bad.Nodes["n"].Status);
        Assert.Contains("'NOPE' does not exist", bad.Nodes["n"].Error!.Message);
    }

    [PluginsRepositoryFact]
    public async Task My_issues_asks_for_what_is_the_token_owners()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await StandInApi.StartAsync((_, _) => new(200, $$"""{ "issues": [ {{Web12}} ] }"""));
        var credential = await CredentialAsync(jira.Address, Email, Token);

        var assigned = await nodegraph.RunAsync(Workflow("jira.mine", credential, "{}", "{}"));
        var mentioned = await nodegraph.RunAsync(Workflow("jira.mine", credential,
            """{ "which": "mentionedInComments", "openOnly": false, "updatedDays": 7 }""", "{}"));

        Assert.True(assigned.Nodes["n"].Status == NodeRunStatus.Succeeded, assigned.Nodes["n"].Error?.Message);
        Assert.Equal("WEB-12", Assert.Single(assigned.Nodes["n"].Outputs!["issue"]).Json!["key"]!.GetValue<string>());
        Assert.True(mentioned.Nodes["n"].Status == NodeRunStatus.Succeeded, mentioned.Nodes["n"].Error?.Message);
        var asked = jira.Requests.Select(Uri.UnescapeDataString).ToList();
        Assert.Contains("jql=assignee = currentUser() AND statusCategory != Done ORDER BY updated DESC&", asked[0]);
        Assert.Contains("jql=comment ~ currentUser() AND updated >= \"-7d\" ORDER BY updated DESC&", asked[1]);
    }

    [PluginsRepositoryFact]
    public async Task Activity_gives_the_status_changes_and_comments_of_others_since_then_and_says_which_mention_me()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await ActiveJiraAsync();
        var credential = await CredentialAsync(jira.Address, Email, Token);

        var run = await nodegraph.RunAsync(Workflow("jira.activity", credential, """{ "hours": 2 }""", "{}"));

        var node = run.Nodes["n"];
        Assert.True(node.Status == NodeRunStatus.Succeeded, node.Error?.Message);
        var search = Uri.UnescapeDataString(jira.Requests.Single(r => r.Contains("/search/jql", StringComparison.Ordinal)));
        Assert.Contains("jql=((assignee = currentUser() OR comment ~ currentUser())) AND updated >= \"-121m\" ORDER BY updated DESC&", search);
        Assert.Contains("expand=changelog", search);

        // Oldest first. Left out: what I did myself, what is older than two hours, and the change of assignee.
        var events = node.Outputs!["event"].Select(i => i.Json!).ToList();
        Assert.Equal(["status", "comment"], events.Select(e => e["type"]!.GetValue<string>()));
        Assert.All(events, e => Assert.Equal(("WEB-12", "Checkout fails on Safari", "Bo Chen"),
            (e["issue"]!.GetValue<string>(), e["summary"]!.GetValue<string>(), e["by"]!["name"]!.GetValue<string>())));
        Assert.Equal(("In Progress", "In Review"), (events[0]["from"]!.GetValue<string>(), events[0]["to"]!.GetValue<string>()));
        Assert.Equal(("503", true, "[~accountid:acc-1] can you check?", $"{jira.Address}/browse/WEB-12?focusedCommentId=503"),
            (events[1]["commentId"]!.GetValue<string>(), events[1]["mentionsMe"]!.GetValue<bool>(), events[1]["text"]!.GetValue<string>(),
             events[1]["commentUrl"]!.GetValue<string>()));
    }

    [PluginsRepositoryFact]
    public async Task Activity_can_keep_my_own_and_other_fields_or_only_the_comments_that_mention_me()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await ActiveJiraAsync();
        var credential = await CredentialAsync(jira.Address, Email, Token);

        var everything = await nodegraph.RunAsync(Workflow("jira.activity", credential,
            """{ "hours": 2, "skipMine": false, "otherChanges": true }""", """{ "jql": { "value": "project = WEB order by key" } }"""));
        var mentions = await nodegraph.RunAsync(Workflow("jira.activity", credential,
            """{ "hours": 2, "skipMine": false, "statusChanges": false, "onlyMentions": true }""", "{}"));

        Assert.True(everything.Nodes["n"].Status == NodeRunStatus.Succeeded, everything.Nodes["n"].Error?.Message);
        Assert.Contains("jql=(project = WEB) AND updated >= ", Uri.UnescapeDataString(jira.Requests.First(r => r.Contains("/search/jql", StringComparison.Ordinal))));
        Assert.Equal([("status", "In Review"), ("field", "Sam Lee"), ("status", "Done"), ("comment", null), ("comment", null)],
            everything.Nodes["n"].Outputs!["event"].Select(i => (i.Json!["type"]!.GetValue<string>(), i.Json!["to"]?.GetValue<string>())));
        Assert.Equal("503", Assert.Single(mentions.Nodes["n"].Outputs!["event"]).Json!["commentId"]!.GetValue<string>());
        // With no changes asked for, the issues come without their history.
        Assert.DoesNotContain("expand=changelog", jira.Requests.Last(r => r.Contains("/search/jql", StringComparison.Ordinal)));
    }

    [PluginsRepositoryFact]
    public async Task Activity_since_the_last_run_tells_nothing_twice()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "jira");
        await using var jira = await ActiveJiraAsync();
        var credential = await CredentialAsync(jira.Address, Email, Token);
        var saved = await nodegraph.Service.SaveWorkflowAsync(Workflow("jira.activity", credential, """{ "hours": 2, "sinceLastRun": true }""", "{}"));

        var first = await nodegraph.RunAsync(saved.Workflow);
        var second = await nodegraph.RunAsync(saved.Workflow);

        Assert.True(first.Nodes["n"].Status == NodeRunStatus.Succeeded, first.Nodes["n"].Error?.Message);
        Assert.Equal(2, first.Nodes["n"].OutputCounts!.GetValueOrDefault("event"));
        Assert.True(second.Nodes["n"].Status == NodeRunStatus.Succeeded, second.Nodes["n"].Error?.Message);
        Assert.Equal(0, second.Nodes["n"].OutputCounts!.GetValueOrDefault("event"));
        // The second run asks only for what changed since the first: a minute or two, not two hours.
        var searches = jira.Requests.Where(r => r.Contains("/search/jql", StringComparison.Ordinal)).Select(Uri.UnescapeDataString).ToList();
        Assert.Contains("updated >= \"-121m\"", searches[0]);
        Assert.Matches("updated >= \"-[12]m\"", searches[1]);
    }

    // A Jira where WEB-12 had, in the last half hour: Bo move it to In Review and assign it, me move it to Done, me comment,
    // and Bo comment with a mention of me. Three days ago: another status change and a comment.
    private static Task<StandInApi> ActiveJiraAsync()
    {
        static string At(double minutesAgo) => DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToString("yyyy-MM-dd'T'HH:mm:ss.fff") + "+0000";
        const string bo = """{ "displayName": "Bo Chen", "accountId": "acc-2" }""";
        const string me = """{ "displayName": "Sam Lee", "accountId": "acc-1" }""";
        var history = $$"""
            "changelog": { "histories": [
              { "id": "3", "author": {{me}}, "created": "{{At(20)}}", "items": [ { "field": "status", "fromString": "In Review", "toString": "Done" } ] },
              { "id": "2", "author": {{bo}}, "created": "{{At(30)}}", "items": [
                  { "field": "status", "fromString": "In Progress", "toString": "In Review" },
                  { "field": "assignee", "fromString": null, "toString": "Sam Lee" } ] },
              { "id": "1", "author": {{bo}}, "created": "{{At(3 * 24 * 60)}}", "items": [ { "field": "status", "fromString": "To Do", "toString": "In Progress" } ] } ] },
            """;
        var comments = $$"""
            { "startAt": 0, "maxResults": 50, "total": 3, "comments": [
              { "id": "503", "author": {{bo}}, "body": "[~accountid:acc-1] can you check?", "created": "{{At(10)}}" },
              { "id": "502", "author": {{me}}, "body": "Fix is in review.", "created": "{{At(15)}}" },
              { "id": "501", "author": {{bo}}, "body": "Seen on iOS 18 too.", "created": "{{At(3 * 24 * 60)}}" } ] }
            """;
        return StandInApi.StartAsync((_, request) => request.Path.Value switch
        {
            _ when request.Headers.Authorization != Basic => new(401),
            "/rest/api/2/myself" => new(200, me),
            "/rest/api/2/search/jql" => new(200, $$"""{ "issues": [ {{Web12.Replace("\"fields\":", history + "\"fields\":")}} ] }"""),
            "/rest/api/2/issue/WEB-12/comment" => new(200, comments),
            _ => new(404),
        });
    }

    private static Workflows.WorkflowDefinition Workflow(string type, string credential, string parameters, string inputs) => NodeGraphFixture.Workflow($$$"""
        {
          "name": "Jira",
          "nodes": [
            { "id": "t", "type": "core.manual-trigger", "name": "Start" },
            { "id": "n", "type": "{{{type}}}", "name": "Node", "parameters": {{{parameters}}}, "inputs": {{{inputs}}},
              "credentials": { "site": "{{{credential}}}" } }
          ],
          "connections": [ { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "n", "port": "trigger" } } ]
        }
        """);

    private async Task<string> CredentialAsync(string url, string? email, string token) =>
        (await nodegraph.Service.CreateCredentialAsync(new SaveCredentialRequest($"Jira {Guid.NewGuid():N}", "jira.site",
            new Dictionary<string, string?> { ["url"] = url, ["email"] = email, ["token"] = token }))).Id;
}
