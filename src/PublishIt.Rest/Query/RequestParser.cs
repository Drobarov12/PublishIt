using System.Text;

namespace PublishIt.Rest.Query;

/// <summary>
/// Parses the PostgREST-inspired URL grammar (docs/05-rest-api.md) into a <see cref="ReadRequest"/>.
/// The parser only checks syntax. Whether tables and columns exist is checked by the SQL builder.
/// </summary>
public static class RequestParser
{
    public static readonly HashSet<string> Operators =
        ["eq", "neq", "gt", "gte", "lt", "lte", "like", "ilike", "is", "in", "cs", "cd"];

    /// <summary>Query parameters that are not column filters.</summary>
    public static readonly HashSet<string> ReservedParams =
        ["select", "order", "limit", "offset", "on_conflict", "columns", "apikey"];

    private static readonly string[] LogicKeys = ["or", "and", "not.or", "not.and"];

    public static ReadRequest ParseRead(IEnumerable<KeyValuePair<string, string?>> query, string? rangeHeader = null)
    {
        IReadOnlyList<SelectItem> select = [new SelectItem("*")];
        var filters = new List<FilterNode>();
        IReadOnlyList<OrderTerm> order = [];
        int? limit = null;
        var offset = 0;

        foreach (var (key, rawValue) in query)
        {
            var value = rawValue ?? "";
            switch (key)
            {
                case "select":
                    select = ParseSelect(value);
                    break;
                case "order":
                    order = ParseOrder(value);
                    break;
                case "limit":
                    limit = ParseNonNegativeInt("limit", value);
                    break;
                case "offset":
                    offset = ParseNonNegativeInt("offset", value);
                    break;
                case var k when ReservedParams.Contains(k):
                    break;
                case var k when LogicKeys.Contains(k):
                    filters.Add(ParseLogicGroup(k, value));
                    break;
                default:
                    filters.Add(ParseCondition(key, value));
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(rangeHeader))
        {
            var (from, to) = ParseRange(rangeHeader);
            offset = from;
            if (to is { } t) limit = Math.Min(limit ?? int.MaxValue, t - from + 1);
        }

        return new ReadRequest(select, filters, order, limit, offset);
    }

    // ---------- select ----------

    public static IReadOnlyList<SelectItem> ParseSelect(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [new SelectItem("*")];
        return SplitTopLevel(value, ',').Select(ParseSelectItem).ToList();
    }

    private static SelectItem ParseSelectItem(string raw)
    {
        var item = raw.Trim();
        if (item.Length == 0) throw RestException.BadRequest("Empty item in 'select'");

        IReadOnlyList<SelectItem>? children = null;
        var paren = item.IndexOf('(');
        if (paren >= 0)
        {
            if (!item.EndsWith(')'))
                throw RestException.BadRequest($"Unbalanced parentheses in select item '{item}'");
            children = ParseSelect(item[(paren + 1)..^1]);
            item = item[..paren].Trim();
        }

        string? alias = null;
        var colon = item.IndexOf(':');
        if (colon >= 0)
        {
            if (item.Contains("::"))
                throw RestException.BadRequest("Casts ('::') in select are not supported yet", hint: "See docs/05-rest-api.md");
            alias = item[..colon].Trim();
            item = item[(colon + 1)..].Trim();
            if (alias.Length == 0) throw RestException.BadRequest($"Empty alias in select item '{raw.Trim()}'");
        }

        string? hint = null;
        var bang = item.IndexOf('!');
        if (bang >= 0)
        {
            hint = item[(bang + 1)..].Trim();
            item = item[..bang].Trim();
            if (children is null) throw RestException.BadRequest($"'!' hints are only allowed on embedded relations: '{raw.Trim()}'");
        }

        if (item.Length == 0) throw RestException.BadRequest($"Missing name in select item '{raw.Trim()}'");
        if (item == "*" && (alias is not null || children is not null))
            throw RestException.BadRequest("'*' cannot have an alias or children");
        if (item.Contains("->"))
            throw RestException.BadRequest("JSON paths in select are not supported yet", hint: "See docs/05-rest-api.md");

        return new SelectItem(item, alias, children, hint);
    }

    // ---------- filters ----------

    public static ConditionNode ParseCondition(string column, string value)
    {
        if (string.IsNullOrWhiteSpace(column)) throw RestException.BadRequest("Empty filter column");
        if (column.Contains('.'))
            throw RestException.BadRequest($"Filtering on embedded resources ('{column}') is not supported yet");

        var negated = false;
        if (value.StartsWith("not.", StringComparison.Ordinal))
        {
            negated = true;
            value = value[4..];
        }

        var dot = value.IndexOf('.');
        if (dot <= 0)
            throw RestException.BadRequest($"Invalid filter '{column}={value}'",
                hint: "Filters look like column=operator.value, e.g. age=gte.18");

        var op = value[..dot];
        if (!Operators.Contains(op))
            throw RestException.BadRequest($"Unknown operator '{op}' in filter on '{column}'",
                hint: "Supported: " + string.Join(", ", Operators));

        return new ConditionNode(column, op, negated, value[(dot + 1)..]);
    }

    private static LogicNode ParseLogicGroup(string key, string value)
    {
        var negated = key.StartsWith("not.", StringComparison.Ordinal);
        var isOr = key.EndsWith("or", StringComparison.Ordinal);
        if (!(value.StartsWith('(') && value.EndsWith(')')))
            throw RestException.BadRequest($"'{key}' must be wrapped in parentheses, e.g. {key}=(a.eq.1,b.eq.2)");
        return new LogicNode(isOr, negated, ParseLogicChildren(value[1..^1]));
    }

    private static List<FilterNode> ParseLogicChildren(string inner)
    {
        var result = new List<FilterNode>();
        foreach (var raw in SplitTopLevel(inner, ','))
        {
            var part = raw.Trim();
            if (part.Length == 0) throw RestException.BadRequest("Empty condition in logic group");

            var nested = LogicKeys.FirstOrDefault(k => part.StartsWith(k + "(", StringComparison.Ordinal));
            if (nested is not null)
            {
                result.Add(ParseLogicGroup(nested, part[nested.Length..]));
                continue;
            }

            var dot = part.IndexOf('.');
            if (dot <= 0) throw RestException.BadRequest($"Invalid condition '{part}' in logic group");
            var condition = ParseCondition(part[..dot], part[(dot + 1)..]);
            result.Add(condition with { Value = condition.Operator == "in" ? condition.Value : Unquote(condition.Value) });
        }
        return result;
    }

    /// <summary>Parses the value of an <c>in</c> filter: <c>(1,2,"a,b")</c>.</summary>
    public static IReadOnlyList<string> ParseInList(string value)
    {
        if (!(value.StartsWith('(') && value.EndsWith(')')))
            throw RestException.BadRequest($"'in' values must be wrapped in parentheses, e.g. in.(1,2,3), got '{value}'");
        var inner = value[1..^1];
        if (inner.Trim().Length == 0) return [];
        return SplitTopLevel(inner, ',').Select(v => Unquote(v.Trim())).ToList();
    }

    // ---------- order / paging ----------

    public static IReadOnlyList<OrderTerm> ParseOrder(string value)
    {
        var terms = new List<OrderTerm>();
        foreach (var raw in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0) throw RestException.BadRequest("Empty term in 'order'");
            var parts = raw.Split('.');
            var term = new OrderTerm(parts[0]);
            foreach (var modifier in parts.Skip(1))
            {
                term = modifier switch
                {
                    "asc" => term with { Descending = false },
                    "desc" => term with { Descending = true },
                    "nullsfirst" => term with { NullsFirst = true },
                    "nullslast" => term with { NullsFirst = false },
                    _ => throw RestException.BadRequest($"Unknown order modifier '{modifier}' in '{raw}'",
                        hint: "Use asc, desc, nullsfirst or nullslast"),
                };
            }
            terms.Add(term);
        }
        return terms;
    }

    /// <summary>Parses a <c>Range: 0-9</c> header (also accepts <c>items=0-9</c> and open-ended <c>10-</c>).</summary>
    public static (int From, int? To) ParseRange(string header)
    {
        var value = header.Trim();
        if (value.StartsWith("items=", StringComparison.OrdinalIgnoreCase)) value = value[6..];
        var dash = value.IndexOf('-');
        if (dash <= 0 || !int.TryParse(value[..dash], out var from) || from < 0)
            throw new RestException(416, "PI-REST-416", $"Invalid Range header '{header}'", hint: "Use e.g. Range: 0-9");
        var toText = value[(dash + 1)..];
        if (toText.Length == 0) return (from, null);
        if (!int.TryParse(toText, out var to) || to < from)
            throw new RestException(416, "PI-REST-416", $"Invalid Range header '{header}'", hint: "Use e.g. Range: 0-9");
        return (from, to);
    }

    private static int ParseNonNegativeInt(string name, string value) =>
        int.TryParse(value, out var n) && n >= 0
            ? n
            : throw RestException.BadRequest($"'{name}' must be a non-negative integer, got '{value}'");

    // ---------- helpers ----------

    /// <summary>Splits on <paramref name="separator"/>, ignoring separators inside parentheses or double quotes.</summary>
    public static List<string> SplitTopLevel(string s, char separator)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        var inQuotes = false;

        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (inQuotes)
            {
                current.Append(c);
                if (c == '\\' && i + 1 < s.Length) current.Append(s[++i]);
                else if (c == '"') inQuotes = false;
                continue;
            }
            switch (c)
            {
                case '"': inQuotes = true; current.Append(c); break;
                case '(': depth++; current.Append(c); break;
                case ')':
                    depth--;
                    if (depth < 0) throw RestException.BadRequest($"Unbalanced parentheses in '{s}'");
                    current.Append(c);
                    break;
                default:
                    if (c == separator && depth == 0)
                    {
                        parts.Add(current.ToString());
                        current.Clear();
                    }
                    else current.Append(c);
                    break;
            }
        }
        if (inQuotes) throw RestException.BadRequest($"Unterminated quote in '{s}'");
        if (depth != 0) throw RestException.BadRequest($"Unbalanced parentheses in '{s}'");
        parts.Add(current.ToString());
        return parts;
    }

    /// <summary>Removes surrounding double quotes and unescapes <c>\"</c> and <c>\\</c>.</summary>
    public static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"') return value;
        var sb = new StringBuilder();
        for (var i = 1; i < value.Length - 1; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length - 1) i++;
            sb.Append(value[i]);
        }
        return sb.ToString();
    }
}
