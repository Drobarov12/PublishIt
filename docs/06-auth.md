# 06 – Auth

Base path: `/auth/v1`. Endpoints are **inspired by GoTrue** (Supabase Auth), but this is our own API (D-002b).

## Data model (`auth` schema)

```sql
auth.users (
  id                 uuid primary key default gen_random_uuid(),
  email              citext unique,
  encrypted_password text,                 -- bcrypt
  email_confirmed_at timestamptz,
  last_sign_in_at    timestamptz,
  raw_app_meta_data  jsonb not null default '{}',   -- set only by admin/service
  raw_user_meta_data jsonb not null default '{}',   -- set by the user
  role               text not null default 'authenticated',
  banned_until       timestamptz,
  created_at, updated_at timestamptz,
  deleted_at         timestamptz
)

auth.sessions (
  id uuid pk, user_id uuid fk, created_at, updated_at, not_after timestamptz,
  user_agent text, ip inet
)

auth.refresh_tokens (
  id bigserial pk, token_hash text unique, session_id uuid fk, user_id uuid fk,
  parent text, revoked bool default false, created_at, updated_at
)

auth.one_time_tokens (
  id uuid pk, user_id uuid fk, token_type text,   -- confirmation | recovery | email_change
  token_hash text, relates_to text, created_at, expires_at
)
```

- Refresh tokens and one-time tokens are stored **hashed** (SHA-256). The raw value is only ever sent to the user.
- Apps usually create a `public.profiles` table linked to `auth.users.id`. A trigger example is included in the docs and templates.

## Endpoints (MVP)

| Method | Path | Who | Description |
|---|---|---|---|
| POST | `/signup` | anon | `{email, password, data?}` → user (+ session if confirmation is off) |
| POST | `/token?grant_type=password` | anon | `{email, password}` → session |
| POST | `/token?grant_type=refresh_token` | anon | `{refresh_token}` → new session (rotation) |
| POST | `/logout` | user | Revoke the current session (`?scope=global|local|others`) |
| GET | `/user` | user | Current user |
| PUT | `/user` | user | Update email, password or `data` (user_metadata) |
| POST | `/recover` | anon | Send a password recovery email |
| GET/POST | `/verify` | anon | Verify a confirmation/recovery token, then redirect with tokens |
| GET | `/settings` | anon | Public settings (signup enabled, autoconfirm) |
| GET | `/admin/users` | service_role | List users (paging) |
| POST | `/admin/users` | service_role | Create user (can set confirmed, app_metadata) |
| GET/PUT/DELETE | `/admin/users/{id}` | service_role | Manage one user |

### Session response
```json
{
  "access_token": "<jwt>",
  "token_type": "bearer",
  "expires_in": 3600,
  "expires_at": 1765003600,
  "refresh_token": "opaque-random-string",
  "user": { "id": "...", "email": "...", "user_metadata": {}, "app_metadata": {}, ... }
}
```

## Flows

### Sign up
1. Validate the email format and the password policy (min length, configurable).
2. If the email exists: return the **same generic response** (no user enumeration) when confirmation is required. With autoconfirm on, return `409 PI-AUTH-409` (the app needs to know so it can fall back to sign-in; see [15](15-migration-from-supabase.md)).
3. Hash the password with bcrypt (cost 10–12) and insert the user.
4. If `PUBLISHIT_AUTH_AUTOCONFIRM=true`: create a session and return tokens.
   Otherwise: create a confirmation token and send an email with a link to `/auth/v1/verify?token=...&type=signup&redirect_to=...`.

### Sign in (password)
1. Find the user by email. Verify bcrypt in **constant time**, and do a dummy hash when the user doesn't exist.
2. Reject if not confirmed (when required) or banned.
3. Create a session plus a refresh token, then issue the access JWT.

### Refresh (rotation with reuse detection)
1. Hash the incoming token and look it up.
2. If it's found and not revoked: revoke it, issue a new child token (`parent` = old), and issue a new access JWT.
3. If it's found but **already revoked** (reuse) → allow a short grace period (for example 10 s, for parallel tabs);
   after that, revoke the **whole session**. This is a sign of token theft.

### Recovery
`/recover` → email with a link → `/verify?type=recovery` → redirects to the app with a session in the URL fragment → app calls `PUT /user {password}`.

## Email

- `IEmailSender` with an SMTP implementation (MailKit).
- Templates (confirmation, recovery, email change) are simple HTML files with `{{ .ConfirmationURL }}`-style placeholders. They can be overridden via a mounted folder.
- Dev: **Mailpit** container in Docker Compose.

## Security checklist

- Rate limits: signup/recover per IP and per email, token endpoint per IP.
- Allowed redirect URLs: `PUBLISHIT_AUTH_REDIRECT_ALLOWLIST`, so `redirect_to` cannot be used for open redirects.
- Access token lifetime is 1 h by default. Refresh tokens are valid until the session is revoked or reaches `not_after`.
- Never log passwords, tokens or token hashes.
- Password change revokes the user's other sessions.

> Decided (D-006): bcrypt. Users move from Supabase by migrating on login (D-012), so hash compatibility is not required.

## Later
OAuth providers (Google, GitHub), magic link / OTP, phone/SMS, MFA (TOTP), anonymous sign-ins,
SAML SSO, custom access token hook (a Postgres function that adds claims), audit log table.
