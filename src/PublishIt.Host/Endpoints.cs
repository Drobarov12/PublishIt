using Npgsql;
using PublishIt.Core.Data;
using PublishIt.Core.Http;
using PublishIt.Database;
using PublishIt.Realtime;

namespace PublishIt.Host;

public static class Endpoints
{
    /// <summary><c>/health</c> = process is alive. <c>/health/ready</c> = DB reachable as authenticator and migrations applied.</summary>
    public static void MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        app.MapGet("/health/ready", async (DbDataSources ds, MigrationRunner migrations, ReplicationListener realtime,
            ILoggerFactory lf, CancellationToken ct) =>
        {
            try
            {
                await using (var conn = await ds.Api.OpenConnectionAsync(ct))
                await using (var cmd = new NpgsqlCommand("SELECT 1", conn))
                    await cmd.ExecuteScalarAsync(ct);

                // Realtime replication is informational: Broadcast works without it, so it never fails readiness.
                var pending = await migrations.GetPendingAsync(ct);
                return pending.Count == 0
                    ? Results.Ok(new { status = "ready", realtime = realtime.Status })
                    : Results.Json(new { status = "pending_migrations", pending }, statusCode: 503);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                lf.CreateLogger("Health").LogWarning(ex, "Readiness check failed");
                return Results.Json(new { status = "database_unavailable" }, statusCode: 503);
            }
        });
    }

    /// <summary>
    /// <c>GET /system/v1/whoami</c> shows how the request is seen by Postgres: the role it runs as and what the
    /// auth.* helpers return. It goes through the full pipeline (API key, JWT, DbSession), so it doubles as a
    /// smoke test. It only reveals the caller's own identity.
    /// </summary>
    public static void MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/system/v1/whoami", async (HttpContext ctx, IDbSessionFactory sessions, CancellationToken ct) =>
        {
            var claims = ctx.GetRequestClaims();
            await using var session = await sessions.BeginAsync(claims, ctx.Request.Method, ctx.Request.Path, ct);
            await using var cmd = session.CreateCommand(
                "SELECT current_user::text, auth.uid()::text, auth.role(), auth.email()");
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return Results.Ok(new
            {
                role = claims.Role,
                dbRole = reader.GetString(0),
                authUid = reader.IsDBNull(1) ? null : reader.GetString(1),
                authRole = reader.IsDBNull(2) ? null : reader.GetString(2),
                email = reader.IsDBNull(3) ? null : reader.GetString(3),
            });
        });
    }
}
