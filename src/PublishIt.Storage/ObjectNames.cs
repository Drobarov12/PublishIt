using System.Text;
using System.Text.RegularExpressions;

namespace PublishIt.Storage;

/// <summary>Rules for bucket ids, object names, MIME types and backend keys (docs/08-storage.md).</summary>
public static partial class ObjectNames
{
    public const int MaxNameBytes = 1024;

    /// <summary>
    /// Bucket ids that would collide with the fixed routes under <c>/storage/v1/object/</c>
    /// (for example <c>/object/list/{bucket}</c>).
    /// </summary>
    public static readonly HashSet<string> ReservedBucketIds =
        ["public", "authenticated", "sign", "list", "info", "move", "copy", "upload"];

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,62}$")]
    private static partial Regex BucketIdPattern();

    public static void ValidateBucketId(string id)
    {
        if (!BucketIdPattern().IsMatch(id))
            throw StorageException.BadRequest($"Invalid bucket id '{id}'",
                hint: "Use 1-63 lower-case letters, digits, '.', '_' or '-', starting with a letter or digit.");
        if (ReservedBucketIds.Contains(id))
            throw StorageException.BadRequest($"'{id}' is a reserved word and cannot be a bucket id");
    }

    /// <summary>
    /// Object names are paths like <c>user1/photos/cat.png</c>: valid text, at most 1024 UTF-8 bytes, no control
    /// characters or backslashes, no empty, <c>.</c> or <c>..</c> segments, no leading or trailing slash.
    /// Names never reach the file system (backend keys are random), but these rules keep paths unambiguous.
    /// </summary>
    public static string ValidateName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            throw StorageException.BadRequest("The object name is empty");
        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
            throw StorageException.BadRequest($"The object name is longer than {MaxNameBytes} bytes");
        foreach (var c in name)
        {
            if (char.IsControl(c) || c == '\\')
                throw StorageException.BadRequest("The object name contains a control character or a backslash");
            if (char.IsSurrogate(c) && !IsValidUtf16(name))
                throw StorageException.BadRequest("The object name is not valid text");
        }
        foreach (var segment in name.Split('/'))
        {
            if (segment is "" or "." or "..")
                throw StorageException.BadRequest($"Invalid object name '{name}'",
                    hint: "Use paths like 'folder/file.png': no leading, trailing or double slashes, and no '.' or '..' segments.");
        }
        return name;
    }

    private static bool IsValidUtf16(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(s[i])) return false;
        }
        return true;
    }

    /// <summary>The MIME type without parameters, lower case: <c>Text/Plain; charset=utf-8</c> → <c>text/plain</c>.</summary>
    public static string NormalizeMime(string? contentType)
    {
        var mime = (contentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        return mime.Length == 0 ? "application/octet-stream" : mime;
    }

    /// <summary>Checks a MIME type against a bucket's allow list. Entries may end in <c>/*</c> (e.g. <c>image/*</c>).</summary>
    public static bool IsMimeAllowed(string mime, IReadOnlyList<string>? allowed)
    {
        if (allowed is null || allowed.Count == 0) return true;
        foreach (var entry in allowed)
        {
            var e = entry.Trim().ToLowerInvariant();
            if (e == mime || e == "*/*") return true;
            if (e.EndsWith("/*", StringComparison.Ordinal) && mime.StartsWith(e[..^1], StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// A new backend key for one version of an object: <c>{bucket}/{2 hex chars}/{guid}</c>. User-provided names
    /// never become file paths, so there is no path traversal, no case or reserved-name problems, and a move is a
    /// metadata update only (D-020).
    /// </summary>
    public static string NewVersionKey(string bucketId)
    {
        var v = Guid.NewGuid().ToString("N");
        return $"{bucketId}/{v[..2]}/{v}";
    }
}
