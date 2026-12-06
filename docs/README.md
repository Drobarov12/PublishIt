# PublishIt – Design Docs

These documents describe **what** we build and **how** each part works, before we write code.
Each doc is one piece of the system. Docs are living: update them when a decision changes.

## Reading order

| # | Doc | What it covers |
|---|---|---|
| 00 | [Vision & Scope](00-vision-and-scope.md) | Goals, non-goals, MVP feature list |
| 01 | [Architecture](01-architecture.md) | Components, how a request flows, structural options (monolith vs services) |
| 02 | [Tech Stack](02-tech-stack.md) | .NET and alternatives, libraries, solution layout options |
| 03 | [Database Foundation](03-database.md) | Postgres setup, schemas, roles, migrations |
| 04 | [Request Pipeline & API Keys](04-request-pipeline.md) | API keys, JWT verification, switching Postgres role per request |
| 05 | [REST API](05-rest-api.md) | PostgREST-style auto API: URL grammar, filters, writes, RPC, schema cache |
| 06 | [Auth](06-auth.md) | Users, sessions, tokens, email flows, admin API |
| 07 | [Row Level Security](07-row-level-security.md) | Helper functions, policy patterns, how every module enforces RLS |
| 08 | [Storage](08-storage.md) | Buckets, objects, backends (disk / S3), signed URLs |
| 09 | [Realtime](09-realtime.md) | WebSocket protocol, Postgres changes via logical replication, broadcast |
| 10 | [Studio](10-studio.md) | Dashboard screens and the Meta API it uses |
| 11 | [Configuration & Deployment](11-deployment.md) | Env vars, Docker Compose, production notes |
| 12 | [Testing Strategy](12-testing.md) | Unit, integration, security and SDK tests |
| 13 | [Roadmap & Milestones](13-roadmap.md) | Build order for the MVP and what comes after |
| 14 | [Client SDK](14-client-sdk.md) | `@publishit/client`: our TypeScript SDK, including realtime |
| 15 | [Migration from Supabase](15-migration-from-supabase.md) | Moving the existing app: migrate users on login, upload local data |
| — | [Decision Log](decisions.md) | All open and closed decisions in one place |
| — | [Open Questions](questions.md) | Questions for Martin that came up during implementation |
| — | [Milestones](milestones/) | What was built in each milestone and **how to test it** |

## Conventions

- **Decisions** are tracked as `D-xxx` in [decisions.md](decisions.md). Docs link to them instead of repeating the debate.
- **Open questions** inside a doc are marked with `> ❓ Open:`.
- **MVP vs Later**: every doc ends with a *Later* section for features that are out of MVP scope.
- Code examples are illustrative. The final code may differ.
