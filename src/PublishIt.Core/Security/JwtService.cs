using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using PublishIt.Core.Configuration;

namespace PublishIt.Core.Security;

public sealed record JwtValidationResult(bool IsValid, RequestClaims? Claims, string? Error, bool Expired)
{
    public static JwtValidationResult Ok(RequestClaims claims) => new(true, claims, null, false);
    public static JwtValidationResult Fail(string error, bool expired = false) => new(false, null, error, expired);
}

/// <summary>Issues and validates HS256 JWTs signed with PUBLISHIT_JWT_SECRET (D-009).</summary>
public sealed class JwtService
{
    private readonly JsonWebTokenHandler _handler = new() { SetDefaultTimesOnTokenCreation = false };
    private readonly SymmetricSecurityKey _key;
    private readonly TokenValidationParameters _validation;

    public JwtService(PublishItOptions options) : this(options.JwtSecret) { }

    public JwtService(string secret)
    {
        _key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        _validation = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = _key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>
    /// Creates a token from the given claims exactly as passed in. Callers must include <c>exp</c>
    /// (and normally <c>iat</c>). No default times are added, which keeps API keys deterministic.
    /// </summary>
    public string CreateToken(IReadOnlyDictionary<string, object> claims)
    {
        if (!claims.ContainsKey("exp"))
            throw new ArgumentException("Token claims must include 'exp'.", nameof(claims));

        var descriptor = new SecurityTokenDescriptor
        {
            Claims = claims.ToDictionary(kv => kv.Key, kv => kv.Value),
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256),
        };
        return _handler.CreateToken(descriptor);
    }

    public async Task<JwtValidationResult> ValidateAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return JwtValidationResult.Fail("JWT is missing");

        var result = await _handler.ValidateTokenAsync(token, _validation);
        if (!result.IsValid)
        {
            return result.Exception is SecurityTokenExpiredException
                ? JwtValidationResult.Fail("JWT expired", expired: true)
                : JwtValidationResult.Fail("Invalid JWT");
        }

        var jwt = (JsonWebToken)result.SecurityToken;
        if (!jwt.TryGetPayloadValue<string>("role", out var role) || string.IsNullOrEmpty(role))
            return JwtValidationResult.Fail("JWT has no role claim");

        jwt.TryGetPayloadValue<string>("sub", out var sub);
        jwt.TryGetPayloadValue<string>("email", out var email);
        jwt.TryGetPayloadValue<string>("session_id", out var sessionId);
        var payloadJson = Base64UrlEncoder.Decode(jwt.EncodedPayload);

        return JwtValidationResult.Ok(new RequestClaims(role, sub, email, sessionId, payloadJson));
    }
}
