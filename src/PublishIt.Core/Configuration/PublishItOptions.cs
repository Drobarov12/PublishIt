using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace PublishIt.Core.Configuration;

/// <summary>
/// All PublishIt settings. Read from flat keys (<c>PUBLISHIT_*</c>), which work the same way
/// as environment variables and in appsettings.json. See docs/11-deployment.md.
/// </summary>
public sealed partial class PublishItOptions
{
    /// <summary>Secret used by appsettings.Development.json. Rejected outside Development.</summary>
    public const string DevJwtSecret = "dev-only-jwt-secret-do-not-use-in-production-0001";

    public string PublicUrl { get; init; } = "http://localhost:8000";

    public string DbHost { get; init; } = "localhost";
    public int DbPort { get; init; } = 5432;
    public string DbName { get; init; } = "postgres";
    public string DbAdminUser { get; init; } = "postgres";
    public string DbAdminPassword { get; init; } = "";
    public string DbAuthenticatorPassword { get; init; } = "";
    public int DbApiMaxPoolSize { get; init; } = 50;
    public int DbAdminMaxPoolSize { get; init; } = 10;
    public string DbStatementTimeout { get; init; } = "8s";

    public string JwtSecret { get; init; } = "";
    public int JwtExpirySeconds { get; init; } = 3600;
    public string? AnonKey { get; init; }
    public string? ServiceRoleKey { get; init; }

    public IReadOnlyList<string> RestSchemas { get; init; } = ["public"];
    public int RestMaxRows { get; init; } = 1000;
    public bool AutoEnableRls { get; init; } = true;
    public bool MigrateOnStart { get; init; } = true;
    public IReadOnlyList<string> CorsOrigins { get; init; } = ["*"];

    // ----- Auth (docs/06-auth.md) -----
    /// <summary>Default redirect target after email verification. Defaults to <see cref="PublicUrl"/>.</summary>
    public string? AuthSiteUrlSetting { get; init; }
    public string AuthSiteUrl => AuthSiteUrlSetting ?? PublicUrl;
    public bool AuthAutoconfirm { get; init; }
    public bool AuthSignupEnabled { get; init; } = true;
    /// <summary>Allowed <c>redirect_to</c> URLs. A trailing <c>*</c> means prefix match.</summary>
    public IReadOnlyList<string> AuthRedirectAllowlist { get; init; } = [];
    public int AuthPasswordMinLength { get; init; } = 8;
    public int AuthRateLimitPerMinute { get; init; } = 30;
    public int AuthRefreshReuseGraceSeconds { get; init; } = 10;
    public string? AuthTemplatesPath { get; init; }

    public string? SmtpHost { get; init; }
    public int SmtpPort { get; init; } = 587;
    public string? SmtpUser { get; init; }
    public string? SmtpPass { get; init; }
    public string SmtpFrom { get; init; } = "PublishIt <noreply@localhost>";

    // ----- Storage (docs/08-storage.md) -----
    /// <summary>Directory of the disk backend. Relative paths are resolved against the working directory.</summary>
    public string StoragePath { get; init; } = "/data/storage";
    /// <summary>Global upload limit in bytes. Buckets can set a lower limit.</summary>
    public long StorageMaxFileSize { get; init; } = 50L * 1024 * 1024;

    // ----- Realtime (docs/09-realtime.md) -----
    /// <summary>Postgres Changes (logical replication). Broadcast works either way.</summary>
    public bool RealtimeEnabled { get; init; } = true;
    public int RealtimeMaxConnections { get; init; } = 1000;

    // ----- Studio (docs/10-studio.md) -----
    /// <summary>Studio is served only if this is true AND a username and password are set (D-025).</summary>
    public bool StudioEnabled { get; init; } = true;
    public string? StudioUsername { get; init; }
    public string? StudioPassword { get; init; }
    /// <summary>Directory with the built Studio app (index.html + assets). Default: <c>studio</c> next to the binaries.</summary>
    public string? StudioDistPath { get; init; }

    /// <summary>True when Studio can be used: enabled and credentials configured.</summary>
    public bool StudioActive => StudioEnabled && StudioUsername is not null && StudioPassword is not null;

    public static PublishItOptions Load(IConfiguration c)
    {
        var d = new PublishItOptions();
        return new PublishItOptions
        {
            AuthSiteUrlSetting = NullIfEmpty(c["PUBLISHIT_AUTH_SITE_URL"]),
            AuthAutoconfirm = Bool(c, "PUBLISHIT_AUTH_AUTOCONFIRM", d.AuthAutoconfirm),
            AuthSignupEnabled = Bool(c, "PUBLISHIT_AUTH_SIGNUP_ENABLED", d.AuthSignupEnabled),
            AuthRedirectAllowlist = List(c, "PUBLISHIT_AUTH_REDIRECT_ALLOWLIST", d.AuthRedirectAllowlist),
            AuthPasswordMinLength = Int(c, "PUBLISHIT_AUTH_PASSWORD_MIN_LENGTH", d.AuthPasswordMinLength),
            AuthRateLimitPerMinute = Int(c, "PUBLISHIT_AUTH_RATE_LIMIT_PER_MINUTE", d.AuthRateLimitPerMinute),
            AuthRefreshReuseGraceSeconds = Int(c, "PUBLISHIT_AUTH_REFRESH_REUSE_GRACE_SECONDS", d.AuthRefreshReuseGraceSeconds),
            AuthTemplatesPath = NullIfEmpty(c["PUBLISHIT_AUTH_TEMPLATES_PATH"]),
            SmtpHost = NullIfEmpty(c["PUBLISHIT_SMTP_HOST"]),
            SmtpPort = Int(c, "PUBLISHIT_SMTP_PORT", d.SmtpPort),
            SmtpUser = NullIfEmpty(c["PUBLISHIT_SMTP_USER"]),
            SmtpPass = NullIfEmpty(c["PUBLISHIT_SMTP_PASS"]),
            SmtpFrom = Str(c, "PUBLISHIT_SMTP_FROM", d.SmtpFrom),
            StoragePath = Str(c, "PUBLISHIT_STORAGE_PATH", d.StoragePath),
            StorageMaxFileSize = Size(c, "PUBLISHIT_STORAGE_MAX_FILE_SIZE", d.StorageMaxFileSize),
            RealtimeEnabled = Bool(c, "PUBLISHIT_REALTIME_ENABLED", d.RealtimeEnabled),
            RealtimeMaxConnections = Int(c, "PUBLISHIT_REALTIME_MAX_CONNECTIONS", d.RealtimeMaxConnections),
            StudioEnabled = Bool(c, "PUBLISHIT_STUDIO_ENABLED", d.StudioEnabled),
            StudioUsername = NullIfEmpty(c["PUBLISHIT_STUDIO_USERNAME"]),
            StudioPassword = NullIfEmpty(c["PUBLISHIT_STUDIO_PASSWORD"]),
            StudioDistPath = NullIfEmpty(c["PUBLISHIT_STUDIO_DIST_PATH"]),
            PublicUrl = Str(c, "PUBLISHIT_PUBLIC_URL", d.PublicUrl),
            DbHost = Str(c, "PUBLISHIT_DB_HOST", d.DbHost),
            DbPort = Int(c, "PUBLISHIT_DB_PORT", d.DbPort),
            DbName = Str(c, "PUBLISHIT_DB_NAME", d.DbName),
            DbAdminUser = Str(c, "PUBLISHIT_DB_ADMIN_USER", d.DbAdminUser),
            DbAdminPassword = Str(c, "PUBLISHIT_DB_ADMIN_PASSWORD", d.DbAdminPassword),
            DbAuthenticatorPassword = Str(c, "PUBLISHIT_DB_AUTHENTICATOR_PASSWORD", d.DbAuthenticatorPassword),
            DbApiMaxPoolSize = Int(c, "PUBLISHIT_DB_API_MAX_POOL_SIZE", d.DbApiMaxPoolSize),
            DbAdminMaxPoolSize = Int(c, "PUBLISHIT_DB_ADMIN_MAX_POOL_SIZE", d.DbAdminMaxPoolSize),
            DbStatementTimeout = Str(c, "PUBLISHIT_DB_STATEMENT_TIMEOUT", d.DbStatementTimeout),
            JwtSecret = Str(c, "PUBLISHIT_JWT_SECRET", d.JwtSecret),
            JwtExpirySeconds = Int(c, "PUBLISHIT_JWT_EXPIRY", d.JwtExpirySeconds),
            AnonKey = NullIfEmpty(c["PUBLISHIT_ANON_KEY"]),
            ServiceRoleKey = NullIfEmpty(c["PUBLISHIT_SERVICE_ROLE_KEY"]),
            RestSchemas = List(c, "PUBLISHIT_REST_SCHEMAS", d.RestSchemas),
            RestMaxRows = Int(c, "PUBLISHIT_REST_MAX_ROWS", d.RestMaxRows),
            AutoEnableRls = Bool(c, "PUBLISHIT_AUTO_ENABLE_RLS", d.AutoEnableRls),
            MigrateOnStart = Bool(c, "PUBLISHIT_MIGRATE_ON_START", d.MigrateOnStart),
            CorsOrigins = List(c, "PUBLISHIT_CORS_ORIGINS", d.CorsOrigins),
        };
    }

    /// <summary>Returns a list of configuration problems. Empty = valid.</summary>
    public IReadOnlyList<string> Validate(bool isDevelopment)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(JwtSecret))
            errors.Add("PUBLISHIT_JWT_SECRET is required.");
        else if (JwtSecret.Length < 32)
            errors.Add("PUBLISHIT_JWT_SECRET must be at least 32 characters.");
        else if (JwtSecret == DevJwtSecret && !isDevelopment)
            errors.Add("PUBLISHIT_JWT_SECRET is the development secret. Set a real secret outside Development.");

        if (string.IsNullOrEmpty(DbAdminPassword))
            errors.Add("PUBLISHIT_DB_ADMIN_PASSWORD is required.");
        if (string.IsNullOrEmpty(DbAuthenticatorPassword))
            errors.Add("PUBLISHIT_DB_AUTHENTICATOR_PASSWORD is required.");
        if (JwtExpirySeconds is < 60 or > 7 * 24 * 3600)
            errors.Add("PUBLISHIT_JWT_EXPIRY must be between 60 and 604800 seconds.");
        if (!TimeoutPattern().IsMatch(DbStatementTimeout))
            errors.Add("PUBLISHIT_DB_STATEMENT_TIMEOUT must look like '8s', '500ms', '2min' or '0'.");
        if (RestMaxRows < 1)
            errors.Add("PUBLISHIT_REST_MAX_ROWS must be at least 1.");
        if (RestSchemas.Count == 0)
            errors.Add("PUBLISHIT_REST_SCHEMAS must contain at least one schema.");
        foreach (var s in RestSchemas)
            if (!IdentifierPattern().IsMatch(s))
                errors.Add($"PUBLISHIT_REST_SCHEMAS contains an invalid schema name '{s}'.");

        if (AuthPasswordMinLength is < 6 or > 72)
            errors.Add("PUBLISHIT_AUTH_PASSWORD_MIN_LENGTH must be between 6 and 72.");
        if (AuthRateLimitPerMinute < 1)
            errors.Add("PUBLISHIT_AUTH_RATE_LIMIT_PER_MINUTE must be at least 1.");
        if (AuthRefreshReuseGraceSeconds is < 0 or > 300)
            errors.Add("PUBLISHIT_AUTH_REFRESH_REUSE_GRACE_SECONDS must be between 0 and 300.");
        if (!AuthAutoconfirm && SmtpHost is null && !isDevelopment)
            errors.Add("PUBLISHIT_SMTP_HOST is required to send confirmation emails " +
                       "(or set PUBLISHIT_AUTH_AUTOCONFIRM=true).");
        if (RealtimeMaxConnections < 1)
            errors.Add("PUBLISHIT_REALTIME_MAX_CONNECTIONS must be at least 1.");
        if (StudioEnabled && StudioPassword is { Length: < 12 })
            errors.Add("PUBLISHIT_STUDIO_PASSWORD must be at least 12 characters (Studio has full database access).");
        if (StudioEnabled && (StudioUsername is null) != (StudioPassword is null))
            errors.Add("Set both PUBLISHIT_STUDIO_USERNAME and PUBLISHIT_STUDIO_PASSWORD, or neither (Studio off).");
        if (StorageMaxFileSize < 1)
            errors.Add("PUBLISHIT_STORAGE_MAX_FILE_SIZE must be positive.");
        if (!Uri.TryCreate(AuthSiteUrl, UriKind.Absolute, out _))
            errors.Add("PUBLISHIT_AUTH_SITE_URL (or PUBLISHIT_PUBLIC_URL) must be an absolute URL.");
        return errors;
    }

    [GeneratedRegex(@"^\d+(ms|s|min)?$")]
    private static partial Regex TimeoutPattern();

    [GeneratedRegex(@"^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex IdentifierPattern();

    private static string? NullIfEmpty(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    private static string Str(IConfiguration c, string key, string def) => NullIfEmpty(c[key]) ?? def;

    private static int Int(IConfiguration c, string key, int def) =>
        NullIfEmpty(c[key]) is { } v
            ? int.TryParse(v, out var i) ? i : throw new InvalidOperationException($"{key} must be an integer.")
            : def;

    /// <summary>Bytes, with an optional KB/MB/GB suffix (powers of 1024): <c>52428800</c>, <c>50MB</c>.</summary>
    public static long ParseSize(string key, string value)
    {
        var v = value.Trim().ToUpperInvariant();
        long factor = 1;
        foreach (var (suffix, f) in new[] { ("GB", 1L << 30), ("MB", 1L << 20), ("KB", 1L << 10), ("B", 1L) })
        {
            if (v.EndsWith(suffix, StringComparison.Ordinal))
            {
                factor = f;
                v = v[..^suffix.Length].Trim();
                break;
            }
        }
        return long.TryParse(v, out var n) && n >= 0
            ? checked(n * factor)
            : throw new InvalidOperationException($"{key} must be a size like 52428800 or 50MB.");
    }

    private static long Size(IConfiguration c, string key, long def) =>
        NullIfEmpty(c[key]) is { } v ? ParseSize(key, v) : def;

    private static bool Bool(IConfiguration c, string key, bool def) =>
        NullIfEmpty(c[key]) is { } v
            ? bool.TryParse(v, out var b) ? b : throw new InvalidOperationException($"{key} must be true or false.")
            : def;

    private static IReadOnlyList<string> List(IConfiguration c, string key, IReadOnlyList<string> def) =>
        NullIfEmpty(c[key]) is { } v
            ? v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : def;
}
