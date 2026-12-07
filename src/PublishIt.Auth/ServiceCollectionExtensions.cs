using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PublishIt.Auth.Email;
using PublishIt.Auth.Security;
using PublishIt.Core.Configuration;
using PublishIt.Core.Http;

namespace PublishIt.Auth;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPublishItAuth(this IServiceCollection services)
    {
        // auth.* columns are snake_case; map them onto PascalCase properties.
        Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;

        services.AddSingleton<PasswordHasher>();
        services.AddSingleton<SessionIssuer>();
        services.AddSingleton<EmailTemplates>();
        services.AddSingleton<RedirectValidator>();
        services.AddSingleton<AuthService>();
        services.AddSingleton<IEmailSender>(sp =>
        {
            var o = sp.GetRequiredService<PublishItOptions>();
            return o.SmtpHost is not null
                ? new SmtpEmailSender(o)
                : new LogEmailSender(sp.GetRequiredService<ILogger<LogEmailSender>>());
        });

        // Per-IP fixed window on signup/token/recover/verify. Behind a reverse proxy, configure forwarded
        // headers so RemoteIpAddress is the client, not the proxy.
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(AuthEndpoints.RateLimitPolicy, ctx =>
            {
                var limit = ctx.RequestServices.GetRequiredService<PublishItOptions>().AuthRateLimitPerMinute;
                return RateLimitPartition.GetFixedWindowLimiter(
                    ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });
            o.OnRejected = async (context, ct) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await ApiErrors.WriteAsync(context.HttpContext, StatusCodes.Status429TooManyRequests,
                    "PI-AUTH-429", "Too many requests", hint: "Wait a minute and try again.");
            };
        });
        return services;
    }
}
