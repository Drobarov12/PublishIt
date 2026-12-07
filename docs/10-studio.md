# 10 – Studio (Dashboard) & Meta API

Studio is a web app served by the Host at `/studio/` (`/` redirects there). It talks to the public APIs and to an internal **Meta API**.

## Access to Studio

Studio has **full power** over the database, so it needs its own login (D-011, D-025):
- `PUBLISHIT_STUDIO_USERNAME` / `PUBLISHIT_STUDIO_PASSWORD` (password ≥ 12 characters). Studio is **on only when both
  are set** and `PUBLISHIT_STUDIO_ENABLED` is not `false`. Otherwise `/studio` answers 404 with a hint.
- `POST /studio/api/login` sets an **HttpOnly, SameSite=Strict** cookie (`Secure` when the public URL is https),
  valid 12 hours. It is an HMAC-signed token: nothing is stored on the server, and changing the password logs every
  session out. 10 failed logins per minute per IP → 429 (successful logins are never limited).
- `GET /studio/api/session`, `POST /studio/api/logout`.
- The browser **never receives the service_role key for API calls**. `StudioMiddleware` turns a valid session into
  service_role on the server for:
  - `/meta/v1/*` (Meta API), and
  - `/studio/api/proxy/{rest|auth|storage}/v1/*` → the public API path (other targets → 404). A browser
    `Authorization` header is dropped.
- **CSRF:** requests with the cookie must send `X-PublishIt-Studio: 1`. Together with SameSite=Strict, a foreign site
  cannot make the browser call these endpoints.
- Scripts can call `/meta/v1` with the service_role key instead of a session.
- The Settings screen shows the keys (service_role only after a click), because developers need them to configure
  their apps.

## Screens

| Screen | Features |
|---|---|
| **Table Editor** | Schemas (system ones marked), tables with RLS-off / realtime markers, paged grid with sort, insert/edit/delete rows (tables with a primary key), create table (columns, PK, identity, defaults, references, RLS, realtime), add/edit/drop columns, rename, description, RLS and realtime toggles, replica identity, delete table (optional CASCADE) |
| **SQL Editor** | Monaco with PostgreSQL highlighting, Ctrl+Enter runs the selection or everything, several result sets, saved snippets (`publishit.snippets`) |
| **Authentication** | Users with paging, filter, create (confirmed or not), confirm email, ban/unban, delete, metadata view |
| **Policies** | Per table: list, create from templates ([07](07-row-level-security.md)), edit (name, roles, expressions), delete, enable RLS |
| **Storage** | Buckets (create with public flag, size limit, MIME types; empty + delete), folder browser, upload (replaces same name), download, copy public or signed URL, delete |
| **Functions** | Functions per schema with arguments, result, language, volatility, security definer and the full definition |
| **Settings** | URL, keys, quick-start snippet, read-only server settings |

**Table data goes through SQL (D-026).** The grid reads with `SELECT … LIMIT/OFFSET` and writes with
`INSERT/UPDATE/DELETE … WHERE <primary key>` through `/meta/v1/query`. Every value is a quoted text literal cast to
the column type (`'…'::timestamptz`), exactly as Postgres prints it. This works the same for every schema, view and
type (enums, arrays, json, ranges), unlike REST, which only sees exposed schemas. Studio is the admin, so RLS does not
apply here (same as Supabase's table editor).

## Meta API (`/meta/v1`)

Only for Studio sessions or the `service_role` key (403 otherwise). Runs on the **admin** pool. snake_case JSON.
Errors: `PI-META-400/404`, Postgres errors keep their SQLSTATE (for example `42704` unknown type).

| Method | Path | Description |
|---|---|---|
| GET | `/schemas` | `[{name, owner, system}]` |
| GET | `/tables?schema=public` | Tables, views, materialized views: columns (type, nullable, default, identity, PK, unique, enum values, comment), primary key, foreign keys, RLS, row estimate, replica identity, realtime, policy count |
| GET | `/tables/{schema}/{name}` | One table (404 if missing) |
| POST | `/tables` | `{schema, name, comment?, rls_enabled?, realtime?, columns:[{name, type, nullable?, default?, primary_key?, unique?, identity?: "always"\|"by default", references?: "table(col)"}]}` → 201 + table |
| PATCH | `/tables/{schema}/{name}` | `{name?, schema?, comment?, rls_enabled?, rls_forced?, realtime?, replica_identity?: "full"\|"default"}` |
| DELETE | `/tables/{schema}/{name}?cascade=true` | Drop table |
| POST | `/tables/{schema}/{name}/columns` | Add column (same fields as in create) |
| PATCH | `/tables/{schema}/{name}/columns/{column}` | `{name?, type? (converted with USING col::type), nullable?, default? (null drops it), comment?}` |
| DELETE | `/tables/{schema}/{name}/columns/{column}?cascade=true` | Drop column |
| GET | `/policies?schema=&table=` | Policies |
| POST | `/policies` | `{schema, table, name, command, permissive?, roles, using?, check?}` |
| PATCH | `/policies/{schema}/{table}/{name}` | `{name?, roles?, using?, check?}` (the command cannot change: recreate) |
| DELETE | `/policies/{schema}/{table}/{name}` | Drop policy |
| GET | `/functions?schema=public` | Functions and procedures (not those of extensions) |
| GET | `/types` | `{enums: [{schema, name, values}]}` |
| POST | `/query` | `{query}` → `{result_sets: [{columns, rows, row_count, truncated}], rows_affected, duration_ms}` |
| GET/POST | `/snippets` | Saved queries |
| PATCH/DELETE | `/snippets/{id}` | |
| GET | `/config` | URL, keys, settings, realtime status |

- DDL is built from **typed requests**: identifiers are always quoted, types must match a strict pattern (no quotes,
  semicolons or comments), comments are quoted literals. Defaults and policy expressions are SQL expressions by
  nature. Each request runs in **one transaction** and every statement is logged with the Studio user.
- `/query` runs on its **own unpooled connection** (so `SET`, temp tables or an open transaction never leak), with
  `statement_timeout = 60s`, at most 1000 rows per result set (the full count is still reported), all values as text.
  The SQL text is **not logged** (it may contain passwords); only its length and the user are.
- After DDL the schema reload NOTIFY fires through the event trigger, so REST sees the change.

## Tech (D-004)
React + Vite + TypeScript, Mantine, TanStack Query, Monaco (bundled, PostgreSQL language only, lazy-loaded with the
SQL editor). TanStack Table was not needed: the grids are simple and paged on the server. The app lives in `studio/`,
is built into `studio/dist`, and the Docker image copies it to `/app/studio`, served at `/studio/` with a SPA fallback,
hashed assets cached for a year, and a strict CSP (`default-src 'self'`, `frame-ancestors 'none'`).

Development: `dotnet run --project src/PublishIt.Host` (port 8000) and `cd studio && npm run dev` (port 5173, proxies
`/meta` and `/studio/api` to 8000). Or build once and point `PUBLISHIT_STUDIO_DIST_PATH` at `studio/dist`.

## Later
Visual schema diagram, a policy tester ("run as user"), query history, CSV import/export, a database
roles UI, a logs explorer, multiple Studio users with roles.
