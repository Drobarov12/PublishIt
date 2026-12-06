# 10 – Studio (Dashboard) & Meta API

Studio is a web app served by the Host at `/` (or `/studio`). It talks to the public APIs and to an internal **Meta API**.

## Access to Studio

Studio has **full power** over the database, so it needs its own login:
- `PUBLISHIT_STUDIO_USERNAME` / `PUBLISHIT_STUDIO_PASSWORD` (set in env; Supabase self-hosted uses basic auth at the gateway).
- On login the backend sets an **HttpOnly, SameSite=Strict cookie** session. The browser never receives the service_role key.
- All Studio calls go to `/meta/v1/*` and `/studio-proxy/*`, and the server adds service_role privileges.
- Option to disable Studio completely in production (`PUBLISHIT_STUDIO_ENABLED=false`).

> ❓ Open (D-011): Studio users as rows in a `publishit.studio_users` table (multiple admins) vs a single env-configured admin. MVP recommendation: single admin from env.

## Screens (MVP)

| Screen | Features | Uses |
|---|---|---|
| **Table Editor** | List tables per schema, grid with paging/sort/filter, insert/edit/delete rows, create/alter/drop tables and columns, RLS on/off badge, realtime on/off toggle | Meta API + REST (as service_role) |
| **SQL Editor** | Monaco editor, run query, results grid, save snippets (in `publishit.snippets`) | Meta `/query` |
| **Authentication** | Users list, search, create/invite, delete, ban, view metadata; auth settings (signup on/off, autoconfirm, SMTP test) | Auth admin API |
| **Policies** | Per table: list RLS policies, create/edit/delete with templates (from [07](07-row-level-security.md)) | Meta API |
| **Storage** | Buckets list/create (public/private, limits), file browser by folder, upload, download, delete, copy URL | Storage API (as service_role) |
| **Settings / API** | Project URL, anon key, service_role key (reveal on click), JWT expiry, quick-start code snippets | Meta `/config` |

Nice to have in MVP if time allows: a database **Functions** list and a **Logs** tail (last N server log lines).

## Meta API (`/meta/v1`) — postgres-meta equivalent

Only for Studio sessions or `service_role`. Runs on the **admin** pool.

| Method | Path | Description |
|---|---|---|
| GET | `/schemas` | List schemas |
| GET | `/tables?schema=public` | Tables with columns, PK, FKs, rls_enabled, row estimate, in_realtime_publication |
| POST/PATCH/DELETE | `/tables[/{id}]` | Create / alter / drop table |
| POST/PATCH/DELETE | `/columns[/{id}]` | Add / alter / drop column |
| GET/POST/PATCH/DELETE | `/policies[/{id}]` | RLS policies |
| GET | `/functions` | Functions |
| GET | `/types` | Enums & types (for column type picker) |
| POST | `/query` | Run arbitrary SQL `{query}` → `{columns, rows, rowCount, durationMs}` |
| GET/PUT | `/publication/tables` | Realtime publication membership |
| GET | `/config` | URL, keys, settings |

- DDL is built from **typed requests** (for example `{name, type, nullable, default}`), with identifiers validated and quoted. Raw SQL is only used in `/query`.
- `/query` has a statement timeout and a row limit on results (for example 1000 rows displayed).
- After DDL, the schema reload NOTIFY fires automatically through the event trigger.

## Tech (D-004)
Recommended: React + Vite + TypeScript, TanStack Table/Query, Monaco editor, a component kit (shadcn/ui or Mantine).
It is built into `studio/dist` and copied into the Host image as static files.

## Later
Visual schema diagram, a policy tester ("run as user"), query history, CSV import/export, a database
roles UI, a logs explorer, multiple Studio users with roles.
