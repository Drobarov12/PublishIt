namespace PublishIt.Rest.Query;

/// <summary>
/// One item of <c>?select=</c>: a column (<c>title</c>, <c>name:title</c>), <c>*</c>, or an embedded relation
/// (<c>author:profiles(id,username)</c>, <c>profiles!fk_name(*)</c>).
/// </summary>
public sealed record SelectItem(string Name, string? Alias = null, IReadOnlyList<SelectItem>? Children = null,
    string? Hint = null)
{
    public bool IsStar => Name == "*";
    public bool IsEmbed => Children is not null;
    public string OutputName => Alias ?? Name;
}

public abstract record FilterNode;

/// <summary><c>column=[not.]op.value</c></summary>
public sealed record ConditionNode(string Column, string Operator, bool Negated, string Value) : FilterNode;

/// <summary><c>or=(...)</c>, <c>and=(...)</c>, <c>not.or=(...)</c>, and nested groups.</summary>
public sealed record LogicNode(bool IsOr, bool Negated, IReadOnlyList<FilterNode> Children) : FilterNode;

public sealed record OrderTerm(string Column, bool Descending = false, bool? NullsFirst = null);

public sealed record ReadRequest(
    IReadOnlyList<SelectItem> Select,
    IReadOnlyList<FilterNode> Filters,
    IReadOnlyList<OrderTerm> Order,
    int? Limit,
    int Offset);

/// <summary>A client error in the request (bad syntax, unknown column, ...). Becomes a 4xx response.</summary>
public sealed class RestException(int status, string code, string message, string? details = null, string? hint = null)
    : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Details { get; } = details;
    public string? Hint { get; } = hint;

    public static RestException BadRequest(string message, string? details = null, string? hint = null) =>
        new(400, "PI-REST-400", message, details, hint);
}
