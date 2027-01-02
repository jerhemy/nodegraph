using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace NodeGraph.Server.Tests;

/// <summary>The backup of the whole install over the REST API, up to the restart that applies a restore.</summary>
public sealed class BackupApiTests(ApiTests.Factory factory) : IClassFixture<ApiTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task A_backup_is_downloaded_uploaded_again_and_waits_for_the_restart_once_confirmed()
    {
        var credential = await PostAsync("/api/credentials", """
            { "name": "Shop", "type": "http.bearer", "fields": { "token": "tok-api-secret-value" } }
            """, HttpStatusCode.Created);
        var workflow = await PostAsync("/api/workflows", """{ "name": "Backed up" }""", HttpStatusCode.Created);
        var workflowId = workflow["workflow"]!["id"]!.GetValue<string>();

        var download = await _client.GetAsync("/api/backup?runs=false");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/zip", download.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Matches(@"^nodegraph-backup-\d{8}-\d{4}\.zip$", download.Content.Headers.ContentDisposition.FileName!.Trim('"'));
        Assert.True(download.Headers.CacheControl!.NoStore);
        var bytes = await download.Content.ReadAsByteArrayAsync();

        using (var zip = new ZipArchive(new MemoryStream(bytes)))
        {
            var names = zip.Entries.Select(e => e.FullName).ToList();
            Assert.Contains($"data/workflows/{workflowId}.json", names);
            Assert.Contains($"data/credentials/{credential["id"]!.GetValue<string>()}.json", names);
            Assert.Contains(names, n => n.StartsWith("data/keys/", StringComparison.Ordinal));
            using var manifest = zip.GetEntry("backup.json")!.Open();
            var described = JsonNode.Parse(manifest)!;
            Assert.Equal("nodegraph.backup", described["format"]!.GetValue<string>());
            Assert.False(described["runs"]!.GetValue<bool>());
            Assert.Equal(1, described["contents"]!["credentials"]!.GetValue<int>());
        }

        // Nothing waits until a backup is uploaded; a form post from another site's page isn't one.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.GetAsync("/api/backup/restore")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync("/api/backup/restore")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/api/backup/restore/apply", null)).StatusCode);
        var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", "backup.zip" } };
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await _client.PostAsync("/api/backup/restore", form)).StatusCode);
        var notBackup = await _client.PostAsync("/api/backup/restore", Zip("hello"u8.ToArray()));
        Assert.Equal(HttpStatusCode.BadRequest, notBackup.StatusCode);
        Assert.Contains("isn't a zip", (await notBackup.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>());

        var staged = await _client.PostAsync("/api/backup/restore", Zip(bytes));
        Assert.Equal(HttpStatusCode.OK, staged.StatusCode);
        var restore = (await staged.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(1, restore["backup"]!["contents"]!["workflows"]!.GetValue<int>());
        Assert.True(restore["current"]!["workflows"]!.GetValue<int>() >= 1);
        Assert.False(restore["applying"]!.GetValue<bool>());
        Assert.Contains(restore["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("run history", StringComparison.Ordinal));
        Assert.False((await _client.GetFromJsonAsync<JsonObject>("/api/backup/restore"))!["applying"]!.GetValue<bool>());

        // Confirmed without the restart: it waits, and no other upload takes its place.
        var applied = await _client.PostAsJsonAsync("/api/backup/restore/apply", new { inactive = true, restart = false });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        var answer = (await applied.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.False(answer["restarting"]!.GetValue<bool>());
        Assert.True(answer["restore"]!["applying"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/api/backup/restore", Zip(bytes))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/workflows/{workflowId}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync("/api/backup/restore")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.GetAsync("/api/backup/restore")).StatusCode);
        Assert.False(Directory.Exists(Path.Combine(factory.DataPath, "restore-pending")));
    }

    private static ByteArrayContent Zip(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        return content;
    }

    private async Task<JsonObject> PostAsync(string url, string json, HttpStatusCode expected)
    {
        var response = await _client.PostAsync(url, new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }
}
