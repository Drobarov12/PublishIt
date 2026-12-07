using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using NpgsqlTypes;
using PublishIt.Core.Data;
using PublishIt.Core.Security;

namespace PublishIt.Realtime;

/// <summary>
/// Answers "may this user see this changed row?" by selecting the row by primary key as the user, so RLS and
/// GRANTs decide exactly as for a REST read. Also checks subscriptions up front (table published, SELECT privilege).
/// </summary>
public sealed class ChangeAuthorizer(DbDataSources dataSources, IDbSessionFactory sessions)
{
    public const string Publication = "publishit_realtime";
    private readonly ConcurrentDictionary<uint, string[]> _primaryKeys = new();

    /// <summary>Called when the replication stream announces a (possibly changed) relation.</summary>
    public void Invalidate(uint relationId) => _primaryKeys.TryRemove(relationId, out _);

    public async Task<bool> CanSeeAsync(RequestClaims claims, DecodedChange change, CancellationToken ct)
    {
        if (claims.IsServiceRole) return true;

        var pk = await PrimaryKeyAsync(change.RelationId, ct);
        if (pk.Length == 0) return false; // no way to identify the row: only service_role gets these events
        var values = pk.Select(c => change.NewText.GetValueOrDefault(c)).ToArray();
        if (values.Any(v => v is null)) return false;

        var where = string.Join(" AND ", pk.Select((c, i) => $"{Quote(c)} = ${i + 1}"));
        await using var session = await sessions.BeginAsync(claims, "REALTIME", $"/realtime/v1/{change.Schema}.{change.Table}", ct);
        await using var cmd = session.CreateCommand($"SELECT 1 FROM {Quote(change.Schema)}.{Quote(change.Table)} WHERE {where}");
        foreach (var v in values)
            cmd.Parameters.Add(new NpgsqlParameter { Value = v!, NpgsqlDbType = NpgsqlDbType.Unknown });
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    /// <summary>
    /// A DELETE cannot be RLS-checked (the row is gone), so non-service_role subscribers only get the primary key in
    /// <c>old_record</c>, even when the table has REPLICA IDENTITY FULL and the WAL holds the whole old row.
    /// </summary>
    public async Task<DecodedChange> KeyOnlyDeleteAsync(DecodedChange change, CancellationToken ct)
    {
        var pk = await PrimaryKeyAsync(change.RelationId, ct);
        var old = new JsonObject();
        foreach (var column in pk)
            if (change.OldRecord.TryGetPropertyValue(column, out var value))
                old[column] = value?.DeepClone();
        return change with { OldRecord = old };
    }

    private async Task<string[]> PrimaryKeyAsync(uint relationId, CancellationToken ct)
    {
        if (_primaryKeys.TryGetValue(relationId, out var cached)) return cached;
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);
        var columns = (await conn.QueryAsync<string>(new CommandDefinition(
            """
            SELECT a.attname::text
            FROM pg_index i
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY (i.indkey)
            WHERE i.indrelid = @relationId::oid AND i.indisprimary
            ORDER BY array_position(i.indkey::int2[], a.attnum)
            """, new { relationId = (long)relationId }, cancellationToken: ct))).ToArray();
        _primaryKeys[relationId] = columns;
        return columns;
    }

    /// <summary>Checks at subscribe time that the table exists, is published and is readable by the role.</summary>
    public async Task EnsureCanSubscribeAsync(RequestClaims claims, string schema, string table, CancellationToken ct)
    {
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<SubscribeCheck>(new CommandDefinition(
            """
            SELECT EXISTS (SELECT 1 FROM pg_publication_tables p
                           WHERE p.pubname = @publication AND p.schemaname = n.nspname AND p.tablename = c.relname) AS published,
                   has_table_privilege(@role, c.oid, 'SELECT') AS canselect
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relname = @table AND c.relkind IN ('r', 'p')
            """, new { publication = Publication, role = claims.Role, schema, table }, cancellationToken: ct));

        if (row is null)
            throw new RealtimeException("PI-RT-404", $"Table {schema}.{table} not found");
        if (!row.CanSelect)
            throw new RealtimeException("PI-RT-403", $"Role '{claims.Role}' cannot read {schema}.{table}");
        if (!row.Published)
            throw new RealtimeException("PI-RT-400", $"Table {schema}.{table} is not enabled for realtime",
                $"Run: ALTER PUBLICATION {Publication} ADD TABLE {schema}.{table};");
    }

    private sealed class SubscribeCheck
    {
        public bool Published { get; init; }
        public bool CanSelect { get; init; }
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
