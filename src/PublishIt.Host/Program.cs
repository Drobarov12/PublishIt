using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Diagnostics;
using Npgsql;
using PublishIt.Auth;
using PublishIt.Core;
using PublishIt.Core.Configuration;
using PublishIt.Core.Http;
using PublishIt.Database;
using PublishIt.Host;
using PublishIt.Realtime;
using PublishIt.Rest;
using PublishIt.Storage;
using PublishIt.Studio;
using PublishIt.Studio.Meta;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddPublishItCore();
builder.Services.AddPublishItDatabase();
builder.Services.AddHostedService<StartupTasks>();
builder.Services.AddPublishItRest(); // after StartupTasks: schema cache loads once migrations are applied
builder.Services.AddPublishItAuth();
builder.Services.AddPublishItStorage();
builder.Services.AddPublishItRealtime(); // after StartupTasks: the publication comes from a migration
builder.Services.AddPublishItStudio();

builder.Services.AddCors();
builder.Services.AddOptions<CorsOptions>().Configure<PublishItOptions>((cors, o) =>
    cors.AddDefaultPolicy(p =>
    {
        if (o.CorsOrigins.Contains("*")) p.AllowAnyOrigin();
        else p.WithOrigins([.. o.CorsOrigins]);
        p.AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("Content-Range", "Content-Location", "Content-Disposition", "ETag");
    }));

var app = builder.Build();

// CLI commands: `dotnet run -- keys`, `dotnet run -- migrate`.
if (args.Length > 0 && Cli.IsCommand(args[0]))
    return await Cli.RunAsync(app, args[0]);

app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
{
    var error = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
    if (error is PostgresException pg)
    {
        var role = ctx.Features.Get<PublishIt.Core.Security.RequestClaims>()?.Role;
        var (status, apiError) = ApiErrors.FromPostgres(pg, role);
        await ApiErrors.WriteAsync(ctx, status, apiError);
        return;
    }
    await ApiErrors.WriteAsync(ctx, 500, "PI-500", "Internal server error");
}));

app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
app.UseMiddleware<StudioMiddleware>(); // may rewrite /studio/api/proxy/* paths, so it runs before routing
app.UseRouting();
app.UseMiddleware<PublishItAuthMiddleware>();
app.UseRateLimiter();

app.MapHealthEndpoints();
app.MapSystemEndpoints();
app.MapRestEndpoints();
app.MapAuthEndpoints();
app.MapStorageEndpoints();
app.MapRealtimeEndpoints();
app.MapMetaEndpoints();
app.MapStudioEndpoints();

await app.RunAsync();
return 0;

/// <summary>Marker for WebApplicationFactory in integration tests.</summary>
public partial class Program;
