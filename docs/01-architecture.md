# 01 – Architecture

## How Supabase does it (reference)

```
             ┌──────────── Kong (API gateway, API-key check) ────────────┐
 client ───▶ │ /rest/v1 → PostgREST (Haskell)                             │
             │ /auth/v1 → GoTrue (Go)                                     │
             │ /storage/v1 → Storage API (TypeScript) ──▶ S3 / disk       │
             │ /realtime/v1 → Realtime (Elixir)                           │
             │ /pg → postgres-meta (TypeScript)   ◀── Studio (Next.js)    │
             └────────────────────────────┬───────────────────────────────┘
                                          ▼
                                     PostgreSQL
```

Each service is independent and talks to Postgres directly. Because they all trust the same **JWT secret**,
any service can verify a token that was issued by GoTrue.

## PublishIt components (logical)

| Component | Responsibility | Supabase equivalent |
|---|---|---|
| **Gateway / Pipeline** | Routing, API-key check, JWT validation, CORS, rate limits | Kong |
| **Rest** | Turn HTTP requests into safe SQL | PostgREST |
| **Auth** | Users, sessions, tokens, emails | GoTrue |
| **Storage** | Bucket/object metadata in Postgres, bytes in a file backend | Storage API |
| **Realtime** | WebSockets, Postgres changes stream, broadcast | Realtime |
| **Meta** | Inspect and change the schema (tables, columns, policies) for Studio | postgres-meta |
| **Studio** | Web dashboard | Studio |
| **Postgres** | Data, RLS, roles, functions | Postgres |

## Core request flow (the most important idea)

Every data request, whether REST, Storage or a Realtime permission check, goes through the same steps:

```
1. Client sends:   apikey: <anon key>     Authorization: Bearer <user JWT or anon key>
2. Pipeline:       validate apikey → validate JWT → extract claims (sub, role, ...)
3. Open DB connection as the low-privilege "authenticator" login role
4. BEGIN;
   SET LOCAL ROLE authenticated;                                -- from JWT "role" claim
   SELECT set_config('request.jwt.claims', '<claims json>', true);
5. Run the generated SQL. Postgres applies RLS using auth.uid() and friends.
6. COMMIT; return JSON
```

Because the role and claims are set **per transaction** (`SET LOCAL`, `set_config(..., true)`),
pooled connections are safe to reuse. Details are in [04-request-pipeline.md](04-request-pipeline.md).

## Structural options

The user asked to keep the structure open. Here are the realistic options. The decision is **D-001**.

### Option A – Modular monolith (recommended)

One ASP.NET Core process hosts all modules. Each module is its own project with clear boundaries
(no reaching into another module's internals).

```
                 ┌──────────── PublishIt.Host (one process) ────────────┐
 client ───────▶ │ Pipeline middleware (api key, JWT, CORS)            │
                 │  ├─ /rest/v1      → Rest module                      │
                 │  ├─ /auth/v1      → Auth module                      │
                 │  ├─ /storage/v1   → Storage module ──▶ disk / S3     │
                 │  ├─ /realtime/v1  → Realtime module (WebSocket)      │
                 │  └─ /meta/v1      → Meta module   ◀── Studio (SPA)   │
                 └────────────────────────┬─────────────────────────────┘
                                          ▼
                                     PostgreSQL
```

- ➕ One deploy, one config, one log stream. Simplest to run and debug.
- ➕ Shared code (JWT, DB role switching, errors) without network hops.
- ➕ Fits G1 and G3.
- ➖ Realtime and REST scale together. That is fine for a single project.
- ➖ A bug or memory leak in one module affects all of them.

Modules can be split later if needed. Each one only depends on `PublishIt.Core`, so moving it into its own
host is mostly packaging work.

### Option B – Microservices like Supabase

Separate processes for each component, with a gateway in front (YARP in .NET, or Kong/Caddy).

- ➕ Independent scaling and deploys. Closest to Supabase.
- ➖ Many containers, service-to-service config, harder local dev.
- ➖ A lot of overhead for a small team and a single-project product.

### Option C – Compose existing OSS, write only glue

Run the real PostgREST and GoTrue and write only Storage, Realtime and Studio ourselves.

- ➕ Fastest route to a working product.
- ➖ Defeats the purpose (learning and owning the code). Mixed languages. Mentioned only for completeness.

### Option D – Hybrid

A monolith for Rest, Auth, Storage and Meta, plus a separate Realtime process, because Realtime is long-lived,
stateful and holds a replication slot.

- A reasonable *later* step if Realtime load grows. Start with A, but keep Realtime isolated behind
  interfaces so it can move out.

**Recommendation:** start with **Option A** and keep module boundaries strict, with **Option D** as the planned
escape hatch.

## Cross-cutting concerns

| Concern | Approach |
|---|---|
| Error format | One JSON shape everywhere: `{ "code", "message", "details", "hint" }` (PostgREST style) |
| Logging | Structured logs (Serilog or built-in) with a request id and user id, never tokens or passwords |
| Config | Environment variables plus appsettings, see [11-deployment.md](11-deployment.md) |
| Health | `/health` (liveness) and `/health/ready` (DB reachable, migrations applied) |
| CORS | Configurable allowed origins, default `*` for anon access like Supabase |
| Rate limiting | ASP.NET Core rate limiter on auth endpoints (signup, token, recover) |
| Observability | OpenTelemetry traces/metrics (optional exporter) |

## Module dependency rule

```
Host ──▶ Rest, Auth, Storage, Realtime, Meta ──▶ Core
```
- Modules **never** reference each other directly.
- When one needs another, it goes through an interface in Core, for example Storage asks Core for the current user's claims, not Auth.
- Auth owns the `auth` schema, Storage owns the `storage` schema. Other modules only read them through SQL functions.
