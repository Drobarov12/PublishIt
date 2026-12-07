using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace PublishIt.Realtime;

/// <summary>
/// All open connections of this node (single node, in memory: see "Scaling note" in docs/09-realtime.md).
/// Broadcast fan-out and Postgres Changes dispatch go through here.
/// </summary>
public sealed class RealtimeHub(ChangeAuthorizer authorizer, ILogger<RealtimeHub> logger)
{
    private readonly ConcurrentDictionary<RealtimeConnection, byte> _connections = new();

    public int Count => _connections.Count;

    public bool TryAdd(RealtimeConnection connection, int maxConnections)
    {
        if (_connections.Count >= maxConnections) return false;
        _connections[connection] = 0;
        return true;
    }

    public void Remove(RealtimeConnection connection) => _connections.TryRemove(connection, out _);

    /// <summary>Sends to every connection on the channel. The sender is skipped unless it joined with self: true.</summary>
    public int Broadcast(string channel, string @event, JsonNode? data, RealtimeConnection? sender)
    {
        var message = Protocol.Broadcast(channel, @event, data);
        var sent = 0;
        foreach (var connection in _connections.Keys)
        {
            if (!connection.TryGetChannel(channel, out var joined)) continue;
            if (connection == sender && !joined.BroadcastSelf) continue;
            connection.Send(message);
            sent++;
        }
        return sent;
    }

    public bool HasChangeSubscribers(string schema, string table) =>
        _connections.Keys.Any(c => c.Channels().Any(ch => ch.Changes.Any(s => s.Schema == schema && s.Table == table)));

    /// <summary>
    /// Delivers one change to every matching subscription whose user may see the row (RLS, checked once per
    /// distinct set of claims). DELETE events carry only the old key and are not RLS-checked (the row is gone).
    /// </summary>
    public async Task DispatchAsync(DecodedChange change, CancellationToken ct)
    {
        var targets = new List<(RealtimeConnection Connection, string Channel, string SubscriptionId)>();
        foreach (var connection in _connections.Keys)
            foreach (var channel in connection.Channels())
                foreach (var sub in channel.Changes)
                    if (sub.Matches(change))
                        targets.Add((connection, channel.Name, sub.Id));
        if (targets.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        DecodedChange? keyOnlyDelete = null;
        foreach (var group in targets.GroupBy(t => t.Connection.ClaimsKey))
        {
            var live = group.Where(t => !t.Connection.CheckTokenExpired(now)).ToList();
            if (live.Count == 0) continue;

            var claims = live[0].Connection.Claims;
            var toSend = change;
            try
            {
                if (change.Event == ChangeEvent.Delete)
                {
                    if (!claims.IsServiceRole)
                        toSend = keyOnlyDelete ??= await authorizer.KeyOnlyDeleteAsync(change, ct);
                }
                else if (!await authorizer.CanSeeAsync(claims, change, ct))
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "RLS check for a realtime change on {Schema}.{Table} failed", change.Schema, change.Table);
                continue;
            }

            foreach (var t in live)
                t.Connection.Send(Protocol.Change(t.Channel, t.SubscriptionId, toSend));
        }
    }

    public void CloseAll()
    {
        foreach (var connection in _connections.Keys) connection.Abort("Server is shutting down");
    }
}
