using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PublishIt.Realtime;

/// <summary>
/// Turns Postgres text-format values from the replication stream into JSON, so change events look like REST
/// responses: numbers as numbers, booleans as booleans, json/jsonb as JSON, 1-D arrays as JSON arrays and
/// timestamps in ISO 8601. Anything else stays a string.
/// </summary>
public static class PgValueConverter
{
    // Type OIDs from pg_type (stable across Postgres versions).
    private const uint Bool = 16, Int8 = 20, Int2 = 21, Int4 = 23, Oid = 26, Json = 114, Float4 = 700, Float8 = 701,
        Timestamp = 1114, TimestampTz = 1184, Numeric = 1700, Jsonb = 3802;

    private static readonly Dictionary<uint, uint> ArrayElementTypes = new()
    {
        [1000] = Bool, [1005] = Int2, [1007] = Int4, [1016] = Int8, [1021] = Float4, [1022] = Float8,
        [1231] = Numeric, [199] = Json, [3807] = Jsonb, [1115] = Timestamp, [1185] = TimestampTz,
        [1009] = 25 /* text */, [1015] = 1043 /* varchar */, [2951] = 2950 /* uuid */, [1182] = 1082 /* date */,
    };

    public static JsonNode? Convert(uint typeOid, string? text)
    {
        if (text is null) return null;
        switch (typeOid)
        {
            case Bool:
                return JsonValue.Create(text == "t");
            case Int2 or Int4 or Int8 or Oid:
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)
                    ? JsonValue.Create(l) : JsonValue.Create(text);
            case Float4 or Float8 or Numeric:
                // NaN / Infinity have no JSON number form.
                // Postgres prints finite numbers in a form that is also valid JSON (1.50, -3, 1e+30).
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                    ? JsonNode.Parse(text)
                    : JsonValue.Create(text);
            case Json or Jsonb:
                try
                {
                    return JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    return JsonValue.Create(text);
                }
            case Timestamp:
                return JsonValue.Create(text.Replace(' ', 'T'));
            case TimestampTz:
                return JsonValue.Create(IsoTimestampTz(text));
        }

        if (ArrayElementTypes.TryGetValue(typeOid, out var elementType) && ParseArray(text) is { } items)
            return new JsonArray(items.Select(i => Convert(elementType, i)).ToArray());

        return JsonValue.Create(text);
    }

    /// <summary><c>2026-12-07 16:50:36.17+00</c> → <c>2026-12-07T16:50:36.17+00:00</c> (same as to_json).</summary>
    private static string IsoTimestampTz(string text)
    {
        var s = text.Replace(' ', 'T');
        var sign = Math.Max(s.LastIndexOf('+'), s.LastIndexOf('-'));
        return sign > 10 && s.Length - sign == 3 ? s + ":00" : s;
    }

    /// <summary>
    /// Parses a one-dimensional array literal like <c>{a,"b c",NULL}</c>. Returns null for anything else
    /// (nested arrays, bounds), which the caller then keeps as a string.
    /// </summary>
    public static List<string?>? ParseArray(string text)
    {
        if (text.Length < 2 || text[0] != '{' || text[^1] != '}') return null;
        var items = new List<string?>();
        if (text.Length == 2) return items;

        var sb = new StringBuilder();
        var i = 1;
        while (i < text.Length - 1)
        {
            if (text[i] == '"')
            {
                i++;
                while (i < text.Length - 1 && text[i] != '"')
                {
                    if (text[i] == '\\') i++;
                    sb.Append(text[i]);
                    i++;
                }
                i++; // closing quote
                items.Add(sb.ToString());
            }
            else
            {
                while (i < text.Length - 1 && text[i] != ',')
                {
                    if (text[i] == '{') return null; // nested
                    sb.Append(text[i]);
                    i++;
                }
                var raw = sb.ToString();
                items.Add(raw == "NULL" ? null : raw);
            }
            sb.Clear();
            if (i < text.Length - 1 && text[i] == ',') i++;
            else if (i < text.Length - 1) return null;
        }
        return items;
    }
}
