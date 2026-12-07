using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using NpgsqlTypes;
using PublishIt.Core.Configuration;
using PublishIt.Core.Data;
using PublishIt.Core.Http;
using PublishIt.Rest.Query;
using PublishIt.Rest.Schema;
using PublishIt.Rest.Sql;

namespace PublishIt.Rest;

public static class RestEndpoints
{
    public const string SingleObjectMediaType = "application/vnd.publishit.object+json";

    public static void MapRestEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/rest/v1", OpenApiAsync);
        app.MapMethods("/rest/v1/{table}", [HttpMethods.Get, HttpMethods.Head], ReadAsync);
        app.MapPost("/rest/v1/{table}", (string table, HttpContext ctx, SchemaCache cache, IDbSessionFactory sessions,
            PublishItOptions options, CancellationToken ct) => WriteAsync(WriteKind.Insert, table, ctx, cache, sessions, options, ct));
        app.MapPatch("/rest/v1/{table}", (string table, HttpContext ctx, SchemaCache cache, IDbSessionFactory sessions,
            PublishItOptions options, CancellationToken ct) => WriteAsync(WriteKind.Update, table, ctx, cache, sessions, options, ct));
        app.MapDelete("/rest/v1/{table}", (string table, HttpContext ctx, SchemaCache cache, IDbSessionFactory sessions,
            PublishItOptions options, CancellationToken ct) => WriteAsync(WriteKind.Delete, table, ctx, cache, sessions, options, ct));
        app.MapMethods("/rest/v1/rpc/{function}", [HttpMethods.Get, HttpMethods.Post], RpcAsync);
    }

    // ---------- GET / HEAD ----------

    private static async Task ReadAsync(string table, HttpContext ctx, SchemaCache cache,
        IDbSessionFactory sessions, PublishItOptions options, CancellationToken ct)
    {
        try
        {
            var schema = cache.Current;
            var target = FindTable(schema, options, table);
            var request = RequestParser.ParseRead(QueryPairs(ctx), ctx.Request.Headers.Range.ToString());
            var singleObject = WantsSingleObject(ctx);
            var withCount = PreferHeader.Has(ctx, "count=exact");

            var built = ReadQueryBuilder.Build(schema, target, request, options.RestMaxRows, singleObject, withCount);

            await using var session = await sessions.BeginAsync(ctx.GetRequestClaims(),
                ctx.Request.Method, ctx.Request.Path, ct);

            var total = built.Count is { } countSql ? await CountAsync(session, countSql, ct) : (long?)null;
            var (body, pageCount) = await ReadJsonAsync(session, built.Main, ct);
            RequireSingleRow(singleObject, pageCount);

            await WriteRowsAsync(ctx, body, pageCount, built.Offset, total, singleObject, 200, ct);
        }
        catch (RestException ex)
        {
            await WriteErrorAsync(ctx, ex);
        }
    }

    // ---------- POST / PATCH / DELETE ----------

    private enum WriteKind { Insert, Update, Delete }

    private static async Task WriteAsync(WriteKind kind, string table, HttpContext ctx, SchemaCache cache,
        IDbSessionFactory sessions, PublishItOptions options, CancellationToken ct)
    {
        try
        {
            var schema = cache.Current;
            var target = FindTable(schema, options, table);
            var claims = ctx.GetRequestClaims();
            var prefs = WritePreferences.Parse(ctx.Request.Headers["Prefer"]);
            var request = RequestParser.ParseRead(QueryPairs(ctx));
            var singleObject = WantsSingleObject(ctx);

            if (request.Order.Count > 0 || request.Limit is not null || request.Offset > 0)
                throw RestException.BadRequest("order, limit and offset are not supported on writes",
                    hint: "Use filters to pick the rows to change.");
            if (kind == WriteKind.Insert && request.Filters.Count > 0)
                throw RestException.BadRequest("Filters are not allowed on insert",
                    hint: "Query parameters on POST may only be select, on_conflict and columns.");
            if (kind != WriteKind.Insert && prefs.Upsert != UpsertMode.None)
                throw RestException.BadRequest("Prefer: resolution=... only applies to POST (insert)");

            var returning = prefs.ReturnRepresentation ? request.Select : null;
            BuiltWrite built;
            switch (kind)
            {
                case WriteKind.Insert:
                {
                    var payload = WritePayload.Parse(await ReadBodyAsync(ctx, ct), allowArray: true);
                    if (payload.RowCount == 0)
                    {
                        // Nothing to insert: answer like an insert of zero rows without touching the database.
                        await WriteWriteResultAsync(ctx, 201, prefs.ReturnRepresentation ? "[]" : null, 0, singleObject: false, ct);
                        return;
                    }
                    var onConflict = ctx.Request.Query["on_conflict"].ToString() is { Length: > 0 } oc
                        ? oc.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        : null;
                    built = WriteQueryBuilder.Insert(schema, target, payload, prefs.Upsert, onConflict, returning, singleObject);
                    break;
                }
                case WriteKind.Update:
                {
                    var payload = WritePayload.Parse(await ReadBodyAsync(ctx, ct), allowArray: false);
                    built = WriteQueryBuilder.Update(schema, target, payload, request.Filters,
                        claims.IsServiceRole, returning, singleObject);
                    break;
                }
                default:
                    built = WriteQueryBuilder.Delete(schema, target, request.Filters,
                        claims.IsServiceRole, returning, singleObject);
                    break;
            }

            await using var session = await sessions.BeginAsync(claims, ctx.Request.Method, ctx.Request.Path, ct);

            string? body = null;
            long affected;
            if (built.Returning)
            {
                (body, affected) = await ReadJsonAsync(session, built.Sql, ct);
            }
            else
            {
                await using var cmd = Command(session, built.Sql);
                affected = await cmd.ExecuteNonQueryAsync(ct);
            }

            // Checked before commit: a wrong row count rolls the write back.
            RequireSingleRow(singleObject && built.Returning, affected);
            await session.CommitAsync(ct);

            var status = kind == WriteKind.Insert ? 201 : built.Returning ? 200 : 204;
            await WriteWriteResultAsync(ctx, status, built.Returning ? body ?? "[]" : null, affected, singleObject, ct);
        }
        catch (RestException ex)
        {
            await WriteErrorAsync(ctx, ex);
        }
    }

    // ---------- RPC ----------

    private static async Task RpcAsync(string function, HttpContext ctx, SchemaCache cache,
        IDbSessionFactory sessions, PublishItOptions options, CancellationToken ct)
    {
        try
        {
            var schema = cache.Current;
            var schemaName = options.RestSchemas[0];
            var isGet = HttpMethods.IsGet(ctx.Request.Method);
            var pairs = QueryPairs(ctx).ToList();

            var args = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            JsonElement? root = null;
            ReadRequest request;

            if (isGet)
            {
                // Query parameters named like an argument are arguments; the rest are select/filters/order.
                var argNames = schema.FindFunctions(schemaName, function)
                    .SelectMany(f => f.Args).Select(a => a.Name).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
                foreach (var (key, value) in pairs.Where(p => argNames.Contains(p.Key)))
                    args[key] = JsonSerializer.SerializeToElement(value);
                request = RequestParser.ParseRead(pairs.Where(p => !argNames.Contains(p.Key)), ctx.Request.Headers.Range.ToString());
            }
            else
            {
                var text = await ReadBodyAsync(ctx, ct);
                try
                {
                    root = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text).RootElement.Clone();
                }
                catch (JsonException ex)
                {
                    throw RestException.BadRequest("The request body is not valid JSON", details: ex.Message);
                }
                if (root.Value.ValueKind == JsonValueKind.Object)
                    foreach (var p in root.Value.EnumerateObject())
                        args[p.Name] = p.Value.Clone();
                request = RequestParser.ParseRead(pairs, ctx.Request.Headers.Range.ToString());
            }

            var bodyIsObject = isGet || root!.Value.ValueKind == JsonValueKind.Object;
            var (fn, wholeBody) = RpcQueryBuilder.Resolve(schema, schemaName, function, args.Keys, bodyIsObject);

            if (isGet && wholeBody)
                throw new RestException(405, "PI-REST-405", $"'{function}' takes the whole JSON body, so call it with POST");
            if (isGet && !fn.IsReadOnly)
                throw new RestException(405, "PI-REST-405", $"'{function}' is VOLATILE, so it can only be called with POST",
                    hint: "Mark the function STABLE or IMMUTABLE if it does not change data.");

            var callArgs = wholeBody ? new Dictionary<string, JsonElement> { [""] = root!.Value } : args;
            var singleObject = WantsSingleObject(ctx);
            var built = RpcQueryBuilder.Build(schema, fn, wholeBody, callArgs, request, options.RestMaxRows,
                singleObject, PreferHeader.Has(ctx, "count=exact"));

            await using var session = await sessions.BeginAsync(ctx.GetRequestClaims(),
                ctx.Request.Method, ctx.Request.Path, ct);

            if (fn.ReturnKind == FunctionReturnKind.Void)
            {
                await using (var cmd = Command(session, built.Main))
                    await cmd.ExecuteNonQueryAsync(ct);
                await session.CommitAsync(ct);
                ctx.Response.StatusCode = 204;
                return;
            }

            var total = built.Count is { } countSql ? await CountAsync(session, countSql, ct) : (long?)null;
            var (body, rows) = await ReadJsonAsync(session, built.Main, ct);
            var isSet = fn.ReturnKind is FunctionReturnKind.SetOfRows or FunctionReturnKind.SetOfScalar;
            RequireSingleRow(singleObject && isSet, rows);
            await session.CommitAsync(ct);

            if (isSet)
            {
                await WriteRowsAsync(ctx, body, rows, built.Offset, total, singleObject, 200, ct);
            }
            else
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(body ?? "null", ct);
            }
        }
        catch (RestException ex)
        {
            await WriteErrorAsync(ctx, ex);
        }
    }

    // ---------- OpenAPI ----------

    private static async Task OpenApiAsync(HttpContext ctx, SchemaCache cache, PublishItOptions options)
    {
        if (!ctx.GetRequestClaims().IsServiceRole)
        {
            await ApiErrors.WriteAsync(ctx, 403, "PI-REST-403", "The OpenAPI description needs the service_role key",
                hint: "It lists every table and function, so it is not public.");
            return;
        }
        var doc = OpenApiDocument.Build(cache.Current, options.RestSchemas[0], options.PublicUrl);
        ctx.Response.ContentType = "application/openapi+json";
        await ctx.Response.WriteAsync(doc.ToJsonString());
    }

    // ---------- helpers ----------

    private static DbTable FindTable(SchemaSnapshot schema, PublishItOptions options, string table) =>
        schema.FindTable(options.RestSchemas[0], table)
        ?? throw new RestException(404, "PI-REST-404", $"Table or view '{table}' not found",
            hint: "If you just created it, the schema cache reloads automatically within a second.");

    private static IEnumerable<KeyValuePair<string, string?>> QueryPairs(HttpContext ctx) =>
        ctx.Request.Query.SelectMany(q => q.Value.Select(v => new KeyValuePair<string, string?>(q.Key, v)));

    private static bool WantsSingleObject(HttpContext ctx) =>
        ctx.Request.Headers.Accept.ToString().Contains(SingleObjectMediaType);

    private static void RequireSingleRow(bool singleObject, long rows)
    {
        if (singleObject && rows != 1)
            throw new RestException(406, "PI-REST-406",
                "JSON object requested, but the result has " + (rows == 0 ? "no rows" : "more than one row"),
                details: $"Rows: {rows}");
    }

    private static async Task<string> ReadBodyAsync(HttpContext ctx, CancellationToken ct)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        return await reader.ReadToEndAsync(ct);
    }

    private static async Task<long> CountAsync(DbSession session, BuiltSql sql, CancellationToken ct)
    {
        await using var cmd = Command(session, sql);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <summary>Runs SQL that returns one row: (json text, row count).</summary>
    private static async Task<(string? Body, long Rows)> ReadJsonAsync(DbSession session, BuiltSql sql, CancellationToken ct)
    {
        await using var cmd = Command(session, sql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1));
    }

    private static async Task WriteRowsAsync(HttpContext ctx, string? body, long pageCount, int offset, long? total,
        bool singleObject, int status, CancellationToken ct)
    {
        ctx.Response.Headers.ContentRange = pageCount == 0
            ? $"*/{total?.ToString() ?? "*"}"
            : $"{offset}-{offset + pageCount - 1}/{total?.ToString() ?? "*"}";
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = singleObject ? SingleObjectMediaType : "application/json";
        if (!HttpMethods.IsHead(ctx.Request.Method))
            await ctx.Response.WriteAsync(body ?? "[]", ct);
    }

    /// <summary>Write responses carry the number of affected rows as <c>Content-Range: */N</c>.</summary>
    private static async Task WriteWriteResultAsync(HttpContext ctx, int status, string? body, long affected,
        bool singleObject, CancellationToken ct)
    {
        ctx.Response.Headers.ContentRange = $"*/{affected}";
        ctx.Response.StatusCode = status;
        if (body is null) return;
        ctx.Response.ContentType = singleObject ? SingleObjectMediaType : "application/json";
        await ctx.Response.WriteAsync(body, ct);
    }

    private static Task WriteErrorAsync(HttpContext ctx, RestException ex) =>
        ApiErrors.WriteAsync(ctx, ex.Status, ex.Code, ex.Message, ex.Details, ex.Hint);

    private static NpgsqlCommand Command(DbSession session, BuiltSql sql)
    {
        var cmd = session.CreateCommand(sql.Sql);
        foreach (var value in sql.Parameters)
            cmd.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlDbType.Unknown });
        return cmd;
    }
}

public static class PreferHeader
{
    /// <summary>Checks the comma-separated Prefer header(s) for an exact token such as <c>count=exact</c>.</summary>
    public static bool Has(HttpContext ctx, string token) =>
        ctx.Request.Headers["Prefer"]
            .SelectMany(h => (h ?? "").Split(',', StringSplitOptions.TrimEntries))
            .Contains(token, StringComparer.OrdinalIgnoreCase);
}
