using Microsoft.Extensions.DependencyInjection;
using PublishIt.Core.Configuration;
using PublishIt.Storage.Backend;

namespace PublishIt.Storage;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPublishItStorage(this IServiceCollection services)
    {
        // storage.* columns are snake_case.
        Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;

        services.AddSingleton<IStorageBackend>(sp =>
            new DiskStorageBackend(sp.GetRequiredService<PublishItOptions>().StoragePath));
        services.AddSingleton<StorageStore>();
        services.AddSingleton<SignedUrls>(sp => new SignedUrls(sp.GetRequiredService<PublishItOptions>()));
        services.AddSingleton<StorageService>();
        services.AddSingleton<OrphanCleanup>();
        services.AddHostedService(sp => sp.GetRequiredService<OrphanCleanup>());
        return services;
    }
}
