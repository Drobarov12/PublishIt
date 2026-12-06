using Microsoft.Extensions.DependencyInjection;

namespace PublishIt.Database;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPublishItDatabase(this IServiceCollection services)
    {
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton<PlatformSettingsSync>();
        return services;
    }
}
