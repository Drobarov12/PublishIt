namespace PublishIt.Rest.Schema;

/// <param name="DefaultSql">
/// The column default as SQL, read from pg_catalog (so it is trusted). Used for keys that some rows of a bulk insert
/// leave out. Identity columns get <c>nextval(...)</c> of their sequence.
/// </param>
public sealed record DbColumn(string Name, string DataType, bool IsNullable, bool HasDefault, string? DefaultSql = null);

/// <summary>A foreign key from (FromSchema.FromTable).FromColumns to (ToSchema.ToTable).ToColumns.</summary>
public sealed record DbForeignKey(
    string Name,
    string FromSchema, string FromTable, IReadOnlyList<string> FromColumns,
    string ToSchema, string ToTable, IReadOnlyList<string> ToColumns);

public sealed record DbTable(
    string Schema,
    string Name,
    bool IsView,
    IReadOnlyList<DbColumn> Columns,
    IReadOnlyList<string> PrimaryKey)
{
    private readonly Dictionary<string, DbColumn> _byName = Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);

    public DbColumn? FindColumn(string name) => _byName.GetValueOrDefault(name);
}

/// <summary>An input argument of a function. <see cref="Name"/> is empty for unnamed arguments.</summary>
public sealed record DbFunctionArg(string Name, string DataType, bool HasDefault);

public enum FunctionReturnKind
{
    /// <summary><c>RETURNS void</c></summary>
    Void,
    /// <summary>One scalar value (also <c>RETURNS record</c> without OUT arguments).</summary>
    Scalar,
    /// <summary><c>RETURNS SETOF scalar</c></summary>
    SetOfScalar,
    /// <summary>One row: a composite type, a table row type, or OUT arguments.</summary>
    Row,
    /// <summary><c>RETURNS SETOF table</c>, <c>RETURNS TABLE(...)</c>, <c>SETOF composite</c>.</summary>
    SetOfRows,
}

/// <summary>
/// A function in an exposed schema, callable through <c>/rest/v1/rpc/{name}</c>.
/// <see cref="ReturnColumns"/> is set for <see cref="FunctionReturnKind.Row"/> and <see cref="FunctionReturnKind.SetOfRows"/>.
/// <see cref="ReturnTable"/> is set when the function returns the row type of an exposed table, which enables embeds.
/// </summary>
public sealed record DbFunction(
    string Schema,
    string Name,
    IReadOnlyList<DbFunctionArg> Args,
    string ReturnType,
    FunctionReturnKind ReturnKind,
    IReadOnlyList<DbColumn> ReturnColumns,
    (string Schema, string Name)? ReturnTable,
    char Volatility)
{
    public bool IsReadOnly => Volatility is 's' or 'i';

    /// <summary>A single unnamed json/jsonb argument receives the whole request body.</summary>
    public bool TakesWholeBody =>
        Args.Count == 1 && Args[0].Name.Length == 0 && Args[0].DataType is "json" or "jsonb";
}

/// <summary>An immutable snapshot of the exposed schemas. Swapped as a whole on reload.</summary>
public sealed class SchemaSnapshot
{
    private readonly Dictionary<(string, string), DbTable> _tables;
    private readonly ILookup<(string, string), DbFunction> _functions;

    public SchemaSnapshot(IEnumerable<DbTable> tables, IEnumerable<DbForeignKey> foreignKeys, DateTimeOffset loadedAt,
        IEnumerable<DbFunction>? functions = null)
    {
        _tables = tables.ToDictionary(t => (t.Schema, t.Name));
        ForeignKeys = foreignKeys.ToList();
        Functions = (functions ?? []).ToList();
        _functions = Functions.ToLookup(f => (f.Schema, f.Name));
        LoadedAt = loadedAt;
    }

    public IReadOnlyList<DbForeignKey> ForeignKeys { get; }
    public IReadOnlyList<DbFunction> Functions { get; }
    public DateTimeOffset LoadedAt { get; }
    public IEnumerable<DbTable> Tables => _tables.Values;

    public DbTable? FindTable(string schema, string name) => _tables.GetValueOrDefault((schema, name));

    /// <summary>All overloads with this name.</summary>
    public IReadOnlyList<DbFunction> FindFunctions(string schema, string name) => _functions[(schema, name)].ToList();
}
