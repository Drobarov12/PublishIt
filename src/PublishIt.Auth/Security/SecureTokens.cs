using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace PublishIt.Auth.Security;

/// <summary>Random opaque tokens (refresh tokens, email links). Only <see cref="Hash"/> values are stored.</summary>
public static class SecureTokens
{
    public static string Create() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
