using PublishIt.Core.Configuration;
using PublishIt.Database;

namespace PublishIt.Host;

/// <summary>
/// Runs before the server accepts requests: validate config (fail fast), apply migrations, sync settings.
/// </summary>
public sealed class StartupTasks(
    PublishItOptions options,
    MigrationRunner migrations,
    PlatformSettingsSync settingsSync,
    IHostEnvironment env,
    ILogger<StartupTasks> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        ThrowIfInvalid(options, env);

        if (options.MigrateOnStart)
            await migrations.RunAsync(ct);
        else
            logger.LogInformation("PUBLISHIT_MIGRATE_ON_START=false, skipping migrations");

        await settingsSync.ApplyAsync(ct);
        logger.LogInformation("PublishIt started. Public URL: {PublicUrl}", options.PublicUrl);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public static void ThrowIfInvalid(PublishItOptions options, IHostEnvironment env)
    {
        var errors = options.Validate(env.IsDevelopment());
        if (errors.Count > 0)
            throw new InvalidOperationException(
                "Invalid PublishIt configuration:" + Environment.NewLine + " - " +
                string.Join(Environment.NewLine + " - ", errors));
    }
}
