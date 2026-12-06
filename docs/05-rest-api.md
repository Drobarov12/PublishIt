# 05 – REST API (PostgREST-style)

Base path: `/rest/v1`. The URL grammar is **inspired by PostgREST** because it is a proven design. We are not bound to it (D-002b) and may simplify or change details.

## Components

```
HTTP request
   │
   ▼
RequestParser ──▶ ApiRequest (AST: target, select tree, filters, order, range, prefer, body)
   │
   ▼
Planner (uses SchemaCache: is the table known? columns? FKs for embeds?)
   │
   ▼
SqlBuilder ──▶ parameterized SQL + parameters
   │
   ▼
DbSession (role + claims) ──▶ Postgres builds JSON ──▶ streamed to response
```

- **SchemaCache:** tables, views, columns, types, primary keys, foreign keys and functions in exposed schemas.
  Loaded at startup and reloaded on `NOTIFY publishit_schema_reload`.
- **Security rule:** identifiers (table and column names) are **never** taken from the URL directly. They are
  looked up in the SchemaCache and quoted (`"public"."todos"`). All values are SQL parameters. This makes SQL injection impossible by design.

## Endpoints

| Method | Path | Action |
|---|---|---|
| GET | `/rest/v1/{table}` | Select rows |
| HEAD | `/rest/v1/{table}` | Count only (with `Prefer: count=exact`) |
| POST | `/rest/v1/{table}` | Insert (single object or array). Upsert with `Prefer: resolution=merge-duplicates` |
| PATCH | `/rest/v1/{table}?filters` | Update matching rows |
| DELETE | `/rest/v1/{table}?filters` | Delete matching rows |
| POST | `/rest/v1/rpc/{function}` | Call a function with JSON args |
| GET | `/rest/v1/rpc/{function}?arg=..` | Call a stable/immutable function |
| GET | `/rest/v1/` | OpenAPI document for the exposed schema |

## Query grammar

### Columns and embeds
```
?select=id,title,done
?select=*,author:profiles(id,username)        -- embed via FK, renamed
?select=id,comments(id,body)                   -- one-to-many embed
```
MVP: **one level** of embedding, many-to-one and one-to-many. Nested embedding is *Later*.

### Filters (`column=operator.value`)
| Operator | SQL |
|---|---|
| `eq`, `neq`, `gt`, `gte`, `lt`, `lte` | `=`, `<>`, `>`, `>=`, `<`, `<=` |
| `like`, `ilike` | `LIKE` / `ILIKE` (`*` becomes `%`) |
| `is` | `IS NULL / TRUE / FALSE` |
| `in` | `= ANY($1)` from `in.(1,2,3)` |
| `cs`, `cd` | `@>`, `<@` (arrays/jsonb) |
| `not.<op>` | negation |
| `or=(a.eq.1,b.gt.2)`, `and=(...)` | boolean groups |

JSON path filters (`data->>key=eq.x`) and full-text search (`fts`) are *Later*.

### Ordering and paging
```
?order=created_at.desc.nullslast,id.asc
?limit=20&offset=40
Range: 0-19          (header alternative)
```
Response header `Content-Range: 0-19/137` (the total only with `Prefer: count=exact`).

### Prefer header
| Value | Effect |
|---|---|
| `return=minimal` (default for writes) | 201/204 with no body |
| `return=representation` | Return the written rows |
| `count=exact` | Include total count |
| `resolution=merge-duplicates` / `ignore-duplicates` | Upsert behavior (with `on_conflict=col`) |

### Single object
`Accept: application/vnd.publishit.object+json` returns an object instead of an array. 0 or more than 1 rows return 406.

## SQL generation (example)

`GET /rest/v1/todos?select=id,title&done=eq.false&order=id.desc&limit=10`

```sql
WITH _source AS (
  SELECT "todos"."id", "todos"."title"
  FROM "public"."todos"
  WHERE "todos"."done" = $1
  ORDER BY "todos"."id" DESC
  LIMIT $2 OFFSET $3
)
SELECT coalesce(json_agg(_s), '[]')::text AS body,
       count(*) AS page_count
FROM _source _s;
```

Postgres builds the JSON, so .NET only streams a string. This is fast and avoids type mapping problems.

Writes use `INSERT ... SELECT FROM json_populate_recordset(null::"public"."todos", $1) RETURNING ...`,
so the whole JSON body goes in as one parameter and Postgres does the type casting.

## Safety limits

- `PUBLISHIT_REST_MAX_ROWS` (for example 1000): a hard cap on rows per request.
- PATCH/DELETE **without filters** are rejected unless the role is `service_role`. This protects against accidental full-table writes.
- Statement timeout per role (see pipeline doc).

## Errors (examples)

| Case | Status | code |
|---|---|---|
| Unknown table | 404 | `PI-REST-404` |
| Unknown column in select/filter | 400 | `PI-REST-400` |
| Single object requested but 0/many rows | 406 | `PI-REST-406` |
| RLS denies an insert | 403 | `42501` |

## Later
Nested embeds, JSON path filters, full-text search, aggregates, `Prefer: tx=rollback`, CSV output,
multiple schemas through the `Accept-Profile` header, computed columns.
