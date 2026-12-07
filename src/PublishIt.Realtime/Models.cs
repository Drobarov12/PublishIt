using System.Text.Json.Nodes;

namespace PublishIt.Realtime;

public enum ChangeEvent { Insert, Update, Delete }

/// <summary>One decoded row change from the replication stream.</summary>
/// <param name="Record">New row (INSERT/UPDATE). Empty for DELETE.</param>
/// <param name="OldRecord">Old row: all columns with REPLICA IDENTITY FULL, otherwise only the key (or empty).</param>
/// <param name="NewText">New row values in Postgres text form (used for the RLS check by primary key).</param>
/// <param name="OldText">Old row / key values in Postgres text form.</param>
public sealed record DecodedChange(
    uint RelationId,
    string Schema,
    string Table,
    ChangeEvent Event,
    JsonObject Record,
    JsonObject OldRecord,
    IReadOnlyDictionary<string, string?> NewText,
    IReadOnlyDictionary<string, string?> OldText,
    DateTime CommitTimestamp)
{
    public string EventName => Event switch
    {
        ChangeEvent.Insert => "INSERT",
        ChangeEvent.Update => "UPDATE",
        _ => "DELETE",
    };
}

/// <summary>A <c>changes</c> entry of a subscribe request.</summary>
public sealed record ChangeSubscription(string Id, string Schema, string Table, string Event, ChangeFilter? Filter)
{
    public bool Matches(DecodedChange change)
    {
        if (change.Schema != Schema || change.Table != Table) return false;
        if (Event != "*" && Event != change.EventName) return false;
        if (Filter is null) return true;
        return change.Event == ChangeEvent.Delete
            ? Filter.Matches(change.OldRecord, missingMatches: true)
            : Filter.Matches(change.Record);
    }
}

/// <summary>A channel this connection has joined.</summary>
public sealed record JoinedChannel(string Name, bool BroadcastSelf, IReadOnlyList<ChangeSubscription> Changes);
