# M4: REST writes, RPC and OpenAPI

Status: **Implemented**, 2026-12-07. Unit tests: 190 (46 new). Integration tests: 115 (34 new), run locally against
Docker (Testcontainers, postgres:17) and in CI.

## What was built

| Area | Where | Notes |
|---|---|---|
| Insert / upsert | `Sql/WriteQueryBuilder.cs`, `Query/WritePayload.cs` | Object or array body → one JSON parameter → `json_populate_recordset`. Upsert via `Prefer: resolution=merge-duplicates \| ignore-duplicates` + `?on_conflict=` |
| Update / delete | `Sql/WriteQueryBuilder.cs` | Same filter grammar as reads. Filters required unless service_role |
| Representation | `WriteQueryBuilder.Finish` | `Prefer: return=representation` wraps the write in a CTE and reuses the read projection (`?select=`, embeds) |
| RPC | `Sql/RpcQueryBuilder.cs`, `Schema/SchemaLoader.cs` | Functions loaded into the schema cache. Named arguments, overloads by name, scalar / set / row / table results, filters on table results |
| OpenAPI | `OpenApiDocument.cs` | `GET /rest/v1/` (service_role only): tables with column schemas, write operations, functions |
| Defaults | `SchemaLoader` (column defaults) | Keys missing in some rows of a bulk insert get the column default, identity included |
| Endpoints | `RestEndpoints.cs` | POST/PATCH/DELETE `/rest/v1/{table}`, GET/POST `/rest/v1/rpc/{fn}`, GET `/rest/v1/` |

Full rules: [05-rest-api.md](../05-rest-api.md) ("Writes" and "RPC").

### Decisions made during implementation (please review)

- **D-015 Write semantics:** `return=minimal` by default. PATCH/DELETE without filters are refused (400) except for service_role. If you ask for a single object and the write touches 0 or 2+ rows, you get a 406 **and nothing is changed**.
- **D-016 Missing keys get defaults:** in `[{"title":"a"},{"title":"b","done":true}]` the first row gets `done`'s default instead of NULL. Caveat: in a bulk **upsert** a left-out key resets an existing row's column to its default, so send the same keys in every row (the migration upload does).
- **D-017 OpenAPI needs service_role.** It reveals every table and function name.
- **D-018 RPC:** GET only for STABLE/IMMUTABLE functions. One unnamed json/jsonb argument receives the whole body. Functions run as the caller, so RLS applies.
- **Security note (not a change):** like Supabase, new functions in `public` can be executed by anon and authenticated. Revoke EXECUTE for functions that must stay private, and prefer SECURITY INVOKER (the default).

## How to test

### Automated
```
dotnet test tests/PublishIt.UnitTests          # SQL shape of writes/upserts/RPC, payload + Prefer parsing, function metadata, OpenAPI types
dotnet test tests/PublishIt.IntegrationTests   # needs Docker running (or PUBLISHIT_TEST_PG)
```

`RestWriteTests` is the **RLS security suite for writes**. One table has owner-only SELECT / INSERT WITH CHECK /
UPDATE USING + WITH CHECK / DELETE policies, another is insert-only. It checks:
- Insert: defaults (`user_id DEFAULT auth.uid()`), bulk + representation, inserting for another user → 403, anon → 401, insert-only table works with minimal but 403 with representation, 406 rollback, bad JSON / unknown column / bad type / NOT NULL / duplicate key → 400/400/400/400/409.
- Upsert: merge, ignore, upsert onto another user's row → 403, `on_conflict` on a unique column, 2,000-row bulk upsert run twice (idempotent, the migration case).
- Update: own rows only (other users' rows → 204 `*/0`), cannot change `user_id` to someone else (WITH CHECK → 403), unfiltered only for service_role, arrays and `order` rejected.
- Delete: own rows only, return deleted rows, unfiltered refused even for anon.

`RpcTests`: scalar, defaults, GET vs POST, 405 for volatile on GET, void → 204 under RLS, SETOF table with select/filter/order, RETURNS TABLE with count, OUT args → object, SETOF int, int[] from JSON and from `{1,2,3}`, whole-body jsonb, `auth.uid()` inside a function, errors (unknown args with signature in `details`, missing function, `RAISE ... USING HINT`, bad type), and OpenAPI access + content.

### Manual with Docker

```
docker compose -f docker/docker-compose.yml up -d --build
pwsh scripts/smoke-rest.ps1
```
The script creates `public.smoke_todos` with an owner-only policy and a confirmed user, then runs insert
(bulk + representation), PATCH, an RLS-blocked insert, an unfiltered DELETE (400), an upsert, an RPC with
`?select=`, an anon read (`[]`), a DELETE with representation and the OpenAPI document. Then it drops the
table again. Expected output (2026-12-07 run):

```
POST   /rest/v1/smoke_todos?select=id,title,done -> 201 [*/2] [{"id":1,"title":"milk","done":false}, {"id":2,"title":"bread","done":true}]
PATCH  /rest/v1/smoke_todos?title=eq.milk -> 204 [*/1]
POST   /rest/v1/smoke_todos -> 403 {"code":"42501","message":"new row violates row-level security policy ..."}
DELETE /rest/v1/smoke_todos -> 400 {"code":"PI-REST-400","message":"DELETE without filters would change every row of the table", ...}
POST   /rest/v1/smoke_todos?select=title -> 201 [*/2] [{"title":"milk (upserted)"}, {"title":"eggs"}]
GET    /rest/v1/rpc/smoke_open_todos?select=title -> 200 [{"title":"eggs"}]
GET    /rest/v1/smoke_todos (anon) -> 200 []
DELETE /rest/v1/smoke_todos?done=eq.true&select=title -> 200 [*/2] [{"title":"bread"}, {"title":"milk (upserted)"}]
OpenAPI paths: /smoke_todos, /rpc/smoke_open_todos
```

By hand with curl:
```
curl -X POST "http://localhost:8000/rest/v1/todos?select=id,title" -H "apikey: <ANON>" -H "Authorization: Bearer <TOKEN>" \
     -H "Content-Type: application/json" -H "Prefer: return=representation" -d '[{"title":"a"},{"title":"b"}]'
curl -X PATCH "http://localhost:8000/rest/v1/todos?id=eq.1" -H "apikey: <ANON>" -H "Authorization: Bearer <TOKEN>" \
     -H "Content-Type: application/json" -d '{"done":true}'
curl -X POST "http://localhost:8000/rest/v1/rpc/my_function" -H "apikey: <ANON>" -H "Content-Type: application/json" -d '{"arg":1}'
curl "http://localhost:8000/rest/v1/" -H "apikey: <SERVICE_ROLE>"
```

## Not in this milestone
`Prefer: missing=null` (opt-out of D-016), `?columns=`, PUT, `Prefer: tx=rollback`, variadic function arguments,
CSV bodies, filters on embedded resources, nested writes → *Later* ([05](../05-rest-api.md)).
