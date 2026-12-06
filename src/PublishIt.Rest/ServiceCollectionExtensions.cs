using Microsoft.Extensions.DependencyInjection;
using PublishIt.Rest.Schema;

namespace PublishIt.Rest;

public static class ServiceCollectionExtensions
{
    /// <summary>Register after the Host's StartupTasks, so migrations run before the schema cache loads.</summary>
    public static IServiceCollection AddPublishItRest(this IServiceCollection services)
    {
        services.AddSingleton<SchemaLoader>();
        services.AddSingleton<SchemaCache>();
        services.AddHostedService<SchemaReloadListener>();
        return services;
    }
}
