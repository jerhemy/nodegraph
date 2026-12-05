using System.Security.Cryptography;
using System.Text;
using Nodecraft.Abstractions;

namespace Nodecraft.Nodes.Core;

public enum EncodeOperation
{
    Sha256,
    Sha512,
    Sha1,
    Md5,
    HmacSha256,
    Base64Encode,
    Base64Decode,
    UrlEncode,
    UrlDecode,
    HexEncode,
}

[Node("data.encode", "Hash / Encode", Category = "Data/Encoding", Icon = "hash",
      Description = "Hashes text (SHA-256, MD5, HMAC…) or converts it to and from Base64, URL or hex encoding.")]
public sealed partial class EncodeNode : NodeBase
{
    [Parameter("Operation")]
    public EncodeOperation Operation { get; set; } = EncodeOperation.Sha256;

    [Input("Text", Required = true)]
    public partial string Text { get; set; }

    [Input("Key", Description = "The HMAC secret."), ShowWhen(nameof(Operation), EncodeOperation.HmacSha256)]
    public partial string? Key { get; set; }

    [Parameter("Hash output", Description = "How hash bytes are written."),
     ShowWhen(nameof(Operation), EncodeOperation.Sha256, EncodeOperation.Sha512, EncodeOperation.Sha1, EncodeOperation.Md5, EncodeOperation.HmacSha256)]
    public HashOutput HashFormat { get; set; } = HashOutput.Hex;

    [Output("Text")]
    public partial string Result { get; set; }

    public override ValueTask ExecuteAsync(INodeContext context, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(Text ?? "");
        Result = Operation switch
        {
            EncodeOperation.Sha256 => Format(SHA256.HashData(bytes)),
            EncodeOperation.Sha512 => Format(SHA512.HashData(bytes)),
            EncodeOperation.Sha1 => Format(SHA1.HashData(bytes)),
            EncodeOperation.Md5 => Format(MD5.HashData(bytes)),
            EncodeOperation.HmacSha256 => Format(HMACSHA256.HashData(Encoding.UTF8.GetBytes(
                string.IsNullOrEmpty(Key) ? throw new NodeExecutionException("HMAC needs a key.") { Port = "key" } : Key), bytes)),
            EncodeOperation.Base64Encode => Convert.ToBase64String(bytes),
            EncodeOperation.Base64Decode => DecodeBase64(Text ?? ""),
            EncodeOperation.UrlEncode => Uri.EscapeDataString(Text ?? ""),
            EncodeOperation.UrlDecode => Uri.UnescapeDataString(Text ?? ""),
            EncodeOperation.HexEncode => Convert.ToHexStringLower(bytes),
            _ => throw new NodeExecutionException($"Unknown operation {Operation}."),
        };
        return ValueTask.CompletedTask;
    }

    private string Format(byte[] hash) => HashFormat == HashOutput.Base64 ? Convert.ToBase64String(hash) : Convert.ToHexStringLower(hash);

    private static string DecodeBase64(string text)
    {
        // Accept URL-safe base64 and missing padding too.
        var normalized = text.Trim().Replace('-', '+').Replace('_', '/');
        normalized = normalized.PadRight(normalized.Length + ((4 - normalized.Length % 4) % 4), '=');
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
        }
        catch (FormatException e)
        {
            throw new NodeExecutionException($"The text isn't valid base64: {e.Message}", e) { Port = "text" };
        }
    }
}

public enum HashOutput
{
    Hex,
    Base64,
}
