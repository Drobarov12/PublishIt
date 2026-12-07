using Microsoft.Extensions.DependencyInjection;

namespace PublishIt.Realtime;

public static class ServiceCollectionExtensions
{
    /// <summary>Register after the Host's StartupTasks, so the publication exists before replication starts.</summary>
    public static IServiceCollection AddPublishItRealtime(this IServiceCollection services)
    {
        Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;
        services.AddSingleton<ChangeAuthorizer>();
        services.AddSingleton<RealtimeHub>();
        services.AddSingleton<ReplicationListener>();
        services.AddHostedService(sp => sp.GetRequiredService<ReplicationListener>());
        return services;
    }
}
