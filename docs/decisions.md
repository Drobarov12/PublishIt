# Decision Log

Status: **Decided** · **Proposed** (recommendation, waiting for confirmation) · **Open** (needs discussion)

| ID | Decision | Status | Choice | Doc |
|---|---|---|---|---|
| D-000 | MVP scope | **Decided** 2026-12-06 | Database + REST, Auth, RLS, Storage, Realtime, minimal Studio. Self-hosted, one project per deployment. PostgreSQL only | [00](00-vision-and-scope.md) |
| D-001 | System structure | **Decided** 2026-12-06 | Modular monolith: one ASP.NET Core host with a project per module. Realtime is kept isolated so it can move out later (Option D) | [01](01-architecture.md) |
| D-002 | Client SDK & API compatibility | ~~Decided~~ **Replaced by D-002b** | ~~Own SDK + supabase-compatible REST/Auth/Storage~~ | [14](14-client-sdk.md) |
| D-002b | Client SDK & API compatibility | **Decided** 2026-12-06 | **Own API and own SDK** (`@publishit/client`). No supabase-js wire compatibility. Supabase is inspiration only | [14](14-client-sdk.md) |
| D-003 | Backend language & layout | **Decided** 2026-12-06 | .NET 10 LTS, project-per-module solution | [02](02-tech-stack.md) |
| D-004 | Studio frontend | **Decided** 2026-12-06 | React + Vite + TypeScript, served as static files by the Host | [02](02-tech-stack.md), [10](10-studio.md) |
| D-005 | Data access | **Decided** 2026-12-06 | Npgsql + Dapper, plain SQL migrations, no EF Core | [02](02-tech-stack.md) |
| D-006 | Password hashing | **Decided** 2026-12-06 | bcrypt | [06](06-auth.md) |
| D-007 | Auto-enable RLS on new tables | **Decided** 2026-12-06 | **On by default** (event trigger). Can be disabled with `PUBLISHIT_AUTO_ENABLE_RLS=false`. Studio still warns on tables without RLS | [03](03-database.md) |
| D-008 | API key model | **Decided** 2026-12-06 | Classic anon / service_role JWT keys | [04](04-request-pipeline.md) |
| D-009 | JWT signing | **Decided** 2026-12-06 | HS256 shared secret for MVP. ES256 + JWKS is *Later* | [04](04-request-pipeline.md) |
| D-010 | Realtime protocol | **Decided** 2026-12-06 | **Our own simple JSON protocol** (not Phoenix). Realtime clients use publishit-js | [09](09-realtime.md) |
| D-011 | Studio admin accounts | **Decided** 2026-12-06 | Single admin from env, HttpOnly cookie session | [10](10-studio.md) |
| D-012 | Moving the existing Supabase project | **Decided** 2026-12-06 | The new app version migrates each user **on their next login**: it creates the PublishIt account with the password it has at that moment, then uploads the user's local data. No hash export, no server-side import tool | [15](15-migration-from-supabase.md) |
| D-013 | DB admin connection | **Decided by Claude** 2026-12-06 (review) | The admin pool logs in as a **superuser** (default `postgres`). Migrations create the API roles and the authenticator password is synced from config at startup. No init script | [03](03-database.md) |
| D-014 | API key generation | **Decided by Claude** 2026-12-06 (review) | If not configured, anon/service keys are derived **deterministically** from the JWT secret (fixed iat/exp), so nothing needs storing. Print them with `dotnet run -- keys`. Rotating the secret rotates the keys | [04](04-request-pipeline.md) |
| D-015 | REST write semantics | **Decided by Claude** 2026-12-07 (review) | `return=minimal` is the default (201/204, no body, `Content-Range: */N` with the affected count). PATCH/DELETE without filters → 400 unless service_role. `order`/`limit` on writes → 400. A single-object `Accept` with ≠1 written row → 406 **and the write is rolled back** | [05](05-rest-api.md) |
| D-016 | Bulk insert with different keys per row | **Decided by Claude** 2026-12-07 (review) | Columns = union of all keys. A row that leaves a key out gets the **column default** (identity → next sequence value), not NULL | [05](05-rest-api.md) |
| D-017 | OpenAPI document | **Decided by Claude** 2026-12-07 (review) | `GET /rest/v1/` needs the **service_role** key (403 otherwise). It lists every table and function, so it is not public | [05](05-rest-api.md) |
| D-018 | RPC rules | **Decided by Claude** 2026-12-07 (review) | Arguments by name; overload chosen by argument names. `GET` only for STABLE/IMMUTABLE functions (405 otherwise). A function with one **unnamed** json/jsonb argument receives the whole body. Functions run as the caller (RLS applies) unless declared SECURITY DEFINER | [05](05-rest-api.md) |
| D-019 | Storage backends in the MVP | **Decided by Claude** 2026-12-07 (review) | **Disk only.** The S3 backend moves to *Later*; the `IStorageBackend` interface is ready for it | [08](08-storage.md) |
| D-020 | Storage backend keys | **Decided by Claude** 2026-12-07 (review) | Keys are `{bucket}/{xx}/{random guid}` per upload, never derived from the object name. Move = metadata update; replaced bytes are deleted after commit; an hourly job removes orphans | [08](08-storage.md) |
| D-021 | Storage JSON style | **Decided by Claude** 2026-12-07 (review) | snake_case (`expires_in`, `signed_url`, `bucket_id`, `sort_by`), like REST and Auth. Delete-many takes `names` | [08](08-storage.md) |
| D-022 | Serving user files | **Decided by Claude** 2026-12-07 (review) | Downloads send `nosniff` and `Content-Security-Policy: sandbox`; non-public downloads are `Cache-Control: private` | [08](08-storage.md) |
| D-023 | Realtime replication slot | **Decided by Claude** 2026-12-07 (review) | A **temporary** pgoutput slot per server start, not a permanent named slot. Delivery is at-most-once: changes while the server is down are not replayed | [09](09-realtime.md) |
| D-024 | Realtime change visibility | **Decided by Claude** 2026-12-07 (review) | INSERT/UPDATE: the row is selected by primary key **as the subscriber** at dispatch time (RLS + GRANTs decide). DELETE: sent to every subscriber, but users get **only the primary key** in `old_record` (service_role gets the full row). Tables without a primary key: only service_role gets events | [09](09-realtime.md) |
| D-025 | Studio login details | **Decided by Claude** 2026-12-07 (review) | Studio is on only when username **and** password (≥ 12 chars) are set. Stateless HMAC cookie, 12 h, HttpOnly + SameSite=Strict, plus a required `X-PublishIt-Studio` header. A session becomes service_role **on the server** (Meta API + proxy to rest/auth/storage); only failed logins are throttled (10/min/IP) | [10](10-studio.md) |
| D-026 | Studio table data | **Decided by Claude** 2026-12-07 (review) | The table editor reads and writes rows with SQL through `/meta/v1/query` (text literals cast to the column type), not through REST. Works for every schema, view and type; RLS does not apply (Studio is the admin). TanStack Table dropped from D-004: plain Mantine tables are enough | [10](10-studio.md) |


## Notes on the reasoning

- **D-001:** One process, one deploy, and shared security code. Microservices add ops cost without benefit for a single project.
- **D-002b + D-010:** There is only one small Supabase project to move, and the app itself will move it (D-012). So matching Supabase's wire formats buys nothing, and our own API is free to be simpler. (D-002 kept supabase-js compatibility for REST/Auth/Storage. It was replaced the same day once the migration plan was clear.)
- **D-007:** Supabase's biggest footgun is a new table being readable by anyone with the anon key. We choose secure by default.
- **D-008/D-009:** The simplest model that works. Key rotation and asymmetric keys go in the backlog.
- **D-013:** Event triggers, BYPASSRLS roles and replication all need superuser-level rights, and Supabase's `supabase_admin` is a superuser too. A separate least-privilege admin role would add setup steps without real security gain for a single-project self-host.
- **D-014:** Generating random keys would need storage (a file or table) and a way to show them later. Deterministic keys avoid both.
- **D-015:** `return=minimal` avoids `RETURNING`, which needs a SELECT policy too, so insert-only tables (for example a feedback form) work. Rolling back on 406 means a client asking for "exactly one row" never changes more than it expected.
- **D-016:** PostgREST's default turns a missing key into NULL, which breaks NOT NULL columns with defaults and surprises users. The defaults come from `pg_catalog`, so no user text reaches the SQL. Cost: rows with different keys use a slightly slower `jsonb` path. In a bulk **upsert**, a left-out key also updates an existing row to the default, so send the same keys in every row.
- **D-019:** One self-hosted project with one small app: a Docker volume is enough, and it is backed up with the VM. S3 adds an SDK, credentials and a MinIO test setup for no current need.
- **D-020:** File paths from user input are the classic storage vulnerability (`../`), and file systems differ on case and reserved names. Random keys avoid all of it and make replace-while-downloading safe.
- **D-022:** The API origin also serves the auth endpoints; a user-uploaded `.html` opened directly must not run JavaScript there.
- **D-023:** A permanent slot only helps if the server replays missed changes, which clients can't use anyway (they reload on reconnect, like with Supabase). Its risk is real: a slot nobody reads keeps WAL forever and fills the disk. A temporary slot disappears with its connection.
- **D-024:** With `REPLICA IDENTITY FULL` the WAL has the whole deleted row, and RLS can no longer be checked, so sending it would leak rows to users who could never read them. The key alone tells a client which row to remove.
- **D-025:** No user table or server-side session store for a single admin. Keeping the key on the server means a stolen Studio page or XSS in an app cannot copy it out of the browser's storage. Turning Studio off when it has no password avoids an open admin panel after a careless deploy.
- **D-026:** REST only sees exposed schemas and converts JSON to Postgres types by itself; text literals with a cast round-trip exactly what Postgres prints (timestamps, numerics, arrays, enums) with one code path.
- **D-018:** Volatile functions may change data, and GET requests can be repeated by browsers and caches. Picking overloads by name keeps the rule simple; types would need JSON-to-Postgres type guessing.

## How to record a decision

When a decision is made, change its status to **Decided**, write the final choice and the date, and add one or two
lines on *why* (and what we rejected). Keep the history: don't delete rows. If a decision changes, add a new row
(for example D-010b) that says what it replaces.
