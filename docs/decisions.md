# Decision Log

Status: **Decided** · **Proposed** (recommendation, waiting for confirmation) · **Open** (needs discussion)

| ID | Decision | Status | Choice | Doc |
|---|---|---|---|---|
| D-000 | MVP scope | **Decided** 2026-12-06 | Database + REST, Auth, RLS, Storage, Realtime, minimal Studio. Self-hosted, one project per deployment. PostgreSQL only | [00](00-vision-and-scope.md) |
| D-001 | System structure | **Decided** 2026-12-06 | Modular monolith: one ASP.NET Core host with a project per module. Realtime is kept isolated so it can move out later (Option D) | [01](01-architecture.md) |
| D-002 | Client SDK & API compatibility | **Decided** 2026-12-06 | We write **our own SDK** (`publishit-js`), but the REST, Auth and Storage HTTP APIs stay **supabase-compatible**, so supabase-js also works for those | [14](14-client-sdk.md) |
| D-003 | Backend language & layout | **Decided** 2026-12-06 | .NET 10 LTS, project-per-module solution | [02](02-tech-stack.md) |
| D-004 | Studio frontend | **Decided** 2026-12-06 | React + Vite + TypeScript, served as static files by the Host | [02](02-tech-stack.md), [10](10-studio.md) |
| D-005 | Data access | **Decided** 2026-12-06 | Npgsql + Dapper, plain SQL migrations, no EF Core | [02](02-tech-stack.md) |
| D-006 | Password hashing | **Decided** 2026-12-06 | bcrypt (GoTrue-compatible, so users can be imported from Supabase) | [06](06-auth.md) |
| D-007 | Auto-enable RLS on new tables | **Decided** 2026-12-06 | **On by default** (event trigger). Can be disabled with `PUBLISHIT_AUTO_ENABLE_RLS=false`. Studio still warns on tables without RLS | [03](03-database.md) |
| D-008 | API key model | **Decided** 2026-12-06 | Classic anon / service_role JWT keys | [04](04-request-pipeline.md) |
| D-009 | JWT signing | **Decided** 2026-12-06 | HS256 shared secret for MVP. ES256 + JWKS is *Later* | [04](04-request-pipeline.md) |
| D-010 | Realtime protocol | **Decided** 2026-12-06 | **Our own simple JSON protocol** (not Phoenix). Realtime clients use publishit-js | [09](09-realtime.md) |
| D-011 | Studio admin accounts | **Decided** 2026-12-06 | Single admin from env, HttpOnly cookie session | [10](10-studio.md) |

## Notes on the reasoning

- **D-001:** One process, one deploy, and shared security code. Microservices add ops cost without benefit for a single project.
- **D-002 + D-010:** We want our own clean protocol for Realtime, which means we need our own client anyway. Keeping the HTTP APIs supabase-compatible costs little and gives us a free, battle-tested test client (supabase-js) for REST, Auth and Storage.
- **D-007:** Supabase's biggest footgun is a new table being readable by anyone with the anon key. We choose secure by default.
- **D-008/D-009:** The simplest model that is compatible with supabase-js. Key rotation and asymmetric keys go in the backlog.

## How to record a decision

When a decision is made, change its status to **Decided**, write the final choice and the date, and add one or two
lines on *why* (and what we rejected). Keep the history: don't delete rows. If a decision changes, add a new row
(for example D-010b) that says what it replaces.
