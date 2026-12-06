using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PublishIt.Core.Configuration;
using PublishIt.Core.Data;
using PublishIt.Core.Security;

namespace PublishIt.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPublishItCore(this IServiceCollection services)
    {
        // Options are resolved lazily from IConfiguration, so test hosts can override settings.
        services.AddSingleton(sp => PublishItOptions.Load(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<JwtService>();
        services.AddSingleton<ApiKeys>();
        services.AddSingleton<DbDataSources>();
        services.AddSingleton<IDbSessionFactory, DbSessionFactory>();
        return services;
    }
}
