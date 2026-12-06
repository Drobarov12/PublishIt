using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using PublishIt.Core.Data;

namespace PublishIt.Rest.Schema;

/// <summary>Holds the current <see cref="SchemaSnapshot"/>. Reloads replace the whole snapshot atomically.</summary>
public sealed class SchemaCache(SchemaLoader loader, ILogger<SchemaCache> logger)
{
    private volatile SchemaSnapshot? _current;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);

    public SchemaSnapshot Current =>
        _current ?? throw new InvalidOperationException("The schema cache is not loaded yet.");

    public bool IsLoaded => _current is not null;

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _reloadLock.WaitAsync(ct);
        try
        {
            var snapshot = await loader.LoadAsync(ct);
            _current = snapshot;
            logger.LogInformation("Schema cache loaded: {Tables} tables/views, {ForeignKeys} foreign keys",
                snapshot.Tables.Count(), snapshot.ForeignKeys.Count);
        }
        finally
        {
            _reloadLock.Release();
        }
    }
}

/// <summary>
/// Loads the schema cache before the server accepts requests, then LISTENs on <c>publishit_schema_reload</c>
/// (sent by the DDL event trigger) and reloads with a short debounce. It reconnects after connection errors.
/// </summary>
public sealed class SchemaReloadListener(
    SchemaCache cache,
    DbDataSources dataSources,
    ILogger<SchemaReloadListener> logger) : BackgroundService
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);

    public override async Task StartAsync(CancellationToken ct)
    {
        await cache.ReloadAsync(ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);
                var pending = 0;
                conn.Notification += (_, _) => Interlocked.Exchange(ref pending, 1);
                await using (var listen = new NpgsqlCommand("LISTEN publishit_schema_reload", conn))
                    await listen.ExecuteNonQueryAsync(ct);

                // Changes may have happened while we were not listening.
                await cache.ReloadAsync(ct);

                while (!ct.IsCancellationRequested)
                {
                    await conn.WaitAsync(TimeSpan.FromSeconds(30), ct);
                    if (Interlocked.Exchange(ref pending, 0) == 0) continue;

                    // Debounce: a migration fires many DDL events. Wait until it has been quiet for a moment.
                    while (await conn.WaitAsync(Debounce, ct)) { }
                    Interlocked.Exchange(ref pending, 0);
                    await cache.ReloadAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Schema reload listener failed; reconnecting in 2s");
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
