using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Npgsql;
using PublishIt.Core.Security;

namespace PublishIt.Core.Http;

/// <summary>The one error shape used by every module (docs/04-request-pipeline.md).</summary>
public sealed record ApiError(string Code, string Message, string? Details = null, string? Hint = null);

public static class ApiErrors
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static Task WriteAsync(HttpContext ctx, int status, ApiError error)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(error, Json);
    }

    public static Task WriteAsync(HttpContext ctx, int status, string code, string message,
        string? details = null, string? hint = null) =>
        WriteAsync(ctx, status, new ApiError(code, message, details, hint));

    public static IResult Result(int status, ApiError error) => Results.Json(error, Json, statusCode: status);

    /// <summary>
    /// Maps a Postgres error to an HTTP status. The SQLSTATE is passed through as the error code.
    /// </summary>
    public static (int Status, ApiError Error) FromPostgres(PostgresException ex, string? role = null)
    {
        var status = ex.SqlState switch
        {
            // insufficient_privilege: like PostgREST, 401 for anonymous, 403 for logged-in users.
            "42501" => role == DbRoles.Anon ? 401 : 403,
            "42P01" or "42883" => 404,               // undefined table / function
            "23505" or "23503" or "40001" => 409,    // unique, foreign key, serialization
            "57014" => 504,                          // statement timeout
            "P0001" => 400,                          // RAISE EXCEPTION in user code
            _ when ex.SqlState.StartsWith("08") => 503, // connection problems
            _ when ex.SqlState.StartsWith("53") => 503, // insufficient resources
            _ when ex.SqlState.StartsWith("22") => 400, // data exception
            _ when ex.SqlState.StartsWith("23") => 400, // other integrity violations
            _ when ex.SqlState.StartsWith("42") => 400, // syntax / undefined column / ...
            _ => 500,
        };
        var hint = ex.SqlState == "57014"
            ? "The query took longer than the statement timeout (PUBLISHIT_DB_STATEMENT_TIMEOUT)."
            : ex.Hint;
        return (status, new ApiError(ex.SqlState, ex.MessageText, ex.Detail, hint));
    }
}
