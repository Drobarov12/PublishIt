using Dapper;
using PublishIt.Core.Data;

namespace PublishIt.Storage;

public sealed class BucketRow
{
    public string Id { get; init; } = "";
    public bool Public { get; init; }
    public long? FileSizeLimit { get; init; }
    public string[]? AllowedMimeTypes { get; init; }
}

public sealed class ObjectRow
{
    public Guid Id { get; init; }
    public string Version { get; init; } = "";
    public string Metadata { get; init; } = "{}";
    public DateTime UpdatedAt { get; init; }
}

/// <summary>
/// SQL for storage. Methods that take a <see cref="DbSession"/> run as the caller, so RLS on
/// <c>storage.objects</c> / <c>storage.buckets</c> decides. Methods without one use the admin pool and are only
/// used for things RLS does not protect (bucket settings, public buckets, signed URLs, cleanup).
/// </summary>
public sealed class StorageStore(DbDataSources dataSources)
{
    private const string BucketJson =
        "json_build_object('id', b.id, 'name', b.name, 'owner', b.owner, 'public', b.public, " +
        "'file_size_limit', b.file_size_limit, 'allowed_mime_types', b.allowed_mime_types, " +
        "'created_at', b.created_at, 'updated_at', b.updated_at)";

    // ---------- admin ----------

    public async Task<BucketRow?> GetBucketAsync(string id, CancellationToken ct)
    {
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<BucketRow>(new CommandDefinition(
            "SELECT id, public, file_size_limit, allowed_mime_types FROM storage.buckets WHERE id = @id",
            new { id }, cancellationToken: ct));
    }

    /// <summary>Object lookup without RLS: for public buckets and signed URLs, which were authorized another way.</summary>
    public async Task<ObjectRow?> GetObjectAdminAsync(string bucketId, string name, CancellationToken ct)
    {
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<ObjectRow>(new CommandDefinition(
            "SELECT id, version, metadata::text AS metadata, updated_at FROM storage.objects WHERE bucket_id = @bucketId AND name = @name",
            new { bucketId, name }, cancellationToken: ct));
    }

    /// <summary>Which of these backend keys are still referenced by an object.</summary>
    public async Task<HashSet<string>> ReferencedVersionsAsync(string[] keys, CancellationToken ct)
    {
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<string>(new CommandDefinition(
            "SELECT version FROM storage.objects WHERE version = ANY(@keys)", new { keys }, cancellationToken: ct));
        return rows.ToHashSet(StringComparer.Ordinal);
    }

    // ---------- buckets (as caller) ----------

    public async Task<string> ListBucketsAsync(DbSession s, CancellationToken ct) =>
        await s.Connection.ExecuteScalarAsync<string>(new CommandDefinition(
            $"SELECT coalesce(json_agg({BucketJson} ORDER BY b.id), '[]'::json)::text FROM storage.buckets b",
            transaction: s.Transaction, cancellationToken: ct)) ?? "[]";

    public Task<string?> GetBucketJsonAsync(DbSession s, string id, CancellationToken ct) =>
        s.Connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            $"SELECT {BucketJson}::text FROM storage.buckets b WHERE b.id = @id",
            new { id }, s.Transaction, cancellationToken: ct));

    public Task CreateBucketAsync(DbSession s, string id, bool isPublic, long? fileSizeLimit, string[]? mimeTypes,
        CancellationToken ct) =>
        s.Connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO storage.buckets (id, name, owner, public, file_size_limit, allowed_mime_types) " +
            "VALUES (@id, @id, auth.uid(), @isPublic, @fileSizeLimit, @mimeTypes)",
            new { id, isPublic, fileSizeLimit, mimeTypes }, s.Transaction, cancellationToken: ct));

    /// <summary>Updates only the given settings. Returns false if the bucket does not exist.</summary>
    public async Task<bool> UpdateBucketAsync(DbSession s, string id, bool? isPublic,
        (bool Set, long? Value) fileSizeLimit, (bool Set, string[]? Value) mimeTypes, CancellationToken ct)
    {
        var sets = new List<string> { "updated_at = now()" };
        if (isPublic is not null) sets.Add("public = @isPublic");
        if (fileSizeLimit.Set) sets.Add("file_size_limit = @fileSizeLimit");
        if (mimeTypes.Set) sets.Add("allowed_mime_types = @mimeTypes");
        var n = await s.Connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE storage.buckets SET {string.Join(", ", sets)} WHERE id = @id",
            new { id, isPublic, fileSizeLimit = fileSizeLimit.Value, mimeTypes = mimeTypes.Value },
            s.Transaction, cancellationToken: ct));
        return n > 0;
    }

    public Task<bool> BucketHasObjectsAsync(DbSession s, string id, CancellationToken ct) =>
        s.Connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM storage.objects WHERE bucket_id = @id)",
            new { id }, s.Transaction, cancellationToken: ct));

    public async Task<bool> DeleteBucketAsync(DbSession s, string id, CancellationToken ct) =>
        await s.Connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM storage.buckets WHERE id = @id", new { id }, s.Transaction, cancellationToken: ct)) > 0;

    // ---------- objects (as caller) ----------

    public Task<ObjectRow?> GetObjectAsync(DbSession s, string bucketId, string name, CancellationToken ct) =>
        s.Connection.QuerySingleOrDefaultAsync<ObjectRow>(new CommandDefinition(
            "SELECT id, version, metadata::text AS metadata, updated_at FROM storage.objects WHERE bucket_id = @bucketId AND name = @name",
            new { bucketId, name }, s.Transaction, cancellationToken: ct));

    public Task<string?> GetObjectInfoAsync(DbSession s, string bucketId, string name, CancellationToken ct) =>
        s.Connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT json_build_object('id', id, 'bucket_id', bucket_id, 'name', name, 'owner', owner, " +
            "'metadata', metadata, 'created_at', created_at, 'updated_at', updated_at)::text " +
            "FROM storage.objects WHERE bucket_id = @bucketId AND name = @name",
            new { bucketId, name }, s.Transaction, cancellationToken: ct));

    /// <summary>
    /// Inserts the object row. No RETURNING (the id is generated here), so an INSERT-only policy is enough.
    /// With <paramref name="upsert"/>, an existing row gets the new version and metadata (UPDATE policies apply).
    /// </summary>
    public Task InsertObjectAsync(DbSession s, Guid id, string bucketId, string name, string version, string metadataJson,
        bool upsert, CancellationToken ct) =>
        s.Connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO storage.objects (id, bucket_id, name, version, metadata) " +
            "VALUES (@id, @bucketId, @name, @version, @metadataJson::jsonb)" +
            (upsert
                ? " ON CONFLICT (bucket_id, name) DO UPDATE SET version = EXCLUDED.version, metadata = EXCLUDED.metadata, " +
                  "updated_at = now(), last_accessed_at = now()"
                : ""),
            new { id, bucketId, name, version, metadataJson }, s.Transaction, cancellationToken: ct));

    /// <summary>Replaces the bytes of an existing object. Returns false if no row was visible/updatable.</summary>
    public async Task<bool> ReplaceObjectAsync(DbSession s, string bucketId, string name, string version,
        string metadataJson, CancellationToken ct) =>
        await s.Connection.ExecuteAsync(new CommandDefinition(
            "UPDATE storage.objects SET version = @version, metadata = @metadataJson::jsonb, updated_at = now() " +
            "WHERE bucket_id = @bucketId AND name = @name",
            new { bucketId, name, version, metadataJson }, s.Transaction, cancellationToken: ct)) > 0;

    public async Task<bool> MoveObjectAsync(DbSession s, string bucketId, string from, string to, CancellationToken ct) =>
        await s.Connection.ExecuteAsync(new CommandDefinition(
            "UPDATE storage.objects SET name = @to, updated_at = now() WHERE bucket_id = @bucketId AND name = @from",
            new { bucketId, from, to }, s.Transaction, cancellationToken: ct)) > 0;

    /// <summary>Deletes objects by name; returns the deleted (name, version) pairs that RLS let through.</summary>
    public async Task<List<(string Name, string Version)>> DeleteObjectsAsync(DbSession s, string bucketId,
        string[] names, CancellationToken ct)
    {
        var rows = await s.Connection.QueryAsync<(string, string)>(new CommandDefinition(
            "DELETE FROM storage.objects WHERE bucket_id = @bucketId AND name = ANY(@names) RETURNING name, version",
            new { bucketId, names }, s.Transaction, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<List<string>> EmptyBucketAsync(DbSession s, string bucketId, CancellationToken ct) =>
        (await s.Connection.QueryAsync<string>(new CommandDefinition(
            "DELETE FROM storage.objects WHERE bucket_id = @bucketId RETURNING version",
            new { bucketId }, s.Transaction, cancellationToken: ct))).ToList();

    /// <summary>
    /// One level of a "folder": files directly under <paramref name="prefix"/> plus sub-folder names
    /// (folders have <c>id: null</c>). Returns a JSON array.
    /// </summary>
    public async Task<string> ListAsync(DbSession s, string bucketId, string prefix, string search, string sortColumn,
        bool descending, int limit, int offset, CancellationToken ct)
    {
        // sortColumn comes from a fixed allow list in the endpoint.
        var direction = descending ? "DESC" : "ASC";
        var order = sortColumn == "name"
            ? $"i.name {direction}"
            : $"i.{sortColumn} {direction} NULLS LAST, i.name ASC";
        var sql = $"""
            WITH o AS (
              SELECT substr(name, char_length(@prefix) + 1) AS rest, id, metadata, created_at, updated_at
              FROM storage.objects
              WHERE bucket_id = @bucketId AND name LIKE @pattern ESCAPE '\'
            ), x AS (
              SELECT CASE WHEN strpos(rest, '/') > 0 THEN split_part(rest, '/', 1) ELSE rest END AS name,
                     strpos(rest, '/') > 0 AS is_folder, id, metadata, created_at, updated_at
              FROM o
            ), items AS (
              SELECT DISTINCT ON (name) name, is_folder,
                     CASE WHEN is_folder THEN NULL ELSE id END AS id,
                     CASE WHEN is_folder THEN NULL ELSE metadata END AS metadata,
                     CASE WHEN is_folder THEN NULL ELSE created_at END AS created_at,
                     CASE WHEN is_folder THEN NULL ELSE updated_at END AS updated_at
              FROM x
              WHERE @search = '' OR strpos(lower(name), lower(@search)) > 0
              ORDER BY name, is_folder DESC
            )
            SELECT coalesce(json_agg(json_build_object('name', i.name, 'id', i.id, 'metadata', i.metadata,
                     'created_at', i.created_at, 'updated_at', i.updated_at) ORDER BY {order}), '[]'::json)::text
            FROM (SELECT * FROM items i ORDER BY {order} LIMIT @limit OFFSET @offset) i
            """;
        var pattern = EscapeLike(prefix) + "%";
        return await s.Connection.ExecuteScalarAsync<string>(new CommandDefinition(sql,
            new { bucketId, pattern, prefix, search, limit, offset },
            s.Transaction, cancellationToken: ct)) ?? "[]";
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
