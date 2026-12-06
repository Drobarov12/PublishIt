# 12 – Testing Strategy

The product is mostly "HTTP → SQL → Postgres security". So the most valuable tests run against a **real Postgres**.

## Test layers

| Layer | Tool | What | Example |
|---|---|---|---|
| **Unit** | xUnit | Pure logic: URL parser, filter grammar, SQL builder output, JWT helpers, path validation | `?or=(a.eq.1,b.gt.2)` parses into the expected AST. SQL builder never interpolates values |
| **Integration** | xUnit + Testcontainers (postgres:17) + `WebApplicationFactory` | Full HTTP → DB per module | Signup → login → insert todo → select returns only own todo |
| **Security / RLS** | Same as integration | The "must never happen" list from [07](07-row-level-security.md) | User B gets 0 rows / 404 / no realtime event for A's data |
| **SDK** | `@publishit/client` integration tests (vitest) against a running PublishIt in Docker | All features, including realtime | `pi.auth.signUp`, `pi.from().select()`, `pi.storage.upload`, `pi.realtime.channel().onChange()` |
| **Compatibility** | Node + **supabase-js** (pinned version) against a running PublishIt in Docker | REST, Auth and Storage stay supabase-compatible (D-002) | `supabase.auth.signUp`, `from().select().eq()`, `storage.upload` |
| **Migrations** | Integration | Apply all migrations to an empty DB. Re-running is a no-op | |
| **Load (later)** | k6 or NBomber | REST throughput, realtime fan-out | |

## Rules

- Each integration test class gets a fresh database (create from a template DB, which is fast) or uses a transaction plus cleanup.
- Security tests are **required** for every new endpoint that touches user data. A PR without them is incomplete.
- The SQL builder gets snapshot tests (Verify library) so we can see every change in generated SQL during review.
- Fuzz the REST parser with random/malformed query strings. It must return 400, never 500, and never produce SQL with user text in identifiers.

## CI (GitHub Actions)

```
build → unit tests → integration tests (Testcontainers, Docker available on ubuntu runners)
      → docker build → compose up → SDK tests + compat tests (supabase-js) → publish image (on main)
```

## Definition of done (per feature)
1. Doc in `docs/` updated
2. Unit + integration tests
3. RLS/security tests where user data is involved
4. SDK support + test if the feature is client-facing, and a supabase-js compat test for REST, Auth and Storage
