using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PublishIt.Realtime;

/// <summary>
/// A Postgres Changes filter on one column: <c>room_id=eq.5</c>, <c>status=in.(open,closed)</c>.
/// Operators: eq, neq, lt, lte, gt, gte, in. Evaluated in memory on the decoded row.
/// </summary>
public sealed partial record ChangeFilter(string Column, string Operator, IReadOnlyList<string> Values)
{
    [GeneratedRegex(@"^(?<col>[^=]+)=(?<op>eq|neq|lt|lte|gt|gte|in)\.(?<val>.*)$")]
    private static partial Regex Pattern();

    public static ChangeFilter Parse(string text)
    {
        var m = Pattern().Match(text);
        if (!m.Success)
            throw new RealtimeException("PI-RT-400", $"Invalid filter '{text}'",
                "Use column=op.value with op one of eq, neq, lt, lte, gt, gte, in, e.g. room_id=eq.5 or status=in.(a,b)");

        var op = m.Groups["op"].Value;
        var value = m.Groups["val"].Value;
        IReadOnlyList<string> values = [value];
        if (op == "in")
        {
            if (!(value.StartsWith('(') && value.EndsWith(')')))
                throw new RealtimeException("PI-RT-400", "'in' values must be wrapped in parentheses, e.g. in.(1,2)");
            values = value[1..^1].Split(',', StringSplitOptions.TrimEntries)
                .Select(v => v.Length >= 2 && v[0] == '"' && v[^1] == '"' ? v[1..^1] : v).ToList();
        }
        return new ChangeFilter(m.Groups["col"].Value.Trim(), op, values);
    }

    /// <summary>
    /// True if <paramref name="row"/> matches. A missing column or SQL NULL never matches (like SQL comparisons),
    /// except that it does not hide a DELETE whose old row lacks the column (see <paramref name="missingMatches"/>).
    /// </summary>
    public bool Matches(JsonObject row, bool missingMatches = false)
    {
        if (!row.TryGetPropertyValue(Column, out var node)) return missingMatches;
        if (node is not JsonValue value) return false;

        var cmp = Operator == "in" ? 0 : Compare(value, Values[0]);
        return Operator switch
        {
            "eq" => cmp == 0,
            "neq" => cmp is not null and not 0,
            "lt" => cmp < 0,
            "lte" => cmp <= 0,
            "gt" => cmp > 0,
            "gte" => cmp >= 0,
            "in" => Values.Any(v => Compare(value, v) == 0),
            _ => false,
        };
    }

    /// <summary>Compares a row value with the filter text: numerically for numbers, otherwise as text.</summary>
    private static int? Compare(JsonValue value, string filter)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.Number:
                // Read through the JSON text so both element-backed and CLR-backed values work.
                return decimal.TryParse(filter, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)
                       && decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                    ? v.CompareTo(f)
                    : null;
            case JsonValueKind.True:
            case JsonValueKind.False:
                return bool.TryParse(filter, out var b) ? value.GetValue<bool>().CompareTo(b) : null;
            case JsonValueKind.String:
                return string.CompareOrdinal(value.GetValue<string>(), filter);
            default:
                return null;
        }
    }
}

/// <summary>A protocol error that becomes an <c>ack</c> with <c>ok: false</c> or an <c>error</c> message.</summary>
public sealed class RealtimeException(string code, string message, string? hint = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? Hint { get; } = hint;
}
