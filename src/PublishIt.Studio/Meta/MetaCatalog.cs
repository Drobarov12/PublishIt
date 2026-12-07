using Dapper;
using Npgsql;

namespace PublishIt.Studio.Meta;

/// <summary>Reads the Postgres catalog for the Meta API (postgres-meta equivalent). Runs on the admin pool.</summary>
public static class MetaCatalog
{
    /// <summary>Schemas created by PublishIt or Postgres itself. Studio shows them read-mostly.</summary>
    public static readonly string[] SystemSchemas = ["auth", "storage", "publishit", "extensions", "pg_catalog", "information_schema"];

    public sealed class SchemaInfo
    {
        public string Name { get; init; } = "";
        public string Owner { get; init; } = "";
        public bool System => SystemSchemas.Contains(Name);
    }

    public sealed class TableInfo
    {
        public long Id { get; init; }
        public string Schema { get; init; } = "";
        public string Name { get; init; } = "";
        public string Kind { get; init; } = "";
        public bool RlsEnabled { get; init; }
        public bool RlsForced { get; init; }
        public long RowEstimate { get; init; }
        public string ReplicaIdentity { get; init; } = "";
        public bool Realtime { get; init; }
        public string? Comment { get; init; }
        public List<ColumnInfo> Columns { get; } = [];
        public List<string> PrimaryKey { get; } = [];
        public List<ForeignKeyInfo> ForeignKeys { get; } = [];
        public int PolicyCount { get; init; }
    }

    public sealed class ColumnInfo
    {
        public long TableId { get; init; }
        public string Name { get; init; } = "";
        public int Position { get; init; }
        public string Type { get; init; } = "";
        public bool Nullable { get; init; }
        public string? Default { get; init; }
        public string? Identity { get; init; }
        public bool Generated { get; init; }
        public bool IsPrimaryKey { get; init; }
        public bool IsUnique { get; init; }
        public string[]? EnumValues { get; init; }
        public string? Comment { get; init; }
    }

    public sealed class ForeignKeyInfo
    {
        public long TableId { get; init; }
        public string Name { get; init; } = "";
        public string[] Columns { get; init; } = [];
        public string RefSchema { get; init; } = "";
        public string RefTable { get; init; } = "";
        public string[] RefColumns { get; init; } = [];
    }

    public sealed class PolicyInfo
    {
        public string Schema { get; init; } = "";
        public string Table { get; init; } = "";
        public string Name { get; init; } = "";
        public string Command { get; init; } = "";
        public bool Permissive { get; init; }
        public string[] Roles { get; init; } = [];
        public string? Using { get; init; }
        public string? Check { get; init; }
    }

    public sealed class FunctionInfo
    {
        public long Id { get; init; }
        public string Schema { get; init; } = "";
        public string Name { get; init; } = "";
        public string Arguments { get; init; } = "";
        public string Result { get; init; } = "";
        public string Language { get; init; } = "";
        public string Volatility { get; init; } = "";
        public bool SecurityDefiner { get; init; }
        public string Definition { get; init; } = "";
    }

    public sealed class EnumInfo
    {
        public string Schema { get; init; } = "";
        public string Name { get; init; } = "";
        public string[] Values { get; init; } = [];
    }

    public static async Task<IReadOnlyList<SchemaInfo>> SchemasAsync(NpgsqlConnection conn, CancellationToken ct) =>
        (await conn.QueryAsync<SchemaInfo>(new CommandDefinition("""
            SELECT n.nspname::text AS name, pg_get_userbyid(n.nspowner)::text AS owner
            FROM pg_namespace n
            WHERE n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
            ORDER BY 1
            """, cancellationToken: ct))).ToList();

    /// <summary>Tables, views and materialized views of a schema, with columns, keys and policy counts.</summary>
    public static async Task<IReadOnlyList<TableInfo>> TablesAsync(NpgsqlConnection conn, string schema, string? table,
        CancellationToken ct)
    {
        var args = new { schema, table, publication = Ddl.Publication };
        var tables = (await conn.QueryAsync<TableInfo>(new CommandDefinition("""
            SELECT c.oid::int8 AS id, n.nspname::text AS schema, c.relname::text AS name,
                   CASE c.relkind WHEN 'v' THEN 'view' WHEN 'm' THEN 'materialized_view' WHEN 'f' THEN 'foreign_table'
                                  ELSE 'table' END AS kind,
                   c.relrowsecurity AS rls_enabled, c.relforcerowsecurity AS rls_forced,
                   greatest(c.reltuples, 0)::int8 AS row_estimate,
                   CASE c.relreplident WHEN 'f' THEN 'full' WHEN 'd' THEN 'default' WHEN 'n' THEN 'nothing'
                                       ELSE 'index' END AS replica_identity,
                   EXISTS (SELECT 1 FROM pg_publication_tables p
                           WHERE p.pubname = @publication AND p.schemaname = n.nspname AND p.tablename = c.relname) AS realtime,
                   obj_description(c.oid, 'pg_class') AS comment,
                   (SELECT count(*) FROM pg_policy p WHERE p.polrelid = c.oid)::int AS policy_count
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
              AND (@table::text IS NULL OR c.relname = @table)
            ORDER BY c.relname
            """, args, cancellationToken: ct))).ToList();
        if (tables.Count == 0) return tables;

        var byId = tables.ToDictionary(t => t.Id);
        var columns = await conn.QueryAsync<ColumnInfo>(new CommandDefinition("""
            SELECT a.attrelid::int8 AS table_id, a.attname::text AS name, a.attnum::int AS position,
                   format_type(a.atttypid, a.atttypmod) AS type,
                   NOT a.attnotnull AS nullable,
                   pg_get_expr(d.adbin, d.adrelid) AS "default",
                   CASE a.attidentity WHEN 'a' THEN 'always' WHEN 'd' THEN 'by default' END AS identity,
                   a.attgenerated = 's' AS generated,
                   EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = a.attrelid AND i.indisprimary
                                                     AND a.attnum = ANY (i.indkey)) AS is_primary_key,
                   EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = a.attrelid AND i.indisunique
                                                     AND i.indnatts = 1 AND i.indkey[0] = a.attnum) AS is_unique,
                   CASE WHEN t.typtype = 'e' THEN
                     (SELECT array_agg(e.enumlabel::text ORDER BY e.enumsortorder) FROM pg_enum e WHERE e.enumtypid = t.oid)
                   END AS enum_values,
                   col_description(a.attrelid, a.attnum) AS comment
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE n.nspname = @schema AND (@table::text IS NULL OR c.relname = @table)
              AND c.relkind IN ('r', 'p', 'v', 'm', 'f') AND a.attnum > 0 AND NOT a.attisdropped
            ORDER BY a.attrelid, a.attnum
            """, args, cancellationToken: ct));
        foreach (var c in columns)
        {
            if (!byId.TryGetValue(c.TableId, out var t)) continue;
            t.Columns.Add(c);
            if (c.IsPrimaryKey) t.PrimaryKey.Add(c.Name);
        }

        var fks = await conn.QueryAsync<ForeignKeyInfo>(new CommandDefinition("""
            SELECT con.conrelid::int8 AS table_id, con.conname::text AS name,
                   ARRAY(SELECT a.attname::text FROM unnest(con.conkey) WITH ORDINALITY k(n, o)
                         JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.n ORDER BY k.o) AS columns,
                   fn.nspname::text AS ref_schema, fc.relname::text AS ref_table,
                   ARRAY(SELECT a.attname::text FROM unnest(con.confkey) WITH ORDINALITY k(n, o)
                         JOIN pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.n ORDER BY k.o) AS ref_columns
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_class fc ON fc.oid = con.confrelid JOIN pg_namespace fn ON fn.oid = fc.relnamespace
            WHERE con.contype = 'f' AND n.nspname = @schema AND (@table::text IS NULL OR c.relname = @table)
            ORDER BY con.conname
            """, args, cancellationToken: ct));
        foreach (var fk in fks)
            if (byId.TryGetValue(fk.TableId, out var t)) t.ForeignKeys.Add(fk);

        return tables;
    }

    public static async Task<TableInfo?> TableAsync(NpgsqlConnection conn, string schema, string table, CancellationToken ct) =>
        (await TablesAsync(conn, schema, table, ct)).FirstOrDefault();

    public static async Task<IReadOnlyList<PolicyInfo>> PoliciesAsync(NpgsqlConnection conn, string? schema, string? table,
        CancellationToken ct) =>
        (await conn.QueryAsync<PolicyInfo>(new CommandDefinition("""
            SELECT schemaname::text AS schema, tablename::text AS "table", policyname::text AS name, cmd AS command,
                   permissive = 'PERMISSIVE' AS permissive, roles::text[] AS roles, qual AS "using", with_check AS "check"
            FROM pg_policies
            WHERE (@schema::text IS NULL OR schemaname = @schema) AND (@table::text IS NULL OR tablename = @table)
            ORDER BY schemaname, tablename, policyname
            """, new { schema, table }, cancellationToken: ct))).ToList();

    public static async Task<IReadOnlyList<FunctionInfo>> FunctionsAsync(NpgsqlConnection conn, string schema, CancellationToken ct) =>
        (await conn.QueryAsync<FunctionInfo>(new CommandDefinition("""
            SELECT p.oid::int8 AS id, n.nspname::text AS schema, p.proname::text AS name,
                   pg_get_function_identity_arguments(p.oid) AS arguments, pg_get_function_result(p.oid) AS result,
                   l.lanname::text AS language,
                   CASE p.provolatile WHEN 'i' THEN 'immutable' WHEN 's' THEN 'stable' ELSE 'volatile' END AS volatility,
                   p.prosecdef AS security_definer, pg_get_functiondef(p.oid) AS definition
            FROM pg_proc p
            JOIN pg_namespace n ON n.oid = p.pronamespace JOIN pg_language l ON l.oid = p.prolang
            WHERE n.nspname = @schema AND p.prokind IN ('f', 'p')
              AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = p.oid AND d.deptype = 'e')
            ORDER BY p.proname
            """, new { schema }, cancellationToken: ct))).ToList();

    public static async Task<IReadOnlyList<EnumInfo>> EnumsAsync(NpgsqlConnection conn, CancellationToken ct) =>
        (await conn.QueryAsync<EnumInfo>(new CommandDefinition("""
            SELECT n.nspname::text AS schema, t.typname::text AS name,
                   array_agg(e.enumlabel::text ORDER BY e.enumsortorder) AS values
            FROM pg_type t JOIN pg_enum e ON e.enumtypid = t.oid JOIN pg_namespace n ON n.oid = t.typnamespace
            GROUP BY n.nspname, t.typname
            ORDER BY 1, 2
            """, cancellationToken: ct))).ToList();

    public static async Task<bool> InPublicationAsync(NpgsqlConnection conn, string schema, string table, CancellationToken ct) =>
        await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM pg_publication_tables
                           WHERE pubname = @publication AND schemaname = @schema AND tablename = @table)
            """, new { publication = Ddl.Publication, schema, table }, cancellationToken: ct));
}
