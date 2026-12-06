using PublishIt.Core.Configuration;
using PublishIt.Core.Security;

namespace PublishIt.UnitTests;

public class ApiKeysTests
{
    private const string Secret = "unit-test-secret-unit-test-secret-0123456789";

    private static ApiKeys Create(string secret = Secret, string? anon = null)
    {
        var options = new PublishItOptions { JwtSecret = secret, AnonKey = anon };
        return new ApiKeys(options, new JwtService(options));
    }

    [Fact]
    public void Generated_keys_are_deterministic_for_the_same_secret()
    {
        var a = Create();
        var b = Create();

        Assert.Equal(a.AnonKey, b.AnonKey);
        Assert.Equal(a.ServiceRoleKey, b.ServiceRoleKey);
        Assert.NotEqual(a.AnonKey, a.ServiceRoleKey);
    }

    [Fact]
    public void Different_secret_gives_different_keys()
    {
        var a = Create();
        var b = Create("another-secret-another-secret-0123456789ab");

        Assert.NotEqual(a.AnonKey, b.AnonKey);
    }

    [Fact]
    public async Task Generated_keys_are_valid_jwts_with_the_right_role()
    {
        var keys = Create();
        var jwt = new JwtService(Secret);

        var anon = await jwt.ValidateAsync(keys.AnonKey);
        var service = await jwt.ValidateAsync(keys.ServiceRoleKey);

        Assert.Equal(DbRoles.Anon, anon.Claims!.Role);
        Assert.Equal(DbRoles.ServiceRole, service.Claims!.Role);
        Assert.Null(anon.Claims.Subject);
    }

    [Fact]
    public void Match_identifies_keys()
    {
        var keys = Create();

        Assert.Equal(ApiKeyKind.Anon, keys.Match(keys.AnonKey));
        Assert.Equal(ApiKeyKind.ServiceRole, keys.Match(keys.ServiceRoleKey));
        Assert.Equal(ApiKeyKind.None, keys.Match(keys.AnonKey + "x"));
        Assert.Equal(ApiKeyKind.None, keys.Match(""));
        Assert.Equal(ApiKeyKind.None, keys.Match(null));
    }

    [Fact]
    public void Configured_key_overrides_generated_one()
    {
        var keys = Create(anon: "configured-anon-key");
        Assert.Equal("configured-anon-key", keys.AnonKey);
    }
}
