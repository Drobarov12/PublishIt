# M2: REST API – Read

Status: **Implemented**, 2026-12-06. Unit tests pass (102 total, 57 of them new for REST). REST integration tests
are written (19) and run in CI. They have not run locally yet ([Q-001](../questions.md#q-001)).

## What was built

| Area | Where | Notes |
|---|---|---|
| Module | `src/PublishIt.Rest/` | New project, references only Core |
| Schema cache | `Schema/SchemaLoader.cs`, `Schema/SchemaCache.cs` | Tables, views, columns, PKs, FKs of `PUBLISHIT_REST_SCHEMAS` from pg_catalog. Immutable snapshot, swapped atomically |
| Auto reload | `SchemaReloadListener` | Loads before the server starts. `LISTEN publishit_schema_reload` with a 300 ms debounce. Reconnects and reloads after connection loss |
| Parser | `Query/RequestParser.cs` | `select` (columns, aliases, `*`, embeds, `!fk` hints, nesting), filters (`eq neq gt gte lt lte like ilike is in cs cd`, `not.`), `or`/`and`/`not.or`/`not.and` groups (nested, quoted values), `order`, `limit`/`offset`, `Range` header |
| SQL builder | `Sql/ReadQueryBuilder.cs` | Postgres builds the JSON (`json_agg`). Embeds use correlated subqueries (`row_to_json` / `json_agg`). Max 3 levels |
| Endpoint | `RestEndpoints.cs` | `GET`/`HEAD /rest/v1/{table}`, `Prefer: count=exact`, `Content-Range`, single object via `Accept: application/vnd.publishit.object+json` (406 if not exactly 1 row) |
| Config | `PUBLISHIT_REST_MAX_ROWS` (default 1000) | Hard cap on rows per request |

### Safety properties (covered by tests)
- **No SQL injection by construction:** identifiers come only from the schema cache and are quoted. Values are always bind parameters.
- Values are sent as **untyped parameters**, so Postgres casts them to the column's type (uuid, date, int, ...). A bad value gives a clean `400 22P02`.
- Internal schemas (`publishit`, `auth`, ...) are not reachable. Only exposed schemas are loaded.
- RLS applies to the main table **and** to embedded rows, because everything runs in the user's DbSession.

## How to test

### Automated
```
dotnet test tests/PublishIt.UnitTests                       # parser + SQL builder (no DB)
dotnet test tests/PublishIt.IntegrationTests                # needs Docker or PUBLISHIT_TEST_PG, see M0-M1 doc
```
The integration tests (`RestReadTests`) cover: service_role reads everything; RLS per user; anon gets `[]`;
filters, aliases, typed comparisons (date/uuid/in); `or` + `is.null`; `ilike` wildcards; paging with `Content-Range`
and exact count; the `Range` header; HEAD; single object 200/406; many-to-one and one-to-many embeds; RLS inside
embeds; 404 unknown table; 400 unknown column with a hint; 400 bad uuid; internal tables hidden; a new table
appearing automatically after DDL.

### Manual
```
dotnet run --project src/PublishIt.Host
```
In another shell, create a table (as admin, for example with psql):
```sql
CREATE TABLE public.todos (id serial primary key, title text not null, done bool default false);
INSERT INTO public.todos (title) VALUES ('first'), ('second');
-- RLS was enabled automatically (D-007), so add a policy for anon to read:
CREATE POLICY anon_read ON public.todos FOR SELECT TO anon USING (true);
```
Then:
```
curl -H "apikey: <ANON_KEY>" "http://localhost:8000/rest/v1/todos?select=id,title&order=id.desc"
curl -H "apikey: <ANON_KEY>" -H "Prefer: count=exact" -I "http://localhost:8000/rest/v1/todos?limit=1"
curl -H "apikey: <ANON_KEY>" "http://localhost:8000/rest/v1/todos?title=ilike.*sec*"
curl -H "apikey: <ANON_KEY>" "http://localhost:8000/rest/v1/todos?nope=eq.1"      # 400 with hint
```

## Not in this milestone (planned)
- Writes (POST/PATCH/DELETE/upsert) and RPC → **M4**
- The OpenAPI document at `GET /rest/v1/` → M4
- `Accept-Profile` (non-default schemas), JSON path filters, full-text search, casts in select → *Later*
- Filtering on embedded columns (`author.name=eq.x`) → *Later* (returns a clear 400 for now)
