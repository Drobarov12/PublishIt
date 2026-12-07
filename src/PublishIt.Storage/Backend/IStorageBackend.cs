namespace PublishIt.Storage.Backend;

/// <summary>
/// Where object bytes live. Keys are created by <see cref="ObjectNames.NewVersionKey"/> and never contain
/// user input. Each key is written once; replacing an object writes a new key.
/// </summary>
public interface IStorageBackend
{
    /// <summary>Opens a new key for writing. Fails if the key exists.</summary>
    Stream OpenWrite(string key);

    /// <summary>A seekable stream (for Range requests), or null if the key does not exist.</summary>
    Stream? OpenRead(string key);

    Task CopyAsync(string fromKey, string toKey, CancellationToken ct = default);

    /// <summary>Deletes keys. Missing keys are ignored.</summary>
    Task DeleteAsync(IEnumerable<string> keys, CancellationToken ct = default);

    /// <summary>All keys last written before <paramref name="olderThan"/> (for orphan cleanup).</summary>
    IAsyncEnumerable<string> ListKeysAsync(DateTimeOffset olderThan, CancellationToken ct = default);
}
