using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace PublishIt.Storage.Backend;

/// <summary>Stores each key as a file under <c>PUBLISHIT_STORAGE_PATH</c>.</summary>
public sealed partial class DiskStorageBackend : IStorageBackend
{
    private const int BufferSize = 81920;
    private readonly string _root;

    public DiskStorageBackend(string rootPath)
    {
        _root = Path.GetFullPath(rootPath);
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    // Keys come from ObjectNames.NewVersionKey; anything else is a bug, never user input.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,62}/[0-9a-f]{2}/[0-9a-f]{32}$")]
    private static partial Regex KeyPattern();

    private string PathFor(string key)
    {
        if (!KeyPattern().IsMatch(key))
            throw new ArgumentException($"Invalid storage key '{key}'", nameof(key));
        return Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar));
    }

    public Stream OpenWrite(string key)
    {
        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
    }

    public Stream? OpenRead(string key)
    {
        var path = PathFor(key);
        try
        {
            // FileShare.Delete: a replaced version can be deleted while someone is still downloading it.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                BufferSize, useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public async Task CopyAsync(string fromKey, string toKey, CancellationToken ct = default)
    {
        await using var source = OpenRead(fromKey) ?? throw new FileNotFoundException($"Storage key '{fromKey}' not found");
        await using var target = OpenWrite(toKey);
        await source.CopyToAsync(target, ct);
    }

    public Task DeleteAsync(IEnumerable<string> keys, CancellationToken ct = default)
    {
        foreach (var key in keys)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                File.Delete(PathFor(key));
            }
            catch (DirectoryNotFoundException)
            {
                // Already gone.
            }
        }
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<string> ListKeysAsync(DateTimeOffset olderThan,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (File.GetLastWriteTimeUtc(file) >= olderThan.UtcDateTime) continue;
            var key = Path.GetRelativePath(_root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (KeyPattern().IsMatch(key)) yield return key;
        }
    }
}
