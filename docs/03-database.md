# 03 – Database Foundation

## Postgres version and settings

- **PostgreSQL 16+** (17 preferred).
- Required settings:
  - `wal_level = logical` (Realtime, see [09-realtime.md](09-realtime.md))
  - `max_replication_slots >= 4`, `max_wal_senders >= 4`
- Extensions used: `pgcrypto` (gen_random_uuid, digest), `citext` (optional, for emails).
- We ship our own `docker/postgres` image or config on top of the official `postgres` image. We do *not* depend on the `supabase/postgres` image.

## Schemas

| Schema | Owner module | Exposed via REST? | Purpose |
|---|---|---|---|
| `public` | user | ✅ (default) | The app's tables |
| `auth` | Auth | ❌ | Users, sessions, refresh tokens, helper functions |
| `storage` | Storage | ❌ (own API) | Buckets and objects metadata |
| `realtime` | Realtime | ❌ | Publication config, broadcast authorization (later) |
| `publishit` | Core | ❌ | Internal: migration history, settings |

The list of exposed schemas is configurable (`PUBLISHIT_REST_SCHEMAS=public,api`).

## Roles

This is the same model Supabase and PostgREST use.

| Role | Login? | Purpose |
|---|---|---|
| admin (`PUBLISHIT_DB_ADMIN_USER`, default `postgres`) | ✅ | **Superuser** (D-013). Owner of internal schemas. Used by the migration runner, internal tables and Meta (DDL)
| `authenticator` | ✅ | The role the API connects as. `NOINHERIT`, so it can do nothing by itself. It only switches to the roles below |
| `anon` | ❌ | Requests without a user (anon key only) |
| `authenticated` | ❌ | Requests with a valid user JWT |
| `service_role` | ❌ | Trusted servers. Has `BYPASSRLS` |

```sql
CREATE ROLE anon NOLOGIN NOINHERIT;
CREATE ROLE authenticated NOLOGIN NOINHERIT;
CREATE ROLE service_role NOLOGIN NOINHERIT BYPASSRLS;
CREATE ROLE authenticator LOGIN NOINHERIT;   -- password set at every startup from PUBLISHIT_DB_AUTHENTICATOR_PASSWORD
GRANT anon, authenticated, service_role TO authenticator;

GRANT USAGE ON SCHEMA public TO anon, authenticated, service_role;
ALTER DEFAULT PRIVILEGES IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO anon, authenticated, service_role;
ALTER DEFAULT PRIVILEGES IN SCHEMA public
  GRANT USAGE, SELECT ON SEQUENCES TO anon, authenticated, service_role;
ALTER DEFAULT PRIVILEGES IN SCHEMA public
  GRANT EXECUTE ON FUNCTIONS TO anon, authenticated, service_role;
```

> Like Supabase, table privileges are wide open and **RLS is the real access control**. This is dangerous if a
> user forgets to enable RLS. Mitigations:
> - Studio shows a clear warning badge on tables without RLS.
> - **`PUBLISHIT_AUTO_ENABLE_RLS=true` (default, D-007):** an event trigger runs `ENABLE ROW LEVEL SECURITY` on every new table in exposed schemas. A new table is therefore locked until policies are added.

## Connection pools

| Pool | Login role | Used by |
|---|---|---|
| `api` | `authenticator` | Rest, Storage metadata, Realtime RLS checks |
| `admin` | admin superuser | Auth internals, migrations, Meta DDL, schema cache introspection |
| replication | admin superuser | Realtime WAL stream (one dedicated connection) |

Use `NpgsqlDataSource` per pool. Max pool sizes are configurable.

> Note: Auth writes to `auth.users` through the **admin** pool, because Auth is trusted code. User-facing modules
> (Rest, Storage) always use the **api** pool with role switching.

## Migrations

- Plain SQL files embedded in `PublishIt.Database`, named `NNNN_description.sql`, for example `0001_roles.sql`, `0002_auth_schema.sql`.
- They run at startup (option `PUBLISHIT_MIGRATE_ON_START=true`) or via a CLI command `publishit migrate`.
- History is stored in `publishit.migrations (id, name, checksum, applied_at)`.
- Each file runs in a transaction. A changed checksum of an applied file causes a startup error.
- **These are platform migrations only.** User app migrations (their tables) are the user's job: they can use
  Studio's SQL editor or their own tool. A user-migrations CLI is *Later*.

### Initial migration list (draft)

| File | Content |
|---|---|
| `0001_extensions.sql` | pgcrypto, citext |
| `0002_roles.sql` | Roles and grants above |
| `0003_publishit_schema.sql` | Internal schema, settings table |
| `0004_auth_schema.sql` | `auth.users`, `auth.sessions`, `auth.refresh_tokens`, `auth.one_time_tokens` |
| `0005_auth_functions.sql` | `auth.uid()`, `auth.role()`, `auth.jwt()`, `auth.email()` |
| `0006_storage_schema.sql` | `storage.buckets`, `storage.objects` + helper functions |
| `0007_realtime.sql` | publication `publishit_realtime` |
| `0008_schema_change_notify.sql` | Event trigger: `NOTIFY publishit_schema_reload` on DDL |
| `0009_auto_enable_rls.sql` | Event trigger: enable RLS on new tables in exposed schemas (checks the setting in `publishit.settings`) |

## Schema change notification

The REST schema cache must reload when tables change. An event trigger sends a notification:

```sql
CREATE FUNCTION publishit.notify_ddl() RETURNS event_trigger LANGUAGE plpgsql AS $$
BEGIN NOTIFY publishit_schema_reload; END $$;

CREATE EVENT TRIGGER publishit_ddl_watch ON ddl_command_end
  EXECUTE FUNCTION publishit.notify_ddl();
```

The Host keeps one connection `LISTEN`ing on `publishit_schema_reload` and debounces reloads (for example 500 ms).
