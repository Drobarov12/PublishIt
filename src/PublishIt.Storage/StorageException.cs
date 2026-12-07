using System.Text.Json;

namespace PublishIt.Storage;

/// <summary>A client error in a storage request. Becomes <c>{code, message, details, hint}</c> with the status.</summary>
public sealed class StorageException(int status, string code, string message, string? hint = null)
    : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Hint { get; } = hint;

    public static StorageException BadRequest(string message, string? hint = null) =>
        new(400, "PI-STORAGE-400", message, hint);

    public static StorageException NotFound(string message) => new(404, "PI-STORAGE-404", message);

    public static StorageException Conflict(string message, string? hint = null) =>
        new(409, "PI-STORAGE-409", message, hint);

    public static StorageException ServiceRoleOnly() =>
        new(403, "PI-STORAGE-403", "Managing buckets needs the service_role key");
}

/// <summary>Storage JSON is snake_case, like the rest of the PublishIt API.</summary>
public static class StorageJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
}
