using System.Text.Json;
using System.Text.Json.Nodes;
using PublishIt.Auth.Data;

namespace PublishIt.Auth;

/// <summary>JSON conventions of the auth API: snake_case in and out.</summary>
public static class AuthJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    public static object User(AuthUser u, string? newEmail = null) => new Dictionary<string, object?>
    {
        ["id"] = u.Id,
        ["aud"] = "authenticated",
        ["role"] = u.Role,
        ["email"] = u.Email,
        ["email_confirmed_at"] = u.EmailConfirmedAt,
        ["last_sign_in_at"] = u.LastSignInAt,
        ["app_metadata"] = JsonNode.Parse(u.RawAppMetaData),
        ["user_metadata"] = JsonNode.Parse(u.RawUserMetaData),
        ["banned_until"] = u.BannedUntil,
        ["created_at"] = u.CreatedAt,
        ["updated_at"] = u.UpdatedAt,
        // Only present while an email change waits for confirmation.
        ["new_email"] = newEmail,
    }.Where(kv => kv.Key != "new_email" || kv.Value is not null).ToDictionary();

    /// <summary>Validates that optional metadata is a JSON object and returns it as a string ("{}" if absent).</summary>
    public static string ObjectOrEmpty(JsonElement? element, string field)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return "{}";
        if (element.Value.ValueKind != JsonValueKind.Object)
            throw AuthException.BadRequest($"'{field}' must be a JSON object");
        return element.Value.GetRawText();
    }

    /// <summary>Converts JSON into plain CLR values (dictionaries, lists, primitives) for embedding in JWT claims.</summary>
    public static object? ToClr(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => ToClr(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Select(ToClr).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
