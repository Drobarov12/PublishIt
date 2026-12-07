using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using PublishIt.Auth;
using PublishIt.Auth.Data;
using PublishIt.Auth.Email;
using PublishIt.Auth.Security;
using PublishIt.Core.Configuration;
using PublishIt.Core.Security;

namespace PublishIt.UnitTests.Auth;

public class SessionIssuerTests
{
    private const string Secret = "unit-test-secret-unit-test-secret-0123456789";

    [Fact]
    public async Task Access_token_carries_identity_and_nested_metadata()
    {
        var options = new PublishItOptions { JwtSecret = Secret, PublicUrl = "https://api.example.com" };
        var jwt = new JwtService(options);
        var issuer = new SessionIssuer(jwt, options);
        var user = new AuthUser
        {
            Id = Guid.NewGuid(),
            Email = "ana@example.com",
            RawAppMetaData = """{"provider":"email","providers":["email"],"plan":{"tier":"pro","seats":3}}""",
            RawUserMetaData = """{"name":"Ana","newsletter":true}""",
        };
        var sessionId = Guid.NewGuid();

        var session = issuer.Issue(user, sessionId, "refresh");
        var validated = await jwt.ValidateAsync(session.AccessToken);

        Assert.True(validated.IsValid);
        Assert.Equal(DbRoles.Authenticated, validated.Claims!.Role);
        Assert.Equal(user.Id.ToString(), validated.Claims.Subject);
        Assert.Equal(sessionId.ToString(), validated.Claims.SessionId);

        using var payload = JsonDocument.Parse(validated.Claims.ClaimsJson);
        var root = payload.RootElement;
        Assert.Equal("https://api.example.com/auth/v1", root.GetProperty("iss").GetString());
        Assert.Equal("pro", root.GetProperty("app_metadata").GetProperty("plan").GetProperty("tier").GetString());
        Assert.Equal(3, root.GetProperty("app_metadata").GetProperty("plan").GetProperty("seats").GetInt32());
        Assert.Equal("email", root.GetProperty("app_metadata").GetProperty("providers")[0].GetString());
        Assert.True(root.GetProperty("user_metadata").GetProperty("newsletter").GetBoolean());
        Assert.Equal(3600, session.ExpiresIn);
        Assert.InRange(session.ExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 3590, 3610);
    }

    [Fact]
    public void Session_json_has_the_documented_shape()
    {
        var options = new PublishItOptions { JwtSecret = Secret };
        var issuer = new SessionIssuer(new JwtService(options), options);
        var json = JsonSerializer.Serialize(
            issuer.Issue(new AuthUser { Id = Guid.NewGuid(), Email = "a@b.co" }, Guid.NewGuid(), "rt").ToJson(),
            AuthJson.Options);

        using var doc = JsonDocument.Parse(json);
        foreach (var key in new[] { "access_token", "token_type", "expires_in", "expires_at", "refresh_token", "user" })
            Assert.True(doc.RootElement.TryGetProperty(key, out _), $"missing '{key}'");
        Assert.Equal("bearer", doc.RootElement.GetProperty("token_type").GetString());
        Assert.Equal("a@b.co", doc.RootElement.GetProperty("user").GetProperty("email").GetString());
    }
}

public class AuthHelpersTests
{
    [Theory]
    [InlineData("  Ana@Example.COM ", "ana@example.com")]
    [InlineData("a.b+tag@sub.example.org", "a.b+tag@sub.example.org")]
    public void Emails_are_normalized(string input, string expected)
    {
        Assert.Equal(expected, AuthService.NormalizeEmail(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-at-sign")]
    [InlineData("a@b")]
    [InlineData("a b@example.com")]
    [InlineData("a@@example.com")]
    public void Invalid_emails_are_rejected(string? input)
    {
        Assert.Throws<AuthException>(() => AuthService.NormalizeEmail(input));
    }

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("15m", 15 * 60)]
    [InlineData("24h", 24 * 3600)]
    [InlineData("7d", 7 * 86400)]
    public void Ban_durations_parse(string input, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), AuthService.ParseDuration(input));
    }

    [Theory]
    [InlineData("forever")]
    [InlineData("10")]
    [InlineData("-5h")]
    [InlineData("1w")]
    public void Bad_ban_durations_are_rejected(string input)
    {
        Assert.Throws<AuthException>(() => AuthService.ParseDuration(input));
    }

    [Fact]
    public void Password_policy()
    {
        PasswordHasher.Validate("long-enough", 8);
        Assert.Equal(422, Assert.Throws<AuthException>(() => PasswordHasher.Validate("short", 8)).Status);
        Assert.Throws<AuthException>(() => PasswordHasher.Validate(null, 8));
        Assert.Throws<AuthException>(() => PasswordHasher.Validate(new string('x', 73), 8));
        // 24 three-byte characters = 72 bytes: allowed. 25 = 75 bytes: rejected.
        PasswordHasher.Validate(new string('€', 24), 8);
        Assert.Throws<AuthException>(() => PasswordHasher.Validate(new string('€', 25), 8));
    }

    [Fact]
    public void Password_hash_round_trip()
    {
        var hasher = new PasswordHasher();
        var hash = hasher.Hash("correct horse");

        Assert.StartsWith("$2", hash);
        Assert.True(hasher.Verify("correct horse", hash));
        Assert.False(hasher.Verify("wrong horse", hash));
        Assert.False(hasher.Verify("anything", null));
        Assert.False(hasher.Verify("anything", "not-a-bcrypt-hash"));
    }

    [Fact]
    public void Secure_tokens_are_random_and_hashed()
    {
        var a = SecureTokens.Create();
        var b = SecureTokens.Create();

        Assert.NotEqual(a, b);
        Assert.Equal(32, Base64UrlEncoder.DecodeBytes(a).Length);
        Assert.Equal(64, SecureTokens.Hash(a).Length);
        Assert.Equal(SecureTokens.Hash(a), SecureTokens.Hash(a));
        Assert.NotEqual(a, SecureTokens.Hash(a));
    }

    [Fact]
    public void Metadata_must_be_an_object()
    {
        Assert.Equal("{}", AuthJson.ObjectOrEmpty(null, "data"));
        var obj = JsonDocument.Parse("""{"a":1}""").RootElement;
        Assert.Equal("""{"a":1}""", AuthJson.ObjectOrEmpty(obj, "data"));
        var arr = JsonDocument.Parse("[1]").RootElement;
        Assert.Throws<AuthException>(() => AuthJson.ObjectOrEmpty(arr, "data"));
    }
}

public class RedirectValidatorTests
{
    private static readonly RedirectValidator Validator = new(new PublishItOptions
    {
        PublicUrl = "https://api.example.com",
        AuthSiteUrlSetting = "https://app.example.com",
        AuthRedirectAllowlist = ["https://preview.example.com/*", "myapp://auth-callback"],
    });

    [Theory]
    [InlineData("https://app.example.com")]
    [InlineData("https://app.example.com/")]
    [InlineData("https://app.example.com/welcome?x=1")]
    [InlineData("https://preview.example.com/pr-42/login")]
    [InlineData("myapp://auth-callback")]
    public void Allowed(string url) => Assert.True(Validator.IsAllowed(url));

    [Theory]
    [InlineData("https://evil.com")]
    [InlineData("https://app.example.com.evil.com/")]
    [InlineData("https://app.example.com@evil.com/")]
    [InlineData("https://preview.example.com")]       // the allowlist entry requires the path prefix
    [InlineData("myapp://auth-callback/extra")]        // exact entry
    [InlineData("https://app.example.com/#frag")]
    [InlineData("/relative/path")]
    [InlineData("javascript:alert(1)")]
    public void Rejected(string url) => Assert.False(Validator.IsAllowed(url));

    [Fact]
    public void Resolve_falls_back_to_site_url()
    {
        Assert.Equal("https://app.example.com", Validator.Resolve(null));
        Assert.Equal("https://app.example.com", Validator.Resolve("https://evil.com"));
        Assert.Equal("myapp://auth-callback", Validator.Resolve("myapp://auth-callback"));
    }
}

public class EmailTemplateTests
{
    [Fact]
    public void Renders_link_and_escapes_html()
    {
        var templates = new EmailTemplates(new PublishItOptions { AuthSiteUrlSetting = "https://app.example.com" });

        var msg = templates.Render(EmailKind.Signup, "a<b>@example.com", "https://api/verify?token=x&type=signup");

        Assert.Equal("Confirm your email", msg.Subject);
        Assert.Contains("https://api/verify?token=x&amp;type=signup", msg.HtmlBody);
        Assert.Contains("a&lt;b&gt;@example.com", msg.HtmlBody);
        Assert.DoesNotContain("{{", msg.HtmlBody);
        Assert.Contains("https://api/verify?token=x&type=signup", msg.TextBody);
    }

    [Theory]
    [InlineData(EmailKind.Recovery, "Reset your password")]
    [InlineData(EmailKind.EmailChange, "Confirm your new email")]
    public void All_templates_are_embedded(EmailKind kind, string subject)
    {
        var msg = new EmailTemplates(new PublishItOptions()).Render(kind, "a@b.co", "https://x");
        Assert.Equal(subject, msg.Subject);
        Assert.Contains("https://x", msg.HtmlBody);
    }

    [Fact]
    public void Template_folder_overrides_built_in()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(dir, "recovery.html"), "CUSTOM {{ .ConfirmationURL }}", Encoding.UTF8);
        try
        {
            var msg = new EmailTemplates(new PublishItOptions { AuthTemplatesPath = dir })
                .Render(EmailKind.Recovery, "a@b.co", "https://x");
            Assert.Equal("CUSTOM https://x", msg.HtmlBody);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
