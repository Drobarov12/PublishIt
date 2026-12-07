using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Buffers.Text;
using PublishIt.Core.Configuration;

namespace PublishIt.Storage;

/// <summary>
/// Signed download URLs: <c>base64url(json{b, n, exp}).base64url(HMAC-SHA256)</c>. The HMAC key is derived from
/// the JWT secret with a fixed label, so a signed-URL token can never be used as an API token or the other way round.
/// </summary>
public sealed class SignedUrls
{
    public const int MaxExpiresInSeconds = 365 * 24 * 3600;
    private readonly byte[] _key;
    private readonly TimeProvider _time;

    public SignedUrls(PublishItOptions options, TimeProvider? time = null)
    {
        _key = SHA256.HashData(Encoding.UTF8.GetBytes("publishit-storage-signed-url:" + options.JwtSecret));
        _time = time ?? TimeProvider.System;
    }

    private sealed record Payload(string B, string N, long Exp);

    public string CreateToken(string bucketId, string name, int expiresInSeconds)
    {
        var exp = _time.GetUtcNow().ToUnixTimeSeconds() + expiresInSeconds;
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Payload(bucketId, name, exp), StorageJson.Options));
        return payload + "." + Base64Url.EncodeToString(Sign(payload));
    }

    /// <summary>True if the token is authentic, not expired, and was made for exactly this bucket and name.</summary>
    public bool Validate(string? token, string bucketId, string name)
    {
        if (string.IsNullOrEmpty(token)) return false;
        var dot = token.IndexOf('.');
        if (dot <= 0) return false;
        var payloadPart = token[..dot];

        byte[] signature;
        Payload? payload;
        try
        {
            signature = Base64Url.DecodeFromChars(token.AsSpan(dot + 1));
            payload = JsonSerializer.Deserialize<Payload>(Base64Url.DecodeFromChars(payloadPart), StorageJson.Options);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(signature, Sign(payloadPart)) &&
               payload is not null &&
               payload.B == bucketId && payload.N == name &&
               payload.Exp > _time.GetUtcNow().ToUnixTimeSeconds();
    }

    private byte[] Sign(string payloadPart) => HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(payloadPart));

    /// <summary><c>{publicUrl}/storage/v1/object/sign/{bucket}/{path}?token=...</c>, path segments URL-encoded.</summary>
    public static string BuildUrl(string publicUrl, string bucketId, string name, string token) =>
        $"{publicUrl.TrimEnd('/')}/storage/v1/object/sign/{bucketId}/{EncodePath(name)}?token={Uri.EscapeDataString(token)}";

    public static string EncodePath(string name) => string.Join('/', name.Split('/').Select(Uri.EscapeDataString));
}
