# Decision Log

Status: **Decided** · **Proposed** (recommendation, waiting for confirmation) · **Open** (needs discussion)

| ID | Decision | Status | Choice / Recommendation | Doc |
|---|---|---|---|---|
| D-000 | MVP scope | **Decided** | Database + REST, Auth, RLS, Storage, Realtime, minimal Studio. Self-hosted, one project per deployment. PostgreSQL only | [00](00-vision-and-scope.md) |
| D-001 | System structure | Proposed | Modular monolith (Option A), with Realtime split-out (Option D) as the escape hatch | [01](01-architecture.md) |
| D-002 | supabase-js compatibility | Proposed | Yes for REST, Auth and Storage URL shapes, responses and error codes. Realtime: see D-010 | [00](00-vision-and-scope.md) |
| D-003 | Backend language & layout | Proposed | .NET 10 LTS, project-per-module solution | [02](02-tech-stack.md) |
| D-004 | Studio frontend | Open | Recommend React + Vite + TS, alternative Blazor | [02](02-tech-stack.md), [10](10-studio.md) |
| D-005 | Data access | Proposed | Npgsql + Dapper, no EF Core | [02](02-tech-stack.md) |
| D-006 | Password hashing | Proposed | bcrypt (GoTrue-compatible) | [06](06-auth.md) |
| D-007 | Auto-enable RLS on new tables | Open | Off by default plus a Studio warning, or on by default? | [03](03-database.md) |
| D-008 | API key model | Proposed | Classic anon/service_role JWT keys for MVP | [04](04-request-pipeline.md) |
| D-009 | JWT signing | Proposed | HS256 shared secret for MVP. ES256 + JWKS later | [04](04-request-pipeline.md) |
| D-010 | Realtime protocol | Open | Implement a Phoenix Channels subset (supabase-js compatible), with a fallback of our own protocol + TS client | [09](09-realtime.md) |
| D-011 | Studio admin accounts | Proposed | Single admin from env for MVP | [10](10-studio.md) |

## How to record a decision

When a decision is made, change its status to **Decided**, write the final choice and the date, and add one or two
lines on *why* (and what we rejected). Keep the history: don't delete rows.
