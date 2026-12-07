# M3: Auth

Status: **Implemented**, 2026-12-07. Unit tests: 144 (42 new). Auth integration tests: 31. **All green in CI** (run 47856019591, real postgres:17).

## What was built

| Area | Where | Notes |
|---|---|---|
| Module | `src/PublishIt.Auth/` | New project. Uses the admin pool for `auth.*` (trusted code) |
| Schema | `Migrations/0007_auth_schema.sql` | `auth.users`, `auth.sessions`, `auth.refresh_tokens`, `auth.one_time_tokens`. Not reachable via REST |
| Passwords | `Security/PasswordHasher.cs` | bcrypt cost 11 (D-006). Min length is configurable, max 72 bytes (rejected, not truncated). Dummy hash for unknown users (timing) |
| Tokens | `Security/SessionIssuer.cs`, `SecureTokens.cs` | Access JWT with `sub`, `role`, `aud`, `email`, `session_id`, `app_metadata`, `user_metadata`. Refresh and email tokens are random 256-bit values, **stored only as SHA-256** |
| Flows | `AuthService.cs` | signup, password login, refresh rotation + reuse detection, logout scopes, get/update user, email change, recovery, verify, admin |
| HTTP | `AuthEndpoints.cs` | See the table below |
| Email | `Email/` + `Templates/*.html` | SMTP via MailKit. In Development without SMTP, emails are **logged** (with the link). Templates can be overridden with `PUBLISHIT_AUTH_TEMPLATES_PATH` |
| Safety | `RedirectValidator.cs`, rate limiter | `redirect_to` allowlist, per-IP rate limit on signup/token/recover/verify |

### Endpoints (`/auth/v1`, all need the `apikey` except `GET /verify`)

| Method | Path | Who | Result |
|---|---|---|---|
| GET | `/settings` | anyone | `{signup_enabled, autoconfirm, password_min_length}` |
| POST | `/signup?redirect_to=` | anon | `{email, password, data?}` → session (autoconfirm) or `{confirmation_required: true}` |
| POST | `/token?grant_type=password` | anon | `{email, password}` → session |
| POST | `/token?grant_type=refresh_token` | anon | `{refresh_token}` → new session (old refresh token revoked) |
| POST | `/logout?scope=local\|global\|others` | user | 204 |
| GET | `/user` | user | user |
| PUT | `/user?redirect_to=` | user | `{email?, password?, data?}` → user (+ `new_email` while an email change waits for confirmation) |
| POST | `/recover?redirect_to=` | anon | `{email}` → `{}` always |
| GET | `/verify?token=&type=&redirect_to=` | browser | 302 to `redirect_to#access_token=…&refresh_token=…&type=…` or `#error=access_denied&error_code=…` |
| POST | `/verify` | anon | `{token, type}` → session (for native/mobile apps) |
| GET/POST | `/admin/users` | service_role | list (`?page&per_page`) / create (`{email, password?, email_confirm?, user_metadata?, app_metadata?}`) |
| GET/PUT/DELETE | `/admin/users/{id}` | service_role | get / update (`+ ban_duration: "24h" \| "none"`) / delete |

### Decisions made during implementation (please review)

- **Signup response with confirmation:** `{"confirmation_required": true}` for new **and** existing emails, so nobody can probe which emails are registered. With autoconfirm, a duplicate returns `409 PI-AUTH-409`, as planned for the migration in [15](../15-migration-from-supabase.md).
- **Refresh reuse grace (`PUBLISHIT_AUTH_REFRESH_REUSE_GRACE_SECONDS`, default 10):** reusing a revoked refresh token within the grace period (for example two tabs refreshing at once) returns a new token for the same session. After the grace period the **whole session is revoked**.
- **Access tokens stay valid until `exp`** after logout or ban. This is normal for stateless JWTs and matches Supabase. The refresh token stops working right away. Keep `PUBLISHIT_JWT_EXPIRY` short (default 1 h).
- **Emails are stored lower-cased** (plain `text` + unique index) instead of `citext`. citext lives in the `extensions` schema, and its operators would not be found on the search_path.
- **Email change** needs a click from the **new** address (when autoconfirm is off). Password change signs out all *other* sessions.
- **Recovery and signup links also confirm the email**, because they prove the user owns the address.
- **MailKit pinned to 4.18.2.** 5.0.0 came out days ago with breaking API changes.
- **Config check:** outside Development, `PUBLISHIT_SMTP_HOST` is required unless `PUBLISHIT_AUTH_AUTOCONFIRM=true`.

### New settings

`PUBLISHIT_AUTH_SITE_URL`, `PUBLISHIT_AUTH_AUTOCONFIRM`, `PUBLISHIT_AUTH_SIGNUP_ENABLED`, `PUBLISHIT_AUTH_REDIRECT_ALLOWLIST`,
`PUBLISHIT_AUTH_PASSWORD_MIN_LENGTH` (8), `PUBLISHIT_AUTH_RATE_LIMIT_PER_MINUTE` (30), `PUBLISHIT_AUTH_REFRESH_REUSE_GRACE_SECONDS` (10),
`PUBLISHIT_AUTH_TEMPLATES_PATH`, `PUBLISHIT_SMTP_HOST/PORT/USER/PASS/FROM`.

## How to test

### Automated
```
dotnet test tests/PublishIt.UnitTests          # hashing, tokens, JWT claims, redirect allowlist, templates, config
dotnet test tests/PublishIt.IntegrationTests   # needs Docker (Testcontainers) or PUBLISHIT_TEST_PG
```
`AuthTests` (integration) covers:
- **Signup:** the email link signs the user in through a browser-style redirect, and the token works against the DB as that user (`auth.uid()`). Links are single use. Bad tokens redirect with `#error`. A disallowed `redirect_to` falls back to the site URL. Duplicate signup looks identical and resends. Input validation.
- **Login:** wrong password and unknown email give byte-identical answers. Email is case-insensitive. JWT claims as documented.
- **Refresh:** rotation, reuse → session revoked, grace period, invalid token.
- **Logout:** local vs global. User endpoints refuse anon and service keys.
- **Update user:** metadata merge, password change signs out other sessions, email change confirmed from the new address, 409 on a taken email.
- **Recovery:** the full flow, plus no email for unknown addresses.
- **Admin:** service_role only, create/list/get, `app_metadata` lands in the JWT, ban/unban, delete (the deleted user's token gets 401).
- **Autoconfirm** mode (session + 409), **rate limiting** (429), and the auth tables are not exposed via REST.

### Manual with Docker (once Docker Desktop is installed)

```
cp docker/.env.example docker/.env          # set the secrets
docker compose -f docker/docker-compose.yml up -d --build
docker compose -f docker/docker-compose.yml run --rm publishit keys     # copy the anon key
```

```
# 1. sign up → confirmation email appears in Mailpit: http://localhost:8025
curl -X POST http://localhost:8000/auth/v1/signup -H "apikey: <ANON>" -H "Content-Type: application/json" \
     -d '{"email":"me@example.com","password":"supersecret"}'

# 2. click the link in Mailpit → you land on PUBLISHIT_AUTH_SITE_URL#access_token=...

# 3. log in
curl -X POST "http://localhost:8000/auth/v1/token?grant_type=password" -H "apikey: <ANON>" \
     -H "Content-Type: application/json" -d '{"email":"me@example.com","password":"supersecret"}'

# 4. use the access token
curl http://localhost:8000/auth/v1/user -H "apikey: <ANON>" -H "Authorization: Bearer <ACCESS_TOKEN>"
curl http://localhost:8000/system/v1/whoami -H "apikey: <ANON>" -H "Authorization: Bearer <ACCESS_TOKEN>"
```

Without Docker, `dotnet run --project src/PublishIt.Host` in Development logs the email (with the link) to the console instead.

## Not in this milestone
OAuth providers, magic links/OTP, MFA, phone, anonymous users, audit log → *Later* ([13](../13-roadmap.md)).
Per-email rate limits (only per-IP for now). Forwarded-headers config for running behind a proxy is in M8 (hardening).
