# 00 – Vision & Scope

## Vision

PublishIt gives a developer a complete backend in one `docker compose up`:
a Postgres database they own, an instant and secure API over it, users and logins,
file storage and live updates, plus a small dashboard to manage it.

It takes the best ideas from Supabase, which are:

1. **Postgres is the center.** Tables, permissions (RLS) and functions live in the database, not in app code.
2. **The API is generated, not written.** Create a table and you can use it over HTTP right away.
3. **Security is enforced by the database.** Every request runs as a Postgres role with the user's JWT claims, so RLS policies decide what is visible.

The difference from Supabase: **smaller, simpler, one codebase**. Supabase runs about 10 separate services
written in Go, Elixir, Haskell and TypeScript. PublishIt aims to be one main service plus Postgres.

## Goals

- **G1:** Self-hosted, single project per deployment. Easy to run locally and on one VM.
- **G2:** Secure by default. Nothing is reachable without an API key, and RLS is the primary access control.
- **G3:** Small, readable codebase that one or two developers can fully understand.
- **G4:** Our own API and our own client SDK `@publishit/client` ([14](14-client-sdk.md)). Supabase is **inspiration, not a compatibility target** (D-002b). We copy good ideas, not wire formats.
- **G6:** Move the one existing Supabase project to PublishIt through the app itself ([15](15-migration-from-supabase.md)).
- **G5:** Good developer experience: clear errors, a usable Studio, good docs.

## Non-goals (for MVP)

- Hosting many projects or tenants from one deployment (a cloud platform like supabase.com)
- Databases other than PostgreSQL
- Edge/serverless functions
- GraphQL API
- OAuth/social login, MFA, SAML/SSO
- Image transformations, resumable (TUS) uploads
- Horizontal scaling of realtime across many nodes
- Branching, backups UI, log explorer, analytics

These go into [13-roadmap.md](13-roadmap.md) under *Later*.

## MVP feature list

### Database + REST API
- Auto CRUD endpoints for tables and views in exposed schemas (default `public`)
- Filtering, ordering, pagination, column selection, counts
- One level of embedded relations through foreign keys
- Calling Postgres functions over RPC
- Schema cache that reloads when the schema changes

### Auth
- Email + password sign up / sign in
- Email confirmation, password recovery (via SMTP)
- JWT access tokens + rotating refresh tokens
- Get/update current user, logout
- Admin API (service role): list/create/update/delete users

### Row Level Security
- Roles `anon`, `authenticated`, `service_role`
- `auth.uid()`, `auth.role()`, `auth.jwt()` helper functions
- Enforced the same way for REST, Storage and Realtime

### Storage
- Public and private buckets
- Upload, download, list, move, delete objects
- Access controlled by RLS on `storage.objects`
- Signed URLs for temporary access
- Backends: local disk and S3-compatible

### Realtime
- WebSocket endpoint
- **Postgres Changes:** subscribe to INSERT/UPDATE/DELETE on tables, filtered by RLS
- **Broadcast:** send messages between clients on a channel
- (Presence is *Later*)

### Studio (minimal)
- Table editor: browse, insert, edit, delete rows; create tables/columns
- SQL editor
- Auth users list and management
- Storage browser
- RLS policies viewer/editor
- Project settings: API URL, keys, JWT settings

## Who uses it

| Persona | Needs |
|---|---|
| **App developer** | Uses `@publishit/client` (or plain HTTP) from a frontend/mobile app. Needs anon key + user login. |
| **Backend/admin** | Uses service role key from trusted servers, writes migrations and RLS policies. |
| **Operator** | Deploys with Docker, sets secrets, does backups of Postgres. |

## Success criteria for the MVP

- A todo app built with **@publishit/client** (auth + CRUD + realtime + avatar upload) works end to end.
- The existing app moves off Supabase: a new app version migrates each user on their next login and uploads their local data ([15](15-migration-from-supabase.md)).
- A user can never read another user's rows when correct RLS policies exist. This is covered by automated tests.
- A fresh setup runs with `docker compose up` in under 2 minutes.
