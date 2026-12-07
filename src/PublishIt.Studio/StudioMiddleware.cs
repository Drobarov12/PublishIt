using Microsoft.AspNetCore.Http;
using PublishIt.Core.Http;
using PublishIt.Core.Security;

namespace PublishIt.Studio;

/// <summary>
/// Turns a Studio login into service_role rights on the server side, so the browser never holds the service_role key
/// (docs/10-studio.md):
/// <list type="bullet">
/// <item><c>/meta/v1/*</c> with a valid Studio cookie → handled as a service_role request.</item>
/// <item><c>/studio/api/proxy/{rest|auth|storage}/v1/*</c> with a valid cookie → rewritten to the public API path as
/// service_role. Other targets → 404.</item>
/// </list>
/// Requests with the cookie must also send the <c>X-PublishIt-Studio</c> header. Browsers only send it from Studio's own
/// pages (a cross-site page would need a CORS preflight with credentials, which is never allowed), so together with
/// <c>SameSite=Strict</c> this blocks CSRF. Runs before routing, so the rewritten path is the one that gets routed.
/// </summary>
public sealed class StudioMiddleware(RequestDelegate next, StudioSessions sessions, ApiKeys keys)
{
    public const string HeaderName = "X-PublishIt-Studio";
    public const string UserItem = "publishit.studio_user";
    public static readonly PathString ProxyPrefix = "/studio/api/proxy";
    public static readonly PathString MetaPrefix = "/meta/v1";
    public static readonly PathString[] ProxyTargets = ["/rest/v1", "/auth/v1", "/storage/v1"];

    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path;
        var isProxy = path.StartsWithSegments(ProxyPrefix, StringComparison.OrdinalIgnoreCase, out var target);
        var isMeta = path.StartsWithSegments(MetaPrefix, StringComparison.OrdinalIgnoreCase);
        if ((!isProxy && !isMeta) || HttpMethods.IsOptions(ctx.Request.Method))
        {
            await next(ctx);
            return;
        }

        var user = sessions.Validate(ctx.Request.Cookies[StudioSessions.CookieName]);
        if (user is null)
        {
            if (isProxy)
            {
                await ApiErrors.WriteAsync(ctx, 401, "PI-STUDIO-401", "Not logged in to Studio");
                return;
            }
            // /meta/v1 without a session: the normal API key check applies (service_role key only).
            await next(ctx);
            return;
        }

        if (!ctx.Request.Headers.ContainsKey(HeaderName))
        {
            await ApiErrors.WriteAsync(ctx, 403, "PI-STUDIO-403", $"Missing {HeaderName} header",
                hint: "Studio requests must send this header (CSRF protection).");
            return;
        }

        if (isProxy)
        {
            if (!ProxyTargets.Any(t => target.StartsWithSegments(t, StringComparison.OrdinalIgnoreCase)))
            {
                await ApiErrors.WriteAsync(ctx, 404, "PI-STUDIO-404", "Unknown proxy target",
                    hint: "Studio can proxy /rest/v1, /auth/v1 and /storage/v1.");
                return;
            }
            ctx.Request.Path = target;
        }

        ctx.Request.Headers["apikey"] = keys.ServiceRoleKey;
        ctx.Request.Headers.Remove("Authorization");
        ctx.Items[UserItem] = user;
        await next(ctx);
    }
}
