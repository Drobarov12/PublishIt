# 09 – Realtime

Path: `wss://<host>/realtime/v1?apikey=<anon key>`

MVP features: **Postgres Changes** and **Broadcast**. Presence is *Later*.

## Protocol — D-010 (our own)

A simple JSON protocol, designed for us and implemented by `@publishit/client` ([14](14-client-sdk.md)).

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
     "event":"INSERT","record":{"id":42,"room_id":5,"body":"hi"},"old_record":{},"commit_timestamp":"2026-12-06T18:00:00.000000Z"}}
```

- `event` can be `INSERT`, `UPDATE`, `DELETE` or `*`.
- Without an `auth` message, the connection uses the apikey's role (`anon`).
- The protocol version is in the URL path, so a future `/realtime/v2` can change the format without breaking old clients.

## Postgres Changes — how it works

```
Postgres WAL ──(pgoutput, logical replication)──▶ ReplicationListener (1 per server, temporary slot)
                                                        │ decoded change, dispatched on COMMIT
                                                        ▼
                                                   RealtimeHub
                              (which connections subscribe to schema.table + event + filter?)
                                                        │ candidate subscribers, grouped by claims
                                                        ▼
                                                 ChangeAuthorizer
                                     (SELECT the row by primary key as that user)
                                                        │ allowed subscribers
                                                        ▼
                                        `change` message into each socket's outbox
```

### 1. Replication (D-023)
- Publication `publishit_realtime` is created by migration `0009`, empty. Add tables with SQL (Studio later):
  `ALTER PUBLICATION publishit_realtime ADD TABLE public.messages;`
  Subscribing to a table that is not in the publication fails with `PI-RT-400` and this command as the hint.
- On start, the server creates a **temporary** logical replication slot (`publishit_rt_<random>`, pgoutput) and
  reads it with `Npgsql.Replication`. Postgres drops a temporary slot by itself when the connection ends, so a
  crashed or removed server can never leave a slot behind that keeps WAL forever.
- If the replication connection drops, it reconnects after 5 s with a new slot.
- **Delivery is at-most-once.** Changes made while the server is down or reconnecting are not sent. Clients that
  need every change reload their data after (re)connecting. Supabase behaves the same for clients.
- Postgres needs `wal_level=logical` (the Docker Compose file sets it). Without it, Postgres Changes are off with a
  warning in the log, and Broadcast still works. `GET /health/ready` shows `"realtime": "running"` (or the reason it
  is not), without failing readiness.
- Changes are collected per transaction and sent on `COMMIT`, so a rolled-back transaction sends nothing.
- `old_record` on UPDATE: empty unless the table has `REPLICA IDENTITY FULL` (`ALTER TABLE t REPLICA IDENTITY FULL;`).
  Large unchanged TOASTed values (big text/jsonb) are left out of `record` on UPDATE.
- Column values: numbers, booleans and json/jsonb become JSON values, one-dimensional arrays become JSON arrays,
  timestamps use ISO 8601, and everything else (uuid, text, date, numeric NaN, multi-dimensional arrays) is a string.

### 2. Filters
One filter per subscription, on one column: `eq, neq, lt, lte, gt, gte, in`, for example `room_id=eq.5` or
`status=in.(open,closed)`. They are evaluated in memory on the decoded row: numbers compare as numbers, everything
else as text. A NULL or missing column never matches, except on DELETE (the old row usually has only the key, so
a DELETE is not hidden by a filter on another column).

### 3. Who gets what (D-024)
- **At subscribe time:** the table must exist (`PI-RT-404`), the role must have `SELECT` on it (`PI-RT-403`), and it
  must be published (`PI-RT-400`).
- **INSERT and UPDATE:** for each change, subscribers are grouped by identical role + claims (N tabs of one user =
  1 check), and the row is selected as that user:
  ```sql
  BEGIN; SET LOCAL role ...; set_config('request.jwt.claims', ...);
  SELECT 1 FROM "public"."messages" WHERE "id" = $1;   -- visible to this user?
  ROLLBACK;
  ```
  The check sees the row as it is **at dispatch time**, which is usually milliseconds after the commit. If the row
  was changed or deleted again in between, the newer state decides.
- **DELETE:** the row is gone, so RLS cannot be checked. Every subscriber of the table gets the event, but users
  only get the **primary key** in `old_record`, even when the table has `REPLICA IDENTITY FULL`. Only
  `service_role` gets the full old row.
- **Tables without a primary key:** only `service_role` gets INSERT/UPDATE events (the row cannot be looked up).
- `service_role` skips the RLS check.
- Expired tokens: the client gets `token_expired` once, and changes stop until it sends `auth` with a new token.
- Cost: one query per change and per distinct user. For high volumes (cursor positions, typing indicators) use
  Broadcast instead (Supabase gives the same advice).

## Broadcast
- Pure in-memory fan-out: a client sends `broadcast {event, data}` on a channel it joined, and every other client
  on the same channel receives it. A client that joined with `"broadcast": {"self": true}` also receives its own.
- Server-side: `POST /realtime/v1/api/broadcast` with the service_role key,
  body `{"messages": [{"channel": "room:1", "event": "x", "data": {...}}]}` (1–100 messages)
  → `202 {"delivered": <number of sockets>}`.
- There is no authorization on broadcast channels: anyone with the anon key can join any channel name. Do not
  broadcast secrets; use a hard-to-guess channel name or Postgres Changes for private data. Private channels are *Later*.

## Server internals (.NET)

| Piece | Notes |
|---|---|
| Endpoint | `app.UseWebSockets()` (server pings every 30 s), `/realtime/v1`. A plain HTTP request gets 400 |
| Connection | `RealtimeConnection`: a receive loop handles requests, a send loop drains a bounded outbox |
| Backpressure | Outbox of 1000 messages. A client that cannot keep up is disconnected, never slowing others |
| Heartbeat | A socket with no message for 60 s is closed. The SDK sends `ping` every ~25 s |
| Limits | 64 KB per message, 100 channels per connection, 100 messages/s per connection (`PI-RT-429`), `PUBLISHIT_REALTIME_MAX_CONNECTIONS` per server (503 when full) |

### Error codes
`PI-RT-400` bad request (invalid JSON, unknown type, bad filter, table not published, broadcast before joining),
`PI-RT-403` no SELECT on the table, `PI-RT-404` table not found, `PI-RT-429` rate or channel limit,
`PI-RT-503` too many connections, `PI-JWT-401`/`PI-JWT-403` bad token in `auth`.

## Scaling note
MVP is a **single node**: the subscription registry and broadcast are in-memory. For more than one node we would
need a backplane (Postgres NOTIFY or Redis), and replication must stay on a single leader. This is *Later*, and it
is why Option D in [01-architecture.md](01-architecture.md) exists.

## Later
Presence, private channels with RLS authorization, multi-node backplane, replaying missed events, column-level filtering.
