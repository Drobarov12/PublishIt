using System.Text.Json;
using Npgsql;
using PublishIt.Auth.Data;
using PublishIt.Core.Configuration;
using PublishIt.Core.Security;

namespace PublishIt.Auth.Security;

public sealed record ClientInfo(string? UserAgent, string? Ip);

/// <summary>What the client receives after sign-in, refresh or verify.</summary>
public sealed record SessionResult(
    string AccessToken, long ExpiresIn, long ExpiresAt, string RefreshToken, Guid SessionId, AuthUser User)
{
    public object ToJson() => new Dictionary<string, object?>
    {
        ["access_token"] = AccessToken,
        ["token_type"] = "bearer",
        ["expires_in"] = ExpiresIn,
        ["expires_at"] = ExpiresAt,
        ["refresh_token"] = RefreshToken,
        ["user"] = AuthJson.User(User),
    };
}

/// <summary>Creates sessions, refresh tokens and access JWTs (docs/04-request-pipeline.md, "JWT format").</summary>
public sealed class SessionIssuer(JwtService jwt, PublishItOptions options)
{
    /// <summary>Starts a new session with a fresh refresh token. Runs inside the caller's transaction.</summary>
    public async Task<SessionResult> StartSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, AuthUser user,
        ClientInfo client)
    {
        var sessionId = await AuthStore.InsertSessionAsync(c, tx, user.Id, Truncate(client.UserAgent, 512), client.Ip);
        var refreshToken = SecureTokens.Create();
        await AuthStore.InsertRefreshTokenAsync(c, tx, SecureTokens.Hash(refreshToken), sessionId, user.Id, parentId: null);
        await AuthStore.TouchSignInAsync(c, tx, user.Id);
        return Issue(user, sessionId, refreshToken);
    }

    public SessionResult Issue(AuthUser user, Guid sessionId, string refreshToken)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddSeconds(options.JwtExpirySeconds).ToUnixTimeSeconds();
        var claims = new Dictionary<string, object>
        {
            ["iss"] = options.PublicUrl.TrimEnd('/') + "/auth/v1",
            ["sub"] = user.Id.ToString(),
            ["aud"] = DbRoles.Authenticated,
            ["role"] = user.Role,
            ["email"] = user.Email ?? "",
            ["session_id"] = sessionId.ToString(),
            ["app_metadata"] = Metadata(user.RawAppMetaData),
            ["user_metadata"] = Metadata(user.RawUserMetaData),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = expiresAt,
        };
        return new SessionResult(jwt.CreateToken(claims), options.JwtExpirySeconds, expiresAt, refreshToken,
            sessionId, user);
    }

    private static object Metadata(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return AuthJson.ToClr(doc.RootElement) ?? new Dictionary<string, object?>();
    }

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];
}
