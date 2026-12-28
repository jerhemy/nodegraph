using System.Text.Json;
using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine;

namespace NodeGraph.Runtime.Storage;

/// <summary>
/// Credentials from a JSON file (<c>data/credentials.json</c>): an object of credential id → fields.
/// String values may reference secrets kept elsewhere: <c>"env:NAME"</c> reads an environment variable and
/// <c>"file:path"</c> reads a file (e.g. a private key). The file is re-read when it changes.
/// </summary>
/// <example>
/// <code>
/// {
///   "pi-cluster": { "type": "ssh.login", "username": "pi", "privateKey": "file:~/.ssh/id_ed25519" },
///   "github":     { "type": "http.bearer", "token": "env:GITHUB_TOKEN" }
/// }
/// </code>
/// </example>
public sealed class FileCredentialProvider(string path) : ICredentialProvider
{
    private readonly Lock _lock = new();
    private (DateTime Stamp, JsonObject Credentials)? _cache;

    public string Path { get; } = path;

    public ValueTask<TCredential?> GetAsync<TCredential>(string credentialId, CancellationToken cancellationToken)
        where TCredential : class
    {
        if (Load().TryGetPropertyValue(credentialId, out var entry) && entry is JsonObject fields)
        {
            return ValueTask.FromResult<TCredential?>(NodeValueConverter.FromJson<TCredential>(Resolve(fields, credentialId)));
        }

        return ValueTask.FromResult<TCredential?>(null);
    }

    /// <summary>Credential ids and their declared types (never the values).</summary>
    public IReadOnlyList<(string Id, string? Type)> List() =>
        Load().Select(p => (p.Key, (p.Value as JsonObject)?["type"]?.GetValue<string>())).OrderBy(p => p.Key).ToList();

    private JsonObject Load()
    {
        lock (_lock)
        {
            if (!File.Exists(Path))
            {
                return [];
            }

            var stamp = File.GetLastWriteTimeUtc(Path);
            if (_cache is { } cached && cached.Stamp == stamp)
            {
                return cached.Credentials;
            }

            try
            {
                var parsed = JsonNode.Parse(File.ReadAllText(Path), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                    ?? throw new JsonException("The file must hold a JSON object of credential id → fields.");
                _cache = (stamp, parsed);
                return parsed;
            }
            catch (JsonException e)
            {
                throw new NodeExecutionException($"Couldn't read {Path}: {e.Message}");
            }
        }
    }

    private static JsonObject Resolve(JsonObject fields, string credentialId)
    {
        var resolved = new JsonObject();
        foreach (var (key, value) in fields)
        {
            resolved[key] = value is JsonValue v && v.TryGetValue<string>(out var text) ? JsonValue.Create(Expand(text, credentialId, key)) : value?.DeepClone();
        }

        return resolved;
    }

    private static string Expand(string value, string credentialId, string field)
    {
        if (value.StartsWith("env:", StringComparison.Ordinal))
        {
            return Environment.GetEnvironmentVariable(value[4..])
                ?? throw new NodeExecutionException($"Credential '{credentialId}': environment variable {value[4..]} (field '{field}') isn't set.");
        }

        if (value.StartsWith("file:", StringComparison.Ordinal))
        {
            var file = value[5..];
            if (file.StartsWith('~'))
            {
                file = System.IO.Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), file[1..]);
            }

            return File.Exists(file)
                ? File.ReadAllText(file)
                : throw new NodeExecutionException($"Credential '{credentialId}': file {file} (field '{field}') doesn't exist.");
        }

        return value;
    }
}
