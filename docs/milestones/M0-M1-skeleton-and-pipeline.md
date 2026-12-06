# M0 + M1: Skeleton, Database Foundation & Request Pipeline

Status: **Implemented**, 2026-12-06. Unit tests pass (45). Integration tests (31) **pass in CI** (GitHub Actions,
real postgres:17). Not run locally yet, because the dev machine has no Docker or Postgres ([Q-001](../questions.md#q-001)).

## What was built

| Area | Where | Notes |
|---|---|---|
| Solution layout | `PublishIt.slnx`, `src/`, `tests/` | .NET 10, project per module (D-001, D-003). Rest, Auth and the other modules are added in their milestones |
| Configuration | `src/PublishIt.Core/Configuration/PublishItOptions.cs` | Flat `PUBLISHIT_*` keys (env vars or appsettings). Fails fast on missing or weak secrets |
| JWT | `src/PublishIt.Core/Security/JwtService.cs` | HS256 only (`alg: none` and other algorithms are rejected), exp required, 30 s clock skew |
| API keys | `src/PublishIt.Core/Security/ApiKeys.cs` | anon + service_role JWTs, **derived deterministically from the secret** (D-014) |
| Pipeline | `src/PublishIt.Core/Http/PublishItAuthMiddleware.cs` | Protects `/rest/v1`, `/auth/v1`, `/storage/v1`, `/realtime/v1`, `/system/v1` |
| DB session | `src/PublishIt.Core/Data/DbSession.cs` | Runs `BEGIN` + `set_config('role'/'request.jwt.claims'/statement_timeout, …, true)` |
| Error format | `src/PublishIt.Core/Http/ApiErrors.cs` | `{code, message, details, hint}`. Postgres SQLSTATE → HTTP status mapping |
| Migrations | `src/PublishIt.Database/Migrations/*.sql` + `MigrationRunner.cs` | Embedded SQL, checksums (line-ending safe), advisory lock, one transaction per file |
| Startup | `src/PublishIt.Host/StartupTasks.cs` | Validate config → migrate → sync settings and authenticator password |
| Endpoints | `src/PublishIt.Host/Endpoints.cs` | `/health`, `/health/ready`, `/system/v1/whoami` |
| CLI | `src/PublishIt.Host/Cli.cs` | `keys`, `migrate` |
| Docker | `Dockerfile`, `docker/docker-compose.yml`, `docker/.env.example` | Not run yet (no Docker on the dev machine) |
| CI | `.github/workflows/ci.yml` | Build + unit + integration tests (Testcontainers) + docker build |

### Migrations so far

| File | Content |
|---|---|
| `0001_extensions` | `extensions` schema with pgcrypto, citext |
| `0002_roles` | `anon`, `authenticated`, `service_role` (BYPASSRLS), `authenticator` (LOGIN NOINHERIT), grants, default privileges |
| `0003_publishit_schema` | `publishit.settings` |
| `0004_auth_helpers` | `auth.jwt()`, `auth.uid()`, `auth.role()`, `auth.email()` |
| `0005_schema_reload_notify` | Event triggers → `NOTIFY publishit_schema_reload` on any DDL |
| `0006_auto_enable_rls` | Event trigger: RLS on for new tables in exposed schemas (D-007) |

## How to test

### 1. Automated: unit tests (no database needed)

```
dotnet test tests/PublishIt.UnitTests
```
These cover JWT validation (expired, wrong secret, `alg: none`, tampered payload, missing role), API key
determinism, config validation, the SQLSTATE → HTTP mapping, and migration ordering and checksums.

### 2. Automated: integration tests (need Postgres)

Choose **one**:

```
# a) With Docker running, Testcontainers starts postgres:17 automatically
dotnet test tests/PublishIt.IntegrationTests

# b) With any Postgres 16+ you already have (needs a superuser; a temp database is created and dropped)
$env:PUBLISHIT_TEST_PG = "Host=localhost;Port=5432;Username=postgres;Password=postgres"   # PowerShell
dotnet test tests/PublishIt.IntegrationTests
```

What they prove:
- **Startup:** migrations apply, are recorded, and re-running them is a no-op. `/health/ready` is 200. Roles have the right attributes. Settings are synced.
- **Auto RLS:** a new `public` table gets RLS on. A table in a non-exposed schema does not.
- **Schema notify:** DDL sends `publishit_schema_reload`.
- **Pipeline:** no key or a wrong key → 401. The anon key runs as `anon`. The service key runs as `service_role`. A user JWT runs as `authenticated` and `auth.uid()` returns the `sub`. Expired, foreign-secret and Basic-auth requests → 401. A non-API role → 403. CORS preflight works without a key. 40 concurrent mixed requests never mix identities.
- **RLS contract:** users see only their own rows, anon sees nothing without a policy, and service_role sees everything. A user can't insert, update or delete someone else's rows. Uncommitted sessions roll back. Role and claims never leak back into the pool. `authenticator` alone has no table access.

### 3. Manual: run the server

```
# Postgres on localhost:5432 with user postgres/postgres (for example: docker compose -f docker/docker-compose.yml up -d db)
dotnet run --project src/PublishIt.Host                  # http://localhost:8000, Development settings
dotnet run --project src/PublishIt.Host -- keys          # prints anon + service_role keys
```

Then:

```
curl http://localhost:8000/health/ready
# {"status":"ready"}

curl http://localhost:8000/system/v1/whoami
# 401 {"code":"PI-KEY-401","message":"No API key found in request",...}

curl -H "apikey: <ANON_KEY>" http://localhost:8000/system/v1/whoami
# {"role":"anon","dbRole":"anon","authUid":null,...}

curl -H "apikey: <SERVICE_KEY>" http://localhost:8000/system/v1/whoami
# {"role":"service_role","dbRole":"service_role",...}
```

A user token can be tested once Auth (M3) issues them. Until then, the integration tests mint user tokens directly.

### 4. Manual: full Docker stack

```
cp docker/.env.example docker/.env      # edit the secrets
docker compose -f docker/docker-compose.yml up -d --build
curl http://localhost:8000/health/ready
docker compose -f docker/docker-compose.yml run --rm publishit keys
```

## Known gaps / follow-ups

- Integration tests and the Docker image haven't been run on this machine yet ([Q-001](../questions.md#q-001)). CI will run both on push.
- The authenticator password is set with `ALTER ROLE ... PASSWORD` at startup. With `log_statement=ddl` or `all`, Postgres would log it. Don't enable that, or move to a pre-hashed SCRAM secret later.
- Rate limiting is planned for M3 (auth endpoints).
