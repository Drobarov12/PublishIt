using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using PublishIt.Core.Configuration;
using PublishIt.Core.Data;
using PublishIt.Core.Http;
using PublishIt.Core.Security;
using PublishIt.Realtime;

namespace PublishIt.Studio.Meta;

/// <summary>
/// <c>/meta/v1</c>: catalog reads, typed DDL, policies, the SQL editor, snippets and config (docs/10-studio.md).
/// Only for Studio sessions (see <see cref="StudioMiddleware"/>) or the service_role key. Runs on the admin pool.
/// </summary>
public static class MetaEndpoints
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static void MapMetaEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/meta/v1").AddEndpointFilter(async (ctx, next) =>
        {
            if (!ctx.HttpContext.GetRequestClaims().IsServiceRole)
                return ApiErrors.Result(403, new ApiError("PI-META-403",
                    "The Meta API needs a Studio session or the service_role key"));
            try
            {
                return await next(ctx);
            }
            catch (MetaException ex)
            {
                return ApiErrors.Result(ex.Status, new ApiError(ex.Code, ex.Message, Hint: ex.Hint));
            }
        });

        g.MapGet("/schemas", (DbDataSources ds, CancellationToken ct) =>
            WithAdmin(ds, ct, async conn => Ok(await MetaCatalog.SchemasAsync(conn, ct))));

        // ----- tables -----
        g.MapGet("/tables", (string? schema, DbDataSources ds, CancellationToken ct) =>
            WithAdmin(ds, ct, async conn => Ok(await MetaCatalog.TablesAsync(conn, schema ?? "public", null, ct))));

        g.MapGet("/tables/{schema}/{name}", (string schema, string name, DbDataSources ds, CancellationToken ct) =>
            WithAdmin(ds, ct, async conn => Ok(await MetaCatalog.TableAsync(conn, schema, name, ct) ?? throw NotFound(schema, name))));

        g.MapPost("/tables", async (HttpContext ctx, DbDataSources ds, ILoggerFactory lf, CancellationToken ct) =>
        {
            var body = await BodyAsync(ctx);
            var schema = Ddl.Str(body, "schema") ?? "public";
            var name = Ddl.Str(body, "name") ?? throw MetaException.BadRequest("'name' is required");
            await ExecAsync(ctx, ds, lf, Ddl.CreateTable(body), ct);
            return await WithAdmin(ds, ct, async conn =>
                Results.Json(await MetaCatalog.TableAsync(conn, schema, name, ct), Json, statusCode: 201));
        });

        g.MapPatch("/tables/{schema}/{name}", async (string schema, string name, HttpContext ctx, DbDataSources ds,
            ILoggerFactory lf, CancellationToken ct) =>
        {
            var body = await BodyAsync(ctx);
            var inPublication = await WithAdmin(ds, ct, conn => MetaCatalog.InPublicationAsync(conn, schema, name, ct));
            await ExecAsync(ctx, ds, lf, Ddl.AlterTable(schema, name, body, inPublication), ct);
            var newSchema = Ddl.Str(body, "schema") ?? schema;
            var newName = Ddl.Str(body, "name") ?? name;
            return await WithAdmin(ds, ct, async conn => Ok(await MetaCatalog.TableAsync(conn, newSchema, newName, ct)));
        });

        g.MapDelete("/tables/{schema}/{name}", async (string schema, string name, bool? cascade, HttpContext ctx,
            DbDataSources ds, ILoggerFactory lf, CancellationToken ct) =>
        {
            await ExecAsync(ctx, ds, lf, [Ddl.DropTable(schema, name, cascade == true)], ct);
            return Results.NoContent();
        });

        // ----- columns -----
        g.MapPost("/tables/{schema}/{name}/columns", async (string schema, string name, HttpContext ctx, DbDataSources ds,
            ILoggerFactory lf, CancellationToken ct) =>
        {
            await ExecAsync(ctx, ds, lf, Ddl.AddColumn(schema, name, await BodyAsync(ctx)), ct);
            return await WithAdmin(ds, ct, async conn =>
                Results.Json(await MetaCatalog.TableAsync(conn, schema, name, ct), Json, statusCode: 201));
        });

        g.MapPatch("/tables/{schema}/{name}/columns/{column}", async (string schema, string name, string column,
            HttpContext ctx, DbDataSources ds, ILoggerFactory lf, CancellationToken ct) =>
        {
            await ExecAsync(ctx, ds, lf, Ddl.AlterColumn(schema, name, column, await BodyAsync(ctx)), ct);
            return await WithAdmin(ds, ct, async conn => Ok(await MetaCatalog.TableAsync(conn, schema, name, ct)));
        });

        g.MapDelete("/tables/{schema}/{name}/columns/{column}", async (string schema, string name, string column,
            bool? cascade, HttpContext ctx, DbDataSources ds, ILoggerFactory lf, CancellationToken ct) =>
        {
            await ExecAsync(ctx, ds, lf, [Ddl.DropColumn(schema, name, column, cascade == true)], ct);
            return Results.NoContent();
        });

        // ----- policies -----
        g.MapGet("/policies", (string? schema, string? table, DbDataSources ds, CancellationToken ct) =>
            WithAdmin(ds, ct, async conn => Ok(await MetaCatalog.PoliciesAsync(conn, schema, table, ct))));

        g.MapPost("/policies", async (HttpContext ctx, DbDataSources ds, ILoggerFactory lf, CancellationToken ct) =>
        {
            var body = await BodyAsync(ctx);
            await ExecAsync(ctx, ds, lf, [Ddl.CreatePolicy(body)], ct);
            var policies = await WithAdmin(ds, ct, conn =>
                MetaCatalog.PoliciesAsync(conn, Ddl.Str(body, "schema") ?? "public", Ddl.Str(body, "table"), ct));
            return Results.Json(policies.First(p => p.Name == Ddl.Str(body, "name")), Json, statusCode: 201);
        });

        g.MapPatch("/policies/{schema}/{table}/{name}", async (string schema, string table, string name, HttpContext ctx,
            DbDataSources ds, ILoggerFactory lf, CancellationToken ct) =>
        {
            var body = await BodyAsync(ctx);
            await ExecAsync(ctx, ds, lf, Ddl.AlterPolicy(schema, table, name, body), ct);
            var newName = Ddl.Str(body, "name") ?? name;
            var policies = await WithAdmin(ds, ct, conn => MetaCatalog.PoliciesAsync(conn, schema, table, ct));
            return Ok(policies.First(p => p.Name == newName));
        });

        g.MapDelete("/policies/{schema}/{table}/{name}", async (string schema, string table, string name, HttpContext ctx,
            DbDataSources ds, ILoggerFactory lf, CancellationToken ct) =>
        {
            await ExecAsync(ctx, ds, lf, [Ddl.DropPolicy(schema, table, name)], ct);
            return Results.NoContent();
        });

        // ----- functions, types -----
        g.MapGet("/functions", (string? schema, DbDataSources ds, CancellationToken ct) =>
            WithAdmin(ds, ct, async conn => Ok(await MetaCatalog.FunctionsAsync(conn, schema ?? "public", ct))));

        g.MapGet("/types", (DbDataSources ds, CancellationToken ct) =>
            WithAdmin(ds, ct, async conn => Ok(new { enums = await MetaCatalog.EnumsAsync(conn, ct) })));

        // ----- SQL editor -----
        g.MapPost("/query", async (HttpContext ctx, DbDataSources ds, ILoggerFactory lf, CancellationToken ct) =>
        {
            var body = await BodyAsync(ctx);
            var query = Ddl.Str(body, "query") ?? throw MetaException.BadRequest("'query' is required");
            // The text is not logged: it may contain secrets (ALTER ROLE ... PASSWORD).
            lf.CreateLogger("PublishIt.Studio").LogInformation("SQL editor query by {User} ({Length} chars)", Who(ctx), query.Length);
            return Ok(await SqlRunner.RunAsync(ds.SqlEditorConnectionString, query, ct));
        });

        g.MapGet("/snippets", (DbDataSources ds, CancellationToken ct) => WithAdmin(ds, ct, async conn =>
            Ok(await conn.QueryAsync<Snippet>(new CommandDefinition(
                "SELECT id, name, query, created_at, updated_at FROM publishit.snippets ORDER BY name", cancellationToken: ct)))));

        g.MapPost("/snippets", async (HttpContext ctx, DbDataSources ds, CancellationToken ct) =>
        {
            var body = await BodyAsync(ctx);
            var name = SnippetName(Ddl.Str(body, "name"));
            var query = Ddl.Str(body, "query") ?? "";
            return await WithAdmin(ds, ct, async conn => Results.Json(await conn.QuerySingleAsync<Snippet>(new CommandDefinition(
                """
                INSERT INTO publishit.snippets (name, query) VALUES (@name, @query)
                RETURNING id, name, query, created_at, updated_at
                """, new { name, query }, cancellationToken: ct)), Json, statusCode: 201));
        });

        g.MapPatch("/snippets/{id:guid}", async (Guid id, HttpContext ctx, DbDataSources ds, CancellationToken ct) =>
        {
            var body = await BodyAsync(ctx);
            var name = body.ContainsKey("name") ? SnippetName(Ddl.Str(body, "name")) : null;
            var query = Ddl.Str(body, "query");
            return await WithAdmin(ds, ct, async conn =>
            {
                var updated = await conn.QuerySingleOrDefaultAsync<Snippet>(new CommandDefinition(
                    """
                    UPDATE publishit.snippets SET name = coalesce(@name, name), query = coalesce(@query, query), updated_at = now()
                    WHERE id = @id RETURNING id, name, query, created_at, updated_at
                    """, new { id, name, query }, cancellationToken: ct));
                return updated is null ? throw new MetaException(404, "Snippet not found") : Ok(updated);
            });
        });

        g.MapDelete("/snippets/{id:guid}", (Guid id, DbDataSources ds, CancellationToken ct) => WithAdmin(ds, ct, async conn =>
        {
            var deleted = await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM publishit.snippets WHERE id = @id", new { id }, cancellationToken: ct));
            return deleted == 0 ? throw new MetaException(404, "Snippet not found") : Results.NoContent();
        }));

        // ----- config -----
        g.MapGet("/config", (HttpContext ctx, PublishItOptions o, ApiKeys keys) =>
        {
            var realtime = ctx.RequestServices.GetService<ReplicationListener>();
            return Ok(new
            {
                PublicUrl = o.PublicUrl,
                AnonKey = keys.AnonKey,
                ServiceRoleKey = keys.ServiceRoleKey,
                JwtExpiry = o.JwtExpirySeconds,
                RestSchemas = o.RestSchemas,
                RestMaxRows = o.RestMaxRows,
                AutoEnableRls = o.AutoEnableRls,
                Auth = new
                {
                    SiteUrl = o.AuthSiteUrl,
                    SignupEnabled = o.AuthSignupEnabled,
                    Autoconfirm = o.AuthAutoconfirm,
                    SmtpConfigured = o.SmtpHost is not null,
                    RedirectAllowlist = o.AuthRedirectAllowlist,
                },
                Storage = new { MaxFileSize = o.StorageMaxFileSize },
                Realtime = new { Enabled = o.RealtimeEnabled, Status = realtime?.Status, Publication = Ddl.Publication },
                StudioUser = Who(ctx),
            });
        });
    }

    public sealed class Snippet
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = "";
        public string Query { get; init; } = "";
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
    }

    private static string SnippetName(string? name) =>
        name is { Length: > 0 and <= 200 } ? name : throw MetaException.BadRequest("'name' must be 1-200 characters");

    private static IResult Ok(object? value) => Results.Json(value, Json);

    private static MetaException NotFound(string schema, string name) => new(404, $"Table {schema}.{name} not found");

    private static string Who(HttpContext ctx) => ctx.Items[StudioMiddleware.UserItem] as string ?? "service_role key";

    private static async Task<JsonObject> BodyAsync(HttpContext ctx)
    {
        try
        {
            return await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted) as JsonObject
                   ?? throw MetaException.BadRequest("The body must be a JSON object");
        }
        catch (JsonException)
        {
            throw MetaException.BadRequest("Invalid JSON");
        }
    }

    private static async Task<T> WithAdmin<T>(DbDataSources ds, CancellationToken ct, Func<NpgsqlConnection, Task<T>> action)
    {
        await using var conn = await ds.Admin.OpenConnectionAsync(ct);
        return await action(conn);
    }

    /// <summary>Runs DDL statements in one transaction: all or nothing. Each statement is logged.</summary>
    private static async Task ExecAsync(HttpContext ctx, DbDataSources ds, ILoggerFactory lf, IReadOnlyList<string> statements,
        CancellationToken ct)
    {
        if (statements.Count == 0) throw MetaException.BadRequest("Nothing to change");
        var logger = lf.CreateLogger("PublishIt.Studio");
        await using var conn = await ds.Admin.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var sql in statements)
        {
            logger.LogInformation("Studio DDL by {User}: {Sql}", Who(ctx), sql);
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}
