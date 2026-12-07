using PublishIt.Rest.Query;
using PublishIt.Rest.Schema;
using static PublishIt.Rest.Sql.ReadQueryBuilder;

namespace PublishIt.Rest.Sql;

/// <summary>
/// The SQL of a write. With <see cref="Returning"/> the statement yields one row (json body, row count) like a read;
/// without it the statement has no result and the affected row count comes from the command.
/// </summary>
public sealed record BuiltWrite(BuiltSql Sql, bool Returning);

/// <summary>
/// Builds INSERT (and upsert), UPDATE and DELETE for <c>/rest/v1/{table}</c>. See docs/05-rest-api.md.
/// The body goes in as one JSON parameter and Postgres casts it with <c>json_populate_recordset</c>, so column types
/// are handled by Postgres itself.
/// </summary>
public static class WriteQueryBuilder
{
    /// <param name="returning">Select list for <c>Prefer: return=representation</c>, or null for return=minimal.</param>
    /// <param name="onConflict">Conflict columns for upserts; defaults to the primary key.</param>
    public static BuiltWrite Insert(SchemaSnapshot schema, DbTable table, WritePayload payload,
        UpsertMode upsert, IReadOnlyList<string>? onConflict, IReadOnlyList<SelectItem>? returning, bool singleObject)
    {
        var b = new ReadQueryBuilder(schema);
        // Validates every key against the schema cache; from here on only cached names are used.
        var columns = payload.Columns.Select(c => Column(table, c).Name).ToList();
        var conflict = upsert == UpsertMode.None ? "" : OnConflict(table, columns, upsert, onConflict);

        string write;
        if (columns.Count == 0)
        {
            if (payload.RowCount > 1)
                throw RestException.BadRequest("Every object in a bulk insert is empty",
                    hint: "Send at least one column, or insert the rows one by one to use only defaults.");
            write = $"INSERT INTO {Qualified(table)} AS t0 DEFAULT VALUES{conflict}";
        }
        else
        {
            var columnList = string.Join(", ", columns.Select(Quote));
            // Keys that some rows leave out get the column default in those rows (D-016).
            var defaulted = columns
                .Where(c => payload.PartialColumns.Contains(c) && table.FindColumn(c)!.DefaultSql is not null)
                .ToHashSet(StringComparer.Ordinal);

            if (defaulted.Count == 0)
            {
                var values = string.Join(", ", columns.Select(c => "_p." + Quote(c)));
                write = $"INSERT INTO {Qualified(table)} AS t0 ({columnList}) " +
                        $"SELECT {values} FROM json_populate_recordset(NULL::{Qualified(table)}, {b.P(payload.RowsJson)}::json) _p" +
                        conflict;
            }
            else
            {
                var values = string.Join(", ", columns.Select(c => defaulted.Contains(c)
                    ? $"CASE WHEN _j.j ? {Literal(c)} THEN _p.{Quote(c)} ELSE ({table.FindColumn(c)!.DefaultSql}) END"
                    : "_p." + Quote(c)));
                write = $"INSERT INTO {Qualified(table)} AS t0 ({columnList}) " +
                        $"SELECT {values} FROM jsonb_array_elements({b.P(payload.RowsJson)}::jsonb) WITH ORDINALITY _j(j, n), " +
                        $"LATERAL jsonb_populate_record(NULL::{Qualified(table)}, _j.j) _p ORDER BY _j.n" +
                        conflict;
            }
        }

        return Finish(b, table, write, returning, singleObject);
    }

    public static BuiltWrite Update(SchemaSnapshot schema, DbTable table, WritePayload payload,
        IReadOnlyList<FilterNode> filters, bool allowUnfiltered, IReadOnlyList<SelectItem>? returning, bool singleObject)
    {
        RequireFilters(filters, allowUnfiltered, "PATCH");
        if (payload.Columns.Count == 0)
            throw RestException.BadRequest("Nothing to update: the JSON object has no columns");

        var b = new ReadQueryBuilder(schema);
        var set = string.Join(", ", payload.Columns.Select(c =>
        {
            var q = Quote(Column(table, c).Name);
            return $"{q} = _p.{q}";
        }));
        var from = $"json_populate_recordset(NULL::{Qualified(table)}, {b.P(payload.RowsJson)}::json) _p";
        var where = b.Where(table, "t0", filters);
        var write = $"UPDATE {Qualified(table)} AS t0 SET {set} FROM {from}{where}";

        return Finish(b, table, write, returning, singleObject);
    }

    public static BuiltWrite Delete(SchemaSnapshot schema, DbTable table, IReadOnlyList<FilterNode> filters,
        bool allowUnfiltered, IReadOnlyList<SelectItem>? returning, bool singleObject)
    {
        RequireFilters(filters, allowUnfiltered, "DELETE");
        var b = new ReadQueryBuilder(schema);
        var where = b.Where(table, "t0", filters);
        return Finish(b, table, $"DELETE FROM {Qualified(table)} AS t0{where}", returning, singleObject);
    }

    private static string OnConflict(DbTable table, IReadOnlyList<string> columns, UpsertMode upsert,
        IReadOnlyList<string>? onConflict)
    {
        var target = onConflict is { Count: > 0 }
            ? onConflict.Select(c => Column(table, c).Name).ToList()
            : table.PrimaryKey.ToList();
        if (target.Count == 0)
            throw RestException.BadRequest($"'{table.Name}' has no primary key, so an upsert needs on_conflict",
                hint: "Add ?on_conflict=column (a column with a unique constraint).");

        var targetList = string.Join(", ", target.Select(Quote));
        var updates = columns.Where(c => !target.Contains(c)).ToList();
        if (upsert == UpsertMode.Ignore || updates.Count == 0)
            return $" ON CONFLICT ({targetList}) DO NOTHING";

        return $" ON CONFLICT ({targetList}) DO UPDATE SET " +
               string.Join(", ", updates.Select(c => $"{Quote(c)} = EXCLUDED.{Quote(c)}"));
    }

    /// <summary>A SQL string literal. Only used for column names that come from the schema cache.</summary>
    private static string Literal(string value) => "'" + value.Replace("'", "''") + "'";

    private static void RequireFilters(IReadOnlyList<FilterNode> filters, bool allowUnfiltered, string method)
    {
        if (filters.Count == 0 && !allowUnfiltered)
            throw RestException.BadRequest($"{method} without filters would change every row of the table",
                hint: "Add a filter such as ?id=eq.1. Only the service_role key may change all rows at once.");
    }

    private static BuiltWrite Finish(ReadQueryBuilder b, DbTable table, string write,
        IReadOnlyList<SelectItem>? returning, bool singleObject)
    {
        if (returning is null)
            return new BuiltWrite(new BuiltSql(write, b.Params), Returning: false);

        var projection = b.Projection(table, "t0", returning, depth: 0);
        var sql = $"WITH _w AS ({write} RETURNING t0.*) " +
                  $"SELECT {JsonAggregate(singleObject)}, count(*) FROM (SELECT {projection} FROM _w t0) _r";
        return new BuiltWrite(new BuiltSql(sql, b.Params), Returning: true);
    }
}
