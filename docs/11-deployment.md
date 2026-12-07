# 11 – Configuration & Deployment

## Configuration (environment variables)

All settings can be given as env vars (`PUBLISHIT_*`) or in `appsettings.json` (`PublishIt:*`). Secrets come only from env or a mounted secret file.

| Variable | Default | Description |
|---|---|---|
| `PUBLISHIT_PUBLIC_URL` | `http://localhost:8000` | External base URL (used in emails, `iss`, signed URLs) |
| `PUBLISHIT_DB_HOST/PORT/NAME` | `db/5432/postgres` | |
| `PUBLISHIT_DB_AUTHENTICATOR_PASSWORD` | — (required) | Password for the `authenticator` role |
| `PUBLISHIT_DB_ADMIN_USER` | `postgres` | Admin (superuser) login, D-013 |
| `PUBLISHIT_DB_ADMIN_PASSWORD` | — (required) | Password for the admin user |
| `PUBLISHIT_DB_STATEMENT_TIMEOUT` | `8s` | Per-request timeout for anon/authenticated (service_role: none) |
| `PUBLISHIT_JWT_SECRET` | — (required, ≥32 chars) | Signs access tokens, API keys, signed URLs |
| `PUBLISHIT_JWT_EXPIRY` | `3600` | Access token lifetime (seconds) |
| `PUBLISHIT_ANON_KEY` / `PUBLISHIT_SERVICE_ROLE_KEY` | generated | If not set, they are generated from the secret at first start and printed once |
| `PUBLISHIT_REST_SCHEMAS` | `public` | Exposed schemas |
| `PUBLISHIT_REST_MAX_ROWS` | `1000` | |
| `PUBLISHIT_AUTO_ENABLE_RLS` | `true` | Enable RLS automatically on new tables (D-007) |
| `PUBLISHIT_AUTH_AUTOCONFIRM` | `false` | Skip email confirmation |
| `PUBLISHIT_AUTH_SIGNUP_ENABLED` | `true` | |
| `PUBLISHIT_AUTH_SITE_URL` | public url | Default redirect after verify |
| `PUBLISHIT_AUTH_REDIRECT_ALLOWLIST` | — | Comma-separated allowed `redirect_to` URLs/globs |
| `PUBLISHIT_SMTP_HOST/PORT/USER/PASS/FROM` | — | Email |
| `PUBLISHIT_STORAGE_PATH` | `/data/storage` | Disk backend directory (the only backend for now, D-019). Back it up together with the database |
| `PUBLISHIT_STORAGE_MAX_FILE_SIZE` | `52428800` | Bytes, or with a suffix: `50MB`, `1GB`. Buckets can set a lower limit |
| *Later:* `PUBLISHIT_STORAGE_BACKEND`, `PUBLISHIT_S3_ENDPOINT/REGION/BUCKET/ACCESS_KEY/SECRET_KEY` | — | S3 backend (D-019) |
| `PUBLISHIT_REALTIME_ENABLED` | `true` | `false` turns off the replication listener (Postgres Changes). Broadcast keeps working |
| `PUBLISHIT_REALTIME_MAX_CONNECTIONS` | `1000` | WebSocket connections per server; more → 503 |
| `PUBLISHIT_STUDIO_ENABLED` | `true` | `false` turns Studio off even when credentials are set |
| `PUBLISHIT_STUDIO_USERNAME/PASSWORD` | — | Studio admin login. Studio is on only when both are set (password ≥ 12 chars, D-025) |
| `PUBLISHIT_STUDIO_DIST_PATH` | `studio` next to the binaries | Built Studio files. The Docker image has them; set it to `studio/dist` when running from source |
| `PUBLISHIT_MIGRATE_ON_START` | `true` | |
| `PUBLISHIT_CORS_ORIGINS` | `*` | |

Startup **fails fast** if a required secret is missing or weak.

## Docker Compose (target shape)

```yaml
services:
  db:
    image: postgres:17
    command: ["postgres", "-c", "wal_level=logical", "-c", "max_replication_slots=10",
              "-c", "max_wal_senders=10", "-c", "max_slot_wal_keep_size=2GB"]
    environment:
      POSTGRES_PASSWORD: ${POSTGRES_PASSWORD}
    volumes: [ "db-data:/var/lib/postgresql/data", "./docker/postgres/init:/docker-entrypoint-initdb.d" ]
    healthcheck: { test: ["CMD", "pg_isready", "-U", "postgres"], interval: 5s }

  publishit:
    image: publishit:latest           # API + Studio static files
    depends_on: { db: { condition: service_healthy } }
    ports: [ "8000:8080" ]
    env_file: .env
    volumes: [ "storage-data:/data/storage" ]

  mailpit:                            # dev only
    image: axllent/mailpit
    ports: [ "8025:8025" ]

  # minio:                           # optional, for testing the S3 backend
volumes: { db-data: {}, storage-data: {} }
```

No init script is needed. PublishIt connects as the `postgres` superuser, migrations create the API roles, and the
`authenticator` password is set from env at every startup (D-013).

A `.env.example` plus a `scripts/generate-keys` command (generates the JWT secret, anon key and service key) ship with the repo.

## Production notes

- Put a TLS-terminating reverse proxy in front (Caddy, nginx, Traefik). WebSockets must be allowed on `/realtime/v1`.
- Back up Postgres (pg_dump / WAL archiving) **and** the storage volume or S3 bucket. They must be restored together.
- Disable Studio, or protect it by IP/VPN.
- Monitor: replication slot lag, DB connections, 5xx rate, realtime connection count.
- Image: multi-stage Dockerfile (Node builds Studio → .NET SDK builds API → `aspnet` runtime image, non-root user).

## Local development

```
docker compose up db mailpit       # infra
dotnet run --project src/PublishIt.Host
cd studio && npm run dev           # Vite dev server proxies /meta, /rest, ... to the Host
```
