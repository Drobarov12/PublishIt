# 02 – Tech Stack

> Decided: .NET 10 backend (D-003), Npgsql + Dapper (D-005), React + Vite Studio (D-004).

## Backend language options

| | .NET (C#) | Go | Node/TypeScript |
|---|---|---|---|
| Team familiarity | ✅ preferred | ➖ | ➖ |
| Postgres driver | **Npgsql**: excellent, supports logical replication natively | pgx: excellent | node-postgres: good. Replication via extra libs |
| WebSockets at scale | Kestrel is very fast | Very good | OK |
| Single binary / small image | AOT possible (limits on reflection) | ✅ native | ➖ |
| Reuse of Supabase code | No | GoTrue is Go | Storage and postgres-meta are TS |

**Recommendation:** .NET. Npgsql's built-in support for logical replication (`Npgsql.Replication`) is a big
advantage for Realtime, and ASP.NET Core covers HTTP, WebSockets, auth and rate limiting out of the box.

## .NET stack

| Area | Choice | Why / notes |
|---|---|---|
| Runtime | **.NET 10 (LTS)** | Long-term support until Nov 2028 |
| Web | ASP.NET Core Minimal APIs | Light and fast. We build dynamic routes anyway |
| DB driver | **Npgsql** | Data source pooling, `NpgsqlDataSource`, replication |
| Data access | Raw Npgsql + **Dapper** for internal tables | REST generates dynamic SQL, so an ORM doesn't help there. EF Core is *not* used (D-005) |
| JSON | System.Text.Json | Postgres builds most JSON itself (`json_agg`), so we mostly stream it through |
| JWT | `Microsoft.IdentityModel.JsonWebTokens` | Issue + validate HS256/ES256 |
| Password hashing | **BCrypt.Net-Next** (bcrypt) | GoTrue-compatible, so we can import Supabase users (D-006) |
| Migrations | Plain `.sql` files + small runner (or **DbUp**) | The SQL is the product, so keep it visible |
| Storage S3 | AWSSDK.S3 (works with MinIO, R2 and similar) | Behind an `IStorageBackend` interface |
| Email | MailKit (SMTP) | Mailpit for local dev |
| Logging | Serilog or `Microsoft.Extensions.Logging` + OpenTelemetry | |
| Tests | xUnit + **Testcontainers** (real Postgres) + FluentAssertions or Shouldly | See [12-testing.md](12-testing.md) |

## Studio (frontend) options — D-004

| Option | ➕ | ➖ |
|---|---|---|
| **Blazor (WebAssembly or Server)** | All C#, shares DTOs with backend | Smaller UI ecosystem (grids, SQL editor) |
| **React + Vite + TypeScript** | Best ecosystem: TanStack Table, Monaco editor, shadcn/ui. Like Supabase Studio | Second language |
| Vue / Svelte | Lighter | Same second-language cost as React |

**Decided (D-004):** React + Vite. Studio is mostly a data grid plus a code editor, and those are best served in the
JS ecosystem. The built SPA is served as static files by the Host, so there is still only one container.

## Solution layout (for Option A – modular monolith)

```
PublishIt/
├─ src/
│  ├─ PublishIt.Host/            # Program.cs, wiring, middleware, serves Studio static files
│  ├─ PublishIt.Core/            # config, JWT, DbSession (role switching), errors, abstractions
│  ├─ PublishIt.Database/        # SQL migrations (embedded) + migration runner
│  ├─ PublishIt.Rest/            # schema cache, URL parser, SQL builder, endpoints
│  ├─ PublishIt.Auth/            # users, sessions, tokens, mailer, endpoints
│  ├─ PublishIt.Storage/         # buckets/objects, backends (Disk, S3), endpoints
│  ├─ PublishIt.Realtime/        # WebSocket server, channels, replication listener
│  └─ PublishIt.Meta/            # schema introspection & DDL for Studio
├─ studio/                       # React + Vite app
├─ clients/
│  └─ js/                        # @publishit/client SDK (TypeScript)
├─ tests/
│  ├─ PublishIt.Rest.Tests/      # unit tests (parser, SQL builder)
│  ├─ PublishIt.IntegrationTests/ # Testcontainers: HTTP → Postgres end-to-end
│  └─ compat/                    # supabase-js test suite (Node) against a running PublishIt
├─ docker/
│  ├─ docker-compose.yml
│  └─ postgres/                  # postgres config (wal_level=logical)
├─ docs/
└─ PublishIt.sln
```

### Alternative layouts we considered

- **Vertical slices inside one project** (`Features/Rest/...`, `Features/Auth/...`): fewer projects and faster to start,
  but the boundaries are only folders, so they are easier to break. Fine if we want the minimum ceremony.
- **Clean Architecture per module** (Domain/Application/Infrastructure ×5): too much ceremony for a system whose
  "domain" is mostly SQL. Not recommended.

> Decided (D-001 / D-003): modular monolith with a project-per-module layout.
