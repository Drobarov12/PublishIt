using Dapper;
using Npgsql;

namespace PublishIt.Auth.Data;

/// <summary>SQL for the auth schema. All methods take the caller's connection and transaction.</summary>
public static class AuthStore
{
    public static Task<AuthUser?> FindByEmailAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string email,
        bool forUpdate = false) =>
        c.QuerySingleOrDefaultAsync<AuthUser>(
            $"SELECT {AuthUser.Columns} FROM auth.users WHERE email = @email{(forUpdate ? " FOR UPDATE" : "")}",
            new { email }, tx);

    public static Task<AuthUser?> FindByIdAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id,
        bool forUpdate = false) =>
        c.QuerySingleOrDefaultAsync<AuthUser>(
            $"SELECT {AuthUser.Columns} FROM auth.users WHERE id = @id{(forUpdate ? " FOR UPDATE" : "")}",
            new { id }, tx);

    public static Task<AuthUser> InsertUserAsync(NpgsqlConnection c, NpgsqlTransaction tx, string email,
        string? passwordHash, bool confirmed, string appMetaJson, string userMetaJson) =>
        c.QuerySingleAsync<AuthUser>($"""
            INSERT INTO auth.users (email, encrypted_password, email_confirmed_at, raw_app_meta_data, raw_user_meta_data)
            VALUES (@email, @passwordHash, CASE WHEN @confirmed THEN now() END, @appMetaJson::jsonb, @userMetaJson::jsonb)
            RETURNING {AuthUser.Columns}
            """, new { email, passwordHash, confirmed, appMetaJson, userMetaJson }, tx);

    public static Task<AuthUser> UpdateAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, string setClause,
        object parameters) =>
        c.QuerySingleAsync<AuthUser>(
            $"UPDATE auth.users SET {setClause}, updated_at = now() WHERE id = @id RETURNING {AuthUser.Columns}",
            MergeId(parameters, id), tx);

    public static Task<int> TouchSignInAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id) =>
        c.ExecuteAsync("UPDATE auth.users SET last_sign_in_at = now() WHERE id = @id", new { id }, tx);

    // ----- one-time tokens -----

    public static Task UpsertOneTimeTokenAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, string type,
        string tokenHash, string? relatesTo, TimeSpan lifetime) =>
        c.ExecuteAsync("""
            INSERT INTO auth.one_time_tokens (user_id, token_type, token_hash, relates_to, expires_at)
            VALUES (@userId, @type, @tokenHash, @relatesTo, now() + make_interval(secs => @lifetimeSeconds))
            ON CONFLICT (user_id, token_type) DO UPDATE
              SET token_hash = excluded.token_hash, relates_to = excluded.relates_to,
                  created_at = now(), expires_at = excluded.expires_at
            """, new { userId, type, tokenHash, relatesTo, lifetimeSeconds = lifetime.TotalSeconds }, tx);

    public sealed class ConsumedToken
    {
        public Guid UserId { get; set; }
        public string? RelatesTo { get; set; }
        public bool Expired { get; set; }
    }

    /// <summary>Deletes the token (single use) and returns it. Expired tokens are deleted too, and reported as expired.</summary>
    public static Task<ConsumedToken?> ConsumeOneTimeTokenAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        string type, string tokenHash) =>
        c.QuerySingleOrDefaultAsync<ConsumedToken>("""
            DELETE FROM auth.one_time_tokens
            WHERE token_hash = @tokenHash AND token_type = @type
            RETURNING user_id, relates_to, expires_at < now() AS expired
            """, new { type, tokenHash }, tx);

    // ----- sessions & refresh tokens -----

    public static Task<Guid> InsertSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId,
        string? userAgent, string? ip) =>
        c.QuerySingleAsync<Guid>("""
            INSERT INTO auth.sessions (user_id, user_agent, ip)
            VALUES (@userId, @userAgent, CAST(@ip AS inet))
            RETURNING id
            """, new { userId, userAgent, ip }, tx);

    public static Task InsertRefreshTokenAsync(NpgsqlConnection c, NpgsqlTransaction tx, string tokenHash,
        Guid sessionId, Guid userId, long? parentId) =>
        c.ExecuteAsync("""
            INSERT INTO auth.refresh_tokens (token_hash, session_id, user_id, parent_id)
            VALUES (@tokenHash, @sessionId, @userId, @parentId)
            """, new { tokenHash, sessionId, userId, parentId }, tx);

    public sealed class RefreshTokenRow
    {
        public long Id { get; set; }
        public Guid SessionId { get; set; }
        public Guid UserId { get; set; }
        public bool Revoked { get; set; }
        public DateTime? RevokedAt { get; set; }
        public DateTime? SessionNotAfter { get; set; }
    }

    public static Task<RefreshTokenRow?> FindRefreshTokenForUpdateAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        string tokenHash) =>
        c.QuerySingleOrDefaultAsync<RefreshTokenRow>("""
            SELECT rt.id, rt.session_id, rt.user_id, rt.revoked, rt.revoked_at, s.not_after AS session_not_after
            FROM auth.refresh_tokens rt
            JOIN auth.sessions s ON s.id = rt.session_id
            WHERE rt.token_hash = @tokenHash
            FOR UPDATE OF rt
            """, new { tokenHash }, tx);

    public static Task RevokeRefreshTokenAsync(NpgsqlConnection c, NpgsqlTransaction tx, long id) =>
        c.ExecuteAsync("UPDATE auth.refresh_tokens SET revoked = true, revoked_at = now() WHERE id = @id",
            new { id }, tx);

    public static Task TouchSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid sessionId) =>
        c.ExecuteAsync("UPDATE auth.sessions SET updated_at = now() WHERE id = @sessionId", new { sessionId }, tx);

    public static Task<int> DeleteSessionAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid sessionId, Guid userId) =>
        c.ExecuteAsync("DELETE FROM auth.sessions WHERE id = @sessionId AND user_id = @userId",
            new { sessionId, userId }, tx);

    public static Task<int> DeleteUserSessionsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid userId,
        Guid? exceptSessionId = null) =>
        c.ExecuteAsync(
            "DELETE FROM auth.sessions WHERE user_id = @userId AND (@exceptSessionId::uuid IS NULL OR id <> @exceptSessionId)",
            new { userId, exceptSessionId }, tx);

    private static DynamicParameters MergeId(object parameters, Guid id)
    {
        var p = new DynamicParameters(parameters);
        p.Add("id", id);
        return p;
    }
}
