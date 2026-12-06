using System.Security.Cryptography;
using System.Text;
using PublishIt.Core.Configuration;

namespace PublishIt.Core.Security;

public enum ApiKeyKind { None, Anon, ServiceRole }

/// <summary>
/// The two project API keys (D-008). If they are not configured, they are derived <b>deterministically</b>
/// from the JWT secret (fixed iat/exp), so they stay the same across restarts without being stored anywhere.
/// Print them with <c>dotnet run -- keys</c>.
/// </summary>
public sealed class ApiKeys
{
    // 2025-12-06T05:46:40Z, fixed so the generated keys are deterministic.
    private const long FixedIssuedAt = 1_765_000_000;
    // 2100-01-01T00:00:00Z
    private const long FixedExpiry = 4_102_444_800;

    public string AnonKey { get; }
    public string ServiceRoleKey { get; }

    public ApiKeys(PublishItOptions options, JwtService jwt)
    {
        AnonKey = options.AnonKey ?? Generate(jwt, DbRoles.Anon);
        ServiceRoleKey = options.ServiceRoleKey ?? Generate(jwt, DbRoles.ServiceRole);
    }

    public static string Generate(JwtService jwt, string role) =>
        jwt.CreateToken(new Dictionary<string, object>
        {
            ["iss"] = "publishit",
            ["role"] = role,
            ["iat"] = FixedIssuedAt,
            ["exp"] = FixedExpiry,
        });

    public ApiKeyKind Match(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return ApiKeyKind.None;
        if (FixedTimeEquals(candidate, AnonKey)) return ApiKeyKind.Anon;
        if (FixedTimeEquals(candidate, ServiceRoleKey)) return ApiKeyKind.ServiceRole;
        return ApiKeyKind.None;
    }

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
