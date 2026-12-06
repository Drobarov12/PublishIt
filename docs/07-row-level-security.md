# 07 – Row Level Security

RLS is not a separate service. It is a **contract** that every module follows. This doc defines that contract.

## The contract

1. All user-facing SQL runs inside a `DbSession` with `role` and `request.jwt.claims` set (see [04](04-request-pipeline.md)).
2. Policies read the user through helper functions, never through app parameters.
3. `service_role` bypasses RLS. Use it only from trusted servers.
4. A module may use the admin pool **only** for its own internal tables (Auth → `auth.*`, Storage housekeeping), never to read user data on behalf of a user.

## Helper functions (`auth` schema)

```sql
CREATE FUNCTION auth.jwt() RETURNS jsonb STABLE LANGUAGE sql AS $$
  SELECT coalesce(nullif(current_setting('request.jwt.claims', true), ''), '{}')::jsonb
$$;

CREATE FUNCTION auth.uid() RETURNS uuid STABLE LANGUAGE sql AS $$
  SELECT nullif(auth.jwt() ->> 'sub', '')::uuid
$$;

CREATE FUNCTION auth.role() RETURNS text STABLE LANGUAGE sql AS $$
  SELECT auth.jwt() ->> 'role'
$$;

CREATE FUNCTION auth.email() RETURNS text STABLE LANGUAGE sql AS $$
  SELECT auth.jwt() ->> 'email'
$$;

GRANT USAGE ON SCHEMA auth TO anon, authenticated, service_role;
GRANT EXECUTE ON FUNCTION auth.jwt(), auth.uid(), auth.role(), auth.email()
  TO anon, authenticated, service_role;
```

These names match Supabase, so policies from the existing Supabase project can be copied over almost unchanged ([15](15-migration-from-supabase.md)).

## Policy patterns (to include in docs/templates)

```sql
-- Owner-only table
ALTER TABLE todos ENABLE ROW LEVEL SECURITY;
CREATE POLICY "own rows" ON todos
  FOR ALL TO authenticated
  USING (user_id = auth.uid())
  WITH CHECK (user_id = auth.uid());

-- Public read, owner write
CREATE POLICY "read all" ON posts FOR SELECT TO anon, authenticated USING (true);
CREATE POLICY "insert own" ON posts FOR INSERT TO authenticated WITH CHECK (author_id = auth.uid());

-- Performance tip: wrap in a subselect so it is evaluated once per query, not per row
USING (user_id = (SELECT auth.uid()))
```

## How each module enforces RLS

| Module | How |
|---|---|
| **Rest** | Generated SQL runs as the request role, so Postgres filters rows. Nothing extra is needed |
| **Storage** | Before reading or writing bytes, it runs `SELECT/INSERT/UPDATE/DELETE` on `storage.objects` **as the user**. If RLS blocks it, the operation is denied ([08](08-storage.md)) |
| **Realtime** | For each change event, it checks if each subscriber can `SELECT` that row by running a check query as the subscriber ([09](09-realtime.md)) |
| **Meta / Studio** | Requires `service_role` (or the Studio admin login). It works on the schema, not as a user |

## Safety features

- **RLS-disabled warning:** Meta exposes `rls_enabled` per table. Studio shows a red badge. An auto-enable event trigger is **on by default** (D-007).
- **Policy tester (Later):** Studio "run as user X" that executes a query with chosen claims.

## Tests that must exist

See [12-testing.md](12-testing.md). At minimum, for REST, Storage and Realtime:
- user A cannot read, update or delete user B's rows or objects or receive B's changes
- anon cannot access tables with authenticated-only policies
- service_role can access everything
- a forged JWT (wrong secret, `alg: none`, expired) is rejected before SQL runs
