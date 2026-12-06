# Open Questions for Martin

Questions that came up during implementation. Each one has the default I chose so work could continue.
Answer here or in chat, and I'll update the decision log.

## Q-001: How do you want to run Postgres for development and tests? {#q-001}

> **Update:** GitHub Actions runs the integration tests against real Postgres on every push. They passed for M0+M1
> (run 47703500021). So this question is about **local** development comfort (`dotnet run`, debugging), not correctness.

**Context:** this machine has no Docker, no WSL and no local Postgres. The integration tests (31 of them) need a
real Postgres, and so does `dotnet run`. I tried to start a portable Postgres from a temporary folder, but that
was blocked by the permission settings, so I didn't continue.

**Options:**
1. **Install Docker Desktop** (recommended): `docker compose -f docker/docker-compose.yml up -d db` gives you Postgres, and the integration tests use Testcontainers automatically. This also matches production.
2. **Install PostgreSQL 17 for Windows** (EDB installer), then set `PUBLISHIT_TEST_PG=Host=localhost;Port=5432;Username=postgres;Password=<pw>` for tests. In `postgresql.conf` set `wal_level = logical`, which Realtime (M6) needs.
3. **Allow me to run a portable Postgres** from a temp folder (allow the action in the Claude Code permission settings). I can then run the tests myself.
4. Rely on **GitHub Actions** only (CI runs the integration tests on every push).

**Default until answered:** code is written and compiled, unit tests run locally, and integration tests run in CI.

## Q-002: Supabase data that exists only on the server

Moved from [15-migration-from-supabase.md](15-migration-from-supabase.md): is the app's local data the full
truth, or does some user data exist only on Supabase (for example created on another device)? This only matters for M9.
