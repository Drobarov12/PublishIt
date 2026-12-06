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
        app.MapMethods("/rest/v1/{table}", [HttpMethods.Get, HttpMethods.Head], ReadAsync);
    }

    private static async Task ReadAsync(string table, HttpContext ctx, SchemaCache cache,
        IDbSessionFactory sessions, PublishItOptions options, CancellationToken ct)
    {
        try
        {
            var schema = cache.Current;
            var target = schema.FindTable(options.RestSchemas[0], table)
                ?? throw new RestException(404, "PI-REST-404", $"Table or view '{table}' not found",
                    hint: "If you just created it, the schema cache reloads automatically within a second.");

            var request = RequestParser.ParseRead(
                ctx.Request.Query.SelectMany(q => q.Value.Select(v => new KeyValuePair<string, string?>(q.Key, v))),
                ctx.Request.Headers.Range.ToString());
            var singleObject = ctx.Request.Headers.Accept.ToString().Contains(SingleObjectMediaType);
            var withCount = PreferHeader.Has(ctx, "count=exact");

            var built = ReadQueryBuilder.Build(schema, target, request, options.RestMaxRows, singleObject, withCount);

            await using var session = await sessions.BeginAsync(ctx.GetRequestClaims(),
                ctx.Request.Method, ctx.Request.Path, ct);

            long? total = null;
            if (built.Count is { } countSql)
            {
                await using var countCmd = Command(session, countSql);
                total = (long)(await countCmd.ExecuteScalarAsync(ct))!;
            }

            string? body;
            long pageCount;
            await using (var cmd = Command(session, built.Main))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                await reader.ReadAsync(ct);
                body = reader.IsDBNull(0) ? null : reader.GetString(0);
                pageCount = reader.GetInt64(1);
            }

            if (singleObject && pageCount != 1)
            {
                throw new RestException(406, "PI-REST-406",
                    "JSON object requested, but the result has " + (pageCount == 0 ? "no rows" : "more than one row"),
                    details: $"Rows returned: {pageCount}");
            }

            ctx.Response.Headers.ContentRange = pageCount == 0
                ? $"*/{total?.ToString() ?? "*"}"
                : $"{built.Offset}-{built.Offset + pageCount - 1}/{total?.ToString() ?? "*"}";
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = singleObject ? SingleObjectMediaType : "application/json";

            if (!HttpMethods.IsHead(ctx.Request.Method))
                await ctx.Response.WriteAsync(body ?? "[]", ct);
        }
        catch (RestException ex)
        {
            await ApiErrors.WriteAsync(ctx, ex.Status, ex.Code, ex.Message, ex.Details, ex.Hint);
        }
    }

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
