# 09 – Realtime

Path: `wss://<host>/realtime/v1?apikey=<anon key>`

MVP features: **Postgres Changes** and **Broadcast**. Presence is *Later*.

## Protocol — D-010 (our own)

A simple JSON protocol, designed for us and implemented by `@publishit/client` ([14](14-client-sdk.md)).
It is not compatible with supabase-js realtime, and that is intended.

Every message is one JSON text frame:

```json
{ "type": "subscribe", "ref": "7", "channel": "room:5", "payload": { ... } }
```

- `type` (required): the message kind.
- `ref` (optional): set by the client on requests. The server echoes it in the matching `ack`.
- `channel` (optional): channel name, free text up to 255 chars (for example `room:5`).

### Client → server

| type | payload | Purpose |
|---|---|---|
| `auth` | `{ "token": "<jwt>" }` | Set or refresh the user token for the whole connection. It can be sent at any time |
| `subscribe` | `{ "changes": [ {schema, table, event, filter} ], "broadcast": { "self": false } }` | Join a channel. `changes` is optional |
| `unsubscribe` | `{}` | Leave a channel |
| `broadcast` | `{ "event": "typing", "data": { ... } }` | Send to everyone on the channel |
| `ping` | `{}` | Keepalive (every ~25 s) |

### Server → client

| type | payload | Purpose |
|---|---|---|
| `ack` | `{ "ok": true, "subscriptions": ["s1"] }` or `{ "ok": false, "error": {code, message} }` | Reply to a request with `ref` |
| `change` | `{ "subscription": "s1", "schema", "table", "event": "INSERT", "record": {...}, "old_record": {...}, "commit_timestamp" }` | A database change |
| `broadcast` | `{ "event": "typing", "data": {...} }` | A broadcast from another client |
| `pong` | `{}` | Reply to ping |
| `token_expired` | `{}` | The JWT expired. Change events stop until a new `auth` is sent |
| `error` | `{ code, message }` | A connection-level error (for example rate limited). The server may close afterwards |

### Example session

```
→ {"type":"auth","ref":"1","payload":{"token":"eyJ..."}}
← {"type":"ack","ref":"1","payload":{"ok":true}}
→ {"type":"subscribe","ref":"2","channel":"room:5","payload":{
     "changes":[{"schema":"public","table":"messages","event":"INSERT","filter":"room_id=eq.5"}],
     "broadcast":{"self":false}}}
← {"type":"ack","ref":"2","channel":"room:5","payload":{"ok":true,"subscriptions":["s1"]}}
← {"type":"change","channel":"room:5","payload":{"subscription":"s1","schema":"public","table":"messages",
     "event":"INSERT","record":{"id":42,"room_id":5,"body":"hi"},"commit_timestamp":"2026-12-06T18:00:00Z"}}
```

- `event` can be `INSERT`, `UPDATE`, `DELETE` or `*`.
- Without an `auth` message, the connection uses the apikey's role (`anon`).
- The protocol version is in the URL path, so a future `/realtime/v2` can change the format without breaking old clients.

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
