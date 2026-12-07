using Microsoft.AspNetCore.Http;
using PublishIt.Core.Security;

namespace PublishIt.Core.Http;

/// <summary>
/// Checks the API key and the JWT for every request under the API prefixes, then stores <see cref="RequestClaims"/>
/// for the endpoint. See docs/04-request-pipeline.md.
/// </summary>
public sealed class PublishItAuthMiddleware(RequestDelegate next, ApiKeys keys, JwtService jwt)
{
    public static readonly PathString[] ProtectedPrefixes =
    [
        "/rest/v1", "/auth/v1", "/storage/v1", "/realtime/v1", "/system/v1", "/meta/v1",
    ];

    /// <summary>
    /// GET routes under a protected prefix that work without an API key. Email links are opened in a browser,
    /// which can't send headers.
    /// </summary>
    public static readonly PathString[] OpenGetPaths = ["/auth/v1/verify"];

    /// <summary>
    /// GET/HEAD prefixes that work without an API key: public-bucket downloads and signed URLs are used in
    /// <c>&lt;img src&gt;</c> and plain links. Their endpoints do their own checks (bucket is public / token is valid).
    /// </summary>
    public static readonly PathString[] OpenGetPrefixes = ["/storage/v1/object/public", "/storage/v1/object/sign"];

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (HttpMethods.IsOptions(ctx.Request.Method) || !IsProtected(ctx.Request.Path) || IsOpenGet(ctx.Request))
        {
            await next(ctx);
            return;
        }

        // WebSockets cannot send custom headers from browsers, so the query string is also accepted.
        string? apiKey = ctx.Request.Headers["apikey"].FirstOrDefault();
        if (string.IsNullOrEmpty(apiKey)) apiKey = ctx.Request.Query["apikey"].FirstOrDefault();

        if (string.IsNullOrEmpty(apiKey))
        {
            await ApiErrors.WriteAsync(ctx, 401, "PI-KEY-401", "No API key found in request",
                hint: "Send the anon or service_role key in the 'apikey' header.");
            return;
        }

        if (keys.Match(apiKey) == ApiKeyKind.None)
        {
            await ApiErrors.WriteAsync(ctx, 401, "PI-KEY-401", "Invalid API key");
            return;
        }

        var token = apiKey;
        var authorization = ctx.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(authorization))
        {
            const string prefix = "Bearer ";
            if (!authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                await ApiErrors.WriteAsync(ctx, 401, "PI-JWT-401", "Authorization header must use the Bearer scheme");
                return;
            }
            token = authorization[prefix.Length..].Trim();
        }

        var result = await jwt.ValidateAsync(token);
        if (!result.IsValid)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
            await ApiErrors.WriteAsync(ctx, 401, "PI-JWT-401", result.Error!);
            return;
        }

        if (!DbRoles.IsApiRole(result.Claims!.Role))
        {
            await ApiErrors.WriteAsync(ctx, 403, "PI-JWT-403", $"Role '{result.Claims.Role}' is not allowed");
            return;
        }

        ctx.Features.Set(result.Claims);
        await next(ctx);
    }

    private static bool IsOpenGet(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) &&
         OpenGetPaths.Any(p => request.Path.Equals(p, StringComparison.OrdinalIgnoreCase))) ||
        ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
         OpenGetPrefixes.Any(p => request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)));

    private static bool IsProtected(PathString path)
    {
        foreach (var prefix in ProtectedPrefixes)
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}

public static class RequestClaimsHttpExtensions
{
    /// <summary>Claims set by <see cref="PublishItAuthMiddleware"/>. Throws if the route is not protected.</summary>
    public static RequestClaims GetRequestClaims(this HttpContext ctx) =>
        ctx.Features.Get<RequestClaims>()
        ?? throw new InvalidOperationException("No RequestClaims. Is this endpoint under a protected prefix?");
}
