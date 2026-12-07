# PublishIt

A small, self-hosted backend platform inspired by [Supabase](https://github.com/supabase/supabase).
One deployment = one project: a PostgreSQL database with an instant REST API, authentication,
row level security, file storage, realtime subscriptions and a minimal web dashboard (Studio).

> Status: **in development**. M0–M7 done (skeleton, migrations, request pipeline, REST read + write + RPC, auth, storage, realtime, Studio). Design docs in [`docs/`](docs/README.md); test instructions per milestone in [`docs/milestones/`](docs/milestones/).

## What's in the MVP

| Feature | Supabase equivalent | Doc |
|---|---|---|
| Auto-generated REST API over Postgres tables | PostgREST | [docs/05-rest-api.md](docs/05-rest-api.md) |
| Email/password auth with JWT | GoTrue / Supabase Auth | [docs/06-auth.md](docs/06-auth.md) |
| Row Level Security driven by the JWT user | Postgres RLS + `auth.uid()` | [docs/07-row-level-security.md](docs/07-row-level-security.md) |
| File storage with buckets and policies | Storage API | [docs/08-storage.md](docs/08-storage.md) |
| Realtime table changes + broadcast | Realtime | [docs/09-realtime.md](docs/09-realtime.md) |
| Minimal dashboard | Studio | [docs/10-studio.md](docs/10-studio.md) |

Start reading at [docs/README.md](docs/README.md).
