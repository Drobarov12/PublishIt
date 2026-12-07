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


## Notes on the reasoning

- **D-001:** One process, one deploy, and shared security code. Microservices add ops cost without benefit for a single project.
- **D-002b + D-010:** There is only one small Supabase project to move, and the app itself will move it (D-012). So matching Supabase's wire formats buys nothing, and our own API is free to be simpler. (D-002 kept supabase-js compatibility for REST/Auth/Storage. It was replaced the same day once the migration plan was clear.)
- **D-007:** Supabase's biggest footgun is a new table being readable by anyone with the anon key. We choose secure by default.
- **D-008/D-009:** The simplest model that works. Key rotation and asymmetric keys go in the backlog.
- **D-013:** Event triggers, BYPASSRLS roles and replication all need superuser-level rights, and Supabase's `supabase_admin` is a superuser too. A separate least-privilege admin role would add setup steps without real security gain for a single-project self-host.
- **D-014:** Generating random keys would need storage (a file or table) and a way to show them later. Deterministic keys avoid both.

## How to record a decision

When a decision is made, change its status to **Decided**, write the final choice and the date, and add one or two
lines on *why* (and what we rejected). Keep the history: don't delete rows. If a decision changes, add a new row
(for example D-010b) that says what it replaces.
