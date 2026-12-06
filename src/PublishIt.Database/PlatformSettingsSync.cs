using System.Text.Json;
using Npgsql;
using PublishIt.Core.Configuration;
using PublishIt.Core.Data;

namespace PublishIt.Database;

/// <summary>
/// Runs at every startup after migrations. It copies config that SQL needs into publishit.settings
/// and sets the authenticator role's password from config.
/// </summary>
public sealed class PlatformSettingsSync(DbDataSources dataSources, PublishItOptions options)
{
    public async Task ApplyAsync(CancellationToken ct = default)
    {
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);

        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO publishit.settings (key, value)
            VALUES ('auto_enable_rls', $1::jsonb), ('rest_schemas', $2::jsonb)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()
            """, conn))
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(options.AutoEnableRls) });
            cmd.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(options.RestSchemas) });
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // ALTER ROLE cannot take bind parameters, so Postgres itself quotes the literal with format(%L).
        string alterSql;
        await using (var cmd = new NpgsqlCommand(
                         $"SELECT format('ALTER ROLE {DbDataSources.AuthenticatorRole} WITH PASSWORD %L', $1)", conn))
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = options.DbAuthenticatorPassword });
            alterSql = (string)(await cmd.ExecuteScalarAsync(ct))!;
        }
        await using (var cmd = new NpgsqlCommand(alterSql, conn))
            await cmd.ExecuteNonQueryAsync(ct);
    }
}
