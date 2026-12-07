using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PublishIt.Storage.Backend;

namespace PublishIt.Storage;

/// <summary>
/// Removes backend files that no object row points to: uploads that crashed or were refused, replaced versions
/// whose delete failed. Only files older than <see cref="MinAge"/> are considered, so uploads in progress are safe.
/// </summary>
public sealed class OrphanCleanup(IStorageBackend backend, StorageStore store, ILogger<OrphanCleanup> logger)
    : BackgroundService
{
    public static readonly TimeSpan MinAge = TimeSpan.FromHours(1);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>One pass. Returns the number of deleted files.</summary>
    public async Task<int> RunOnceAsync(TimeSpan minAge, CancellationToken ct = default)
    {
        var deleted = 0;
        var batch = new List<string>(500);
        await foreach (var key in backend.ListKeysAsync(DateTimeOffset.UtcNow - minAge, ct))
        {
            batch.Add(key);
            if (batch.Count == 500) deleted += await FlushAsync(batch, ct);
        }
        if (batch.Count > 0) deleted += await FlushAsync(batch, ct);
        return deleted;
    }

    private async Task<int> FlushAsync(List<string> batch, CancellationToken ct)
    {
        var referenced = await store.ReferencedVersionsAsync([.. batch], ct);
        var orphans = batch.Where(k => !referenced.Contains(k)).ToList();
        batch.Clear();
        await backend.DeleteAsync(orphans, ct);
        return orphans.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var n = await RunOnceAsync(MinAge, stoppingToken);
                if (n > 0) logger.LogInformation("Storage cleanup removed {Count} orphaned files", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Storage cleanup failed; will retry");
            }
        }
    }
}
