using Microsoft.Extensions.Logging;
using Npgsql;
using PublishIt.Core.Data;

namespace PublishIt.Database;

public sealed class MigrationChecksumException(string name)
    : Exception($"Migration '{name}' was already applied but its content changed. Applied migrations must never be edited; add a new migration instead.");

/// <summary>
/// Applies the embedded platform migrations on the admin connection (docs/03-database.md).
/// Each migration runs in its own transaction. An advisory lock stops two instances from migrating at the same time.
/// </summary>
public sealed class MigrationRunner(DbDataSources dataSources, ILogger<MigrationRunner> logger)
{
    private const long AdvisoryLockKey = 0x5055_424C_4953_4849; // "PUBLISHI"

    private const string BootstrapSql = """
        CREATE SCHEMA IF NOT EXISTS publishit;
        CREATE TABLE IF NOT EXISTS publishit.migrations (
          name       text PRIMARY KEY,
          checksum   text NOT NULL,
          applied_at timestamptz NOT NULL DEFAULT now()
        );
        """;

    /// <returns>The number of migrations applied.</returns>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);
        await ExecAsync(conn, $"SELECT pg_advisory_lock({AdvisoryLockKey})", ct);
        try
        {
            await ExecAsync(conn, BootstrapSql, ct);
            var applied = await GetAppliedAsync(conn, ct);
            var count = 0;

            foreach (var migration in EmbeddedMigrations.All)
            {
                if (applied.TryGetValue(migration.Name, out var checksum))
                {
                    if (checksum != migration.Checksum) throw new MigrationChecksumException(migration.Name);
                    continue;
                }

                logger.LogInformation("Applying migration {Migration}", migration.Name);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await using (var cmd = new NpgsqlCommand(migration.Sql, conn, tx))
                    await cmd.ExecuteNonQueryAsync(ct);
                await using (var cmd = new NpgsqlCommand(
                                 "INSERT INTO publishit.migrations (name, checksum) VALUES ($1, $2)", conn, tx))
                {
                    cmd.Parameters.Add(new NpgsqlParameter { Value = migration.Name });
                    cmd.Parameters.Add(new NpgsqlParameter { Value = migration.Checksum });
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
                count++;
            }

            logger.LogInformation("Migrations up to date ({Applied} applied now, {Total} total)",
                count, EmbeddedMigrations.All.Count);
            return count;
        }
        finally
        {
            await ExecAsync(conn, $"SELECT pg_advisory_unlock({AdvisoryLockKey})", CancellationToken.None);
        }
    }

    /// <summary>Names of embedded migrations that are not applied yet (used by /health/ready).</summary>
    public async Task<IReadOnlyList<string>> GetPendingAsync(CancellationToken ct = default)
    {
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);
        await using (var check = new NpgsqlCommand("SELECT to_regclass('publishit.migrations') IS NOT NULL", conn))
        {
            if (!(bool)(await check.ExecuteScalarAsync(ct))!)
                return EmbeddedMigrations.All.Select(m => m.Name).ToList();
        }
        var applied = await GetAppliedAsync(conn, ct);
        return EmbeddedMigrations.All.Where(m => !applied.ContainsKey(m.Name)).Select(m => m.Name).ToList();
    }

    private static async Task<Dictionary<string, string>> GetAppliedAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var result = new Dictionary<string, string>();
        await using var cmd = new NpgsqlCommand("SELECT name, checksum FROM publishit.migrations", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    private static async Task ExecAsync(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
