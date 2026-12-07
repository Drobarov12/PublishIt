using System.Text.Json;

namespace PublishIt.Rest.Query;

/// <summary>
/// A JSON request body for POST/PATCH. <see cref="Columns"/> is the union of all keys in body order, and
/// <see cref="RowsJson"/> is always a JSON array of objects, so it can go into <c>json_populate_recordset</c>
/// as one parameter. <see cref="PartialColumns"/> are keys that some rows leave out: those rows get the column
/// default, as if the key had not been sent (D-016).
/// </summary>
public sealed record WritePayload(IReadOnlyList<string> Columns, string RowsJson, int RowCount,
    IReadOnlySet<string> PartialColumns)
{
    /// <param name="allowArray">POST accepts an object or an array of objects; PATCH only an object.</param>
    public static WritePayload Parse(string body, bool allowArray)
    {
        if (string.IsNullOrWhiteSpace(body))
            throw RestException.BadRequest("The request body is empty", hint: "Send a JSON object" + (allowArray ? " or an array of objects" : ""));

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw RestException.BadRequest("The request body is not valid JSON", details: ex.Message);
        }

        using (doc)
        {
            var root = doc.RootElement;
            var columns = new List<string>();
            var keyCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            void AddKeys(JsonElement obj)
            {
                foreach (var p in obj.EnumerateObject())
                {
                    if (keyCounts.TryGetValue(p.Name, out var n)) keyCounts[p.Name] = n + 1;
                    else
                    {
                        keyCounts[p.Name] = 1;
                        columns.Add(p.Name);
                    }
                }
            }

            switch (root.ValueKind)
            {
                case JsonValueKind.Object:
                    AddKeys(root);
                    return new WritePayload(columns, "[" + body.Trim() + "]", 1, new HashSet<string>());

                case JsonValueKind.Array when allowArray:
                    var count = 0;
                    foreach (var item in root.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            throw RestException.BadRequest($"Item {count} of the array is not a JSON object");
                        AddKeys(item);
                        count++;
                    }
                    var partial = keyCounts.Where(kv => kv.Value < count).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
                    return new WritePayload(columns, body.Trim(), count, partial);

                case JsonValueKind.Array:
                    throw RestException.BadRequest("This request needs a single JSON object, not an array");

                default:
                    throw RestException.BadRequest("The request body must be a JSON object" + (allowArray ? " or an array of objects" : ""));
            }
        }
    }
}

/// <summary>Parsed <c>Prefer</c> header values that matter for writes.</summary>
public sealed record WritePreferences(bool ReturnRepresentation, UpsertMode Upsert)
{
    public static WritePreferences Parse(IEnumerable<string?> headers)
    {
        var tokens = headers
            .SelectMany(h => (h ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(t => t.ToLowerInvariant())
            .ToHashSet();

        var upsert = tokens.Contains("resolution=merge-duplicates") ? UpsertMode.Merge
            : tokens.Contains("resolution=ignore-duplicates") ? UpsertMode.Ignore
            : UpsertMode.None;

        return new WritePreferences(tokens.Contains("return=representation"), upsert);
    }
}

public enum UpsertMode { None, Merge, Ignore }
