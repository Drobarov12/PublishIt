using System.Text;
using Microsoft.IdentityModel.Tokens;
using PublishIt.Core.Security;

namespace PublishIt.UnitTests;

public class JwtServiceTests
{
    private const string Secret = "unit-test-secret-unit-test-secret-0123456789";
    private readonly JwtService _jwt = new(Secret);

    private static Dictionary<string, object> UserClaims(DateTimeOffset exp) => new()
    {
        ["sub"] = "8f1c2a43-0000-4000-8000-000000000001",
        ["role"] = "authenticated",
        ["email"] = "a@example.com",
        ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        ["exp"] = exp.ToUnixTimeSeconds(),
    };

    [Fact]
    public async Task Valid_token_round_trips_claims()
    {
        var token = _jwt.CreateToken(UserClaims(DateTimeOffset.UtcNow.AddHours(1)));

        var result = await _jwt.ValidateAsync(token);

        Assert.True(result.IsValid);
        Assert.Equal("authenticated", result.Claims!.Role);
        Assert.Equal("8f1c2a43-0000-4000-8000-000000000001", result.Claims.Subject);
        Assert.Equal("a@example.com", result.Claims.Email);
        Assert.Contains("\"sub\":\"8f1c2a43-0000-4000-8000-000000000001\"", result.Claims.ClaimsJson);
    }

    [Fact]
    public async Task Expired_token_is_rejected_as_expired()
    {
        var token = _jwt.CreateToken(UserClaims(DateTimeOffset.UtcNow.AddMinutes(-5)));

        var result = await _jwt.ValidateAsync(token);

        Assert.False(result.IsValid);
        Assert.True(result.Expired);
        Assert.Equal("JWT expired", result.Error);
    }

    [Fact]
    public async Task Token_signed_with_other_secret_is_rejected()
    {
        var other = new JwtService("another-secret-another-secret-0123456789ab");
        var token = other.CreateToken(UserClaims(DateTimeOffset.UtcNow.AddHours(1)));

        var result = await _jwt.ValidateAsync(token);

        Assert.False(result.IsValid);
        Assert.False(result.Expired);
    }

    [Fact]
    public async Task Unsigned_alg_none_token_is_rejected()
    {
        static string B64(string s) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(s));
        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var token = $"{B64("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{B64($"{{\"role\":\"service_role\",\"exp\":{exp}}}")}.";

        var result = await _jwt.ValidateAsync(token);

        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task Tampered_payload_is_rejected()
    {
        var token = _jwt.CreateToken(UserClaims(DateTimeOffset.UtcNow.AddHours(1)));
        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1]))
            .Replace("\"authenticated\"", "\"service_role\"");
        var tampered = $"{parts[0]}.{Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload))}.{parts[2]}";

        var result = await _jwt.ValidateAsync(tampered);

        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task Token_without_role_is_rejected()
    {
        var token = _jwt.CreateToken(new Dictionary<string, object>
        {
            ["sub"] = "x",
            ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        });

        var result = await _jwt.ValidateAsync(token);

        Assert.False(result.IsValid);
        Assert.Equal("JWT has no role claim", result.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("a.b.c")]
    public async Task Garbage_is_rejected(string token)
    {
        var result = await _jwt.ValidateAsync(token);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void CreateToken_requires_exp()
    {
        Assert.Throws<ArgumentException>(() => _jwt.CreateToken(new Dictionary<string, object> { ["role"] = "anon" }));
    }
}
