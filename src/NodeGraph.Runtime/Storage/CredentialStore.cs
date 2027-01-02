using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NodeGraph.Abstractions;
using NodeGraph.Engine;
using NodeGraph.Workflows;
using Microsoft.AspNetCore.DataProtection;

namespace NodeGraph.Runtime.Storage;

/// <summary>A credential as stored on disk: plain fields, plus the secret fields encrypted as one blob.</summary>
public sealed record StoredCredential
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Type { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public Dictionary<string, string> Fields { get; init; } = [];

    /// <summary>The secret fields as a JSON object, protected with ASP.NET Core Data Protection.</summary>
    public string? Secrets { get; init; }

    /// <summary>Names of the secret fields that have a value (so the editor can show "saved").</summary>
    public List<string> SecretFields { get; init; } = [];
}

/// <summary>What the editor lists of a credential. Never contains secret values: those are asked for one credential at a time.</summary>
public sealed record CredentialSummary(
    string Id,
    string Name,
    string Type,
    string Source,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<string> SecretsSet)
{
    public IReadOnlyList<string> UsedBy { get; init; } = [];
}

/// <summary>
/// Create or update a credential. For secret fields on update: leave the field out (or null) to keep the saved
/// value, send "" to clear it, or send a new value to replace it.
/// </summary>
public sealed record SaveCredentialRequest(string Name, string Type, Dictionary<string, string?>? Fields);

public sealed class CredentialValidationException(string message) : Exception(message);

/// <summary>
/// Credentials saved from the editor, one JSON file per credential in <c>data/credentials</c>. Secret fields (as
/// declared by the credential type) are encrypted at rest; everything else is plain so the editor can show it.
/// </summary>
public sealed class EncryptedCredentialStore
{
    // Part of the encryption, so it keeps the name NodeGraph had when credentials were first saved.
    private const string Purpose = "Nodecraft.Credentials.v1";

    private readonly string _directory;
    private readonly IDataProtector _protector;
    private readonly NodeTypeRegistry _registry;
    private readonly TimeProvider _time;
    private readonly JsonSerializerOptions _json;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public EncryptedCredentialStore(string directory, IDataProtectionProvider protection, NodeTypeRegistry registry,
        TimeProvider time, JsonSerializerOptions json)
    {
        _directory = directory;
        _protector = protection.CreateProtector(Purpose);
        _registry = registry;
        _time = time;
        _json = new JsonSerializerOptions(json) { WriteIndented = true };
        Directory.CreateDirectory(_directory);
    }

    public async Task<IReadOnlyList<StoredCredential>> ListAsync(CancellationToken ct)
    {
        var all = new List<StoredCredential>();
        foreach (var file in Directory.EnumerateFiles(_directory, "cred_*.json"))
        {
            if (await ReadAsync(file, ct) is { } credential)
            {
                all.Add(credential);
            }
        }

        return all.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Task<StoredCredential?> GetAsync(string id, CancellationToken ct) =>
        IsValidId(id) ? ReadAsync(PathFor(id), ct) : Task.FromResult<StoredCredential?>(null);

    public async Task<StoredCredential> CreateAsync(SaveCredentialRequest request, CancellationToken ct)
    {
        var type = TypeOf(request.Type);
        var now = _time.GetUtcNow();
        var credential = Apply(new StoredCredential
        {
            Id = "cred_" + Guid.CreateVersion7().ToString("N"),
            Name = "",
            Type = type.Type,
            CreatedAt = now,
        }, request, type, existingSecrets: []);

        await _lock.WaitAsync(ct);
        try
        {
            await WriteAsync(credential with { UpdatedAt = now }, ct);
        }
        finally
        {
            _lock.Release();
        }

        return credential with { UpdatedAt = now };
    }

    public async Task<StoredCredential?> UpdateAsync(string id, SaveCredentialRequest request, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var current = await GetAsync(id, ct);
            if (current is null)
            {
                return null;
            }

            if (!string.Equals(current.Type, request.Type, StringComparison.Ordinal))
            {
                throw new CredentialValidationException("A credential's type can't change. Create a new credential instead.");
            }

            var updated = Apply(current, request, TypeOf(current.Type), Unprotect(current)) with { UpdatedAt = _time.GetUtcNow() };
            await WriteAsync(updated, ct);
            return updated;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct)
    {
        if (!IsValidId(id))
        {
            return false;
        }

        await _lock.WaitAsync(ct);
        try
        {
            var path = PathFor(id);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>All fields, secrets decrypted, as the JSON a node's credential class is bound from.</summary>
    public async Task<JsonObject?> ResolveAsync(string id, CancellationToken ct)
    {
        if (await GetAsync(id, ct) is not { } credential)
        {
            return null;
        }

        var json = new JsonObject();
        foreach (var (name, value) in credential.Fields)
        {
            json[name] = value;
        }

        foreach (var (name, value) in Unprotect(credential))
        {
            json[name] = value;
        }

        return json;
    }

    /// <summary>The saved secret values, decrypted, for the editor's "Show". Null when there's no such credential.</summary>
    /// <exception cref="NodeExecutionException">The keys that encrypted them are gone.</exception>
    public async Task<IReadOnlyDictionary<string, string>?> RevealAsync(string id, CancellationToken ct) =>
        await GetAsync(id, ct) is { } credential ? Unprotect(credential) : null;

    private StoredCredential Apply(StoredCredential current, SaveCredentialRequest request, CredentialTypeDescriptor type,
        Dictionary<string, string> existingSecrets)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new CredentialValidationException("Give the credential a name.");
        }

        var incoming = request.Fields ?? [];
        var unknown = incoming.Keys.Where(k => type.Fields.All(f => f.Name != k)).ToList();
        if (unknown.Count > 0)
        {
            throw new CredentialValidationException($"{type.DisplayName} has no field {string.Join(", ", unknown.Select(u => $"'{u}'"))}.");
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var secrets = new Dictionary<string, string>(existingSecrets, StringComparer.Ordinal);
        foreach (var field in type.Fields)
        {
            incoming.TryGetValue(field.Name, out var value);
            if (field.Secret)
            {
                if (value is null)
                {
                    continue; // not sent: keep what's saved
                }

                if (value.Length == 0)
                {
                    secrets.Remove(field.Name);
                }
                else
                {
                    secrets[field.Name] = value;
                }
            }
            else
            {
                var text = value ?? (incoming.ContainsKey(field.Name) ? null : current.Fields.GetValueOrDefault(field.Name));
                if (!string.IsNullOrEmpty(text))
                {
                    fields[field.Name] = text;
                }
            }
        }

        var missing = type.Fields
            .Where(f => f.Required && !(f.Secret ? secrets.ContainsKey(f.Name) : fields.ContainsKey(f.Name)))
            .Select(f => f.DisplayName)
            .ToList();
        if (missing.Count > 0)
        {
            throw new CredentialValidationException($"Fill in {string.Join(", ", missing)}.");
        }

        return current with
        {
            Name = name,
            Fields = fields,
            Secrets = secrets.Count == 0 ? null : _protector.Protect(JsonSerializer.Serialize(secrets)),
            SecretFields = secrets.Keys.Order(StringComparer.Ordinal).ToList(),
        };
    }

    private Dictionary<string, string> Unprotect(StoredCredential credential)
    {
        if (credential.Secrets is null)
        {
            return new(StringComparer.Ordinal);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(_protector.Unprotect(credential.Secrets))
                ?? new(StringComparer.Ordinal);
        }
        catch (CryptographicException e)
        {
            throw new NodeExecutionException(
                $"Credential '{credential.Name}' can't be decrypted: the encryption keys in data/keys are missing or belong to another installation. Re-enter its secrets.", e);
        }
    }

    private CredentialTypeDescriptor TypeOf(string type) =>
        _registry.FindCredentialType(type)
        ?? throw new CredentialValidationException($"No installed node uses credential type '{type}'.");

    private async Task<StoredCredential?> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<StoredCredential>(stream, _json, ct);
    }

    private async Task WriteAsync(StoredCredential credential, CancellationToken ct)
    {
        var path = PathFor(credential.Id);
        var temp = path + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, credential, _json, ct);
        }

        File.Move(temp, path, overwrite: true);
    }

    private string PathFor(string id) => Path.Combine(_directory, id + ".json");

    private static bool IsValidId(string id) =>
        id.Length is > 5 and <= 64 && id.StartsWith("cred_", StringComparison.Ordinal) && id[5..].All(char.IsAsciiLetterOrDigit);
}

/// <summary>Resolves credential ids from the encrypted store first, then from the legacy credentials.json file.</summary>
public sealed class CompositeCredentialProvider(EncryptedCredentialStore store, FileCredentialProvider file) : ICredentialProvider
{
    public async ValueTask<TCredential?> GetAsync<TCredential>(string credentialId, CancellationToken cancellationToken)
        where TCredential : class
    {
        if (credentialId.StartsWith("cred_", StringComparison.Ordinal))
        {
            var json = await store.ResolveAsync(credentialId, cancellationToken).ConfigureAwait(false);
            return json is null ? null : NodeValueConverter.FromJson<TCredential>(json);
        }

        return await file.GetAsync<TCredential>(credentialId, cancellationToken).ConfigureAwait(false);
    }
}
