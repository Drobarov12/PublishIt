# M7: Studio

Status: **Implemented**, 2026-12-07. .NET unit tests: 311 (32 new). Integration tests: 153 (12 new). Studio
(vitest) tests: 7. Checked by hand in Docker in Chrome: login, create table, insert row, SQL editor, policies,
storage, settings, no console errors under the CSP.

## What was built

| Area | Where | Notes |
|---|---|---|
| Backend module | `src/PublishIt.Studio/` | New project, registered in the Host and the Dockerfile |
| Login | `StudioSessions.cs`, `StudioEndpoints.cs` | HMAC cookie (HttpOnly, SameSite=Strict), 12 h, failed-login throttle |
| Session → service_role | `StudioMiddleware.cs` | `/meta/v1/*` and `/studio/api/proxy/{rest,auth,storage}/v1/*`; requires `X-PublishIt-Studio`. Runs before routing (proxy rewrites the path) |
| Meta API | `Meta/MetaEndpoints.cs`, `Meta/MetaCatalog.cs`, `Meta/Ddl.cs` | Catalog reads, typed DDL (tables, columns, policies), functions, enums, config, snippets |
| SQL editor | `Meta/SqlRunner.cs` | Own unpooled admin connection, 60 s timeout, 1000 rows per result, text values |
| Snippets | `Migrations/0010_studio_snippets.sql` | `publishit.snippets` |
| Static app | `StudioEndpoints.cs` | `/studio/` with SPA fallback, strict CSP, immutable hashed assets; `/` redirects |
| Web app | `studio/` | React 19 + Vite 8 + TypeScript + Mantine 9 + TanStack Query + Monaco (bundled, lazy) |
| Docker / CI | `Dockerfile`, `.github/workflows/ci.yml` | Node stage builds Studio into the image; new CI job: `npm ci`, audit, typecheck, tests, build |

Screens: Table Editor, SQL Editor, Authentication, Policies, Storage, Functions, Settings. Full description and the
Meta API: [10-studio.md](../10-studio.md).

### Decisions made during implementation (please review)

- **D-025 Studio login.** On only when username and password (≥ 12 chars) are set; stateless HMAC cookie; a session is turned into service_role on the server, so the browser never uses the key for calls; CSRF header; only failed logins are throttled.
- **D-026 Table data through SQL.** Rows are read and written with SQL (values as text literals cast to the column type) instead of REST, so every schema, view and type works the same. TanStack Table was dropped from D-004: plain tables are enough.
- **Monaco is bundled**, not loaded from a CDN (the CSP only allows Studio's own origin, and self-hosted setups may be offline). Only the PostgreSQL language is included, and it loads with the SQL editor.
- **DOMPurify override** in `studio/package.json`: Monaco 0.58 pulls a DOMPurify version with a known advisory; the override pins the fixed 3.5.x. CI fails on high-severity audit findings.
- **The SQL text is not logged** (it may contain passwords); DDL from the typed endpoints is logged with the Studio user.
- Tables without a primary key can get new rows in the editor but cannot be edited there (use the SQL editor).
- **Bug found by CI and fixed:** a unit test forged a token by replacing `A` with `B` in the signature, which did nothing when the signature had no `A`. It now changes the first signature character.

### New settings

`PUBLISHIT_STUDIO_USERNAME`, `PUBLISHIT_STUDIO_PASSWORD` (both needed to turn Studio on),
`PUBLISHIT_STUDIO_ENABLED` (default `true`), `PUBLISHIT_STUDIO_DIST_PATH` (default `studio` next to the binaries).

## How to test

### Automated
```
dotnet test tests/PublishIt.UnitTests          # sessions (tokens, expiry, tampering, lockout), DDL builder, type validation
dotnet test tests/PublishIt.IntegrationTests   # needs Docker running
cd studio && npm ci && npm run typecheck && npm test && npm run build
```

`StudioTests` covers:
- Login: wrong password → 401, cookie is HttpOnly + SameSite=Strict, session, logout.
- `/meta/v1` without anything → 401, anon key or a user token → 403, service_role key → 200.
- A session without the `X-PublishIt-Studio` header → 403 (meta and proxy).
- Proxy: no session → 401; auth admin works; unknown target → 404; REST runs as service_role (reads a row RLS hides) and a smuggled `Authorization` header is ignored.
- Create table (identity, NOT NULL, default, numeric(10,2), comment, realtime, RLS on by default), change RLS / replica identity / realtime, add / alter (rename + type + nullable) / drop columns, an injected type → 400, an unknown type → `42704`, rename and drop the table.
- Foreign keys and names that need quoting (`Weird "Name"`).
- Policies: create, refuse INSERT + USING, rename + change roles and expression, list, delete.
- Functions, enums and config (keys, publication, Studio user).
- SQL editor: several result sets, text values, NULL, jsonb, the 1000-row cap with the full count, `rows_affected`, syntax error → 400 `42601`, and `SET ROLE` / `search_path` / an open `BEGIN` do not leak into the next query.
- Snippets: create, update, list, delete, 404, validation.
- Static files: `/` → `/studio/`, index with CSP and `no-cache`, deep links get the app shell, assets are immutable, `..` tricks never reach a file outside the dist folder, unknown `/studio/api/*` → 404.

### Manual with Docker

1. Set `PUBLISHIT_STUDIO_USERNAME` and `PUBLISHIT_STUDIO_PASSWORD` in `docker/.env` (see `.env.example`).
2. `docker compose -f docker/docker-compose.yml up -d --build`
3. Open http://localhost:8000/ (redirects to `/studio/`) and log in.
4. Table Editor → **New table** `todos` (id and created_at are prefilled), add a column `title text`, **Create table**.
   The table shows **RLS ON**. **Insert row** with a title containing a quote (`it's`) → the row appears.
5. SQL Editor → **Run** (Ctrl+Enter) on `select * from auth.users limit 10;` → result grid. Save it as a snippet.
6. Policies → `todos` → **New policy** → template "Users read their own rows".
7. Storage → **+** to create a bucket, upload a file, copy its URL, download it.
8. Settings → copy the URL and the anon key for your app.
9. Check that a wrong password shows "Invalid username or password", and that after 10 wrong tries the login
   answers "Too many failed logins".

During development: `dotnet run --project src/PublishIt.Host` with the Studio settings, then `cd studio && npm run dev`
and open http://localhost:5173/studio/.

## Not in this milestone
Schema diagram, policy tester ("run as user"), query history, CSV import/export, a roles UI, a logs view, several
Studio users → *Later* (see [10-studio.md](../10-studio.md)). The SDK is M7b.
