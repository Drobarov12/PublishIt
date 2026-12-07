using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using PublishIt.Auth.Data;
using PublishIt.Auth.Email;
using PublishIt.Auth.Security;
using PublishIt.Core.Configuration;
using PublishIt.Core.Data;
using PublishIt.Core.Security;

namespace PublishIt.Auth;

public sealed record SignupRequest(string? Email, string? Password, JsonElement? Data);
public sealed record PasswordGrantRequest(string? Email, string? Password);
public sealed record RefreshGrantRequest(string? RefreshToken);
public sealed record UpdateUserRequest(string? Email, string? Password, JsonElement? Data);
public sealed record RecoverRequest(string? Email);
public sealed record VerifyRequest(string? Token, string? Type);
public sealed record AdminCreateUserRequest(
    string? Email, string? Password, bool? EmailConfirm, JsonElement? UserMetadata, JsonElement? AppMetadata);
public sealed record AdminUpdateUserRequest(
    string? Email, string? Password, bool? EmailConfirm, JsonElement? UserMetadata, JsonElement? AppMetadata,
    string? BanDuration);

/// <summary>
/// The auth flows from docs/06-auth.md. All auth tables are accessed on the admin pool (trusted code).
/// Emails are sent after the transaction commits.
/// </summary>
public sealed partial class AuthService(
    DbDataSources dataSources,
    PublishItOptions options,
    PasswordHasher hasher,
    SessionIssuer issuer,
    EmailTemplates templates,
    IEmailSender emailSender,
    ILogger<AuthService> logger)
{
    public static readonly TimeSpan SignupTokenLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan RecoveryTokenLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan EmailChangeTokenLifetime = TimeSpan.FromHours(24);

    private const string DefaultAppMetadata = """{"provider":"email","providers":["email"]}""";

    // ================= sign up / sign in =================

    /// <returns>A session (autoconfirm) or <c>null</c> when a confirmation email was (or would have been) sent.</returns>
    public async Task<SessionResult?> SignupAsync(SignupRequest req, ClientInfo client, string? redirectTo,
        CancellationToken ct)
    {
        if (!options.AuthSignupEnabled) throw AuthException.Forbidden("Signups are disabled");
        var email = NormalizeEmail(req.Email);
        PasswordHasher.Validate(req.Password, options.AuthPasswordMinLength);
        var userMeta = AuthJson.ObjectOrEmpty(req.Data, "data");

        EmailMessage? toSend = null;
        SessionResult? session = null;

        await using (var c = await dataSources.Admin.OpenConnectionAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            var existing = await AuthStore.FindByEmailAsync(c, tx, email, forUpdate: true);
            if (existing is not null)
            {
                // With autoconfirm the client needs to know, so it can fall back to sign-in (docs/15).
                if (options.AuthAutoconfirm) throw AuthException.Conflict("User already registered");

                // Otherwise answer exactly like a new signup (no user enumeration), and spend similar time.
                hasher.BurnTime();
                if (!existing.IsConfirmed)
                    toSend = await CreateEmailLinkAsync(c, tx, existing, EmailKind.Signup, email, redirectTo);
            }
            else
            {
                var user = await AuthStore.InsertUserAsync(c, tx, email, hasher.Hash(req.Password!),
                    confirmed: options.AuthAutoconfirm, DefaultAppMetadata, userMeta);

                if (options.AuthAutoconfirm)
                    session = await issuer.StartSessionAsync(c, tx, user, client);
                else
                    toSend = await CreateEmailLinkAsync(c, tx, user, EmailKind.Signup, email, redirectTo);
            }
            await tx.CommitAsync(ct);
        }

        if (toSend is not null) await SendAsync(toSend, ct);
        return session;
    }

    public async Task<SessionResult> SignInWithPasswordAsync(PasswordGrantRequest req, ClientInfo client,
        CancellationToken ct)
    {
        string email;
        try { email = NormalizeEmail(req.Email); }
        catch (AuthException) { throw AuthException.InvalidCredentials(); }
        if (string.IsNullOrEmpty(req.Password)) throw AuthException.InvalidCredentials();

        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        var user = await AuthStore.FindByEmailAsync(c, null, email);
        if (user is null)
        {
            hasher.BurnTime();
            throw AuthException.InvalidCredentials();
        }
        if (!hasher.Verify(req.Password, user.EncryptedPassword)) throw AuthException.InvalidCredentials();
        if (!user.IsConfirmed && !options.AuthAutoconfirm) throw AuthException.EmailNotConfirmed();
        if (user.IsBanned) throw AuthException.Banned();

        await using var tx = await c.BeginTransactionAsync(ct);
        var session = await issuer.StartSessionAsync(c, tx, user, client);
        await tx.CommitAsync(ct);
        return session;
    }

    /// <summary>
    /// Refresh-token rotation with reuse detection (docs/06-auth.md). Reusing a revoked token within the grace
    /// period (parallel tabs) yields a new token. After that it is treated as theft and the session is revoked.
    /// </summary>
    public async Task<SessionResult> RefreshAsync(RefreshGrantRequest req, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(req.RefreshToken)) throw AuthException.BadRequest("refresh_token is required");

        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);

        var row = await AuthStore.FindRefreshTokenForUpdateAsync(c, tx, SecureTokens.Hash(req.RefreshToken))
            ?? throw AuthException.Unauthorized("Invalid refresh token");

        if (row.SessionNotAfter is { } notAfter && notAfter < DateTime.UtcNow)
            throw AuthException.Unauthorized("Session expired");

        if (row.Revoked)
        {
            var grace = TimeSpan.FromSeconds(options.AuthRefreshReuseGraceSeconds);
            if (row.RevokedAt is not { } revokedAt || DateTime.UtcNow - revokedAt > grace)
            {
                await AuthStore.DeleteSessionAsync(c, tx, row.SessionId, row.UserId);
                await tx.CommitAsync(ct);
                logger.LogWarning("Refresh token reuse detected for user {UserId}; session {SessionId} revoked",
                    row.UserId, row.SessionId);
                throw AuthException.Unauthorized("Refresh token already used");
            }
        }
        else
        {
            await AuthStore.RevokeRefreshTokenAsync(c, tx, row.Id);
        }

        var user = await AuthStore.FindByIdAsync(c, tx, row.UserId)
            ?? throw AuthException.Unauthorized("User not found");
        if (user.IsBanned) throw AuthException.Banned();

        var newToken = SecureTokens.Create();
        await AuthStore.InsertRefreshTokenAsync(c, tx, SecureTokens.Hash(newToken), row.SessionId, user.Id, row.Id);
        await AuthStore.TouchSessionAsync(c, tx, row.SessionId);
        await tx.CommitAsync(ct);
        return issuer.Issue(user, row.SessionId, newToken);
    }

    public async Task LogoutAsync(RequestClaims claims, string? scope, CancellationToken ct)
    {
        var (userId, sessionId) = RequireUser(claims);
        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        switch (scope ?? "local")
        {
            case "local":
                if (sessionId is { } sid) await AuthStore.DeleteSessionAsync(c, null, sid, userId);
                break;
            case "global":
                await AuthStore.DeleteUserSessionsAsync(c, null, userId);
                break;
            case "others":
                await AuthStore.DeleteUserSessionsAsync(c, null, userId, exceptSessionId: sessionId);
                break;
            default:
                throw AuthException.BadRequest("scope must be local, global or others");
        }
    }

    // ================= current user =================

    public async Task<AuthUser> GetUserAsync(RequestClaims claims, CancellationToken ct)
    {
        var (userId, _) = RequireUser(claims);
        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        return await AuthStore.FindByIdAsync(c, null, userId)
            ?? throw AuthException.Unauthorized("User not found");
    }

    /// <returns>The updated user and, if an email change waits for confirmation, the new email.</returns>
    public async Task<(AuthUser User, string? PendingEmail)> UpdateUserAsync(RequestClaims claims,
        UpdateUserRequest req, string? redirectTo, CancellationToken ct)
    {
        var (userId, sessionId) = RequireUser(claims);
        EmailMessage? toSend = null;
        string? pendingEmail = null;

        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var user = await AuthStore.FindByIdAsync(c, tx, userId, forUpdate: true)
            ?? throw AuthException.Unauthorized("User not found");

        if (req.Password is not null)
        {
            PasswordHasher.Validate(req.Password, options.AuthPasswordMinLength);
            user = await AuthStore.UpdateAsync(c, tx, userId, "encrypted_password = @hash",
                new { hash = hasher.Hash(req.Password) });
            // Changing the password signs out every other device.
            await AuthStore.DeleteUserSessionsAsync(c, tx, userId, exceptSessionId: sessionId);
        }

        if (req.Data is not null)
        {
            var data = AuthJson.ObjectOrEmpty(req.Data, "data");
            user = await AuthStore.UpdateAsync(c, tx, userId, "raw_user_meta_data = raw_user_meta_data || @data::jsonb",
                new { data });
        }

        if (req.Email is not null)
        {
            var newEmail = NormalizeEmail(req.Email);
            if (newEmail != user.Email)
            {
                if (await AuthStore.FindByEmailAsync(c, tx, newEmail) is not null)
                    throw AuthException.Conflict("Email address already in use");

                if (options.AuthAutoconfirm)
                {
                    user = await AuthStore.UpdateAsync(c, tx, userId, "email = @newEmail", new { newEmail });
                }
                else
                {
                    toSend = await CreateEmailLinkAsync(c, tx, user, EmailKind.EmailChange, newEmail, redirectTo);
                    pendingEmail = newEmail;
                }
            }
        }

        await tx.CommitAsync(ct);
        if (toSend is not null) await SendAsync(toSend, ct);
        return (user, pendingEmail);
    }

    // ================= recovery & verify =================

    /// <summary>Always succeeds from the caller's point of view, so it can't be used to find registered emails.</summary>
    public async Task RecoverAsync(RecoverRequest req, string? redirectTo, CancellationToken ct)
    {
        string email;
        try { email = NormalizeEmail(req.Email); }
        catch (AuthException) { return; }

        EmailMessage? toSend = null;
        await using (var c = await dataSources.Admin.OpenConnectionAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            var user = await AuthStore.FindByEmailAsync(c, tx, email);
            if (user is not null && !user.IsBanned)
                toSend = await CreateEmailLinkAsync(c, tx, user, EmailKind.Recovery, email, redirectTo);
            await tx.CommitAsync(ct);
        }
        if (toSend is not null) await SendAsync(toSend, ct);
    }

    /// <summary>Consumes an email-link token and signs the user in.</summary>
    public async Task<SessionResult> VerifyAsync(VerifyRequest req, ClientInfo client, CancellationToken ct)
    {
        var type = req.Type ?? "";
        if (type is not ("signup" or "recovery" or "email_change"))
            throw AuthException.BadRequest("type must be signup, recovery or email_change");
        if (string.IsNullOrEmpty(req.Token)) throw AuthException.BadRequest("token is required");

        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);

        var consumed = await AuthStore.ConsumeOneTimeTokenAsync(c, tx, type, SecureTokens.Hash(req.Token));
        if (consumed is null || consumed.Expired)
        {
            await tx.CommitAsync(ct); // an expired token is still deleted
            throw AuthException.Unauthorized("Token is invalid or has expired");
        }

        var user = await AuthStore.FindByIdAsync(c, tx, consumed.UserId, forUpdate: true)
            ?? throw AuthException.Unauthorized("User not found");
        if (user.IsBanned) throw AuthException.Banned();

        if (type == "email_change")
        {
            var newEmail = consumed.RelatesTo ?? throw AuthException.Unauthorized("Token is invalid");
            if (await AuthStore.FindByEmailAsync(c, tx, newEmail) is { } other && other.Id != user.Id)
                throw AuthException.Conflict("Email address already in use");
            user = await AuthStore.UpdateAsync(c, tx, user.Id, "email = @newEmail, email_confirmed_at = now()",
                new { newEmail });
        }
        else if (!user.IsConfirmed)
        {
            // Both signup and recovery links prove the user owns the address.
            user = await AuthStore.UpdateAsync(c, tx, user.Id, "email_confirmed_at = now()", new { });
        }

        var session = await issuer.StartSessionAsync(c, tx, user, client);
        await tx.CommitAsync(ct);
        return session;
    }

    // ================= admin (service_role) =================

    public async Task<(IReadOnlyList<AuthUser> Users, long Total)> AdminListUsersAsync(int page, int perPage,
        CancellationToken ct)
    {
        if (page < 1) throw AuthException.BadRequest("page must be >= 1");
        if (perPage is < 1 or > 1000) throw AuthException.BadRequest("per_page must be between 1 and 1000");

        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        var total = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM auth.users");
        var users = await c.QueryAsync<AuthUser>(
            $"SELECT {AuthUser.Columns} FROM auth.users ORDER BY created_at, id LIMIT @perPage OFFSET @offset",
            new { perPage, offset = (page - 1) * perPage });
        return (users.ToList(), total);
    }

    public async Task<AuthUser> AdminGetUserAsync(Guid id, CancellationToken ct)
    {
        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        return await AuthStore.FindByIdAsync(c, null, id) ?? throw AuthException.NotFound("User not found");
    }

    public async Task<AuthUser> AdminCreateUserAsync(AdminCreateUserRequest req, CancellationToken ct)
    {
        var email = NormalizeEmail(req.Email);
        if (req.Password is not null) PasswordHasher.Validate(req.Password, options.AuthPasswordMinLength);
        var userMeta = AuthJson.ObjectOrEmpty(req.UserMetadata, "user_metadata");
        var appMeta = MergeJson(DefaultAppMetadata, AuthJson.ObjectOrEmpty(req.AppMetadata, "app_metadata"));

        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (await AuthStore.FindByEmailAsync(c, tx, email) is not null)
            throw AuthException.Conflict("User already registered");
        var user = await AuthStore.InsertUserAsync(c, tx, email,
            req.Password is null ? null : hasher.Hash(req.Password),
            confirmed: req.EmailConfirm ?? false, appMeta, userMeta);
        await tx.CommitAsync(ct);
        return user;
    }

    public async Task<AuthUser> AdminUpdateUserAsync(Guid id, AdminUpdateUserRequest req, CancellationToken ct)
    {
        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var user = await AuthStore.FindByIdAsync(c, tx, id, forUpdate: true)
            ?? throw AuthException.NotFound("User not found");

        if (req.Email is not null)
        {
            var email = NormalizeEmail(req.Email);
            if (email != user.Email && await AuthStore.FindByEmailAsync(c, tx, email) is not null)
                throw AuthException.Conflict("Email address already in use");
            user = await AuthStore.UpdateAsync(c, tx, id, "email = @email", new { email });
        }
        if (req.Password is not null)
        {
            PasswordHasher.Validate(req.Password, options.AuthPasswordMinLength);
            user = await AuthStore.UpdateAsync(c, tx, id, "encrypted_password = @hash",
                new { hash = hasher.Hash(req.Password) });
        }
        if (req.EmailConfirm is { } confirm)
        {
            user = await AuthStore.UpdateAsync(c, tx, id,
                confirm ? "email_confirmed_at = coalesce(email_confirmed_at, now())" : "email_confirmed_at = NULL",
                new { });
        }
        if (req.UserMetadata is not null)
        {
            var data = AuthJson.ObjectOrEmpty(req.UserMetadata, "user_metadata");
            user = await AuthStore.UpdateAsync(c, tx, id, "raw_user_meta_data = raw_user_meta_data || @data::jsonb",
                new { data });
        }
        if (req.AppMetadata is not null)
        {
            var data = AuthJson.ObjectOrEmpty(req.AppMetadata, "app_metadata");
            user = await AuthStore.UpdateAsync(c, tx, id, "raw_app_meta_data = raw_app_meta_data || @data::jsonb",
                new { data });
        }
        if (req.BanDuration is not null)
        {
            if (req.BanDuration == "none")
            {
                user = await AuthStore.UpdateAsync(c, tx, id, "banned_until = NULL", new { });
            }
            else
            {
                var duration = ParseDuration(req.BanDuration);
                user = await AuthStore.UpdateAsync(c, tx, id, "banned_until = now() + make_interval(secs => @seconds)",
                    new { seconds = duration.TotalSeconds });
                await AuthStore.DeleteUserSessionsAsync(c, tx, id); // a banned user is signed out everywhere
            }
        }

        await tx.CommitAsync(ct);
        return user;
    }

    public async Task AdminDeleteUserAsync(Guid id, CancellationToken ct)
    {
        await using var c = await dataSources.Admin.OpenConnectionAsync(ct);
        var deleted = await c.ExecuteAsync("DELETE FROM auth.users WHERE id = @id", new { id });
        if (deleted == 0) throw AuthException.NotFound("User not found");
    }

    // ================= helpers =================

    private async Task<EmailMessage> CreateEmailLinkAsync(NpgsqlConnection c, NpgsqlTransaction tx, AuthUser user,
        EmailKind kind, string sendTo, string? redirectTo)
    {
        var (type, lifetime, relatesTo) = kind switch
        {
            EmailKind.Signup => ("signup", SignupTokenLifetime, (string?)null),
            EmailKind.Recovery => ("recovery", RecoveryTokenLifetime, null),
            EmailKind.EmailChange => ("email_change", EmailChangeTokenLifetime, sendTo),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var token = SecureTokens.Create();
        await AuthStore.UpsertOneTimeTokenAsync(c, tx, user.Id, type, SecureTokens.Hash(token), relatesTo, lifetime);

        var url = $"{options.PublicUrl.TrimEnd('/')}/auth/v1/verify?token={Uri.EscapeDataString(token)}" +
                  $"&type={type}" +
                  (redirectTo is null ? "" : $"&redirect_to={Uri.EscapeDataString(redirectTo)}");
        return templates.Render(kind, sendTo, url);
    }

    private async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        try
        {
            await emailSender.SendAsync(message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Sending '{Subject}' email failed", message.Subject);
            throw new AuthException(500, "PI-AUTH-500", "Could not send email",
                "Check the SMTP settings (PUBLISHIT_SMTP_*). The request can be retried.");
        }
    }

    private static (Guid UserId, Guid? SessionId) RequireUser(RequestClaims claims)
    {
        if (claims.Role != DbRoles.Authenticated || !Guid.TryParse(claims.Subject, out var userId))
            throw AuthException.Unauthorized("This endpoint requires a user access token");
        Guid? sessionId = Guid.TryParse(claims.SessionId, out var sid) ? sid : null;
        return (userId, sessionId);
    }

    public static string NormalizeEmail(string? email)
    {
        var e = email?.Trim().ToLowerInvariant() ?? "";
        if (e.Length is 0 or > 254 || !EmailPattern().IsMatch(e))
            throw AuthException.BadRequest("A valid email address is required");
        return e;
    }

    /// <summary>Parses ban durations like <c>30m</c>, <c>24h</c>, <c>7d</c>, <c>3600s</c>.</summary>
    public static TimeSpan ParseDuration(string value)
    {
        var m = DurationPattern().Match(value.Trim());
        if (!m.Success) throw AuthException.BadRequest("ban_duration must look like 30m, 24h, 7d or 'none'");
        var n = int.Parse(m.Groups[1].Value);
        return m.Groups[2].Value switch
        {
            "s" => TimeSpan.FromSeconds(n),
            "m" => TimeSpan.FromMinutes(n),
            "h" => TimeSpan.FromHours(n),
            _ => TimeSpan.FromDays(n),
        };
    }

    private static string MergeJson(string baseJson, string overlayJson)
    {
        var target = System.Text.Json.Nodes.JsonNode.Parse(baseJson)!.AsObject();
        foreach (var (key, value) in System.Text.Json.Nodes.JsonNode.Parse(overlayJson)!.AsObject())
            target[key] = value?.DeepClone();
        return target.ToJsonString();
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^(\d{1,6})(s|m|h|d)$")]
    private static partial Regex DurationPattern();
}
