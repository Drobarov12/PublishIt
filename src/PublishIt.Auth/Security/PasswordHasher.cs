using System.Text;

namespace PublishIt.Auth.Security;

/// <summary>bcrypt password hashing (D-006).</summary>
public sealed class PasswordHasher
{
    public const int WorkFactor = 11;

    /// <summary>bcrypt only uses the first 72 bytes. Longer passwords are rejected instead of silently truncated.</summary>
    public const int MaxBytes = 72;

    // Used to spend the same time when a user does not exist, so timing doesn't reveal which emails are registered.
    private readonly string _dummyHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString(), WorkFactor);

    public string Hash(string password) => BCrypt.Net.BCrypt.HashPassword(password, WorkFactor);

    public bool Verify(string password, string? hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            BurnTime();
            return false;
        }
        try
        {
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }
        catch (BCrypt.Net.SaltParseException)
        {
            return false;
        }
    }

    public void BurnTime() => BCrypt.Net.BCrypt.Verify("not-the-password", _dummyHash);

    /// <summary>Throws <see cref="AuthException"/> (422) if the password does not meet the policy.</summary>
    public static void Validate(string? password, int minLength)
    {
        if (string.IsNullOrEmpty(password))
            throw AuthException.WeakPassword("Password is required");
        if (password.Length < minLength)
            throw AuthException.WeakPassword($"Password must be at least {minLength} characters");
        if (Encoding.UTF8.GetByteCount(password) > MaxBytes)
            throw AuthException.WeakPassword($"Password must be at most {MaxBytes} bytes");
    }
}
