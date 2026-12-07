using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PublishIt.Auth.Security;
using PublishIt.Core.Configuration;
using PublishIt.Core.Http;
using PublishIt.Core.Security;

namespace PublishIt.Auth;

public static class AuthEndpoints
{
    public const string RateLimitPolicy = "auth";

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/auth/v1");

        g.MapGet("/settings", (PublishItOptions o) => Results.Json(new Dictionary<string, object>
        {
            ["signup_enabled"] = o.AuthSignupEnabled,
            ["autoconfirm"] = o.AuthAutoconfirm,
            ["password_min_length"] = o.AuthPasswordMinLength,
        }, AuthJson.Options));

        g.MapPost("/signup", (HttpContext ctx, AuthService auth, RedirectValidator redirects, CancellationToken ct) => Handle(async () =>
        {
            var req = await Body<SignupRequest>(ctx);
            var session = await auth.SignupAsync(req, Client(ctx), RedirectParam(ctx, redirects), ct);
            return session is null
                ? Json(new Dictionary<string, object> { ["confirmation_required"] = true })
                : Json(session.ToJson());
        })).RequireRateLimiting(RateLimitPolicy);

        g.MapPost("/token", (HttpContext ctx, AuthService auth, CancellationToken ct) => Handle(async () =>
        {
            var grant = ctx.Request.Query["grant_type"].ToString();
            var session = grant switch
            {
                "password" => await auth.SignInWithPasswordAsync(await Body<PasswordGrantRequest>(ctx), Client(ctx), ct),
                "refresh_token" => await auth.RefreshAsync(await Body<RefreshGrantRequest>(ctx), ct),
                _ => throw AuthException.BadRequest("grant_type must be 'password' or 'refresh_token'"),
            };
            return Json(session.ToJson());
        })).RequireRateLimiting(RateLimitPolicy);

        g.MapPost("/logout", (HttpContext ctx, AuthService auth, CancellationToken ct) => Handle(async () =>
        {
            await auth.LogoutAsync(ctx.GetRequestClaims(), ctx.Request.Query["scope"], ct);
            return Results.NoContent();
        }));

        g.MapGet("/user", (HttpContext ctx, AuthService auth, CancellationToken ct) => Handle(async () =>
            Json(AuthJson.User(await auth.GetUserAsync(ctx.GetRequestClaims(), ct)))));

        g.MapPut("/user", (HttpContext ctx, AuthService auth, RedirectValidator redirects, CancellationToken ct) =>
            Handle(async () =>
            {
                var req = await Body<UpdateUserRequest>(ctx);
                var (user, pending) = await auth.UpdateUserAsync(ctx.GetRequestClaims(), req,
                    RedirectParam(ctx, redirects), ct);
                return Json(AuthJson.User(user, pending));
            }));

        g.MapPost("/recover", (HttpContext ctx, AuthService auth, RedirectValidator redirects, CancellationToken ct) =>
            Handle(async () =>
            {
                await auth.RecoverAsync(await Body<RecoverRequest>(ctx), RedirectParam(ctx, redirects), ct);
                return Json(new Dictionary<string, object>());
            })).RequireRateLimiting(RateLimitPolicy);

        // Opened from an email link in a browser, so it has no apikey (it is exempt in the auth middleware).
        // It always redirects: tokens or the error go into the URL fragment, which is never sent to servers.
        g.MapGet("/verify", async (HttpContext ctx, AuthService auth, RedirectValidator redirects, CancellationToken ct) =>
        {
            var target = redirects.Resolve(ctx.Request.Query["redirect_to"]);
            var type = ctx.Request.Query["type"].ToString();
            string fragment;
            try
            {
                var s = await auth.VerifyAsync(new VerifyRequest(ctx.Request.Query["token"], type), Client(ctx), ct);
                fragment = Fragment(new()
                {
                    ["access_token"] = s.AccessToken,
                    ["expires_in"] = s.ExpiresIn.ToString(),
                    ["expires_at"] = s.ExpiresAt.ToString(),
                    ["refresh_token"] = s.RefreshToken,
                    ["token_type"] = "bearer",
                    ["type"] = type,
                });
            }
            catch (AuthException ex)
            {
                fragment = Fragment(new()
                {
                    ["error"] = "access_denied",
                    ["error_code"] = ex.Code,
                    ["error_description"] = ex.Message,
                });
            }
            return Results.Redirect(target + "#" + fragment);
        }).RequireRateLimiting(RateLimitPolicy);

        // For mobile/native apps that handle the link themselves: same as GET, but returns JSON.
        g.MapPost("/verify", (HttpContext ctx, AuthService auth, CancellationToken ct) => Handle(async () =>
        {
            var session = await auth.VerifyAsync(await Body<VerifyRequest>(ctx), Client(ctx), ct);
            return Json(session.ToJson());
        })).RequireRateLimiting(RateLimitPolicy);

        MapAdmin(g.MapGroup("/admin"));
    }

    private static void MapAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/users", (HttpContext ctx, AuthService auth, CancellationToken ct) => Handle(async () =>
        {
            RequireServiceRole(ctx);
            var page = IntQuery(ctx, "page", 1);
            var perPage = IntQuery(ctx, "per_page", 50);
            var (users, total) = await auth.AdminListUsersAsync(page, perPage, ct);
            return Json(new Dictionary<string, object>
            {
                ["users"] = users.Select(u => AuthJson.User(u)).ToList(),
                ["total"] = total,
                ["page"] = page,
                ["per_page"] = perPage,
            });
        }));

        admin.MapPost("/users", (HttpContext ctx, AuthService auth, CancellationToken ct) => Handle(async () =>
        {
            RequireServiceRole(ctx);
            var user = await auth.AdminCreateUserAsync(await Body<AdminCreateUserRequest>(ctx), ct);
            return Results.Json(AuthJson.User(user), AuthJson.Options, statusCode: 201);
        }));

        admin.MapGet("/users/{id:guid}", (Guid id, HttpContext ctx, AuthService auth, CancellationToken ct) =>
            Handle(async () =>
            {
                RequireServiceRole(ctx);
                return Json(AuthJson.User(await auth.AdminGetUserAsync(id, ct)));
            }));

        admin.MapPut("/users/{id:guid}", (Guid id, HttpContext ctx, AuthService auth, CancellationToken ct) =>
            Handle(async () =>
            {
                RequireServiceRole(ctx);
                var user = await auth.AdminUpdateUserAsync(id, await Body<AdminUpdateUserRequest>(ctx), ct);
                return Json(AuthJson.User(user));
            }));

        admin.MapDelete("/users/{id:guid}", (Guid id, HttpContext ctx, AuthService auth, CancellationToken ct) =>
            Handle(async () =>
            {
                RequireServiceRole(ctx);
                await auth.AdminDeleteUserAsync(id, ct);
                return Results.NoContent();
            }));
    }

    // ---------- helpers ----------

    private static async Task<IResult> Handle(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (AuthException ex)
        {
            return ApiErrors.Result(ex.Status, new ApiError(ex.Code, ex.Message, Hint: ex.Hint));
        }
    }

    private static IResult Json(object value) => Results.Json(value, AuthJson.Options);

    private static async Task<T> Body<T>(HttpContext ctx)
    {
        try
        {
            return await ctx.Request.ReadFromJsonAsync<T>(AuthJson.Options)
                   ?? throw AuthException.BadRequest("Request body is required");
        }
        catch (JsonException)
        {
            throw AuthException.BadRequest("Request body is not valid JSON");
        }
        catch (InvalidOperationException)
        {
            throw AuthException.BadRequest("Content-Type must be application/json");
        }
    }

    private static ClientInfo Client(HttpContext ctx) =>
        new(ctx.Request.Headers.UserAgent.ToString(), ctx.Connection.RemoteIpAddress?.ToString());

    /// <summary>The redirect_to query param, only if it is allowed (otherwise the link falls back to the site URL).</summary>
    private static string? RedirectParam(HttpContext ctx, RedirectValidator redirects)
    {
        var value = ctx.Request.Query["redirect_to"].ToString();
        return value.Length > 0 && redirects.IsAllowed(value) ? value : null;
    }

    private static void RequireServiceRole(HttpContext ctx)
    {
        if (!ctx.GetRequestClaims().IsServiceRole)
            throw AuthException.Forbidden("This endpoint requires the service_role key");
    }

    private static int IntQuery(HttpContext ctx, string name, int fallback)
    {
        var raw = ctx.Request.Query[name].ToString();
        if (raw.Length == 0) return fallback;
        return int.TryParse(raw, out var n) ? n : throw AuthException.BadRequest($"{name} must be an integer");
    }

    private static string Fragment(Dictionary<string, string> values) =>
        string.Join("&", values.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
}
