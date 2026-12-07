using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PublishIt.Core.Http;

namespace PublishIt.Storage;

/// <summary>Routes of <c>/storage/v1</c>. Logic lives in <see cref="StorageService"/>.</summary>
public static class StorageEndpoints
{
    private static readonly string[] GetHead = [HttpMethods.Get, HttpMethods.Head];

    public static void MapStorageEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/storage/v1");

        g.MapGet("/bucket", (HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.ListBucketsAsync(c, ct)));
        g.MapPost("/bucket", (HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.CreateBucketAsync(c, ct)));
        g.MapGet("/bucket/{id}", (string id, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.GetBucketAsync(c, id, ct)));
        g.MapPut("/bucket/{id}", (string id, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.UpdateBucketAsync(c, id, ct)));
        g.MapDelete("/bucket/{id}", (string id, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.DeleteBucketAsync(c, id, ct)));
        g.MapPost("/bucket/{id}/empty", (string id, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.EmptyBucketAsync(c, id, ct)));

        // Literal segments (list, move, sign, ...) take precedence over /object/{bucket}/...; those words are
        // reserved as bucket ids (ObjectNames.ReservedBucketIds).
        g.MapPost("/object/list/{bucket}", (string bucket, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.ListAsync(c, bucket, ct)));
        g.MapPost("/object/move", (HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.MoveAsync(c, ct)));
        g.MapPost("/object/copy", (HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.CopyAsync(c, ct)));
        g.MapPost("/object/sign/{bucket}/{**path}", (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.SignAsync(c, bucket, path, ct)));
        g.MapMethods("/object/sign/{bucket}/{**path}", GetHead, (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.DownloadSignedAsync(c, bucket, path, ct)));
        g.MapMethods("/object/public/{bucket}/{**path}", GetHead, (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.DownloadPublicAsync(c, bucket, path, ct)));
        g.MapMethods("/object/authenticated/{bucket}/{**path}", GetHead, (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.DownloadAsync(c, bucket, path, ct)));
        g.MapGet("/object/info/{bucket}/{**path}", (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.InfoAsync(c, bucket, path, ct)));

        g.MapMethods("/object/{bucket}/{**path}", GetHead, (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.DownloadAsync(c, bucket, path, ct)));
        g.MapPost("/object/{bucket}/{**path}", (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) =>
            Run(() => s.UploadAsync(c, bucket, path, IsTrue(c.Request.Headers["x-upsert"]) ? UploadMode.Upsert : UploadMode.Create, ct)));
        g.MapPut("/object/{bucket}/{**path}", (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.UploadAsync(c, bucket, path, UploadMode.Replace, ct)));
        g.MapDelete("/object/{bucket}/{**path}", (string bucket, string path, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.DeleteOneAsync(c, bucket, path, ct)));
        g.MapDelete("/object/{bucket}", (string bucket, HttpContext c, StorageService s, CancellationToken ct) => Run(() => s.DeleteManyAsync(c, bucket, ct)));
    }

    private static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (StorageException ex)
        {
            return ApiErrors.Result(ex.Status, new ApiError(ex.Code, ex.Message, null, ex.Hint));
        }
    }
}
