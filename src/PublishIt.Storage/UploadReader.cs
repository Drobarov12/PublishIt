using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace PublishIt.Storage;

/// <summary>The file part of an upload: a stream plus its declared content type and cache control.</summary>
public sealed record UploadContent(Stream Body, string ContentType, string? CacheControl);

/// <summary>What was written: size and MD5 (used as the ETag).</summary>
public sealed record WrittenFile(long Size, string Md5Hex);

/// <summary>
/// Reads an upload as a raw body (<c>Content-Type</c> of the file) or as <c>multipart/form-data</c> (first file
/// part; an optional <c>cache_control</c> field before it). Bytes are streamed, never buffered in memory.
/// </summary>
public static class UploadReader
{
    public static async Task<UploadContent> OpenAsync(HttpRequest request, CancellationToken ct)
    {
        var cacheControl = request.Headers["x-cache-control"].FirstOrDefault();

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return new UploadContent(request.Body, ObjectNames.NormalizeMime(request.ContentType), cacheControl);
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary))
            throw StorageException.BadRequest("multipart/form-data upload without a boundary");

        var reader = new MultipartReader(boundary, request.Body);
        while (await reader.ReadNextSectionAsync(ct) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)) continue;

            if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                return new UploadContent(section.Body, ObjectNames.NormalizeMime(section.ContentType), cacheControl);

            if (disposition.Name.Value is "cache_control" or "cacheControl")
            {
                using var sr = new StreamReader(section.Body);
                cacheControl = (await sr.ReadToEndAsync(ct)).Trim();
            }
        }
        throw StorageException.BadRequest("The multipart upload has no file part",
            hint: "Send the file as a form field with a filename, e.g. curl -F file=@photo.png");
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="target"/>, hashing as it goes. Throws 413 as soon as
    /// more than <paramref name="maxBytes"/> arrive.
    /// </summary>
    public static async Task<WrittenFile> CopyAsync(Stream source, Stream target, long maxBytes, CancellationToken ct)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes) throw TooLarge(maxBytes);
            md5.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return new WrittenFile(total, Convert.ToHexStringLower(md5.GetHashAndReset()));
    }

    public static StorageException TooLarge(long maxBytes) =>
        new(413, "PI-STORAGE-413", $"The file is larger than the limit of {maxBytes} bytes",
            hint: "The limit is the smaller of the bucket's file_size_limit and PUBLISHIT_STORAGE_MAX_FILE_SIZE.");

    /// <summary>Lets this request's body be as big as the upload limit (Kestrel's default is 30 MB).</summary>
    public static void AllowBodySize(HttpContext ctx, long maxBytes)
    {
        var feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
            feature.MaxRequestBodySize = maxBytes + 1024 * 1024; // room for multipart headers
    }
}
