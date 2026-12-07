using System.Diagnostics;
using Npgsql;

namespace PublishIt.Studio.Meta;

/// <summary>
/// Runs SQL from the Studio SQL editor as the admin role on its own unpooled connection (so SET, temp tables or an
/// unfinished transaction never leak into other requests). Every value is returned as text, exactly as psql shows it.
/// </summary>
public static class SqlRunner
{
    public const int MaxRowsPerResult = 1000;
    public const int MaxQueryLength = 1_000_000;
    public const string StatementTimeout = "60s";

    public sealed record Column(string Name, string Type);
    public sealed record ResultSet(IReadOnlyList<Column> Columns, IReadOnlyList<string?[]> Rows, int RowCount, bool Truncated);
    /// <param name="RowsAffected">Rows inserted, updated or deleted by all statements together (-1 if none of those ran).</param>
    public sealed record Result(IReadOnlyList<ResultSet> ResultSets, long RowsAffected, long DurationMs);

    public static async Task<Result> RunAsync(string connectionString, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) throw MetaException.BadRequest("'query' is required");
        if (query.Length > MaxQueryLength) throw MetaException.BadRequest($"Query longer than {MaxQueryLength} characters");

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using (var set = new NpgsqlCommand($"SET statement_timeout = '{StatementTimeout}'", conn))
            await set.ExecuteNonQueryAsync(ct);

        var watch = Stopwatch.StartNew();
        await using var cmd = new NpgsqlCommand(query, conn) { AllResultTypesAreUnknown = true, CommandTimeout = 120 };
        var sets = new List<ResultSet>();
        long rowsAffected;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            do
            {
                if (reader.FieldCount == 0) continue;
                var columns = Enumerable.Range(0, reader.FieldCount)
                    .Select(i => new Column(reader.GetName(i), reader.GetDataTypeName(i))).ToList();
                var rows = new List<string?[]>();
                var count = 0;
                while (await reader.ReadAsync(ct))
                {
                    count++;
                    if (rows.Count >= MaxRowsPerResult) continue; // keep counting, stop collecting
                    var row = new string?[reader.FieldCount];
                    for (var i = 0; i < row.Length; i++)
                        row[i] = reader.IsDBNull(i) ? null : reader.GetString(i);
                    rows.Add(row);
                }
                sets.Add(new ResultSet(columns, rows, count, count > rows.Count));
            } while (await reader.NextResultAsync(ct));

            rowsAffected = reader.RecordsAffected;
        }
        return new Result(sets, rowsAffected, watch.ElapsedMilliseconds);
    }
}
