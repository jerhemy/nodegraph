using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Nodecraft.Abstractions;

namespace Nodecraft.Engine;

/// <summary>Looks up stored credentials by id.</summary>
public interface ICredentialProvider
{
    /// <summary>Returns the credential, or null when it doesn't exist.</summary>
    ValueTask<TCredential?> GetAsync<TCredential>(string credentialId, CancellationToken cancellationToken)
        where TCredential : class;
}

/// <summary>Credentials held in memory as JSON (tests, or a host that loads them from configuration).</summary>
public sealed class InMemoryCredentialProvider : ICredentialProvider
{
    private readonly ConcurrentDictionary<string, JsonNode> _credentials = new(StringComparer.Ordinal);

    public InMemoryCredentialProvider Add(string id, object credential)
    {
        _credentials[id] = NodeValueConverter.ToJson(credential) ?? throw new ArgumentNullException(nameof(credential));
        return this;
    }

    public ValueTask<TCredential?> GetAsync<TCredential>(string credentialId, CancellationToken cancellationToken)
        where TCredential : class =>
        ValueTask.FromResult(_credentials.TryGetValue(credentialId, out var json)
            ? NodeValueConverter.FromJson<TCredential>(json)
            : null);
}

/// <summary>Per (workflow, node) state that survives across runs.</summary>
public interface INodeStateStore
{
    INodeState For(string workflowId, string nodeId);
}

public sealed class InMemoryNodeStateStore : INodeStateStore
{
    private readonly ConcurrentDictionary<(string, string, string), JsonNode?> _values = new();

    public INodeState For(string workflowId, string nodeId) => new State(this, workflowId, nodeId);

    private sealed class State(InMemoryNodeStateStore store, string workflowId, string nodeId) : INodeState
    {
        public ValueTask<JsonNode?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(store._values.TryGetValue((workflowId, nodeId, key), out var v) ? v?.DeepClone() : null);

        public ValueTask SetAsync(string key, JsonNode? value, CancellationToken cancellationToken = default)
        {
            store._values[(workflowId, nodeId, key)] = value?.DeepClone();
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            store._values.TryRemove((workflowId, nodeId, key), out _);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Keeps blobs in memory. Fine for a single process; agents will need a shared store.</summary>
public sealed class InMemoryBlobStore : IBlobStore
{
    private readonly ConcurrentDictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

    public async ValueTask<BlobRef> PutAsync(Stream content, string mimeType, string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var id = "blob_" + Guid.CreateVersion7().ToString("N");
        _blobs[id] = buffer.ToArray();
        return new BlobRef(id, mimeType, buffer.Length, fileName);
    }

    public ValueTask<Stream> OpenReadAsync(BlobRef blob, CancellationToken cancellationToken = default) =>
        _blobs.TryGetValue(blob.Id, out var bytes)
            ? ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false))
            : throw new FileNotFoundException($"Blob {blob.Id} doesn't exist.");
}
