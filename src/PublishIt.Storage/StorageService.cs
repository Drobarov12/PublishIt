using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Npgsql;
using PublishIt.Core.Configuration;
using PublishIt.Core.Data;
using PublishIt.Core.Http;
using PublishIt.Storage.Backend;

namespace PublishIt.Storage;

public enum UploadMode { Create, Upsert, Replace }

/// <summary>
/// The storage operations behind <c>/storage/v1</c> (docs/08-storage.md). Object access is decided by RLS on
/// <c>storage.objects</c>, checked in the same transaction as the metadata write.
/// </summary>
public sealed class StorageService(
    StorageStore store,
    IStorageBackend backend,
    IDbSessionFactory sessions,
    SignedUrls signedUrls,
    PublishItOptions options,
    ILogger<StorageService> logger)
{
    public const string DefaultCacheControl = "max-age=3600";

    // ---------- buckets ----------

    public async Task<IResult> ListBucketsAsync(HttpContext ctx, CancellationToken ct)
    {
        await using var s = await BeginAsync(ctx, ct);
        return Json(await store.ListBucketsAsync(s, ct));
    }

    public async Task<IResult> GetBucketAsync(HttpContext ctx, string id, CancellationToken ct)
    {
        await using var s = await BeginAsync(ctx, ct);
        return Json(await store.GetBucketJsonAsync(s, id, ct) ?? throw StorageException.NotFound("Bucket not found"));
    }

    public async Task<IResult> CreateBucketAsync(HttpContext ctx, CancellationToken ct)
    {
        RequireServiceRole(ctx);
        var body = await ReadObjectAsync(ctx, ct);
        var id = GetString(body, "id") ?? GetString(body, "name")
            ?? throw StorageException.BadRequest("A bucket needs an 'id'");
        ObjectNames.ValidateBucketId(id);
        var isPublic = GetBool(body, "public") ?? false;
        var limit = ReadFileSizeLimit(body).Value;
        var mimeTypes = ReadMimeTypes(body).Value;

        await using var s = await BeginAsync(ctx, ct);
        try
        {
            await store.CreateBucketAsync(s, id, isPublic, limit, mimeTypes, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw StorageException.Conflict($"Bucket '{id}' already exists");
        }
        var json = await store.GetBucketJsonAsync(s, id, ct);
        await s.CommitAsync(ct);
        return Json(json!, 201);
    }

    public async Task<IResult> UpdateBucketAsync(HttpContext ctx, string id, CancellationToken ct)
    {
        RequireServiceRole(ctx);
        var body = await ReadObjectAsync(ctx, ct);
        await using var s = await BeginAsync(ctx, ct);
        if (!await store.UpdateBucketAsync(s, id, GetBool(body, "public"), ReadFileSizeLimit(body), ReadMimeTypes(body), ct))
            throw StorageException.NotFound("Bucket not found");
        var json = await store.GetBucketJsonAsync(s, id, ct);
        await s.CommitAsync(ct);
        return Json(json!);
    }

    public async Task<IResult> DeleteBucketAsync(HttpContext ctx, string id, CancellationToken ct)
    {
        RequireServiceRole(ctx);
        await using var s = await BeginAsync(ctx, ct);
        if (await store.BucketHasObjectsAsync(s, id, ct))
            throw StorageException.Conflict($"Bucket '{id}' is not empty", hint: $"Empty it first: POST /storage/v1/bucket/{id}/empty");
        if (!await store.DeleteBucketAsync(s, id, ct)) throw StorageException.NotFound("Bucket not found");
        await s.CommitAsync(ct);
        return Message("Deleted");
    }

    public async Task<IResult> EmptyBucketAsync(HttpContext ctx, string id, CancellationToken ct)
    {
        RequireServiceRole(ctx);
        List<string> versions;
        await using (var s = await BeginAsync(ctx, ct))
        {
            if (await store.GetBucketJsonAsync(s, id, ct) is null) throw StorageException.NotFound("Bucket not found");
            versions = await store.EmptyBucketAsync(s, id, ct);
            await s.CommitAsync(ct);
        }
        await DeleteBytesAsync(versions);
        return Results.Json(new { message = "Emptied", deleted = versions.Count }, StorageJson.Options);
    }

    // ---------- upload ----------

    public async Task<IResult> UploadAsync(HttpContext ctx, string bucketId, string path, UploadMode mode, CancellationToken ct)
    {
        var name = ObjectNames.ValidateName(path);
        var bucket = await store.GetBucketAsync(bucketId, ct) ?? throw StorageException.NotFound("Bucket not found");
        var maxBytes = Math.Min(bucket.FileSizeLimit ?? options.StorageMaxFileSize, options.StorageMaxFileSize);

        var isMultipart = ctx.Request.ContentType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true;
        if (!isMultipart && ctx.Request.ContentLength > maxBytes) throw UploadReader.TooLarge(maxBytes);
        UploadReader.AllowBodySize(ctx, maxBytes);

        var content = await UploadReader.OpenAsync(ctx.Request, ct);
        if (!ObjectNames.IsMimeAllowed(content.ContentType, bucket.AllowedMimeTypes))
            throw new StorageException(415, "PI-STORAGE-415", $"Content type '{content.ContentType}' is not allowed in this bucket",
                hint: "Allowed: " + string.Join(", ", bucket.AllowedMimeTypes!));

        // The previous version (for upsert/replace), read before our write. Its bytes are deleted after commit.
        var previous = mode == UploadMode.Create ? null : await store.GetObjectAdminAsync(bucket.Id, name, ct);
        if (mode == UploadMode.Replace && previous is null) throw StorageException.NotFound("Object not found");

        var key = ObjectNames.NewVersionKey(bucket.Id);
        WrittenFile written;
        try
        {
            await using var target = backend.OpenWrite(key);
            written = await UploadReader.CopyAsync(content.Body, target, maxBytes, ct);
        }
        catch
        {
            await backend.DeleteAsync([key], CancellationToken.None);
            throw;
        }

        var metadata = MetadataJson(written, content.ContentType, content.CacheControl ?? DefaultCacheControl);
        var id = previous?.Id ?? Guid.NewGuid();
        try
        {
            await using var s = await BeginAsync(ctx, ct);
            if (mode == UploadMode.Replace)
            {
                if (!await store.ReplaceObjectAsync(s, bucket.Id, name, key, metadata, ct))
                    throw StorageException.NotFound("Object not found");
            }
            else
            {
                await store.InsertObjectAsync(s, id, bucket.Id, name, key, metadata, mode == UploadMode.Upsert, ct);
            }
            await s.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            // RLS said no (or anything else failed): the new bytes must not stay behind.
            await backend.DeleteAsync([key], CancellationToken.None);
            if (ex is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                throw StorageException.Conflict("The object already exists",
                    hint: "Send the header 'x-upsert: true' to overwrite it, or use PUT to replace it.");
            throw;
        }

        if (previous is not null && previous.Version != key) await DeleteBytesAsync([previous.Version]);
        return Results.Json(new { id, key = $"{bucket.Id}/{name}" }, StorageJson.Options);
    }

    // ---------- download ----------

    public async Task<IResult> DownloadAsync(HttpContext ctx, string bucketId, string path, CancellationToken ct)
    {
        var name = ObjectNames.ValidateName(path);
        ObjectRow? row;
        await using (var s = await BeginAsync(ctx, ct))
            row = await store.GetObjectAsync(s, bucketId, name, ct);
        // Not visible under RLS looks the same as missing, so existence is not leaked.
        return Serve(ctx, row ?? throw StorageException.NotFound("Object not found"), name, isPublic: false);
    }

    public async Task<IResult> DownloadPublicAsync(HttpContext ctx, string bucketId, string path, CancellationToken ct)
    {
        var name = ObjectNames.ValidateName(path);
        var bucket = await store.GetBucketAsync(bucketId, ct);
        var row = bucket is { Public: true } ? await store.GetObjectAdminAsync(bucketId, name, ct) : null;
        return Serve(ctx, row ?? throw StorageException.NotFound("Object not found"), name, isPublic: true);
    }

    public async Task<IResult> DownloadSignedAsync(HttpContext ctx, string bucketId, string path, CancellationToken ct)
    {
        var name = ObjectNames.ValidateName(path);
        if (!signedUrls.Validate(ctx.Request.Query["token"], bucketId, name))
            throw new StorageException(403, "PI-STORAGE-403", "Invalid or expired signed URL");
        var row = await store.GetObjectAdminAsync(bucketId, name, ct);
        return Serve(ctx, row ?? throw StorageException.NotFound("Object not found"), name, isPublic: false);
    }

    public async Task<IResult> SignAsync(HttpContext ctx, string bucketId, string path, CancellationToken ct)
    {
        var name = ObjectNames.ValidateName(path);
        var body = await ReadObjectAsync(ctx, ct);
        var expiresIn = body.TryGetPropertyValue("expires_in", out var e) && e is JsonValue v && v.TryGetValue<int>(out var n)
            ? n
            : throw StorageException.BadRequest("'expires_in' (seconds) is required");
        if (expiresIn < 1 || expiresIn > SignedUrls.MaxExpiresInSeconds)
            throw StorageException.BadRequest($"'expires_in' must be between 1 and {SignedUrls.MaxExpiresInSeconds} seconds");

        // Signing needs read access now (RLS); the URL then works for anyone until it expires.
        await using (var s = await BeginAsync(ctx, ct))
        {
            if (await store.GetObjectAsync(s, bucketId, name, ct) is null) throw StorageException.NotFound("Object not found");
        }
        var token = signedUrls.CreateToken(bucketId, name, expiresIn);
        return Results.Json(new { signed_url = SignedUrls.BuildUrl(options.PublicUrl, bucketId, name, token) }, StorageJson.Options);
    }

    private IResult Serve(HttpContext ctx, ObjectRow row, string name, bool isPublic)
    {
        var stream = backend.OpenRead(row.Version);
        if (stream is null)
        {
            logger.LogError("Storage bytes missing for object {Id} (key {Key})", row.Id, row.Version);
            throw StorageException.NotFound("Object not found");
        }

        var meta = JsonNode.Parse(row.Metadata) as JsonObject ?? [];
        var mime = meta["mimetype"]?.GetValue<string>() ?? "application/octet-stream";
        var etag = meta["etag"]?.GetValue<string>();
        var cacheControl = meta["cache_control"]?.GetValue<string>() ?? DefaultCacheControl;

        var headers = ctx.Response.Headers;
        // Uploaded HTML/SVG must not run scripts on the API's origin.
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        headers.CacheControl = isPublic || cacheControl.Contains("private", StringComparison.OrdinalIgnoreCase)
            ? cacheControl
            : "private, " + cacheControl;

        string? downloadName = null;
        if (ctx.Request.Query.TryGetValue("download", out var download))
            downloadName = string.IsNullOrWhiteSpace(download) ? name.Split('/')[^1] : download.ToString();

        return Results.File(stream, mime, downloadName,
            lastModified: new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc)),
            entityTag: etag is null ? null : new EntityTagHeaderValue($"\"{etag}\""),
            enableRangeProcessing: true);
    }

    // ---------- info / list / delete / move / copy ----------

    public async Task<IResult> InfoAsync(HttpContext ctx, string bucketId, string path, CancellationToken ct)
    {
        var name = ObjectNames.ValidateName(path);
        await using var s = await BeginAsync(ctx, ct);
        return Json(await store.GetObjectInfoAsync(s, bucketId, name, ct) ?? throw StorageException.NotFound("Object not found"));
    }

    public async Task<IResult> ListAsync(HttpContext ctx, string bucketId, CancellationToken ct)
    {
        var body = await ReadObjectAsync(ctx, ct, allowEmpty: true);
        var prefix = (GetString(body, "prefix") ?? "").TrimStart('/');
        if (prefix.Length > 0 && !prefix.EndsWith('/')) prefix += "/";
        var limit = GetInt(body, "limit") ?? 100;
        var offset = GetInt(body, "offset") ?? 0;
        if (limit is < 1 or > 1000) throw StorageException.BadRequest("'limit' must be between 1 and 1000");
        if (offset < 0) throw StorageException.BadRequest("'offset' must not be negative");

        var column = "name";
        var descending = false;
        if (body["sort_by"] is JsonObject sort)
        {
            column = GetString(sort, "column") ?? "name";
            if (column is not ("name" or "created_at" or "updated_at"))
                throw StorageException.BadRequest("sort_by.column must be name, created_at or updated_at");
            descending = (GetString(sort, "order") ?? "asc").Equals("desc", StringComparison.OrdinalIgnoreCase);
        }

        await using var s = await BeginAsync(ctx, ct);
        return Json(await store.ListAsync(s, bucketId, prefix, GetString(body, "search") ?? "", column, descending, limit, offset, ct));
    }

    public async Task<IResult> DeleteOneAsync(HttpContext ctx, string bucketId, string path, CancellationToken ct)
    {
        var name = ObjectNames.ValidateName(path);
        var deleted = await DeleteNamesAsync(ctx, bucketId, [name], ct);
        if (deleted.Count == 0) throw StorageException.NotFound("Object not found");
        return Message("Deleted");
    }

    public async Task<IResult> DeleteManyAsync(HttpContext ctx, string bucketId, CancellationToken ct)
    {
        var body = await ReadObjectAsync(ctx, ct);
        var names = body["names"] is JsonArray a
            ? a.Select(n => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : throw StorageException.BadRequest("'names' must be strings")).ToArray()
            : throw StorageException.BadRequest("'names' (array of object names) is required");
        if (names.Length is 0 or > 1000) throw StorageException.BadRequest("'names' must contain 1 to 1000 names");

        var deleted = await DeleteNamesAsync(ctx, bucketId, names, ct);
        return Results.Json(deleted.Select(d => new { name = d }), StorageJson.Options);
    }

    private async Task<List<string>> DeleteNamesAsync(HttpContext ctx, string bucketId, string[] names, CancellationToken ct)
    {
        List<(string Name, string Version)> rows;
        await using (var s = await BeginAsync(ctx, ct))
        {
            rows = await store.DeleteObjectsAsync(s, bucketId, names, ct);
            await s.CommitAsync(ct);
        }
        await DeleteBytesAsync(rows.Select(r => r.Version));
        return rows.Select(r => r.Name).ToList();
    }

    public async Task<IResult> MoveAsync(HttpContext ctx, CancellationToken ct)
    {
        var (bucketId, from, to) = await ReadMoveRequestAsync(ctx, ct);
        await using var s = await BeginAsync(ctx, ct);
        try
        {
            if (!await store.MoveObjectAsync(s, bucketId, from, to, ct)) throw StorageException.NotFound("Object not found");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw StorageException.Conflict($"'{to}' already exists");
        }
        await s.CommitAsync(ct);
        return Message("Moved");
    }

    public async Task<IResult> CopyAsync(HttpContext ctx, CancellationToken ct)
    {
        var (bucketId, from, to) = await ReadMoveRequestAsync(ctx, ct);
        var id = Guid.NewGuid();
        var key = ObjectNames.NewVersionKey(bucketId);
        await using var s = await BeginAsync(ctx, ct);
        var source = await store.GetObjectAsync(s, bucketId, from, ct) ?? throw StorageException.NotFound("Object not found");
        try
        {
            await backend.CopyAsync(source.Version, key, ct);
            await store.InsertObjectAsync(s, id, bucketId, to, key, source.Metadata, upsert: false, ct);
            await s.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await backend.DeleteAsync([key], CancellationToken.None);
            if (ex is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                throw StorageException.Conflict($"'{to}' already exists");
            throw;
        }
        return Results.Json(new { id, key = $"{bucketId}/{to}" }, StorageJson.Options);
    }

    private static async Task<(string Bucket, string From, string To)> ReadMoveRequestAsync(HttpContext ctx, CancellationToken ct)
    {
        var body = await ReadObjectAsync(ctx, ct);
        var bucket = GetString(body, "bucket_id") ?? throw StorageException.BadRequest("'bucket_id' is required");
        var from = ObjectNames.ValidateName(GetString(body, "source_key"));
        var to = ObjectNames.ValidateName(GetString(body, "destination_key"));
        return (bucket, from, to);
    }

    // ---------- helpers ----------

    private Task<DbSession> BeginAsync(HttpContext ctx, CancellationToken ct) =>
        sessions.BeginAsync(ctx.GetRequestClaims(), ctx.Request.Method, ctx.Request.Path, ct);

    private static void RequireServiceRole(HttpContext ctx)
    {
        if (!ctx.GetRequestClaims().IsServiceRole) throw StorageException.ServiceRoleOnly();
    }

    /// <summary>Deletes replaced or removed bytes. Failures only leave orphans, which the cleanup job removes.</summary>
    private async Task DeleteBytesAsync(IEnumerable<string> keys)
    {
        try
        {
            await backend.DeleteAsync(keys.ToList(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete storage bytes; the orphan cleanup will retry");
        }
    }

    public static string MetadataJson(WrittenFile file, string mime, string cacheControl) =>
        new JsonObject
        {
            ["size"] = file.Size,
            ["mimetype"] = mime,
            ["etag"] = file.Md5Hex,
            ["cache_control"] = cacheControl,
            ["last_modified"] = DateTimeOffset.UtcNow.ToString("O"),
        }.ToJsonString();

    private static IResult Json(string json, int status = 200) =>
        Results.Content(json, "application/json", statusCode: status);

    private static IResult Message(string message) => Results.Json(new { message }, StorageJson.Options);

    private static async Task<JsonObject> ReadObjectAsync(HttpContext ctx, CancellationToken ct, bool allowEmpty = false)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        var text = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(text))
            return allowEmpty ? [] : throw StorageException.BadRequest("A JSON body is required");
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? throw StorageException.BadRequest("The body must be a JSON object");
        }
        catch (JsonException ex)
        {
            throw StorageException.BadRequest("The body is not valid JSON: " + ex.Message);
        }
    }

    private static string? GetString(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? GetBool(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static int? GetInt(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    /// <summary>(present in body, value). <c>null</c> removes the bucket limit.</summary>
    private static (bool Set, long? Value) ReadFileSizeLimit(JsonObject body)
    {
        if (!body.TryGetPropertyValue("file_size_limit", out var node)) return (false, null);
        if (node is null) return (true, null);
        if (node is JsonValue v && v.TryGetValue<long>(out var n) && n > 0) return (true, n);
        if (node is JsonValue s && s.TryGetValue<string>(out var text))
        {
            try
            {
                var parsed = PublishItOptions.ParseSize("file_size_limit", text);
                if (parsed > 0) return (true, parsed);
            }
            catch (InvalidOperationException)
            {
                // fall through
            }
        }
        throw StorageException.BadRequest("'file_size_limit' must be a positive number of bytes (or e.g. \"5MB\"), or null");
    }

    private static (bool Set, string[]? Value) ReadMimeTypes(JsonObject body)
    {
        if (!body.TryGetPropertyValue("allowed_mime_types", out var node)) return (false, null);
        if (node is null) return (true, null);
        if (node is JsonArray a && a.All(x => x?.GetValueKind() == JsonValueKind.String))
            return (true, a.Select(x => x!.GetValue<string>().Trim().ToLowerInvariant()).ToArray());
        throw StorageException.BadRequest("'allowed_mime_types' must be an array of strings like \"image/png\" or \"image/*\", or null");
    }
}
