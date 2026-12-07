using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using PublishIt.Realtime;

namespace PublishIt.IntegrationTests;

/// <summary>
/// /realtime/v1 end to end: broadcast between clients, and Postgres Changes read from logical replication with RLS.
/// To prove that a client did NOT get an event, a later event it should get is sent, and the test checks that this
/// later event is the first one to arrive (messages on one connection keep their order). No sleeps needed.
/// </summary>
[Collection(AppCollection.Name)]
public class RealtimeTests(PublishItAppFixture app) : IAsyncLifetime
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private readonly string _s = Guid.NewGuid().ToString("N")[..8];

    private string Msgs => "rt_msgs_" + _s;     // RLS: owner only, default replica identity
    private string Full => "rt_full_" + _s;     // RLS: owner only, REPLICA IDENTITY FULL
    private string Hidden => "rt_hidden_" + _s; // not in the publication

    public async Task InitializeAsync()
    {
        await app.ExecAdminAsync($"""
            CREATE TABLE public.{Msgs} (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, owner uuid NOT NULL,
                                        room int NOT NULL DEFAULT 1, body text);
            CREATE TABLE public.{Full} (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, owner uuid NOT NULL, body text);
            ALTER TABLE public.{Full} REPLICA IDENTITY FULL;
            CREATE TABLE public.{Hidden} (id int PRIMARY KEY);
            ALTER TABLE public.{Msgs} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE public.{Full} ENABLE ROW LEVEL SECURITY;
            CREATE POLICY own ON public.{Msgs} FOR SELECT TO authenticated USING (owner = auth.uid());
            CREATE POLICY own ON public.{Full} FOR SELECT TO authenticated USING (owner = auth.uid());
            REVOKE ALL ON public.{Msgs}, public.{Full}, public.{Hidden} FROM anon;
            GRANT SELECT ON public.{Msgs}, public.{Full}, public.{Hidden} TO authenticated;
            ALTER PUBLICATION publishit_realtime ADD TABLE public.{Msgs}, public.{Full};
            """);

        var listener = app.Factory.Services.GetRequiredService<ReplicationListener>();
        await listener.Ready.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public Task DisposeAsync() => app.ExecAdminAsync($"""
        ALTER PUBLICATION publishit_realtime DROP TABLE public.{Msgs}, public.{Full};
        DROP TABLE public.{Msgs}, public.{Full}, public.{Hidden};
        """);

    private Task<RtClient> Connect(string? token = null) => RtClient.ConnectAsync(app, token);

    private Task Insert(string table, Guid owner, string body, int room = 1) =>
        app.ExecAdminAsync(table == Msgs
            ? $"INSERT INTO public.{table} (owner, room, body) VALUES ('{owner}', {room}, '{body}')"
            : $"INSERT INTO public.{table} (owner, body) VALUES ('{owner}', '{body}')");

    private JsonObject Changes(string table, string ev = "*", string? filter = null)
    {
        var c = new JsonObject { ["schema"] = "public", ["table"] = table, ["event"] = ev };
        if (filter is not null) c["filter"] = filter;
        return new JsonObject { ["changes"] = new JsonArray(c) };
    }

    // ---------- connection ----------

    [Fact]
    public async Task Plain_http_request_is_rejected()
    {
        var res = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/realtime/v1", app.Keys.AnonKey));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Ping_pong_and_protocol_errors()
    {
        await using var c = await Connect();
        await c.SendAsync(new JsonObject { ["type"] = "ping", ["ref"] = "1" });
        var pong = await c.NextAsync();
        Assert.Equal("pong", pong["type"]!.GetValue<string>());
        Assert.Equal("1", pong["ref"]!.GetValue<string>());

        await c.SendRawAsync("{not json");
        var error = await c.NextAsync();
        Assert.Equal("error", error["type"]!.GetValue<string>());
        Assert.Equal("PI-RT-400", error["payload"]!["code"]!.GetValue<string>());

        var ack = await c.RequestAsync("nope", "x", []);
        Assert.False(ack["payload"]!["ok"]!.GetValue<bool>());

        // Broadcasting to a channel you did not join is refused.
        ack = await c.RequestAsync("broadcast", "not-joined", new JsonObject { ["event"] = "e" });
        Assert.False(ack["payload"]!["ok"]!.GetValue<bool>());
    }

    // ---------- broadcast ----------

    [Fact]
    public async Task Broadcast_reaches_other_clients_and_self_only_when_asked()
    {
        var channel = "room-" + _s;
        await using var a = await Connect();
        await using var b = await Connect();
        await a.JoinAsync(channel);
        await b.JoinAsync(channel, new JsonObject { ["broadcast"] = new JsonObject { ["self"] = true } });

        await a.RequestAsync("broadcast", channel, new JsonObject { ["event"] = "typing", ["data"] = new JsonObject { ["who"] = "a" } });
        var got = await b.NextAsync();
        Assert.Equal("broadcast", got["type"]!.GetValue<string>());
        Assert.Equal("typing", got["payload"]!["event"]!.GetValue<string>());
        Assert.Equal("a", got["payload"]!["data"]!["who"]!.GetValue<string>());

        // b joined with self: true, so b gets its own message; a gets it too. a (self: false) got nothing for its
        // own message: the first broadcast a sees is b's.
        await b.SendAsync(new JsonObject { ["type"] = "broadcast", ["channel"] = channel,
            ["payload"] = new JsonObject { ["event"] = "from-b" } });
        Assert.Equal("from-b", (await b.NextAsync())["payload"]!["event"]!.GetValue<string>());
        Assert.Equal("from-b", (await a.NextAsync("broadcast"))["payload"]!["event"]!.GetValue<string>());
    }

    [Fact]
    public async Task Http_broadcast_needs_service_role()
    {
        var channel = "server-" + _s;
        await using var c = await Connect();
        await c.JoinAsync(channel);

        var body = new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject
            {
                ["channel"] = channel, ["event"] = "notice", ["data"] = new JsonObject { ["n"] = 1 },
            }),
        }.ToJsonString();
        var anon = app.Request(HttpMethod.Post, "/realtime/v1/api/broadcast", app.Keys.AnonKey);
        anon.Content = new StringContent(body, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client.SendAsync(anon)).StatusCode);

        var service = app.Request(HttpMethod.Post, "/realtime/v1/api/broadcast", app.Keys.ServiceRoleKey);
        service.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var res = await app.Client.SendAsync(service);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        Assert.Equal(1, JsonNode.Parse(await res.Content.ReadAsStringAsync())!["delivered"]!.GetValue<int>());

        var got = await c.NextAsync();
        Assert.Equal("notice", got["payload"]!["event"]!.GetValue<string>());
    }

    // ---------- postgres changes ----------

    [Fact]
    public async Task Subscribe_checks_table_publication_and_privilege()
    {
        await using var user = await Connect(app.UserToken(Alice));
        var ack = await user.RequestAsync("subscribe", "c1", Changes(Hidden));
        Assert.Equal("PI-RT-400", ack["payload"]!["error"]!["code"]!.GetValue<string>());
        Assert.Contains("ALTER PUBLICATION", ack["payload"]!["error"]!["hint"]!.GetValue<string>());

        ack = await user.RequestAsync("subscribe", "c2", Changes("no_such_table_" + _s));
        Assert.Equal("PI-RT-404", ack["payload"]!["error"]!["code"]!.GetValue<string>());

        // anon has no SELECT grant on the table.
        await using var anon = await Connect();
        ack = await anon.RequestAsync("subscribe", "c3", Changes(Msgs));
        Assert.Equal("PI-RT-403", ack["payload"]!["error"]!["code"]!.GetValue<string>());

        ack = await user.RequestAsync("subscribe", "c4", Changes(Msgs, filter: "room"));
        Assert.Equal("PI-RT-400", ack["payload"]!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Inserts_are_delivered_only_to_users_rls_lets_see_them()
    {
        await using var alice = await Connect(app.UserToken(Alice));
        await using var bob = await Connect(app.UserToken(Bob));
        await using var service = await Connect(app.Keys.ServiceRoleKey);
        var subId = (await alice.JoinAsync("a", Changes(Msgs, "INSERT")))["payload"]!["subscriptions"]![0]!.GetValue<string>();
        await bob.JoinAsync("b", Changes(Msgs, "INSERT"));
        await service.JoinAsync("s", Changes(Msgs));

        await Insert(Msgs, Alice, "for alice");
        await Insert(Msgs, Bob, "for bob");

        var a = await alice.NextAsync();
        Assert.Equal("change", a["type"]!.GetValue<string>());
        Assert.Equal("a", a["channel"]!.GetValue<string>());
        Assert.Equal(subId, a["payload"]!["subscription"]!.GetValue<string>());
        Assert.Equal("INSERT", a["payload"]!["event"]!.GetValue<string>());
        Assert.Equal(Msgs, a["payload"]!["table"]!.GetValue<string>());
        Assert.Equal("for alice", a["payload"]!["record"]!["body"]!.GetValue<string>());
        Assert.Equal(1, a["payload"]!["record"]!["room"]!.GetValue<int>());
        Assert.EndsWith("Z", a["payload"]!["commit_timestamp"]!.GetValue<string>());

        // Bob's first event is his own row: Alice's row was never sent to him.
        Assert.Equal("for bob", (await bob.NextAsync())["payload"]!["record"]!["body"]!.GetValue<string>());

        // service_role bypasses RLS and sees both.
        Assert.Equal("for alice", (await service.NextAsync())["payload"]!["record"]!["body"]!.GetValue<string>());
        Assert.Equal("for bob", (await service.NextAsync())["payload"]!["record"]!["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task Filters_and_event_types_are_applied()
    {
        await using var alice = await Connect(app.UserToken(Alice));
        await alice.JoinAsync("f", Changes(Msgs, "*", "room=eq.2"));

        await Insert(Msgs, Alice, "room one", room: 1);
        await Insert(Msgs, Alice, "room two", room: 2);
        var first = await alice.NextAsync();
        Assert.Equal("room two", first["payload"]!["record"]!["body"]!.GetValue<string>());

        // UPDATE with the default replica identity: no old values, only the new row.
        await app.ExecAdminAsync($"UPDATE public.{Msgs} SET body = 'edited' WHERE body = 'room two'");
        var update = await alice.NextAsync();
        Assert.Equal("UPDATE", update["payload"]!["event"]!.GetValue<string>());
        Assert.Equal("edited", update["payload"]!["record"]!["body"]!.GetValue<string>());
        Assert.Empty(update["payload"]!["old_record"]!.AsObject());
    }

    [Fact]
    public async Task Replica_identity_full_sends_old_values_but_deletes_only_show_the_key()
    {
        await using var alice = await Connect(app.UserToken(Alice));
        await using var bob = await Connect(app.UserToken(Bob));
        await using var service = await Connect(app.Keys.ServiceRoleKey);
        await alice.JoinAsync("full", Changes(Full));
        await bob.JoinAsync("full", Changes(Full, "DELETE"));
        await service.JoinAsync("full", Changes(Full, "DELETE"));

        await Insert(Full, Alice, "secret v1");
        Assert.Equal("INSERT", (await alice.NextAsync())["payload"]!["event"]!.GetValue<string>());

        await app.ExecAdminAsync($"UPDATE public.{Full} SET body = 'secret v2' WHERE body = 'secret v1'");
        var update = await alice.NextAsync();
        Assert.Equal("secret v1", update["payload"]!["old_record"]!["body"]!.GetValue<string>());
        Assert.Equal("secret v2", update["payload"]!["record"]!["body"]!.GetValue<string>());

        await app.ExecAdminAsync($"DELETE FROM public.{Full} WHERE body = 'secret v2'");

        // A DELETE cannot be RLS-checked, so users (even Bob, who never saw the row) get only the primary key.
        foreach (var user in new[] { alice, bob })
        {
            var delete = await user.NextAsync();
            Assert.Equal("DELETE", delete["payload"]!["event"]!.GetValue<string>());
            var old = delete["payload"]!["old_record"]!.AsObject();
            Assert.Equal(["id"], old.Select(p => p.Key));
            Assert.Empty(delete["payload"]!["record"]!.AsObject());
        }

        // service_role gets the whole old row.
        var full = await service.NextAsync();
        Assert.Equal("secret v2", full["payload"]!["old_record"]!["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task Expired_token_stops_changes_until_a_new_auth()
    {
        await using var alice = await Connect(app.UserToken(Alice, lifetime: TimeSpan.FromSeconds(2)));
        await alice.JoinAsync("exp", Changes(Msgs, "INSERT"));
        await Task.Delay(TimeSpan.FromSeconds(3));

        await Insert(Msgs, Alice, "while expired");
        Assert.Equal("token_expired", (await alice.NextAsync())["type"]!.GetValue<string>());

        var ack = await alice.RequestAsync("auth", null, new JsonObject { ["token"] = app.UserToken(Alice) });
        Assert.True(ack["payload"]!["ok"]!.GetValue<bool>());

        await Insert(Msgs, Alice, "after refresh");
        Assert.Equal("after refresh", (await alice.NextAsync())["payload"]!["record"]!["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task Invalid_auth_token_is_refused()
    {
        await using var c = await Connect();
        var ack = await c.RequestAsync("auth", null, new JsonObject { ["token"] = "not-a-jwt" });
        Assert.False(ack["payload"]!["ok"]!.GetValue<bool>());
        Assert.Equal("PI-JWT-401", ack["payload"]!["error"]!["code"]!.GetValue<string>());
    }
}

/// <summary>A small test client: a background loop reads every message into a queue.</summary>
internal sealed class RtClient : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly WebSocket _socket;
    private readonly Channel<JsonObject> _inbox = Channel.CreateUnbounded<JsonObject>();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _receive;
    private int _ref;

    private RtClient(WebSocket socket)
    {
        _socket = socket;
        _receive = ReceiveAsync();
    }

    public static async Task<RtClient> ConnectAsync(PublishItAppFixture app, string? token)
    {
        var client = app.Factory.Server.CreateWebSocketClient();
        var socket = await client.ConnectAsync(new Uri($"ws://localhost/realtime/v1?apikey={app.Keys.AnonKey}"), CancellationToken.None);
        var rt = new RtClient(socket);
        if (token is not null)
        {
            var ack = await rt.RequestAsync("auth", null, new JsonObject { ["token"] = token });
            Assert.True(ack["payload"]!["ok"]!.GetValue<bool>(), ack.ToJsonString());
        }
        return rt;
    }

    public Task SendAsync(JsonObject message) => SendRawAsync(message.ToJsonString());

    public Task SendRawAsync(string text) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Sends a request with a ref and returns its ack.</summary>
    public async Task<JsonObject> RequestAsync(string type, string? channel, JsonObject payload)
    {
        var r = Interlocked.Increment(ref _ref).ToString();
        var msg = new JsonObject { ["type"] = type, ["ref"] = r, ["payload"] = payload };
        if (channel is not null) msg["channel"] = channel;
        await SendAsync(msg);
        var ack = await NextAsync("ack");
        Assert.Equal(r, ack["ref"]!.GetValue<string>());
        return ack;
    }

    public async Task<JsonObject> JoinAsync(string channel, JsonObject? payload = null)
    {
        var ack = await RequestAsync("subscribe", channel, payload ?? []);
        Assert.True(ack["payload"]!["ok"]!.GetValue<bool>(), ack.ToJsonString());
        return ack;
    }

    /// <summary>The next message (of <paramref name="type"/>, if given; others are skipped).</summary>
    public async Task<JsonObject> NextAsync(string? type = null)
    {
        using var cts = new CancellationTokenSource(Timeout);
        while (true)
        {
            JsonObject msg;
            try
            {
                msg = await _inbox.Reader.ReadAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"No {type ?? "message"} within {Timeout.TotalSeconds}s");
            }
            if (type is null || msg["type"]?.GetValue<string>() == type) return msg;
        }
    }

    private async Task ReceiveAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(buffer.AsMemory(), _cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                _inbox.Writer.TryWrite((JsonObject)JsonNode.Parse(message.ToArray())!);
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        finally
        {
            _inbox.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        await _cts.CancelAsync();
        try { await _receive; } catch { /* closed */ }
        _socket.Dispose();
        _cts.Dispose();
    }
}
