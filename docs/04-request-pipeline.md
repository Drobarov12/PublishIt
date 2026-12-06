# 04 – Request Pipeline & API Keys

This is the shared security core. Every module relies on it.

## API keys

Like Supabase's classic model, there are two project keys. Both are **long-lived JWTs** signed with the project JWT secret:

| Key | `role` claim | Where it is used | Effect |
|---|---|---|---|
| **anon key** | `anon` | Public. Shipped in browser and mobile apps | Requests run as `anon` unless a user JWT is also sent |
| **service_role key** | `service_role` | Secret. Servers only | Requests run as `service_role` and bypass RLS |

The keys are generated at first start (or from env) and shown in Studio → Settings.

> Decided (D-008): this simple two-key model. Opaque "publishable/secret" keys and asymmetric signing are *Later*.

## Headers

| Header | Required | Meaning |
|---|---|---|
| `apikey` | ✅ (all `/rest`, `/storage`, `/realtime`, `/auth` routes) | Must be the anon or service_role key |
| `Authorization: Bearer <jwt>` | optional | A user access token. If missing, the `apikey` JWT is used as the bearer |

## Pipeline steps

```
Request
  │
  ├─ 1. CORS / preflight
  ├─ 2. ApiKeyMiddleware
  │       - missing/invalid apikey → 401 { code: "PI401", message: "Invalid API key" }
  ├─ 3. JwtMiddleware
  │       - token = Authorization bearer ?? apikey
  │       - validate signature, exp, aud ("authenticated" or none for keys)
  │       - invalid/expired → 401 (with WWW-Authenticate)
  │       - build RequestClaims { Role, Sub, Email, SessionId, RawJson }
  ├─ 4. Role guard: role ∈ {anon, authenticated, service_role} else 403
  ├─ 5. Rate limiter (per IP, per route group)
  └─ 6. Module endpoint
          └─ uses IDbSessionFactory to run SQL as that role
```

`RequestClaims` is stored in `HttpContext.Features` and exposed through an `ICurrentRequest` service in Core.

## DbSession: running SQL as the user

The central abstraction in `PublishIt.Core`:

```csharp
public interface IDbSessionFactory
{
    // Opens a connection from the api pool, BEGINs, sets role and claims.
    Task<DbSession> BeginAsync(RequestClaims claims, CancellationToken ct);
}
```

What `BeginAsync` executes, in one round trip:

```sql
BEGIN;
SELECT set_config('role', $1, true),                    -- 'authenticated'
       set_config('request.jwt.claims', $2, true),      -- full claims JSON
       set_config('request.method', $3, true),
       set_config('request.path', $4, true);
```

- `set_config('role', ..., true)` is the same as `SET LOCAL ROLE`, but it can take a parameter. The role value is
  validated against an allowlist **before** it reaches SQL.
- Everything is transaction-scoped, so when the connection returns to the pool nothing leaks to the next request.
- `DbSession.CommitAsync()` / `DisposeAsync()` (which rolls back if not committed).

### Statement timeout
`set_config('statement_timeout', '8s', true)` per role (configurable), to stop runaway queries from anon users.

## JWT format (access tokens issued by Auth)

```json
{
  "iss": "https://<host>/auth/v1",
  "sub": "8f1c...-uuid",
  "aud": "authenticated",
  "role": "authenticated",
  "email": "a@b.com",
  "session_id": "uuid",
  "app_metadata": { "provider": "email" },
  "user_metadata": { },
  "iat": 1765000000,
  "exp": 1765003600
}
```

Signing: **HS256** with `PUBLISHIT_JWT_SECRET` (≥ 32 chars) for MVP (D-009). Because the API is a monolith,
the only other consumer that needs to verify tokens is user code. They can verify with the same secret.

## Error format

Every module returns errors like this:

```json
{ "code": "PI-REST-406", "message": "...", "details": "...", "hint": null }
```

- Postgres errors map to HTTP status (for example `23505` unique violation → 409, `42501` insufficient privilege → 401/403, `P0001` raise → 400).
- Our own codes: `PI-<MODULE>-<NNN>` for PublishIt errors. Postgres SQLSTATE codes (for example `23505`) are passed through as-is.
- The full list of codes lives in `docs/errors.md`, created during M1.
