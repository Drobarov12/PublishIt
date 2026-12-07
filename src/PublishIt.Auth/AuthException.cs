namespace PublishIt.Auth;

/// <summary>An expected auth failure. Turned into the standard error JSON by the endpoints.</summary>
public sealed class AuthException(int status, string code, string message, string? hint = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Hint { get; } = hint;

    public static AuthException BadRequest(string message, string? hint = null) =>
        new(400, "PI-AUTH-400", message, hint);

    public static AuthException InvalidCredentials() =>
        new(400, "PI-AUTH-401", "Invalid login credentials");

    public static AuthException Unauthorized(string message) => new(401, "PI-AUTH-401", message);

    public static AuthException Forbidden(string message) => new(403, "PI-AUTH-403", message);

    public static AuthException EmailNotConfirmed() =>
        new(403, "PI-AUTH-403", "Email not confirmed", "Open the confirmation link that was sent by email.");

    public static AuthException Banned() => new(403, "PI-AUTH-423", "User is banned");

    public static AuthException NotFound(string message) => new(404, "PI-AUTH-404", message);

    public static AuthException Conflict(string message) => new(409, "PI-AUTH-409", message);

    public static AuthException WeakPassword(string message) => new(422, "PI-AUTH-422", message);
}
