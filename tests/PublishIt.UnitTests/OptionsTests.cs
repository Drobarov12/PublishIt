using Microsoft.Extensions.Configuration;
using PublishIt.Core.Configuration;

namespace PublishIt.UnitTests;

public class OptionsTests
{
    private static PublishItOptions Load(Dictionary<string, string?> values) =>
        PublishItOptions.Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    private static Dictionary<string, string?> ValidValues() => new()
    {
        ["PUBLISHIT_JWT_SECRET"] = "a-valid-secret-that-is-long-enough-1234",
        ["PUBLISHIT_DB_ADMIN_PASSWORD"] = "admin",
        ["PUBLISHIT_DB_AUTHENTICATOR_PASSWORD"] = "auth",
        ["PUBLISHIT_SMTP_HOST"] = "smtp.example.com",
    };

    [Fact]
    public void Defaults_are_applied()
    {
        var o = Load(ValidValues());

        Assert.Equal(5432, o.DbPort);
        Assert.Equal(["public"], o.RestSchemas);
        Assert.True(o.AutoEnableRls);
        Assert.Empty(o.Validate(isDevelopment: false));
    }

    [Fact]
    public void Lists_and_bools_are_parsed()
    {
        var values = ValidValues();
        values["PUBLISHIT_REST_SCHEMAS"] = "public, api";
        values["PUBLISHIT_AUTO_ENABLE_RLS"] = "false";

        var o = Load(values);

        Assert.Equal(["public", "api"], o.RestSchemas);
        Assert.False(o.AutoEnableRls);
    }

    [Fact]
    public void Missing_secrets_are_reported()
    {
        var errors = Load(new()).Validate(isDevelopment: false);

        Assert.Contains(errors, e => e.Contains("PUBLISHIT_JWT_SECRET"));
        Assert.Contains(errors, e => e.Contains("PUBLISHIT_DB_ADMIN_PASSWORD"));
        Assert.Contains(errors, e => e.Contains("PUBLISHIT_DB_AUTHENTICATOR_PASSWORD"));
    }

    [Fact]
    public void Short_secret_is_rejected()
    {
        var values = ValidValues();
        values["PUBLISHIT_JWT_SECRET"] = "too-short";

        Assert.Contains(Load(values).Validate(false), e => e.Contains("at least 32"));
    }

    [Fact]
    public void Dev_secret_is_only_allowed_in_development()
    {
        var values = ValidValues();
        values["PUBLISHIT_JWT_SECRET"] = PublishItOptions.DevJwtSecret;
        var o = Load(values);

        Assert.Empty(o.Validate(isDevelopment: true));
        Assert.NotEmpty(o.Validate(isDevelopment: false));
    }

    [Theory]
    [InlineData("public; drop table x")]
    [InlineData("Public")]
    [InlineData("1abc")]
    public void Invalid_schema_names_are_rejected(string schema)
    {
        var values = ValidValues();
        values["PUBLISHIT_REST_SCHEMAS"] = schema;

        Assert.Contains(Load(values).Validate(false), e => e.Contains("invalid schema name"));
    }

    [Theory]
    [InlineData("8s", true)]
    [InlineData("500ms", true)]
    [InlineData("2min", true)]
    [InlineData("0", true)]
    [InlineData("8 seconds", false)]
    [InlineData("8s; select 1", false)]
    public void Statement_timeout_format_is_validated(string value, bool valid)
    {
        var values = ValidValues();
        values["PUBLISHIT_DB_STATEMENT_TIMEOUT"] = value;

        var errors = Load(values).Validate(false);

        Assert.Equal(valid, errors.Count == 0);
    }

    [Fact]
    public void Smtp_is_required_outside_development_unless_autoconfirm()
    {
        var values = ValidValues();
        values.Remove("PUBLISHIT_SMTP_HOST");

        Assert.Contains(Load(values).Validate(false), e => e.Contains("PUBLISHIT_SMTP_HOST"));
        Assert.Empty(Load(values).Validate(isDevelopment: true));

        values["PUBLISHIT_AUTH_AUTOCONFIRM"] = "true";
        Assert.Empty(Load(values).Validate(false));
    }

    [Fact]
    public void Auth_site_url_defaults_to_public_url()
    {
        var values = ValidValues();
        values["PUBLISHIT_PUBLIC_URL"] = "https://api.example.com";

        Assert.Equal("https://api.example.com", Load(values).AuthSiteUrl);

        values["PUBLISHIT_AUTH_SITE_URL"] = "https://app.example.com";
        Assert.Equal("https://app.example.com", Load(values).AuthSiteUrl);
    }

    [Fact]
    public void Non_numeric_port_throws_a_clear_error()
    {
        var values = ValidValues();
        values["PUBLISHIT_DB_PORT"] = "abc";

        var ex = Assert.Throws<InvalidOperationException>(() => Load(values));
        Assert.Contains("PUBLISHIT_DB_PORT", ex.Message);
    }
}
