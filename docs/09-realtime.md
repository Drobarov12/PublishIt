# 09 – Realtime

Path: `wss://<host>/realtime/v1/websocket?apikey=<key>&vsn=1.0.0`

MVP features: **Postgres Changes** and **Broadcast**. Presence is *Later*.

## Protocol — D-010

supabase-js `channel()` speaks the **Phoenix Channels** protocol (from Elixir). To be compatible we implement a
subset of it in .NET. Messages are JSON:

```json
{ "topic": "realtime:room1", "event": "phx_join", "payload": { ... }, "ref": "1", "join_ref": "1" }
```

| Event (client → server) | Purpose |
|---|---|
| `phx_join` | Join a channel. Payload has `config` (broadcast, presence, postgres_changes) and `access_token` |
| `phx_leave` | Leave a channel |
| `heartbeat` (topic `phoenix`) | Keepalive, every ~25 s |
| `access_token` | Refresh the JWT on an open channel |
| `broadcast` | Send a broadcast message |

| Event (server → client) | Purpose |
|---|---|
| `phx_reply` | `{status: "ok"|"error", response}` for each request with a `ref` |
| `postgres_changes` | A database change |
| `broadcast` | A broadcast message from another client |
| `system` | Status messages (for example subscription ready or errors) |
| `phx_close`, `phx_error` | Channel closed or failed |

> ⚠️ Before implementing, verify the exact payload shapes against the supabase-js / realtime-js source and
> record them in `tests/compat`. This doc is a summary, not the spec.

If supabase-js compatibility turns out to be too costly, the fallback is our own simpler JSON protocol plus a small TS client (D-010).

## Join payload (postgres changes)

```json
{
  "config": {
    "broadcast": { "self": false, "ack": false },
    "postgres_changes": [
      { "event": "INSERT", "schema": "public", "table": "messages", "filter": "room_id=eq.5" }
    ]
  },
  "access_token": "<user jwt>"
}
```

The server replies with an id for each postgres_changes subscription. Change events carry those ids so the client
can route them.

## Postgres Changes — how it works

```
Postgres WAL ──(pgoutput, logical replication)──▶ ReplicationListener (1 per server)
                                                        │ decoded change: {schema, table, type, new, old}
                                                        ▼
                                              SubscriptionRegistry
                                    (which sockets subscribe to schema.table + filter?)
                                                        │ candidate subscribers
                                                        ▼
                                              RLS Authorizer (batched)
                                                        │ allowed subscribers
                                                        ▼
                                              push `postgres_changes` to sockets
```

### 1. Replication
- Publication: `CREATE PUBLICATION publishit_realtime;`. Tables are added through Studio or SQL:
  `ALTER PUBLICATION publishit_realtime ADD TABLE messages;`
- One **logical replication slot** (`publishit_realtime_slot`, pgoutput) read with `Npgsql.Replication`.
- Tables need `REPLICA IDENTITY FULL` to receive `old` values on UPDATE/DELETE (otherwise only the PK). Studio offers a toggle.
- The LSN is acknowledged after the events are dispatched. On restart we resume from the slot.
  **Delivery is at-most-once to clients.** Clients that were offline do not get missed events (same as Supabase).

> ⚠️ An abandoned replication slot makes Postgres keep WAL forever and fill the disk. Mitigations: drop the slot
> on clean shutdown if configured, set `max_slot_wal_keep_size`, and monitor slot lag on `/health/ready`.

### 2. Filters
MVP filter operators on a single column: `eq, neq, lt, lte, gt, gte, in`. They are evaluated in memory on the decoded row.

### 3. RLS check
For each change and each candidate subscriber group (same role + same claims hash):

```sql
BEGIN;
SELECT set_config('role', 'authenticated', true), set_config('request.jwt.claims', $claims, true);
SELECT 1 FROM "public"."messages" WHERE "id" = $pk;   -- visible to this user?
ROLLBACK;
```

- Group subscribers by identical claims so that N tabs of the same user = 1 check.
- DELETE events: the row is gone, so we can't check RLS. Like Supabase, we send DELETE events with **only the primary key**, and only to subscribers allowed by the table's GRANTs.
- This is the most expensive part. The cost is O(changes × distinct users). Document the limit and recommend
  Broadcast for high-volume cases (Supabase gives the same advice).
- `service_role` subscribers skip the check.

## Broadcast
- Pure in-memory fan-out: a client sends `broadcast {event, payload}`, and every other client on the same topic receives it (`self: true` includes the sender).
- Also sendable over HTTP: `POST /realtime/v1/api/broadcast` (service_role) for server-side pushes.
- MVP has no authorization on broadcast topics (anyone with the anon key can join). Private channels with RLS on `realtime.messages` are *Later*.

## Server internals (.NET)

| Piece | Notes |
|---|---|
| WebSocket endpoint | ASP.NET Core `app.UseWebSockets()`. One `ClientConnection` per socket with a bounded outgoing `Channel<T>` |
| Backpressure | If a client's outgoing queue is full → drop and send `system` error, or disconnect slow clients |
| Heartbeat | Close sockets with no heartbeat for 60 s |
| Token expiry | When the JWT `exp` passes, stop postgres_changes for that socket until a new `access_token` is sent |
| Limits | Max connections, max channels per connection, max events/sec per connection (configurable) |

## Scaling note
MVP is a **single node**: the subscription registry and broadcast are in-memory. For more than one node we would
need a backplane (Postgres NOTIFY or Redis), and replication must stay on a single leader. This is *Later*, and it
is why Option D in [01-architecture.md](01-architecture.md) exists.

## Later
Presence, private channels with RLS authorization, multi-node backplane, replaying missed events, column-level filtering.
