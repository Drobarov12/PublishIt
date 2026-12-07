using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PublishIt.Core.Security;

namespace PublishIt.Realtime;

/// <summary>
/// One WebSocket client. A receive loop handles requests; a send loop drains a bounded outbox, so a slow client
/// can never block dispatch for others (when its outbox is full it is disconnected).
/// </summary>
public sealed class RealtimeConnection
{
    public const int MaxMessageBytes = 64 * 1024;
    public const int MaxChannels = 100;
    public const int OutboxSize = 1000;
    public const int MaxMessagesPerSecond = 100;
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(60);

    private readonly WebSocket _socket;
    private readonly RealtimeHub _hub;
    private readonly ChangeAuthorizer _authorizer;
    private readonly JwtService _jwt;
    private readonly ILogger _logger;
    private readonly Channel<string> _outbox =
        Channel.CreateBounded<string>(new BoundedChannelOptions(OutboxSize) { SingleReader = true });
    private readonly Lock _lock = new();
    private readonly Dictionary<string, JoinedChannel> _channels = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private string? _closeReason;
    private int _subscriptionCounter;
    private long _windowStart;
    private int _windowCount;

    private RequestClaims _claims;
    private DateTimeOffset? _expiresAt;
    private bool _expiredNotified;

    public RealtimeConnection(WebSocket socket, RequestClaims claims, RealtimeHub hub, ChangeAuthorizer authorizer,
        JwtService jwt, ILogger logger)
    {
        _socket = socket;
        _claims = claims;
        _expiresAt = ExpiryOf(claims);
        _hub = hub;
        _authorizer = authorizer;
        _jwt = jwt;
        _logger = logger;
    }

    public RequestClaims Claims
    {
        get { lock (_lock) return _claims; }
    }

    /// <summary>Connections with the same key see the same rows, so RLS is checked once per key.</summary>
    public string ClaimsKey
    {
        get { lock (_lock) return _claims.Role + "|" + _claims.ClaimsJson; }
    }

    public IReadOnlyList<JoinedChannel> Channels()
    {
        lock (_lock) return [.. _channels.Values];
    }

    public bool TryGetChannel(string name, out JoinedChannel channel)
    {
        lock (_lock) return _channels.TryGetValue(name, out channel!);
    }

    /// <summary>Queues a message. If the client cannot keep up, it is disconnected.</summary>
    public void Send(string message)
    {
        if (!_outbox.Writer.TryWrite(message)) Abort("Client too slow: outgoing queue is full");
    }

    public void Abort(string reason)
    {
        _closeReason ??= reason;
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// True if the user's token has expired. The client is told once (<c>token_expired</c>); change events stop
    /// until it sends a new <c>auth</c>.
    /// </summary>
    public bool CheckTokenExpired(DateTimeOffset now)
    {
        bool notify;
        lock (_lock)
        {
            if (_expiresAt is null || _expiresAt > now) return false;
            notify = !_expiredNotified;
            _expiredNotified = true;
        }
        if (notify) Send(Protocol.Message("token_expired", null, null, null));
        return true;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = cts;
        var sendLoop = SendLoopAsync(cts.Token);
        var status = WebSocketCloseStatus.NormalClosure;
        try
        {
            status = await ReceiveLoopAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            status = WebSocketCloseStatus.PolicyViolation;
        }
        catch (WebSocketException)
        {
            // Client went away.
        }
        finally
        {
            _hub.Remove(this);
            _outbox.Writer.TryComplete();
            try { await sendLoop; } catch (Exception) { /* closing anyway */ }
            await CloseAsync(status);
        }
    }

    private async Task<WebSocketCloseStatus> ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (_socket.State == WebSocketState.Open)
        {
            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
            heartbeat.CancelAfter(HeartbeatTimeout);
            ValueWebSocketReceiveResult result;
            try
            {
                result = await _socket.ReceiveAsync(buffer.AsMemory(), heartbeat.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _closeReason ??= "No message or ping for 60 seconds";
                return WebSocketCloseStatus.PolicyViolation;
            }

            if (result.MessageType == WebSocketMessageType.Close) return WebSocketCloseStatus.NormalClosure;

            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxMessageBytes)
            {
                _closeReason = $"Message larger than {MaxMessageBytes} bytes";
                return WebSocketCloseStatus.MessageTooBig;
            }
            if (!result.EndOfMessage) continue;

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            if (result.MessageType != WebSocketMessageType.Text)
            {
                Send(Protocol.ErrorMessage(new RealtimeException("PI-RT-400", "Only text (JSON) messages are supported")));
                continue;
            }
            await HandleAsync(text, ct);
        }
        return WebSocketCloseStatus.NormalClosure;
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        await foreach (var message in _outbox.Reader.ReadAllAsync(ct))
        {
            if (_socket.State != WebSocketState.Open) break;
            await _socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, ct);
        }
    }

    private async Task CloseAsync(WebSocketCloseStatus status)
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(status, _closeReason, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Already gone.
        }
        if (_closeReason is not null) _logger.LogDebug("Realtime connection closed: {Reason}", _closeReason);
    }

    // ---------- requests ----------

    internal async Task HandleAsync(string text, CancellationToken ct)
    {
        string? type = null, @ref = null, channel = null;
        try
        {
            if (!AllowMessage()) throw new RealtimeException("PI-RT-429", $"More than {MaxMessagesPerSecond} messages per second; message dropped");

            JsonObject msg;
            try
            {
                msg = JsonNode.Parse(text) as JsonObject ?? throw new RealtimeException("PI-RT-400", "A message must be a JSON object");
            }
            catch (JsonException)
            {
                throw new RealtimeException("PI-RT-400", "Invalid JSON");
            }

            type = Str(msg["type"]);
            @ref = msg["ref"] is JsonValue r ? r.ToString() : null;
            channel = Str(msg["channel"]);
            var payload = msg["payload"] as JsonObject ?? [];

            switch (type)
            {
                case "ping":
                    Send(Protocol.Message("pong", @ref, null, null));
                    break;
                case "auth":
                    await AuthAsync(Str(payload["token"]));
                    Send(Protocol.AckOk(@ref, null));
                    break;
                case "subscribe":
                    var ids = await SubscribeAsync(RequireChannel(channel), payload, ct);
                    Send(Protocol.AckOk(@ref, channel, new JsonObject { ["subscriptions"] = new JsonArray([.. ids.Select(i => (JsonNode)i)]) }));
                    break;
                case "unsubscribe":
                    lock (_lock) _channels.Remove(RequireChannel(channel));
                    Send(Protocol.AckOk(@ref, channel));
                    break;
                case "broadcast":
                    BroadcastFromClient(RequireChannel(channel), payload);
                    if (@ref is not null) Send(Protocol.AckOk(@ref, channel));
                    break;
                default:
                    throw new RealtimeException("PI-RT-400", $"Unknown message type '{type}'",
                        "Use auth, subscribe, unsubscribe, broadcast or ping.");
            }
        }
        catch (RealtimeException ex)
        {
            var isRequest = @ref is not null || type is "auth" or "subscribe" or "unsubscribe";
            Send(isRequest ? Protocol.AckError(@ref, channel, ex) : Protocol.ErrorMessage(ex));
        }
    }

    private async Task AuthAsync(string? token)
    {
        if (string.IsNullOrEmpty(token)) throw new RealtimeException("PI-RT-400", "'token' is required");
        var result = await _jwt.ValidateAsync(token);
        if (!result.IsValid) throw new RealtimeException("PI-JWT-401", result.Error ?? "Invalid token");
        if (!DbRoles.IsApiRole(result.Claims!.Role))
            throw new RealtimeException("PI-JWT-403", $"Role '{result.Claims.Role}' is not allowed");
        lock (_lock)
        {
            _claims = result.Claims;
            _expiresAt = ExpiryOf(result.Claims);
            _expiredNotified = false;
        }
    }

    private async Task<List<string>> SubscribeAsync(string channel, JsonObject payload, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_channels.Count >= MaxChannels && !_channels.ContainsKey(channel))
                throw new RealtimeException("PI-RT-429", $"A connection can join at most {MaxChannels} channels");
        }

        var subscriptions = new List<ChangeSubscription>();
        if (payload["changes"] is JsonArray changes)
        {
            foreach (var node in changes)
            {
                if (node is not JsonObject c) throw new RealtimeException("PI-RT-400", "Each 'changes' entry must be an object");
                var schema = Str(c["schema"]) ?? "public";
                var table = Str(c["table"]) ?? throw new RealtimeException("PI-RT-400", "'table' is required in 'changes'");
                var ev = (Str(c["event"]) ?? "*").ToUpperInvariant();
                if (ev is not ("*" or "INSERT" or "UPDATE" or "DELETE"))
                    throw new RealtimeException("PI-RT-400", $"Unknown event '{ev}'", "Use INSERT, UPDATE, DELETE or *.");
                var filter = Str(c["filter"]) is { Length: > 0 } f ? ChangeFilter.Parse(f) : null;

                await _authorizer.EnsureCanSubscribeAsync(Claims, schema, table, ct);
                subscriptions.Add(new ChangeSubscription("s" + Interlocked.Increment(ref _subscriptionCounter), schema, table, ev, filter));
            }
        }
        else if (payload["changes"] is not null)
        {
            throw new RealtimeException("PI-RT-400", "'changes' must be an array");
        }

        var self = payload["broadcast"]?["self"] is JsonValue s && s.TryGetValue<bool>(out var b) && b;
        lock (_lock) _channels[channel] = new JoinedChannel(channel, self, subscriptions);
        return subscriptions.Select(x => x.Id).ToList();
    }

    private void BroadcastFromClient(string channel, JsonObject payload)
    {
        if (!TryGetChannel(channel, out _))
            throw new RealtimeException("PI-RT-400", $"Join '{channel}' before broadcasting to it");
        var ev = Str(payload["event"]) ?? throw new RealtimeException("PI-RT-400", "'event' is required");
        _hub.Broadcast(channel, ev, payload["data"], this);
    }

    private bool AllowMessage()
    {
        var second = Environment.TickCount64 / 1000;
        if (second != _windowStart)
        {
            _windowStart = second;
            _windowCount = 0;
        }
        return ++_windowCount <= MaxMessagesPerSecond;
    }

    private static string RequireChannel(string? channel) =>
        channel is { Length: > 0 and <= 255 }
            ? channel
            : throw new RealtimeException("PI-RT-400", "'channel' is required (1-255 characters)");

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static DateTimeOffset? ExpiryOf(RequestClaims claims)
    {
        try
        {
            using var doc = JsonDocument.Parse(claims.ClaimsJson);
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
