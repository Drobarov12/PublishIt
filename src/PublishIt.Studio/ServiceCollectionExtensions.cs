using Microsoft.Extensions.DependencyInjection;

namespace PublishIt.Studio;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPublishItStudio(this IServiceCollection services)
    {
        Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;
        services.AddSingleton<StudioSessions>();
        return services;
    }
}
