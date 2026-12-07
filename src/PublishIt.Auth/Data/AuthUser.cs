namespace PublishIt.Auth.Data;

/// <summary>A row of auth.users. Dapper maps snake_case columns onto these properties.</summary>
public sealed class AuthUser
{
    public Guid Id { get; set; }
    public string? Email { get; set; }
    public string? EncryptedPassword { get; set; }
    public DateTime? EmailConfirmedAt { get; set; }
    public DateTime? LastSignInAt { get; set; }
    public string RawAppMetaData { get; set; } = "{}";
    public string RawUserMetaData { get; set; } = "{}";
    public string Role { get; set; } = "authenticated";
    public DateTime? BannedUntil { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public bool IsBanned => BannedUntil is { } until && until > DateTime.UtcNow;
    public bool IsConfirmed => EmailConfirmedAt is not null;

    public const string Columns =
        "id, email, encrypted_password, email_confirmed_at, last_sign_in_at, raw_app_meta_data, " +
        "raw_user_meta_data, role, banned_until, created_at, updated_at";
}
