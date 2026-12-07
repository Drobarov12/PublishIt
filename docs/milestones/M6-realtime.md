# M6: Realtime

Status: **Implemented**, 2026-12-07. Unit tests: 279 (40 new). Integration tests: 141 (10 new). Checked by hand
in Docker (`scripts/smoke-realtime.ps1`).

## What was built

| Area | Where | Notes |
|---|---|---|
| Module | `src/PublishIt.Realtime/` | New project, registered in the Host and the Dockerfile |
| Publication | `Migrations/0009_realtime_publication.sql` | `CREATE PUBLICATION publishit_realtime` (empty; add tables with `ALTER PUBLICATION`) |
| WebSocket endpoint | `RealtimeEndpoints.cs`, `RealtimeConnection.cs` | `/realtime/v1?apikey=…`, own JSON protocol (D-010): auth, subscribe, unsubscribe, broadcast, ping |
| Replication | `ReplicationListener.cs` | Temporary pgoutput slot (D-023), changes dispatched on COMMIT, reconnects after 5 s |
| RLS | `ChangeAuthorizer.cs`, `RealtimeHub.cs` | Row selected by primary key as the subscriber, once per distinct claims; DELETE → key only (D-024) |
| Values | `PgValueConverter.cs` | WAL text → JSON (numbers, bools, json, ISO timestamps, 1-D arrays) |
| Filters | `ChangeFilter.cs` | `eq, neq, lt, lte, gt, gte, in` on one column |
| HTTP broadcast | `POST /realtime/v1/api/broadcast` | service_role only, 1–100 messages → 202 `{delivered}` |
| Health | `/health/ready` | Adds `"realtime": "running"` / `"unavailable: …"` / `"disabled"` (never fails readiness) |

Full protocol and rules: [09-realtime.md](../09-realtime.md).

### Decisions made during implementation (please review)

- **D-023 Temporary replication slot.** No slot is left behind if the server dies, so WAL cannot pile up. Cost: changes made while the server is down are not replayed (at-most-once; clients reload after reconnecting).
- **D-024 What each subscriber sees.** INSERT/UPDATE are checked by selecting the row as the user at dispatch time. DELETE goes to everyone subscribed, but users only see the primary key, even with `REPLICA IDENTITY FULL`. Tables without a primary key only send events to service_role.
- **Limits:** 64 KB per message, 100 channels and 100 messages/s per connection, outbox of 1000 messages (slow clients are disconnected), 60 s without a message closes the socket.
- **Broadcast channels are open** to anyone with the anon key (as planned; private channels are *Later*).
- **Bug found by the tests and fixed:** with `REPLICA IDENTITY FULL`, the old row comes before the new row in the stream, so it must be read first. Otherwise the replication loop failed and restarted.

### New settings

`PUBLISHIT_REALTIME_ENABLED` (default `true`), `PUBLISHIT_REALTIME_MAX_CONNECTIONS` (default `1000`).
Postgres needs `wal_level=logical` (already set in `docker/docker-compose.yml`).

## How to test

### Automated
```
dotnet test tests/PublishIt.UnitTests          # value conversion, filters, subscription matching, protocol messages
dotnet test tests/PublishIt.IntegrationTests   # needs Docker running (or PUBLISHIT_TEST_PG with wal_level=logical)
```

`RealtimeTests` creates two RLS tables (owner only; one with `REPLICA IDENTITY FULL`) in the publication and one
table outside it, and connects real WebSocket clients to the test server. It covers:
- Plain HTTP → 400; ping/pong; invalid JSON and unknown types → errors; broadcast before joining → refused.
- Broadcast between clients, with and without `self`; HTTP broadcast (anon → 403, service_role → 202 + delivered).
- Subscribe errors: unpublished table (hint with `ALTER PUBLICATION`), missing table, no SELECT grant, bad filter.
- **RLS:** Alice gets only her rows, Bob only his, service_role both.
- Filters (`room=eq.2`) and UPDATE events (no `old_record` without FULL identity).
- `REPLICA IDENTITY FULL`: UPDATE has old values; DELETE gives users only `{id}`, service_role the full old row.
- Expired token → `token_expired`, no changes; after a new `auth` changes flow again. Bad token → `PI-JWT-401`.

To check that a client did *not* get an event, the tests send a later event that it should get and check that this
one arrives first, so there are no sleeps (except waiting for a 2-second token to expire).

### Manual with Docker

```
docker compose -f docker/docker-compose.yml up -d --build
pwsh scripts/smoke-realtime.ps1
```
Expected (2026-12-07 run, token and ids shortened):
```
-> {"type":"auth","ref":"1","payload":{"token":"eyJ…"}}
<- {"type":"ack","ref":"1","payload":{"ok":true}}
-> {"type":"subscribe","channel":"smoke","ref":"2","payload":{"broadcast":{"self":true},"changes":[{"table":"smoke_rt","schema":"public","event":"*"}]}}
<- {"type":"ack","ref":"2","channel":"smoke","payload":{"subscriptions":["s1"],"ok":true}}
<- {"type":"change","channel":"smoke","payload":{"subscription":"s1","schema":"public","table":"smoke_rt","event":"INSERT","record":{"id":2,"owner":"2c48…","body":"yours"},"old_record":{},"commit_timestamp":"2026-12-07T17:07:06.791996Z"}}
ok: own INSERT delivered, other row hidden by RLS
<- {"type":"broadcast","channel":"smoke","payload":{"event":"hello","data":{"n":1}}}
<- {"type":"broadcast","channel":"smoke","payload":{"event":"server","data":{"ok":true}}}
<- {"type":"pong","ref":"9","payload":{}}
Realtime smoke test passed
```

By hand from a browser console (the stack must be running; get the keys with `docker compose -f docker/docker-compose.yml run --rm publishit keys`):
```js
const ws = new WebSocket("ws://localhost:8000/realtime/v1?apikey=<ANON>");
ws.onmessage = e => console.log(e.data);
ws.onopen = () => ws.send(JSON.stringify({type: "subscribe", ref: "1", channel: "demo", payload: {broadcast: {self: true}}}));
// then: ws.send(JSON.stringify({type: "broadcast", channel: "demo", payload: {event: "hi", data: {x: 1}}}))
```
For Postgres Changes, add a table to the publication (`ALTER PUBLICATION publishit_realtime ADD TABLE public.todos;`),
grant SELECT, send `auth` with a user token, subscribe with `changes`, and insert a row in psql.

## Not in this milestone
Presence, private channels, replay of missed changes, multi-node → *Later*. The SDK's realtime client comes in M7b,
and the Studio "enable realtime" toggle in M7.
