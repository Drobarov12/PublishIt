using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PublishIt.Core.Configuration;

namespace PublishIt.Studio;

/// <summary>
/// Studio login sessions (D-011): an HttpOnly cookie holding <c>base64url(json{u, exp}).base64url(HMAC-SHA256)</c>.
/// The key is derived from the JWT secret AND the Studio password with a fixed label, so the cookie is useless as an
/// API token, and changing the Studio password logs every session out. Nothing is stored on the server.
/// </summary>
public sealed class StudioSessions
{
    public const string CookieName = "publishit_studio";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    private readonly byte[] _key;
    private readonly byte[] _username;
    private readonly byte[] _password;
    private readonly TimeProvider _time;

    public StudioSessions(PublishItOptions options, TimeProvider? time = null)
    {
        _key = SHA256.HashData(Encoding.UTF8.GetBytes(
            "publishit-studio-session:" + options.JwtSecret + ":" + options.StudioPassword));
        // Compared as hashes, so the comparison takes the same time whatever the input length.
        _username = SHA256.HashData(Encoding.UTF8.GetBytes(options.StudioUsername ?? ""));
        _password = SHA256.HashData(Encoding.UTF8.GetBytes(options.StudioPassword ?? ""));
        Enabled = options.StudioActive;
        _time = time ?? TimeProvider.System;
    }

    public bool Enabled { get; }

    // ----- failed-login throttling (successful logins are never limited) -----

    public const int MaxFailedLoginsPerMinute = 10;
    private readonly ConcurrentDictionary<string, (long Minute, int Count)> _failures = new();

    public bool IsLockedOut(string ip) =>
        _failures.TryGetValue(ip, out var f) && f.Minute == CurrentMinute() && f.Count >= MaxFailedLoginsPerMinute;

    public void RecordFailure(string ip)
    {
        var minute = CurrentMinute();
        _failures.AddOrUpdate(ip, (minute, 1), (_, f) => f.Minute == minute ? (minute, f.Count + 1) : (minute, 1));
        if (_failures.Count > 10_000) // drop old windows so the map cannot grow without bound
            foreach (var (key, value) in _failures)
                if (value.Minute != minute) _failures.TryRemove(key, out _);
    }

    private long CurrentMinute() => _time.GetUtcNow().ToUnixTimeSeconds() / 60;

    private sealed record Payload(string U, long Exp);

    /// <summary>Constant-time check of the configured username and password.</summary>
    public bool CheckCredentials(string? username, string? password)
    {
        if (!Enabled) return false;
        var userOk = CryptographicOperations.FixedTimeEquals(_username, SHA256.HashData(Encoding.UTF8.GetBytes(username ?? "")));
        var passOk = CryptographicOperations.FixedTimeEquals(_password, SHA256.HashData(Encoding.UTF8.GetBytes(password ?? "")));
        return userOk & passOk;
    }

    public (string Token, DateTimeOffset ExpiresAt) Create(string username)
    {
        var expiresAt = _time.GetUtcNow().Add(Lifetime);
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Payload(username, expiresAt.ToUnixTimeSeconds())));
        return (payload + "." + Base64Url.EncodeToString(Sign(payload)), expiresAt);
    }

    /// <summary>The username if the token is authentic and not expired, otherwise null.</summary>
    public string? Validate(string? token)
    {
        if (!Enabled || string.IsNullOrEmpty(token)) return null;
        var dot = token.IndexOf('.');
        if (dot <= 0) return null;
        var payloadPart = token[..dot];
        try
        {
            var signature = Base64Url.DecodeFromChars(token.AsSpan(dot + 1));
            if (!CryptographicOperations.FixedTimeEquals(signature, Sign(payloadPart))) return null;
            var payload = JsonSerializer.Deserialize<Payload>(Base64Url.DecodeFromChars(payloadPart));
            return payload is not null && payload.Exp > _time.GetUtcNow().ToUnixTimeSeconds() ? payload.U : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private byte[] Sign(string payloadPart) => HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(payloadPart));
}
