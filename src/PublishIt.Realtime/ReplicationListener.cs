using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Npgsql.Replication;
using Npgsql.Replication.PgOutput;
using Npgsql.Replication.PgOutput.Messages;
using PublishIt.Core.Configuration;
using PublishIt.Core.Data;

namespace PublishIt.Realtime;

/// <summary>
/// Reads the WAL of tables in the <c>publishit_realtime</c> publication (pgoutput) and hands each committed change
/// to the <see cref="RealtimeHub"/>. Uses a <b>temporary</b> replication slot (D-023): Postgres drops it when the
/// connection ends, so a stopped server can never make Postgres keep WAL forever. Changes made while the server is
/// down are not delivered (at-most-once, like Supabase).
/// </summary>
public sealed class ReplicationListener(
    DbDataSources dataSources,
    RealtimeHub hub,
    ChangeAuthorizer authorizer,
    PublishItOptions options,
    ILogger<ReplicationListener> logger) : BackgroundService
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the slot exists and changes are being streamed.</summary>
    public Task Ready => _ready.Task;

    /// <summary><c>disabled</c>, <c>starting</c>, <c>running</c> or <c>unavailable: reason</c>.</summary>
    public string Status { get; private set; } = "starting";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.RealtimeEnabled)
        {
            Status = "disabled";
            return;
        }

        try
        {
            await using var conn = await dataSources.Admin.OpenConnectionAsync(stoppingToken);
            await using var cmd = new NpgsqlCommand("SHOW wal_level", conn);
            var walLevel = (string?)await cmd.ExecuteScalarAsync(stoppingToken);
            if (walLevel != "logical")
            {
                Status = "unavailable: wal_level is not logical";
                logger.LogWarning("Realtime Postgres Changes are off: wal_level is '{WalLevel}', it must be 'logical'. " +
                                  "Broadcast still works. See docs/11-deployment.md", walLevel);
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Realtime could not check wal_level; retrying with the replication loop");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Status = "unavailable: " + ex.Message;
                logger.LogWarning(ex, "Realtime replication stopped; reconnecting in 5 seconds");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { });
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await using var conn = new LogicalReplicationConnection(dataSources.ReplicationConnectionString);
        await conn.Open(ct);

        var slotName = "publishit_rt_" + Guid.NewGuid().ToString("N")[..16];
        var slot = await conn.CreatePgOutputReplicationSlot(slotName, temporarySlot: true,
            slotSnapshotInitMode: LogicalSlotSnapshotInitMode.NoExport, cancellationToken: ct);

        Status = "running";
        _ready.TrySetResult();
        logger.LogInformation("Realtime replication started (slot {Slot})", slotName);

        var pending = new List<DecodedChange>();
        var replicationOptions = new PgOutputReplicationOptions(ChangeAuthorizer.Publication, PgOutputProtocolVersion.V1);
        await foreach (var message in conn.StartReplication(slot, replicationOptions, ct))
        {
            switch (message)
            {
                case RelationMessage relation:
                    authorizer.Invalidate(relation.RelationId);
                    break;
                case InsertMessage insert:
                    await AddAsync(pending, insert.Relation, ChangeEvent.Insert, insert.NewRow, null, false, ct);
                    break;
                case FullUpdateMessage update:
                    await AddAsync(pending, update.Relation, ChangeEvent.Update, update.NewRow, update.OldRow, false, ct);
                    break;
                case IndexUpdateMessage update:
                    await AddAsync(pending, update.Relation, ChangeEvent.Update, update.NewRow, update.Key, true, ct);
                    break;
                case UpdateMessage update:
                    await AddAsync(pending, update.Relation, ChangeEvent.Update, update.NewRow, null, false, ct);
                    break;
                case FullDeleteMessage delete:
                    await AddAsync(pending, delete.Relation, ChangeEvent.Delete, null, delete.OldRow, false, ct);
                    break;
                case KeyDeleteMessage delete:
                    await AddAsync(pending, delete.Relation, ChangeEvent.Delete, null, delete.Key, true, ct);
                    break;
                case CommitMessage commit:
                    foreach (var change in pending)
                        await hub.DispatchAsync(change with { CommitTimestamp = commit.TransactionCommitTimestamp }, ct);
                    pending.Clear();
                    break;
            }
            // Acknowledge: Postgres may recycle WAL up to here.
            conn.SetReplicationStatus(message.WalEnd);
        }
    }

    private async Task AddAsync(List<DecodedChange> pending, RelationMessage relation, ChangeEvent ev,
        ReplicationTuple? newRow, ReplicationTuple? oldRow, bool oldIsKeyOnly, CancellationToken ct)
    {
        // Rows must be read in order even if nobody listens; it is cheap.
        // The old tuple comes first in the stream (UPDATE with REPLICA IDENTITY FULL or a changed key), and the
        // tuples are streamed, so they must be read in that order.
        var (old, oldText) = oldRow is null ? ([], new Dictionary<string, string?>()) : await ReadAsync(relation, oldRow, oldIsKeyOnly, ct);
        var (record, newText) = newRow is null ? ([], new Dictionary<string, string?>()) : await ReadAsync(relation, newRow, false, ct);

        if (!hub.HasChangeSubscribers(relation.Namespace, relation.RelationName)) return;

        // DELETE without REPLICA IDENTITY FULL only has the key; that is also all a DELETE event may show.
        pending.Add(new DecodedChange(relation.RelationId, relation.Namespace, relation.RelationName, ev,
            record, old, newText, oldText, default));
    }

    private static async Task<(JsonObject Json, Dictionary<string, string?> Text)> ReadAsync(RelationMessage relation,
        ReplicationTuple tuple, bool keyOnly, CancellationToken ct)
    {
        var json = new JsonObject();
        var text = new Dictionary<string, string?>(StringComparer.Ordinal);
        var i = 0;
        await foreach (var value in tuple)
        {
            var column = relation.Columns[i++];
            if (value.IsUnchangedToastedValue) continue; // large value not changed: not in the WAL
            if (keyOnly && !column.Flags.HasFlag(RelationMessage.Column.ColumnFlags.PartOfKey)) continue;

            var raw = value.IsDBNull ? null : await value.Get<string>(ct);
            json[column.ColumnName] = PgValueConverter.Convert(column.DataTypeId, raw);
            text[column.ColumnName] = raw;
        }
        return (json, text);
    }
}
