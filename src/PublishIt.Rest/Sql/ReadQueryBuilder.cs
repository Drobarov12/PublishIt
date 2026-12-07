using System.Text;
using PublishIt.Rest.Query;
using PublishIt.Rest.Schema;

namespace PublishIt.Rest.Sql;

/// <summary>
/// SQL plus its parameters. Every value is sent as an untyped ("unknown") text parameter, so Postgres infers
/// the type from the column it is compared with. Identifiers never come from the URL directly: they are looked
/// up in the schema cache and then quoted.
/// </summary>
public sealed record BuiltSql(string Sql, IReadOnlyList<string> Parameters);

public sealed record BuiltRead(BuiltSql Main, BuiltSql? Count, int Offset, int Limit);

/// <summary>
/// What to read from instead of the table itself, e.g. a function call <c>"public"."f"(x := $1::int)</c>.
/// <see cref="Parameters"/> are numbered from $1 and come before the builder's own parameters.
/// </summary>
public sealed record SqlSource(string From, IReadOnlyList<string> Parameters);

/// <summary>Builds the SELECT for <c>GET /rest/v1/{table}</c>. See docs/05-rest-api.md, "SQL generation".</summary>
public sealed class ReadQueryBuilder
{
    public const int MaxEmbedDepth = 3;

    private readonly SchemaSnapshot _schema;
    private readonly List<string> _params;
    private int _aliasCounter;

    internal ReadQueryBuilder(SchemaSnapshot schema, IEnumerable<string>? initialParams = null)
    {
        _schema = schema;
        _params = [.. initialParams ?? []];
    }

    internal IReadOnlyList<string> Params => _params;

    /// <summary>JSON aggregate over the rows of <c>_r</c>: an array, or the first row for single-object requests.</summary>
    internal static string JsonAggregate(bool singleObject) => singleObject
        ? "(json_agg(_r) -> 0)::text"
        : "coalesce(json_agg(_r), '[]'::json)::text";

    public static BuiltRead Build(SchemaSnapshot schema, DbTable table, ReadRequest request, int maxRows,
        bool singleObject, bool withCount, SqlSource? source = null)
    {
        var limit = Math.Min(request.Limit ?? maxRows, maxRows);
        var from = source?.From ?? Qualified(table);

        // The WHERE clause is built twice (main + count) so each query has its own parameter list.
        BuiltSql? count = null;
        if (withCount)
        {
            var cb = new ReadQueryBuilder(schema, source?.Parameters);
            var where = cb.Where(table, "t0", request.Filters);
            count = new BuiltSql($"SELECT count(*) FROM {from} t0{where}", cb._params);
        }

        var b = new ReadQueryBuilder(schema, source?.Parameters);
        var projection = b.Projection(table, "t0", request.Select, depth: 0);
        var mainWhere = b.Where(table, "t0", request.Filters);
        var orderBy = Order(table, "t0", request.Order);
        var json = JsonAggregate(singleObject);

        var sql = new StringBuilder()
            .Append("SELECT ").Append(json).Append(", count(*) FROM (")
            .Append("SELECT ").Append(projection)
            .Append(" FROM ").Append(from).Append(" t0")
            .Append(mainWhere)
            .Append(orderBy)
            .Append(" LIMIT ").Append(limit)
            .Append(" OFFSET ").Append(request.Offset)
            .Append(") _r")
            .ToString();

        return new BuiltRead(new BuiltSql(sql, b._params), count, request.Offset, limit);
    }

    // ---------- projection & embeds ----------

    internal string Projection(DbTable table, string alias, IReadOnlyList<SelectItem> items, int depth)
    {
        var parts = new List<string>();
        foreach (var item in items)
        {
            if (item.IsStar)
                parts.Add($"{alias}.*");
            else if (item.IsEmbed)
                parts.Add(Embed(table, alias, item, depth));
            else
                parts.Add($"{alias}.{Quote(Column(table, item.Name).Name)} AS {Quote(item.OutputName)}");
        }
        return string.Join(", ", parts);
    }

    private string Embed(DbTable parent, string parentAlias, SelectItem item, int depth)
    {
        if (depth + 1 > MaxEmbedDepth)
            throw RestException.BadRequest($"Embedding is limited to {MaxEmbedDepth} levels");

        var (target, fk, manyToOne) = ResolveRelationship(parent, item);
        var childAlias = $"e{++_aliasCounter}";
        var rowAlias = $"_e{_aliasCounter}";
        var childProjection = Projection(target, childAlias, item.Children!, depth + 1);

        // many-to-one: child.to_cols = parent.from_cols ; one-to-many: child.from_cols = parent.to_cols
        var join = manyToOne
            ? fk.ToColumns.Zip(fk.FromColumns, (c, p) => $"{childAlias}.{Quote(c)} = {parentAlias}.{Quote(p)}")
            : fk.FromColumns.Zip(fk.ToColumns, (c, p) => $"{childAlias}.{Quote(c)} = {parentAlias}.{Quote(p)}");

        var inner = $"SELECT {childProjection} FROM {Qualified(target)} {childAlias} WHERE {string.Join(" AND ", join)}";
        var aggregate = manyToOne
            ? $"row_to_json({rowAlias})"
            : $"coalesce(json_agg({rowAlias}), '[]'::json)";
        return $"(SELECT {aggregate} FROM ({inner}) {rowAlias}) AS {Quote(item.OutputName)}";
    }

    /// <summary>
    /// Finds the foreign key that links <paramref name="parent"/> to the embedded table. The embedded table is looked
    /// up in the parent's schema. With several candidate FKs, the client must pick one with <c>table!fk_name(...)</c>.
    /// </summary>
    private (DbTable Target, DbForeignKey Fk, bool ManyToOne) ResolveRelationship(DbTable parent, SelectItem item)
    {
        var target = _schema.FindTable(parent.Schema, item.Name)
            ?? throw RestException.BadRequest($"Could not find the table '{item.Name}' to embed in '{parent.Name}'");

        var candidates = new List<(DbForeignKey Fk, bool ManyToOne)>();
        foreach (var fk in _schema.ForeignKeys)
        {
            if (fk.FromSchema == parent.Schema && fk.FromTable == parent.Name &&
                fk.ToSchema == target.Schema && fk.ToTable == target.Name)
                candidates.Add((fk, true));
            // A self-referencing FK matches the branch above, so it always resolves as many-to-one.
            else if (fk.FromSchema == target.Schema && fk.FromTable == target.Name &&
                     fk.ToSchema == parent.Schema && fk.ToTable == parent.Name)
                candidates.Add((fk, false));
        }

        if (item.Hint is not null)
            candidates = candidates.Where(c => c.Fk.Name == item.Hint).ToList();

        return candidates.Count switch
        {
            1 => (target, candidates[0].Fk, candidates[0].ManyToOne),
            0 => throw RestException.BadRequest(
                $"Could not find a relationship between '{parent.Name}' and '{item.Name}'" +
                (item.Hint is null ? "" : $" using foreign key '{item.Hint}'"),
                hint: "Embedding needs a foreign key between the two tables."),
            _ => throw new RestException(400, "PI-REST-300",
                $"More than one relationship found between '{parent.Name}' and '{item.Name}'",
                details: string.Join(", ", candidates.Select(c => c.Fk.Name)),
                hint: $"Pick one with {item.Name}!<foreign_key_name>(...)"),
        };
    }

    // ---------- filters ----------

    internal string Where(DbTable table, string alias, IReadOnlyList<FilterNode> filters)
    {
        if (filters.Count == 0) return "";
        return " WHERE " + string.Join(" AND ", filters.Select(f => Filter(table, alias, f)));
    }

    private string Filter(DbTable table, string alias, FilterNode node) => node switch
    {
        ConditionNode c => Condition(table, alias, c),
        LogicNode l => Logic(table, alias, l),
        _ => throw new InvalidOperationException("Unknown filter node"),
    };

    private string Logic(DbTable table, string alias, LogicNode node)
    {
        if (node.Children.Count == 0) throw RestException.BadRequest("Empty logic group");
        var joined = "(" + string.Join(node.IsOr ? " OR " : " AND ",
            node.Children.Select(c => Filter(table, alias, c))) + ")";
        return node.Negated ? $"NOT {joined}" : joined;
    }

    private string Condition(DbTable table, string alias, ConditionNode c)
    {
        var col = $"{alias}.{Quote(Column(table, c.Column).Name)}";
        var expr = c.Operator switch
        {
            "eq" => $"{col} = {P(c.Value)}",
            "neq" => $"{col} <> {P(c.Value)}",
            "gt" => $"{col} > {P(c.Value)}",
            "gte" => $"{col} >= {P(c.Value)}",
            "lt" => $"{col} < {P(c.Value)}",
            "lte" => $"{col} <= {P(c.Value)}",
            "like" => $"{col} LIKE {P(c.Value.Replace('*', '%'))}",
            "ilike" => $"{col} ILIKE {P(c.Value.Replace('*', '%'))}",
            "cs" => $"{col} @> {P(c.Value)}",
            "cd" => $"{col} <@ {P(c.Value)}",
            "is" => $"{col} IS {IsValue(c)}",
            "in" => In(col, c.Value),
            _ => throw RestException.BadRequest($"Unknown operator '{c.Operator}'"),
        };
        return c.Negated ? $"NOT ({expr})" : expr;
    }

    private string In(string col, string value)
    {
        var values = RequestParser.ParseInList(value);
        return values.Count == 0 ? "false" : $"{col} IN ({string.Join(", ", values.Select(P))})";
    }

    private static string IsValue(ConditionNode c) => c.Value.ToLowerInvariant() switch
    {
        "null" => "NULL",
        "true" => "TRUE",
        "false" => "FALSE",
        "unknown" => "UNKNOWN",
        _ => throw RestException.BadRequest($"'is' only accepts null, true, false or unknown, got '{c.Value}'"),
    };

    // ---------- order ----------

    private static string Order(DbTable table, string alias, IReadOnlyList<OrderTerm> terms)
    {
        if (terms.Count == 0) return "";
        return " ORDER BY " + string.Join(", ", terms.Select(t =>
            $"{alias}.{Quote(Column(table, t.Column).Name)}" +
            (t.Descending ? " DESC" : " ASC") +
            (t.NullsFirst switch { true => " NULLS FIRST", false => " NULLS LAST", null => "" })));
    }

    // ---------- helpers ----------

    internal string P(string value)
    {
        _params.Add(value);
        return "$" + _params.Count;
    }

    internal static DbColumn Column(DbTable table, string name) =>
        table.FindColumn(name) ?? throw RestException.BadRequest(
            $"Column '{name}' does not exist in '{table.Name}'",
            hint: $"Available columns: {string.Join(", ", table.Columns.Select(c => c.Name))}");

    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public static string Qualified(DbTable table) => $"{Quote(table.Schema)}.{Quote(table.Name)}";
}
