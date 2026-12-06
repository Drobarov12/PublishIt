namespace PublishIt.Rest.Schema;

public sealed record DbColumn(string Name, string DataType, bool IsNullable, bool HasDefault);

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

/// <summary>An immutable snapshot of the exposed schemas. Swapped as a whole on reload.</summary>
public sealed class SchemaSnapshot
{
    private readonly Dictionary<(string, string), DbTable> _tables;

    public SchemaSnapshot(IEnumerable<DbTable> tables, IEnumerable<DbForeignKey> foreignKeys, DateTimeOffset loadedAt)
    {
        _tables = tables.ToDictionary(t => (t.Schema, t.Name));
        ForeignKeys = foreignKeys.ToList();
        LoadedAt = loadedAt;
    }

    public IReadOnlyList<DbForeignKey> ForeignKeys { get; }
    public DateTimeOffset LoadedAt { get; }
    public IEnumerable<DbTable> Tables => _tables.Values;

    public DbTable? FindTable(string schema, string name) => _tables.GetValueOrDefault((schema, name));
}
