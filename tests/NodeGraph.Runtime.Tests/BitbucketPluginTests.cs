using System.Text;
using NodeGraph.Engine.Runs;
using NodeGraph.Runtime.Storage;

namespace NodeGraph.Runtime.Tests;

/// <summary>The plugin repository's bitbucket.cs, against a stand-in Bitbucket that answers the routes its nodes read.</summary>
public sealed class BitbucketPluginTests(RepositoryPluginsFixture nodegraph) : IClassFixture<RepositoryPluginsFixture>
{
    private const string Email = "sam@example.test";
    private const string Token = "bitbucket-test-token";
    private const string Repo = "/2.0/repositories/acme/website";
    private static readonly string Basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Email}:{Token}"));

    private const string Pr7 = """
        { "id": 7, "title": "Fix checkout on Safari", "state": "OPEN", "draft": false, "description": "Fixes WEB-12.",
          "author": { "display_name": "Sam Lee", "account_id": "acc-1" },
          "source": { "branch": { "name": "fix/checkout" } },
          "destination": { "branch": { "name": "main" }, "repository": { "full_name": "acme/website" } },
          "comment_count": 2, "task_count": 0,
          "reviewers": [ { "display_name": "Bo Chen", "account_id": "acc-2" } ],
          "participants": [ { "user": { "display_name": "Bo Chen", "account_id": "acc-2" }, "role": "REVIEWER", "approved": true, "state": "approved" } ],
          "created_on": "2026-12-18T09:00:00+00:00", "updated_on": "2026-12-20T10:00:00+00:00",
          "links": { "html": { "href": "https://bitbucket.org/acme/website/pull-requests/7" } } }
        """;

    private const string Pr8 = """
        { "id": 8, "title": "Add Apple Pay", "state": "OPEN", "author": { "display_name": "Bo Chen", "account_id": "acc-2" },
          "source": { "branch": { "name": "apple-pay" } }, "destination": { "branch": { "name": "main" }, "repository": { "full_name": "acme/website" } } }
        """;

    [PluginsRepositoryFact]
    public async Task Bitbucket_plugin_registers_its_nodes_and_credential()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "bitbucket");

        var types = nodegraph.Service.NodeTypes().Where(t => t.Type.StartsWith("bitbucket.", StringComparison.Ordinal)).ToDictionary(t => t.Type);
        Assert.Equal(["bitbucket.branches", "bitbucket.commits", "bitbucket.file", "bitbucket.pipelines", "bitbucket.pull-request",
            "bitbucket.pull-requests", "bitbucket.repositories"], types.Keys.Order(StringComparer.Ordinal));
        Assert.All(types.Values, t => Assert.Equal("Bitbucket", t.Category));
        var account = nodegraph.Service.CredentialTypes().Single(t => t.Type == "bitbucket.account");
        Assert.Equal(["email", "token", "workspace", "apiUrl"], account.Fields.Select(f => f.Name));
    }

    [PluginsRepositoryFact]
    public async Task List_pull_requests_follows_next_within_the_api_and_never_takes_the_token_elsewhere()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "bitbucket");
        await using var elsewhere = await StandInApi.StartAsync((_, _) => new(200, """{ "values": [ { "id": 666 } ] }"""));
        await using var bitbucket = await StandInApi.StartAsync((api, request) => (request.Path.Value, request.Query["page"].ToString()) switch
        {
            _ when request.Headers.Authorization != Basic => new(401),
            (Repo + "/pullrequests", "") => new(200, $$"""{ "values": [ {{Pr7}} ], "next": "{{api.Address}}{{Repo}}/pullrequests?page=2" }"""),
            (Repo + "/pullrequests", "2") => new(200, $$"""{ "values": [ {{Pr8}} ], "next": "{{elsewhere.Address}}/2.0/more" }"""),
            _ => new(404),
        });
        var credential = await CredentialAsync(bitbucket.Address, Email, Token, workspace: "acme");

        // The repository is named without a workspace: the credential's is used.
        var run = await nodegraph.RunAsync(Workflow("bitbucket.pull-requests", credential,
            """{ "filter": "destination.branch.name = \"main\"" }""", """{ "repository": { "value": "website" } }"""));

        var node = run.Nodes["n"];
        Assert.True(node.Status == NodeRunStatus.Succeeded, node.Error?.Message);
        Assert.Empty(elsewhere.Seen);
        Assert.Equal(2, bitbucket.Seen.Count);
        Assert.Contains("state=OPEN", bitbucket.Seen[0].Request);
        Assert.Contains("q=destination.branch.name%20%3D%20%22main%22", bitbucket.Seen[0].Request);

        var pullRequests = node.Outputs!["pullRequest"].Select(i => i.Json!).ToList();
        Assert.Equal([7, 8], pullRequests.Select(p => p["id"]!.GetValue<int>()));
        var first = pullRequests[0];
        Assert.Equal(("Fix checkout on Safari", "OPEN", "fix/checkout", "main", "acme/website", "Sam Lee"),
            (first["title"]!.GetValue<string>(), first["state"]!.GetValue<string>(), first["source"]!.GetValue<string>(),
             first["destination"]!.GetValue<string>(), first["repository"]!.GetValue<string>(), first["author"]!["name"]!.GetValue<string>()));
        Assert.Equal("https://bitbucket.org/acme/website/pull-requests/7", first["url"]!.GetValue<string>());
        Assert.Equal(["Bo Chen"], first["approvedBy"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
    }

    [PluginsRepositoryFact]
    public async Task List_pull_requests_asks_for_every_state_when_told_to()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "bitbucket");
        await using var bitbucket = await StandInApi.StartAsync((_, _) => new(200, """{ "values": [] }"""));
        var credential = await CredentialAsync(bitbucket.Address, Email, Token);

        var run = await nodegraph.RunAsync(Workflow("bitbucket.pull-requests", credential, """{ "state": "all" }""",
            """{ "repository": { "value": "https://bitbucket.org/acme/website/src/main/" } }"""));

        Assert.True(run.Nodes["n"].Status == NodeRunStatus.Succeeded, run.Nodes["n"].Error?.Message);
        var request = Assert.Single(bitbucket.Seen).Request;
        Assert.StartsWith($"GET {Repo}/pullrequests?", request);
        Assert.All(new[] { "state=OPEN", "state=MERGED", "state=DECLINED", "state=SUPERSEDED" }, state => Assert.Contains(state, request));
    }

    [PluginsRepositoryFact]
    public async Task Get_pull_request_adds_the_diff_through_a_redirect_and_the_comments_that_arent_deleted()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "bitbucket");
        const string diff = "diff --git a/pay.js b/pay.js\n-old\n+new\n";
        await using var bitbucket = await StandInApi.StartAsync((api, request) => request.Path.Value switch
        {
            _ when request.Headers.Authorization != Basic => new(401),
            Repo + "/pullrequests/7" => new(200, Pr7),
            // Bitbucket answers the diff with a redirect to another address of the API, which wants the token too.
            Repo + "/pullrequests/7/diff" => new(302, Location: $"{api.Address}{Repo}/diff/acme/website:abc%0Ddef?from_pullrequest_id=7"),
            _ when request.Path.Value!.StartsWith(Repo + "/diff/", StringComparison.Ordinal) => new(200, diff, "text/plain"),
            Repo + "/pullrequests/7/comments" => new(200, """
                { "values": [
                  { "id": 1, "user": { "display_name": "Bo Chen", "account_id": "acc-2" }, "content": { "raw": "Why not a guard here?" },
                    "inline": { "path": "pay.js", "to": 14 }, "created_on": "2026-12-19T10:00:00+00:00" },
                  { "id": 2, "deleted": true, "content": { "raw": "" } },
                  { "id": 3, "user": { "display_name": "Sam Lee", "account_id": "acc-1" }, "content": { "raw": "Done." }, "parent": { "id": 1 } } ] }
                """),
            _ => new(404),
        });
        var credential = await CredentialAsync(bitbucket.Address, Email, Token);

        var run = await nodegraph.RunAsync(Workflow("bitbucket.pull-request", credential,
            """{ "includeDiff": true, "includeComments": true }""", """{ "repository": { "value": "acme/website" }, "id": { "value": 7 } }"""));

        var node = run.Nodes["n"];
        Assert.True(node.Status == NodeRunStatus.Succeeded, node.Error?.Message);
        var pullRequest = Assert.Single(node.Outputs!["pullRequest"]).Json!;
        Assert.Equal((7, diff, false), (pullRequest["id"]!.GetValue<int>(), pullRequest["diff"]!.GetValue<string>(), pullRequest["diffCut"]!.GetValue<bool>()));
        Assert.Equal(["Bo Chen"], pullRequest["reviewers"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        var comments = pullRequest["comments"]!.AsArray();
        Assert.Equal([1, 3], comments.Select(c => c!["id"]!.GetValue<int>()));
        Assert.Equal(("Why not a guard here?", "pay.js", 14), (comments[0]!["text"]!.GetValue<string>(), comments[0]!["file"]!.GetValue<string>(), comments[0]!["line"]!.GetValue<int>()));
        Assert.Equal(1, comments[1]!["replyTo"]!.GetValue<int>());
    }

    [PluginsRepositoryFact]
    public async Task Get_file_looks_a_branch_up_and_reads_the_file_at_its_commit()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "bitbucket");
        const string hash = "0123456789abcdef0123456789abcdef01234567";
        await using var bitbucket = await StandInApi.StartAsync((_, request) => (request.Path.Value, request.Query["format"].ToString()) switch
        {
            _ when request.Headers.Authorization != Basic => new(401),
            (Repo, _) => new(200, """{ "slug": "website", "mainbranch": { "name": "main" } }"""),
            (Repo + "/refs/branches/main", _) => new(200, $$"""{ "name": "main", "target": { "hash": "{{hash}}" } }"""),
            (Repo + "/refs/branches/release/2.4", _) => new(200, $$"""{ "name": "release/2.4", "target": { "hash": "{{hash}}" } }"""),
            (Repo + "/src/" + hash + "/docs/read me.md", "meta") => new(200, """{ "type": "commit_file", "path": "docs/read me.md", "size": 16 }"""),
            (Repo + "/src/" + hash + "/docs/read me.md", _) => new(200, "# Website\n\nHello", "text/markdown"),
            (Repo + "/src/" + hash + "/docs", "meta") => new(200, """{ "type": "commit_directory", "path": "docs" }"""),
            (Repo + "/src/" + hash + "/docs", _) => new(200, """
                { "values": [ { "type": "commit_file", "path": "docs/read me.md", "size": 16 }, { "type": "commit_directory", "path": "docs/img" } ] }
                """),
            _ => new(404, """{ "type": "error", "error": { "message": "No such file or directory: docs/nope.md" } }"""),
        });
        var credential = await CredentialAsync(bitbucket.Address, Email, Token);

        var file = await nodegraph.RunAsync(Workflow("bitbucket.file", credential, "{}",
            """{ "repository": { "value": "acme/website" }, "path": { "value": "/docs/read me.md" }, "branch": { "value": "release/2.4" } }"""));
        var folder = await nodegraph.RunAsync(Workflow("bitbucket.file", credential, "{}",
            """{ "repository": { "value": "acme/website" }, "path": { "value": "docs" } }"""));
        var missing = await nodegraph.RunAsync(Workflow("bitbucket.file", credential, "{}",
            """{ "repository": { "value": "acme/website" }, "path": { "value": "docs/nope.md" }, "branch": { "value": "0123456" } }"""));

        Assert.True(file.Nodes["n"].Status == NodeRunStatus.Succeeded, file.Nodes["n"].Error?.Message);
        var read = Assert.Single(file.Nodes["n"].Outputs!["file"]).Json!;
        Assert.Equal(("docs/read me.md", "file", hash, "# Website\n\nHello", 16L, false),
            (read["path"]!.GetValue<string>(), read["type"]!.GetValue<string>(), read["commit"]!.GetValue<string>(),
             read["text"]!.GetValue<string>(), read["size"]!.GetValue<long>(), read["cut"]!.GetValue<bool>()));

        // No branch named: the repository's main branch.
        Assert.True(folder.Nodes["n"].Status == NodeRunStatus.Succeeded, folder.Nodes["n"].Error?.Message);
        var listed = Assert.Single(folder.Nodes["n"].Outputs!["file"]).Json!;
        Assert.Equal("folder", listed["type"]!.GetValue<string>());
        Assert.Equal([("docs/read me.md", "file"), ("docs/img", "folder")],
            listed["entries"]!.AsArray().Select(e => (e!["path"]!.GetValue<string>(), e["type"]!.GetValue<string>())));

        // What looks like a commit is used as it is, with no look-up.
        Assert.Equal(NodeRunStatus.Failed, missing.Nodes["n"].Status);
        Assert.Contains("No such file or directory: docs/nope.md", missing.Nodes["n"].Error!.Message);
        Assert.Contains($"GET {Repo}/src/0123456/docs/nope.md?format=meta", bitbucket.Requests);
    }

    [PluginsRepositoryFact]
    public async Task List_pipelines_reads_numbered_pages_with_an_access_token()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "bitbucket");
        static string Run(int number, string result) => $$"""
            { "uuid": "run-{{number}}", "build_number": {{number}}, "state": { "name": "COMPLETED", "result": { "name": "{{result}}" } },
              "target": { "ref_name": "main", "commit": { "hash": "abc{{number}}" } }, "trigger": { "name": "PUSH" },
              "creator": { "display_name": "Sam Lee" }, "created_on": "2026-12-20T10:00:00Z", "completed_on": "2026-12-20T10:04:00Z", "duration_in_seconds": 240 }
            """;
        await using var bitbucket = await StandInApi.StartAsync((_, request) => (request.Path.Value, request.Query["page"].ToString()) switch
        {
            _ when request.Headers.Authorization != $"Bearer {Token}" => new(401),
            (Repo + "/pipelines/", "") => new(200, $$"""{ "page": 1, "pagelen": 2, "size": 3, "values": [ {{Run(31, "SUCCESSFUL")}}, {{Run(30, "FAILED")}} ] }"""),
            (Repo + "/pipelines/", "2") => new(200, $$"""{ "page": 2, "pagelen": 2, "size": 3, "values": [ {{Run(29, "SUCCESSFUL")}} ] }"""),
            _ => new(404),
        });
        var credential = await CredentialAsync(bitbucket.Address, null, Token);

        var run = await nodegraph.RunAsync(Workflow("bitbucket.pipelines", credential, "{}",
            """{ "repository": { "value": "acme/website" }, "branch": { "value": "main" } }"""));

        var node = run.Nodes["n"];
        Assert.True(node.Status == NodeRunStatus.Succeeded, node.Error?.Message);
        Assert.Contains("sort=-created_on", bitbucket.Seen[0].Request);
        Assert.Contains("target.branch=main", bitbucket.Seen[0].Request);
        var pipelines = node.Outputs!["pipeline"].Select(i => i.Json!).ToList();
        Assert.Equal([(31, "SUCCESSFUL"), (30, "FAILED"), (29, "SUCCESSFUL")],
            pipelines.Select(p => (p["number"]!.GetValue<int>(), p["result"]!.GetValue<string>())));
        Assert.Equal(("COMPLETED", "main", "abc30", "PUSH", "Sam Lee", 240, "https://bitbucket.org/acme/website/pipelines/results/30"),
            (pipelines[1]["state"]!.GetValue<string>(), pipelines[1]["branch"]!.GetValue<string>(), pipelines[1]["commit"]!.GetValue<string>(),
             pipelines[1]["trigger"]!.GetValue<string>(), pipelines[1]["startedBy"]!["name"]!.GetValue<string>(),
             pipelines[1]["durationSeconds"]!.GetValue<int>(), pipelines[1]["url"]!.GetValue<string>()));
    }

    [PluginsRepositoryFact]
    public async Task Repositories_commits_and_branches_come_in_short_form()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "bitbucket");
        await using var bitbucket = await StandInApi.StartAsync((_, request) => request.Path.Value switch
        {
            "/2.0/repositories/acme" => new(200, """
                { "values": [ { "name": "Website", "slug": "website", "full_name": "acme/website", "workspace": { "slug": "acme" }, "project": { "key": "WEB" },
                    "is_private": true, "language": "typescript", "mainbranch": { "name": "main" }, "updated_on": "2026-12-20T10:00:00+00:00",
                    "links": { "html": { "href": "https://bitbucket.org/acme/website" } } } ] }
                """),
            Repo + "/commits" => new(200, """
                { "values": [ { "hash": "abc123", "message": "Fix checkout\n\nGuards the pay button.", "date": "2026-12-20T09:00:00+00:00",
                    "author": { "raw": "Sam Lee <sam@example.test>", "user": { "display_name": "Sam Lee", "account_id": "acc-1" } },
                    "parents": [ { "hash": "aaa111" } ] } ] }
                """),
            Repo + "/refs/branches" => new(200, """
                { "values": [ { "name": "fix/checkout", "target": { "hash": "abc123", "message": "Fix checkout", "date": "2026-12-20T09:00:00+00:00",
                    "author": { "raw": "Sam Lee <sam@example.test>" } } } ] }
                """),
            _ => new(404),
        });
        var credential = await CredentialAsync(bitbucket.Address, Email, Token, workspace: "acme");

        var repositories = await nodegraph.RunAsync(Workflow("bitbucket.repositories", credential, "{}", "{}"));
        var commits = await nodegraph.RunAsync(Workflow("bitbucket.commits", credential, """{ "limit": 5 }""",
            """{ "repository": { "value": "website" }, "branch": { "value": "fix/checkout" }, "path": { "value": "src/pay.js" } }"""));
        var branches = await nodegraph.RunAsync(Workflow("bitbucket.branches", credential, "{}", """{ "repository": { "value": "website" } }"""));

        Assert.True(repositories.Nodes["n"].Status == NodeRunStatus.Succeeded, repositories.Nodes["n"].Error?.Message);
        var repository = Assert.Single(repositories.Nodes["n"].Outputs!["repository"]).Json!;
        Assert.Equal(("acme/website", "WEB", true, "main", "https://bitbucket.org/acme/website"),
            (repository["fullName"]!.GetValue<string>(), repository["project"]!.GetValue<string>(), repository["private"]!.GetValue<bool>(),
             repository["mainBranch"]!.GetValue<string>(), repository["url"]!.GetValue<string>()));

        Assert.True(commits.Nodes["n"].Status == NodeRunStatus.Succeeded, commits.Nodes["n"].Error?.Message);
        var asked = bitbucket.Requests.Single(r => r.StartsWith($"GET {Repo}/commits", StringComparison.Ordinal));
        Assert.Contains("include=fix%2Fcheckout", asked);
        Assert.Contains("path=src%2Fpay.js", asked);
        Assert.Contains("pagelen=5", asked);
        var commit = Assert.Single(commits.Nodes["n"].Outputs!["commit"]).Json!;
        Assert.Equal(("abc123", "Fix checkout", "Sam Lee", "aaa111"),
            (commit["hash"]!.GetValue<string>(), commit["title"]!.GetValue<string>(), commit["author"]!["name"]!.GetValue<string>(), commit["parents"]![0]!.GetValue<string>()));

        Assert.True(branches.Nodes["n"].Status == NodeRunStatus.Succeeded, branches.Nodes["n"].Error?.Message);
        var branch = Assert.Single(branches.Nodes["n"].Outputs!["branch"]).Json!;
        Assert.Equal(("fix/checkout", "abc123", "Sam Lee"),
            (branch["name"]!.GetValue<string>(), branch["hash"]!.GetValue<string>(), branch["author"]!["name"]!.GetValue<string>()));
    }

    [PluginsRepositoryFact]
    public async Task A_refused_token_and_a_repository_with_no_workspace_say_what_is_wrong()
    {
        await PluginWait.LoadedAsync(nodegraph.Service, "bitbucket");
        await using var bitbucket = await StandInApi.StartAsync((_, _) => new(401));
        var credential = await CredentialAsync(bitbucket.Address, Email, "wrong");

        var refused = await nodegraph.RunAsync(Workflow("bitbucket.branches", credential, "{}", """{ "repository": { "value": "acme/website" } }"""));
        var unnamed = await nodegraph.RunAsync(Workflow("bitbucket.branches", credential, "{}", """{ "repository": { "value": "website" } }"""));

        Assert.Equal(NodeRunStatus.Failed, refused.Nodes["n"].Status);
        Assert.Contains("Bitbucket refused the sign-in", refused.Nodes["n"].Error!.Message);
        Assert.Equal(NodeRunStatus.Failed, unnamed.Nodes["n"].Status);
        Assert.Contains("names no workspace", unnamed.Nodes["n"].Error!.Message);
        Assert.Single(bitbucket.Seen);
    }

    private static Workflows.WorkflowDefinition Workflow(string type, string credential, string parameters, string inputs) => NodeGraphFixture.Workflow($$$"""
        {
          "name": "Bitbucket",
          "nodes": [
            { "id": "t", "type": "core.manual-trigger", "name": "Start" },
            { "id": "n", "type": "{{{type}}}", "name": "Node", "parameters": {{{parameters}}}, "inputs": {{{inputs}}},
              "credentials": { "account": "{{{credential}}}" } }
          ],
          "connections": [ { "id": "c1", "from": { "node": "t", "port": "fired" }, "to": { "node": "n", "port": "trigger" } } ]
        }
        """);

    private async Task<string> CredentialAsync(string address, string? email, string token, string? workspace = null) =>
        (await nodegraph.Service.CreateCredentialAsync(new SaveCredentialRequest($"Bitbucket {Guid.NewGuid():N}", "bitbucket.account",
            new Dictionary<string, string?> { ["email"] = email, ["token"] = token, ["workspace"] = workspace, ["apiUrl"] = address + "/2.0" }))).Id;
}
