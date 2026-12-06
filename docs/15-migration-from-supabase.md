# 15 – Migration from Supabase (the existing app)

There is one small existing Supabase project. It moves to PublishIt **through the app itself** (D-012).
There is no server-side import tool and no export of Supabase data or password hashes.

## Plan in one picture

```
Old app (Supabase)            New app version (PublishIt)
──────────────────            ───────────────────────────
                              1. User opens the updated app → login screen
                              2. User enters email + password
                              3. App: sign in on PublishIt
                                   ├─ OK → already migrated → normal use
                                   └─ fails (no account) → migration flow ↓
                              4. App: verify the credentials against Supabase (still running)
                              5. App: sign up on PublishIt with the same email + password
                              6. App: upload local data (idempotent upserts) + files
                              7. App: mark "migrated" locally → normal use
```

Supabase keeps running during the migration window. When (almost) all active users have migrated, it is shut down (M9 in [13](13-roadmap.md)).

## Server-side preparation

1. **Recreate the schema** on PublishIt: copy the table definitions from the Supabase project (SQL editor in both Studios).
2. **Copy the RLS policies.** `auth.uid()`, `auth.jwt()` and the `storage.foldername()` helpers have the same names, so most policies paste over unchanged (see [07](07-row-level-security.md)).
3. **Create the storage buckets** with the same names, if the app uses files.
4. **Auth config for the migration window:**
   - `PUBLISHIT_AUTH_AUTOCONFIRM=true`: the app already proved the user owns the account by signing in to Supabase (step 4), so no confirmation email is needed. *Alternative:* keep confirmation on and accept that users must click an email link once.
   - Turn autoconfirm off again after the window if new signups should confirm their email.

## App-side rules (so a failed or repeated migration never breaks data)

| Rule | Why |
|---|---|
| **Keep the existing IDs.** Upload rows with their current primary keys (UUIDs) | The same row uploaded twice is still one row |
| **Use upsert**, not insert: `POST /rest/v1/{table}?on_conflict=id` with `Prefer: resolution=merge-duplicates` | Retries after a crash or a lost connection are safe |
| **Upload in dependency order**: parents before children (FK order) | Avoids foreign key errors |
| **Batch** rows (for example 500 per request) | Stays under `PUBLISHIT_REST_MAX_ROWS` and request size limits |
| **Set `user_id` to the new PublishIt user id** | The PublishIt user gets a new UUID, so RLS `user_id = auth.uid()` must match it. Old Supabase user ids are not reused |
| **Keep `created_at` / `updated_at`** from local data | History is preserved. Columns must accept client values (no forced `DEFAULT now()` overwrite) |
| **Files:** upload with `x-upsert: true` to the same paths, with the user-id folder replaced by the new id | Idempotent, and it matches the folder-based storage policies |
| **Store progress locally** (last table/batch done) and resume on failure | Large local datasets don't restart from zero |
| Mark the user **migrated** only after everything is uploaded | If the app crashes, the next start continues the migration |

> ❓ Open: is the local data on the device the **full** truth, or does some data exist only on Supabase (for
> example data created on another device)? If it does, step 6 should also download that user's rows from
> Supabase (the app still has a Supabase session at that moment) and upload them. Decide before M9.

## Users who never log in again

They stay on Supabase until it is shut down. Options at shutdown time:
- accept that inactive users must sign up fresh (their old local data still migrates if the app has it), or
- do a one-time manual export for the few left, if any matter.

## What the server needs for this (already planned)

- Bulk upsert in REST (`on_conflict` + `merge-duplicates`): [05](05-rest-api.md) ✅
- Signup returning a clear "already exists" error with autoconfirm, so the app can fall back to sign-in: [06](06-auth.md) ✅
- Storage upsert: [08](08-storage.md) ✅
- A migration test in the SDK suite: [12](12-testing.md) ✅

Nothing migration-specific is built on the server. Everything above is general-purpose.
