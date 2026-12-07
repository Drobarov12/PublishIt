using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PublishIt.Core.Configuration;
using PublishIt.Core.Http;
using PublishIt.Core.Security;

namespace PublishIt.Realtime;

public static class RealtimeEndpoints
{
    public static void MapRealtimeEndpoints(this IEndpointRouteBuilder app)
    {
        // wss://host/realtime/v1?apikey=<anon key>   (the apikey middleware accepts it from the query string)
        app.Map("/realtime/v1", ConnectAsync);
        app.MapPost("/realtime/v1/api/broadcast", HttpBroadcastAsync);
    }

    private static async Task ConnectAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            await ApiErrors.WriteAsync(ctx, 400, "PI-RT-400", "Expected a WebSocket upgrade request");
            return;
        }

        var services = ctx.RequestServices;
        var hub = services.GetRequiredService<RealtimeHub>();
        var options = services.GetRequiredService<PublishItOptions>();
        if (hub.Count >= options.RealtimeMaxConnections)
        {
            await ApiErrors.WriteAsync(ctx, 503, "PI-RT-503", "Too many realtime connections",
                hint: "Raise PUBLISHIT_REALTIME_MAX_CONNECTIONS or try again later.");
            return;
        }

        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        var connection = new RealtimeConnection(socket, ctx.GetRequestClaims(), hub,
            services.GetRequiredService<ChangeAuthorizer>(), services.GetRequiredService<JwtService>(),
            services.GetRequiredService<ILoggerFactory>().CreateLogger<RealtimeConnection>());
        if (!hub.TryAdd(connection, options.RealtimeMaxConnections)) return;

        var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, stopping);
        await connection.RunAsync(cts.Token);
    }

    /// <summary>
    /// Server-side broadcast (service_role): <c>{"messages":[{"channel":"room:1","event":"x","data":{...}}]}</c>.
    /// </summary>
    private static async Task<IResult> HttpBroadcastAsync(HttpContext ctx, RealtimeHub hub)
    {
        if (!ctx.GetRequestClaims().IsServiceRole)
            return ApiErrors.Result(403, new ApiError("PI-RT-403", "Broadcasting over HTTP needs the service_role key"));

        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(ctx.Request.Body);
        }
        catch (System.Text.Json.JsonException)
        {
            return ApiErrors.Result(400, new ApiError("PI-RT-400", "Invalid JSON"));
        }

        if (body?["messages"] is not JsonArray messages || messages.Count is 0 or > 100)
            return ApiErrors.Result(400, new ApiError("PI-RT-400", "'messages' must be an array of 1 to 100 messages"));

        var delivered = 0;
        foreach (var m in messages)
        {
            var channel = m?["channel"]?.GetValue<string>();
            var ev = m?["event"]?.GetValue<string>();
            if (string.IsNullOrEmpty(channel) || string.IsNullOrEmpty(ev))
                return ApiErrors.Result(400, new ApiError("PI-RT-400", "Each message needs 'channel' and 'event'"));
            delivered += hub.Broadcast(channel, ev, m!["data"], sender: null);
        }
        return Results.Json(new { delivered }, statusCode: 202);
    }
}
