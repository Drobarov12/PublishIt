using System.Security.Cryptography;
using System.Text;

namespace PublishIt.Database;

public sealed record Migration(string Name, string Sql, string Checksum);

/// <summary>Platform migrations embedded from Migrations/*.sql, in file-name order.</summary>
public static class EmbeddedMigrations
{
    private const string Prefix = "migrations/";

    public static IReadOnlyList<Migration> All { get; } = Load();

    private static List<Migration> Load()
    {
        var asm = typeof(EmbeddedMigrations).Assembly;
        return asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(n =>
            {
                using var stream = asm.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                var sql = Normalize(reader.ReadToEnd());
                return new Migration(Path.GetFileNameWithoutExtension(n[Prefix.Length..]), sql, Checksum(sql));
            })
            .ToList();
    }

    /// <summary>Line endings are normalized so a git checkout with CRLF does not change the checksum.</summary>
    public static string Normalize(string sql) => sql.TrimStart('﻿').Replace("\r\n", "\n");

    public static string Checksum(string sql) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
}
