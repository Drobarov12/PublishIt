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
               (a.atthasdef OR a.attidentity <> '' OR a.attgenerated <> ''),
               CASE WHEN a.attgenerated <> '' THEN NULL
                    WHEN a.attidentity <> '' THEN format('nextval(%L::regclass)',
                         pg_get_serial_sequence(format('%I.%I', n.nspname, c.relname), a.attname))
                    ELSE pg_get_expr(ad.adbin, ad.adrelid) END
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_attribute a ON a.attrelid = c.oid
        LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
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

    // Functions callable via /rest/v1/rpc. Trigger/internal functions and procedures are left out.
    // Argument modes: i=in, o=out, b=inout, v=variadic, t=table column. Missing proargmodes means "all in".
    private const string FunctionsSql = """
        SELECT n.nspname::text, p.proname::text, p.provolatile::text, p.proretset,
               format_type(p.prorettype, NULL), rt.typtype::text,
               coalesce(rn.nspname::text, ''), coalesce(rc.relname::text, ''), coalesce(rc.relkind::text, ''),
               p.pronargdefaults::int,
               coalesce(p.proargnames, '{}'::text[]),
               ARRAY(SELECT format_type(u.t, NULL)
                     FROM unnest(coalesce(p.proallargtypes, p.proargtypes::oid[])) WITH ORDINALITY u(t, o)
                     ORDER BY u.o),
               coalesce(p.proargmodes::text[], '{}'::text[]),
               ARRAY(SELECT a.attname::text FROM pg_attribute a
                     WHERE a.attrelid = rt.typrelid AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum),
               ARRAY(SELECT format_type(a.atttypid, a.atttypmod) FROM pg_attribute a
                     WHERE a.attrelid = rt.typrelid AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum)
        FROM pg_proc p
        JOIN pg_namespace n ON n.oid = p.pronamespace
        JOIN pg_type rt ON rt.oid = p.prorettype
        LEFT JOIN pg_class rc ON rc.oid = rt.typrelid
        LEFT JOIN pg_namespace rn ON rn.oid = rc.relnamespace
        WHERE n.nspname = ANY($1)
          AND p.prokind = 'f'
          AND rt.typname NOT IN ('trigger', 'event_trigger', 'internal', 'language_handler', 'fdw_handler')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')
        ORDER BY 1, 2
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
                entry.Cols.Add(new DbColumn(r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetBoolean(6),
                    r.IsDBNull(7) ? null : r.GetString(7)));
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

        var functions = new List<DbFunction>();
        await using (var cmd = Command(conn, FunctionsSql, schemas))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                functions.Add(ToFunction(new FunctionRow(
                    r.GetString(0), r.GetString(1), r.GetString(2)[0], r.GetBoolean(3),
                    r.GetString(4), r.GetString(5)[0],
                    r.GetString(6), r.GetString(7), r.GetString(8),
                    r.GetInt32(9),
                    r.GetFieldValue<string[]>(10), r.GetFieldValue<string[]>(11), r.GetFieldValue<string[]>(12),
                    r.GetFieldValue<string[]>(13), r.GetFieldValue<string[]>(14))));
            }
        }

        var tables = columns.Select(kv => new DbTable(
            kv.Key.Item1, kv.Key.Item2, kv.Value.IsView, kv.Value.Cols,
            primaryKeys.GetValueOrDefault(kv.Key) ?? []));

        return new SchemaSnapshot(tables, foreignKeys, DateTimeOffset.UtcNow, functions);
    }

    /// <summary>One row of <see cref="FunctionsSql"/>.</summary>
    public sealed record FunctionRow(
        string Schema, string Name, char Volatility, bool ReturnsSet,
        string ReturnType, char ReturnTypeType,
        string ReturnRelSchema, string ReturnRelName, string ReturnRelKind,
        int DefaultCount,
        string[] ArgNames, string[] ArgTypes, string[] ArgModes,
        string[] ReturnAttrNames, string[] ReturnAttrTypes);

    /// <summary>Turns the raw catalog row into a <see cref="DbFunction"/>. Public for unit tests.</summary>
    public static DbFunction ToFunction(FunctionRow row)
    {
        var inputs = new List<(string Name, string Type)>();
        var outputs = new List<DbColumn>();
        for (var i = 0; i < row.ArgTypes.Length; i++)
        {
            var mode = row.ArgModes.Length == 0 ? "i" : row.ArgModes[i];
            var name = i < row.ArgNames.Length ? row.ArgNames[i] : "";
            if (mode is "i" or "b" or "v") inputs.Add((name, row.ArgTypes[i]));
            if (mode is "o" or "b" or "t") outputs.Add(new DbColumn(name, row.ArgTypes[i], true, false));
        }

        // The last `DefaultCount` input arguments have defaults.
        var args = inputs
            .Select((a, i) => new DbFunctionArg(a.Name, a.Type, i >= inputs.Count - row.DefaultCount))
            .ToList();

        FunctionReturnKind kind;
        IReadOnlyList<DbColumn> columns = [];
        (string, string)? returnTable = null;

        if (row.ReturnType == "void")
        {
            kind = FunctionReturnKind.Void;
        }
        else if (row.ReturnTypeType == 'c')
        {
            // Composite: a table/view row type or a CREATE TYPE ... AS (...).
            kind = row.ReturnsSet ? FunctionReturnKind.SetOfRows : FunctionReturnKind.Row;
            columns = row.ReturnAttrNames.Zip(row.ReturnAttrTypes, (n, t) => new DbColumn(n, t, true, false)).ToList();
            if (row.ReturnRelKind is not ("c" or ""))
                returnTable = (row.ReturnRelSchema, row.ReturnRelName);
        }
        else if (outputs.Count > 0)
        {
            // OUT arguments or RETURNS TABLE(...). With a single output column Postgres reports its type as the
            // return type, but the client still gets objects ({"col": value}) for consistency.
            kind = row.ReturnsSet ? FunctionReturnKind.SetOfRows : FunctionReturnKind.Row;
            columns = outputs;
        }
        else
        {
            kind = row.ReturnsSet ? FunctionReturnKind.SetOfScalar : FunctionReturnKind.Scalar;
        }

        return new DbFunction(row.Schema, row.Name, args, row.ReturnType, kind, columns, returnTable, row.Volatility);
    }

    private static NpgsqlCommand Command(NpgsqlConnection conn, string sql, string[] schemas)
    {
        var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = schemas });
        return cmd;
    }
}
