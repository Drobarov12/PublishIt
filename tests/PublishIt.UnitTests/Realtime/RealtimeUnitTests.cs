using System.Text.Json.Nodes;
using PublishIt.Realtime;

namespace PublishIt.UnitTests.Realtime;

public class PgValueConverterTests
{
    [Theory]
    [InlineData(16u, "t", "true")]
    [InlineData(16u, "f", "false")]
    [InlineData(23u, "42", "42")]
    [InlineData(20u, "-9007199254740993", "-9007199254740993")]
    [InlineData(1700u, "12.50", "12.50")]
    [InlineData(701u, "1e+30", "1e+30")]
    [InlineData(701u, "NaN", "\"NaN\"")]
    [InlineData(3802u, "{\"a\": [1, 2]}", "{\"a\":[1,2]}")]
    [InlineData(25u, "plain text", "\"plain text\"")]
    [InlineData(2950u, "3f0e3f2c-1111-2222-3333-444455556666", "\"3f0e3f2c-1111-2222-3333-444455556666\"")]
    [InlineData(1184u, "2026-12-07 16:50:36.177207+00", "\"2026-12-07T16:50:36.177207+00:00\"")]
    [InlineData(1184u, "2026-12-07 18:50:36+02:30", "\"2026-12-07T18:50:36+02:30\"")]
    [InlineData(1114u, "2026-12-07 16:50:36", "\"2026-12-07T16:50:36\"")]
    [InlineData(1007u, "{1,2,3}", "[1,2,3]")]
    [InlineData(1009u, "{a,\"b c\",NULL,\"q\\\"x\"}", "[\"a\",\"b c\",null,\"q\\u0022x\"]")]
    [InlineData(1009u, "{}", "[]")]
    [InlineData(1007u, "{{1,2},{3,4}}", "\"{{1,2},{3,4}}\"")]
    public void Converts_text_values_to_json(uint oid, string text, string expectedJson)
    {
        var node = PgValueConverter.Convert(oid, text);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedJson), node), $"got {node?.ToJsonString()}");
    }

    [Fact]
    public void Null_stays_null() => Assert.Null(PgValueConverter.Convert(23, null));
}

public class ChangeFilterTests
{
    private static readonly JsonObject Row = new()
    {
        ["room_id"] = 5, ["status"] = "open", ["done"] = false, ["note"] = null, ["price"] = 9.5,
    };

    [Theory]
    [InlineData("room_id=eq.5", true)]
    [InlineData("room_id=eq.6", false)]
    [InlineData("room_id=neq.6", true)]
    [InlineData("room_id=gt.4", true)]
    [InlineData("room_id=gte.5", true)]
    [InlineData("room_id=lt.5", false)]
    [InlineData("price=lte.9.5", true)]
    [InlineData("status=eq.open", true)]
    [InlineData("status=in.(closed,open)", true)]
    [InlineData("room_id=in.(1,2)", false)]
    [InlineData("done=eq.false", true)]
    [InlineData("note=eq.x", false)]
    [InlineData("note=neq.x", false)]
    [InlineData("missing=eq.1", false)]
    [InlineData("room_id=eq.abc", false)]
    public void Matches(string filter, bool expected) => Assert.Equal(expected, ChangeFilter.Parse(filter).Matches(Row));

    [Theory]
    [InlineData("room_id")]
    [InlineData("room_id=like.5")]
    [InlineData("room_id=in.1,2")]
    public void Invalid_filters_throw(string filter) => Assert.Throws<RealtimeException>(() => ChangeFilter.Parse(filter));

    [Fact]
    public void Subscription_matches_table_event_and_filter()
    {
        var change = new DecodedChange(1, "public", "messages", ChangeEvent.Insert, new JsonObject { ["room_id"] = 5 }, [],
            new Dictionary<string, string?>(), new Dictionary<string, string?>(), DateTime.UtcNow);

        Assert.True(new ChangeSubscription("s1", "public", "messages", "*", null).Matches(change));
        Assert.True(new ChangeSubscription("s1", "public", "messages", "INSERT", ChangeFilter.Parse("room_id=eq.5")).Matches(change));
        Assert.False(new ChangeSubscription("s1", "public", "messages", "UPDATE", null).Matches(change));
        Assert.False(new ChangeSubscription("s1", "public", "other", "*", null).Matches(change));
        Assert.False(new ChangeSubscription("s1", "private", "messages", "*", null).Matches(change));
    }

    [Fact]
    public void Delete_without_the_filter_column_is_still_delivered()
    {
        // Without REPLICA IDENTITY FULL the old row only has the key, so the filter column is unknown.
        var delete = new DecodedChange(1, "public", "messages", ChangeEvent.Delete, [], new JsonObject { ["id"] = 1 },
            new Dictionary<string, string?>(), new Dictionary<string, string?>(), DateTime.UtcNow);
        Assert.True(new ChangeSubscription("s1", "public", "messages", "DELETE", ChangeFilter.Parse("room_id=eq.5")).Matches(delete));
    }
}

public class ProtocolTests
{
    [Fact]
    public void Messages_have_type_ref_channel_and_payload()
    {
        var ack = JsonNode.Parse(Protocol.AckOk("7", "room:1", new JsonObject { ["subscriptions"] = new JsonArray("s1") }))!;
        Assert.Equal("ack", ack["type"]!.GetValue<string>());
        Assert.Equal("7", ack["ref"]!.GetValue<string>());
        Assert.Equal("room:1", ack["channel"]!.GetValue<string>());
        Assert.True(ack["payload"]!["ok"]!.GetValue<bool>());

        var error = JsonNode.Parse(Protocol.AckError(null, null, new RealtimeException("PI-RT-400", "bad", "fix it")))!;
        Assert.Null(error["ref"]);
        Assert.False(error["payload"]!["ok"]!.GetValue<bool>());
        Assert.Equal("fix it", error["payload"]!["error"]!["hint"]!.GetValue<string>());
    }

    [Fact]
    public void Change_message_shape()
    {
        var change = new DecodedChange(1, "public", "messages", ChangeEvent.Update,
            new JsonObject { ["id"] = 1, ["body"] = "new" }, new JsonObject { ["id"] = 1, ["body"] = "old" },
            new Dictionary<string, string?>(), new Dictionary<string, string?>(),
            new DateTime(2026, 12, 7, 18, 0, 0, DateTimeKind.Utc));
        var msg = JsonNode.Parse(Protocol.Change("room:1", "s2", change))!;
        var payload = msg["payload"]!;

        Assert.Equal("change", msg["type"]!.GetValue<string>());
        Assert.Equal("s2", payload["subscription"]!.GetValue<string>());
        Assert.Equal("UPDATE", payload["event"]!.GetValue<string>());
        Assert.Equal("old", payload["old_record"]!["body"]!.GetValue<string>());
        Assert.Equal("2026-12-07T18:00:00.000000Z", payload["commit_timestamp"]!.GetValue<string>());
    }
}
