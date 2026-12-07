# 13 – Roadmap & Milestones

Build order matters. The **request pipeline + RLS** must be solid before anything else builds on it.

## MVP milestones

| # | Milestone | Deliverables | Depends on |
|---|---|---|---|
| **M0** ✅ | Skeleton | Solution layout, Host, Core config, Docker Compose (db + mailpit), migration runner, roles migration, health endpoints, CI | Decisions D-001, D-003 |
| **M1** ✅ | Pipeline & keys | API key + JWT middleware, `DbSession` role switching, error format, key generation | M0 |
| **M2** ✅ | REST read | Schema cache + reload, parser, SQL builder for SELECT (filters, order, paging, count, single object), OpenAPI | M1 |
| **M3** ✅ | Auth | auth schema, signup/token/refresh/logout/user, email confirm + recovery, admin API, rate limits | M1 |
| **M4** ✅ | REST write + RLS | INSERT/UPDATE/DELETE/upsert, RPC, OpenAPI (moved here from M2), **RLS security test suite** for writes. (Embeds and `auth.*` helpers were already done in M2/M1) | M2, M3 |
| **M5** ✅ | Storage | Schemas + policies, disk backend, upload/download/list/move/copy/delete, signed URLs, orphan cleanup. (S3 backend → *Later*, D-019) | M4 |
| **M6** ✅ | Realtime | WebSocket + own protocol, broadcast (WebSocket + HTTP), logical replication listener (temporary slot, D-023), postgres_changes + RLS checks (D-024) | M4 |
| **M7** ✅ | Studio | Login, Meta API, Table editor, SQL editor, Auth users, Policies, Storage browser, Functions, Settings | M5, M6 (partially parallel from M4) |
| **M7b** | Client SDK | `@publishit/client`: core, auth (auto refresh), rest builder, storage, realtime. Grows with each milestone from M3 onward | M3 → M6 |
| **M8** | Hardening & release | SDK tests green, docs/quick-start, Docker image, example todo app, load smoke test | all |
| **M9** | Move the real app | Recreate schema + policies, ship the app version with on-login migration, monitor, then shut down Supabase ([15](15-migration-from-supabase.md)) | M8 |

```
M0 → M1 ─┬→ M2 ─┐
         └→ M3 ─┴→ M4 ─┬→ M5 ─┐
                       └→ M6 ─┼→ M8
              (M7 Studio from M4, in parallel) ┘
```

M2 and M3 can be developed in parallel, and so can M5, M6 and M7.

## Later (post-MVP backlog)

**Auth:** OAuth providers, magic link/OTP, MFA, anonymous users, custom access token hook, SSO
**REST:** nested embeds, JSON filters, full-text search, aggregates, CSV, `Prefer: missing=null`, PUT, variadic RPC args
**Storage:** S3 backend (D-019), TUS resumable uploads, image transformations, S3 protocol endpoint, batch signing
**Realtime:** Presence, private channels with RLS, multi-node backplane, replay of missed changes, more than one filter per subscription
**Platform:** CLI (`publishit init/migrate/gen types`), TypeScript type generation from schema, Edge/serverless functions (maybe .NET or JS via a runtime), Cron jobs (pg_cron), Queues, Vector (pgvector) helpers
**Ops:** Multi-project control plane, backups UI, logs explorer, metrics dashboard, asymmetric JWT keys / key rotation
**Studio:** schema visualizer, policy tester, multi-user admin, CSV import
