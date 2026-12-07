using System.Text.Json.Nodes;

namespace PublishIt.Realtime;

/// <summary>Builds server → client messages of the realtime protocol (docs/09-realtime.md, D-010).</summary>
public static class Protocol
{
    public static string Message(string type, string? @ref, string? channel, JsonNode? payload)
    {
        var msg = new JsonObject { ["type"] = type };
        if (@ref is not null) msg["ref"] = @ref;
        if (channel is not null) msg["channel"] = channel;
        msg["payload"] = payload ?? new JsonObject();
        return msg.ToJsonString();
    }

    public static string AckOk(string? @ref, string? channel, JsonObject? extra = null)
    {
        var payload = extra ?? [];
        payload["ok"] = true;
        return Message("ack", @ref, channel, payload);
    }

    public static string AckError(string? @ref, string? channel, RealtimeException ex) =>
        Message("ack", @ref, channel, new JsonObject { ["ok"] = false, ["error"] = Error(ex) });

    public static string ErrorMessage(RealtimeException ex) => Message("error", null, null, Error(ex));

    private static JsonObject Error(RealtimeException ex)
    {
        var error = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message };
        if (ex.Hint is not null) error["hint"] = ex.Hint;
        return error;
    }

    public static string Broadcast(string channel, string @event, JsonNode? data) =>
        Message("broadcast", null, channel, new JsonObject { ["event"] = @event, ["data"] = data?.DeepClone() });

    public static string Change(string channel, string subscriptionId, DecodedChange change) =>
        Message("change", null, channel, new JsonObject
        {
            ["subscription"] = subscriptionId,
            ["schema"] = change.Schema,
            ["table"] = change.Table,
            ["event"] = change.EventName,
            ["record"] = change.Record.DeepClone(),
            ["old_record"] = change.OldRecord.DeepClone(),
            ["commit_timestamp"] = DateTime.SpecifyKind(change.CommitTimestamp, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ"),
        });
}
