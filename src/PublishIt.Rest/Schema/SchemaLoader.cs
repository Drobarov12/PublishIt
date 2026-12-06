using Npgsql;
using PublishIt.Core.Configuration;
using PublishIt.Core.Data;

namespace PublishIt.Rest.Schema;

/// <summary>Reads tables, views, columns, primary keys and foreign keys of the exposed schemas from pg_catalog.</summary>
public sealed class SchemaLoader(DbDataSources dataSources, PublishItOptions options)
{
    private const string ColumnsSql = """
        SELECT n.nspname, c.relname, c.relkind::text,
               a.attname, format_type(a.atttypid, a.atttypmod), NOT a.attnotnull,
               (a.atthasdef OR a.attidentity <> '' OR a.attgenerated <> '')
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_attribute a ON a.attrelid = c.oid
        WHERE n.nspname = ANY($1)
          AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
          AND a.attnum > 0 AND NOT a.attisdropped
        ORDER BY n.nspname, c.relname, a.attnum
        """;

    private const string PrimaryKeysSql = """
        SELECT n.nspname, t.relname,
               ARRAY(SELECT a.attname::text
                     FROM unnest(c.conkey) WITH ORDINALITY k(attnum, ord)
                     JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = k.attnum
                     ORDER BY k.ord)
        FROM pg_constraint c
        JOIN pg_class t ON t.oid = c.conrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        WHERE c.contype = 'p' AND n.nspname = ANY($1)
        """;

    private const string ForeignKeysSql = """
        SELECT c.conname::text,
               n1.nspname::text, t1.relname::text,
               ARRAY(SELECT a.attname::text
                     FROM unnest(c.conkey) WITH ORDINALITY k(attnum, ord)
                     JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = k.attnum
                     ORDER BY k.ord),
               n2.nspname::text, t2.relname::text,
               ARRAY(SELECT a.attname::text
                     FROM unnest(c.confkey) WITH ORDINALITY k(attnum, ord)
                     JOIN pg_attribute a ON a.attrelid = c.confrelid AND a.attnum = k.attnum
                     ORDER BY k.ord)
        FROM pg_constraint c
        JOIN pg_class t1 ON t1.oid = c.conrelid
        JOIN pg_namespace n1 ON n1.oid = t1.relnamespace
        JOIN pg_class t2 ON t2.oid = c.confrelid
        JOIN pg_namespace n2 ON n2.oid = t2.relnamespace
        WHERE c.contype = 'f' AND n1.nspname = ANY($1) AND n2.nspname = ANY($1)
        """;

    public async Task<SchemaSnapshot> LoadAsync(CancellationToken ct = default)
    {
        var schemas = options.RestSchemas.ToArray();
        await using var conn = await dataSources.Admin.OpenConnectionAsync(ct);

        var columns = new Dictionary<(string, string), (bool IsView, List<DbColumn> Cols)>();
        await using (var cmd = Command(conn, ColumnsSql, schemas))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var key = (r.GetString(0), r.GetString(1));
                if (!columns.TryGetValue(key, out var entry))
                {
                    var kind = r.GetString(2);
                    entry = (kind is "v" or "m", []);
                    columns[key] = entry;
                }
                entry.Cols.Add(new DbColumn(r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetBoolean(6)));
            }
        }

        var primaryKeys = new Dictionary<(string, string), string[]>();
        await using (var cmd = Command(conn, PrimaryKeysSql, schemas))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                primaryKeys[(r.GetString(0), r.GetString(1))] = r.GetFieldValue<string[]>(2);
        }

        var foreignKeys = new List<DbForeignKey>();
        await using (var cmd = Command(conn, ForeignKeysSql, schemas))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                foreignKeys.Add(new DbForeignKey(
                    r.GetString(0),
                    r.GetString(1), r.GetString(2), r.GetFieldValue<string[]>(3),
                    r.GetString(4), r.GetString(5), r.GetFieldValue<string[]>(6)));
            }
        }

        var tables = columns.Select(kv => new DbTable(
            kv.Key.Item1, kv.Key.Item2, kv.Value.IsView, kv.Value.Cols,
            primaryKeys.GetValueOrDefault(kv.Key) ?? []));

        return new SchemaSnapshot(tables, foreignKeys, DateTimeOffset.UtcNow);
    }

    private static NpgsqlCommand Command(NpgsqlConnection conn, string sql, string[] schemas)
    {
        var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = schemas });
        return cmd;
    }
}
