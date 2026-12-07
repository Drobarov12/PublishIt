using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using PublishIt.Core.Configuration;
using PublishIt.Core.Http;
using PublishIt.Studio.Meta;

namespace PublishIt.Studio;

/// <summary>Studio login/logout/session and the static Studio app under <c>/studio/</c>.</summary>
public static class StudioEndpoints
{
    /// <summary>Studio pages may only load their own scripts and talk to their own origin.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
        "font-src 'self' data:; worker-src 'self' blob:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; " +
        "form-action 'self'; object-src 'none'";

    public static void MapStudioEndpoints(this IEndpointRouteBuilder app)
    {
        var options = app.ServiceProvider.GetRequiredService<PublishItOptions>();
        if (!options.StudioActive)
        {
            var reason = options.StudioEnabled
                ? "Studio is off: set PUBLISHIT_STUDIO_USERNAME and PUBLISHIT_STUDIO_PASSWORD to turn it on."
                : "Studio is turned off (PUBLISHIT_STUDIO_ENABLED=false).";
            app.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("PublishIt.Studio").LogInformation("{Reason}", reason);
            app.Map("/studio/{**path}", () => ApiErrors.Result(404, new ApiError("PI-STUDIO-404", "Studio is not available", Hint: reason)));
            return;
        }

        app.MapGet("/", () => Results.Redirect("/studio/"));

        app.MapPost("/studio/api/login", LoginAsync);
        app.MapPost("/studio/api/logout", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Delete(StudioSessions.CookieName, CookieOptions(ctx, options, null));
            return Results.NoContent();
        });
        app.MapGet("/studio/api/session", (HttpContext ctx, StudioSessions sessions) =>
        {
            var user = sessions.Validate(ctx.Request.Cookies[StudioSessions.CookieName]);
            return user is null
                ? ApiErrors.Result(401, new ApiError("PI-STUDIO-401", "Not logged in to Studio"))
                : Results.Json(new { username = user }, MetaEndpoints.Json);
        });
        app.Map("/studio/api/{**path}", () => ApiErrors.Result(404, new ApiError("PI-STUDIO-404", "Not found")));

        var dist = options.StudioDistPath ?? Path.Combine(AppContext.BaseDirectory, "studio");
        var files = Directory.Exists(dist) ? new PhysicalFileProvider(Path.GetFullPath(dist)) : null;
        var contentTypes = new FileExtensionContentTypeProvider();
        app.MapMethods("/studio/{**path}", ["GET", "HEAD"], (string? path, HttpContext ctx) => ServeFile(ctx, files, contentTypes, path));
    }

    private static async Task<IResult> LoginAsync(HttpContext ctx, StudioSessions sessions, PublishItOptions options,
        ILoggerFactory lf)
    {
        string? username, password;
        try
        {
            var body = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted) as JsonObject;
            username = body?["username"]?.GetValue<string>();
            password = body?["password"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return ApiErrors.Result(400, new ApiError("PI-STUDIO-400", "Send {\"username\": ..., \"password\": ...}"));
        }

        var logger = lf.CreateLogger("PublishIt.Studio");
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (sessions.IsLockedOut(ip))
        {
            ctx.Response.Headers.RetryAfter = "60";
            return ApiErrors.Result(429, new ApiError("PI-STUDIO-429", "Too many failed logins",
                Hint: $"Wait a minute. Each IP may fail {StudioSessions.MaxFailedLoginsPerMinute} times per minute."));
        }
        if (!sessions.CheckCredentials(username, password))
        {
            sessions.RecordFailure(ip);
            logger.LogWarning("Failed Studio login for {Username} from {Ip}", username, ip);
            return ApiErrors.Result(401, new ApiError("PI-STUDIO-401", "Invalid username or password"));
        }

        var (token, expiresAt) = sessions.Create(username!);
        ctx.Response.Cookies.Append(StudioSessions.CookieName, token, CookieOptions(ctx, options, expiresAt));
        logger.LogInformation("Studio login by {Username} from {Ip}", username, ctx.Connection.RemoteIpAddress);
        return Results.Json(new { username, expires_at = expiresAt }, MetaEndpoints.Json);
    }

    private static CookieOptions CookieOptions(HttpContext ctx, PublishItOptions options, DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = ctx.Request.IsHttps || options.PublicUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase),
        Path = "/",
        Expires = expires,
        IsEssential = true,
    };

    private static IResult ServeFile(HttpContext ctx, PhysicalFileProvider? files, FileExtensionContentTypeProvider contentTypes,
        string? path)
    {
        var headers = ctx.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";

        var index = files?.GetFileInfo("index.html");
        if (files is null || index is null || !index.Exists)
        {
            return Results.Content(
                "<!doctype html><title>PublishIt Studio</title><p>Studio is not built. Run <code>npm ci &amp;&amp; npm run build</code> " +
                "in <code>studio/</code>, or use the Docker image.</p>", "text/html", statusCode: 503);
        }

        // The file provider refuses paths that leave its root ("..").
        var file = string.IsNullOrEmpty(path) ? null : files.GetFileInfo(path);
        if (file is { Exists: true, IsDirectory: false, PhysicalPath: not null })
        {
            if (!contentTypes.TryGetContentType(file.Name, out var type)) type = "application/octet-stream";
            // Vite puts content hashes in asset file names, so they never change.
            headers.CacheControl = path!.StartsWith("assets/", StringComparison.Ordinal)
                ? "public, max-age=31536000, immutable"
                : "no-cache";
            return Results.File(file.PhysicalPath, type);
        }

        // Client-side routes (/studio/tables/...) get the app shell.
        headers.CacheControl = "no-cache";
        return Results.File(index.PhysicalPath!, "text/html; charset=utf-8");
    }
}
