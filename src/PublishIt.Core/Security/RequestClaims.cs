namespace PublishIt.Core.Security;

/// <summary>The three Postgres roles an API request may run as. See docs/03-database.md.</summary>
public static class DbRoles
{
    public const string Anon = "anon";
    public const string Authenticated = "authenticated";
    public const string ServiceRole = "service_role";

    public static bool IsApiRole(string? role) => role is Anon or Authenticated or ServiceRole;
}

/// <summary>
/// Who is making the request, taken from a verified JWT.
/// <see cref="ClaimsJson"/> is the raw JWT payload, which is passed to Postgres as <c>request.jwt.claims</c>.
/// </summary>
public sealed record RequestClaims(
    string Role,
    string? Subject,
    string? Email,
    string? SessionId,
    string ClaimsJson)
{
    public bool IsServiceRole => Role == DbRoles.ServiceRole;
}
