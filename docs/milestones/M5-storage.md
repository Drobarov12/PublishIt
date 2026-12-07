# M5: Storage

Status: **Implemented**, 2026-12-07. Unit tests: 239 (49 new). Integration tests: 131 (16 new). Checked by hand
in Docker (`scripts/smoke-storage.ps1`).

## What was built

| Area | Where | Notes |
|---|---|---|
| Module | `src/PublishIt.Storage/` | New project, registered in the Host and the Dockerfile |
| Schema | `Migrations/0008_storage_schema.sql` | `storage.buckets`, `storage.objects` (RLS on), `foldername/filename/extension` helpers |
| Backend | `Backend/DiskStorageBackend.cs` | Files under `PUBLISHIT_STORAGE_PATH`, random version keys (D-020) |
| Operations | `StorageService.cs`, `StorageStore.cs` | Buckets, upload (raw/multipart, upsert, replace), download (caller/public/signed), info, list, move, copy, delete |
| Signed URLs | `SignedUrls.cs` | HMAC token with its own derived key, bound to bucket + name |
| Cleanup | `OrphanCleanup.cs` | Hourly background job: deletes files that no row references (older than 1 h) |
| Pipeline | `PublishItAuthMiddleware` | `GET/HEAD /storage/v1/object/public/...` and `/object/sign/...` work without an API key |
| Docker | `Dockerfile` | `/data/storage` exists and belongs to the non-root `app` user, so a new volume is writable |

Full API and rules: [08-storage.md](../08-storage.md).

### Decisions made during implementation (please review)

- **D-019 Disk only for now.** S3 moved to *Later*. A Docker volume is enough for one small app; back it up with the database.
- **D-020 Random backend keys.** Object names never become file paths, so there is no path traversal. Moving an object is a metadata update. Replacing a file never disturbs a download in progress.
- **D-021 snake_case JSON** (`expires_in`, `signed_url`, `bucket_id`, `source_key`, `sort_by`), and delete-many takes `{"names": [...]}`.
- **D-022 Safe serving.** `nosniff` + `Content-Security-Policy: sandbox` on every download, `Cache-Control: private` unless the bucket is public.
- **Buckets are admin-managed:** create/update/delete/empty need the service_role key. Users see buckets only if you add a SELECT policy on `storage.buckets` (most apps don't need to).
- **Upload refused = bytes deleted.** The file is written first, then the row is inserted as the user. If RLS refuses, the file is removed right away.
- **Upload response** is `{id, key}`. A duplicate gives 409 unless you send `x-upsert: true`; PUT replaces and gives 404 if the object is missing.

### New settings

`PUBLISHIT_STORAGE_PATH` (default `/data/storage`; `data/storage` in Development),
`PUBLISHIT_STORAGE_MAX_FILE_SIZE` (default 50 MB, accepts `50MB`).

## How to test

### Automated
```
dotnet test tests/PublishIt.UnitTests          # names, bucket ids, MIME lists, signed URL tokens, disk backend, upload limits, size parsing
dotnet test tests/PublishIt.IntegrationTests   # needs Docker running (or PUBLISHIT_TEST_PG)
```

`StorageTests` sets up a private bucket with the "own folder" policy and a public bucket (images only, 1 KB),
then covers:
- Bucket lifecycle and permissions: service_role only, 409 on duplicate, reserved ids, partial update, users see no buckets, delete non-empty → 409, empty, delete.
- Owner upload and download (content type, ETag, `private`, CSP sandbox). Another user, anon → 404. service_role → 200.
- Upload into someone else's folder → 403 (anon → 401) **and no file left on disk**.
- Duplicate → 409; `x-upsert` and PUT replace, and the old bytes are gone (one file on disk).
- Multipart with the part's content type and a `cache_control` field.
- Public bucket without an API key; wrong type → 415; too big → 413; a private bucket is not reachable via `/public/`.
- `Range` → 206, `If-None-Match` → 304, `?download` → attachment.
- Signed URLs: work without auth, forged or wrong-path tokens → 403, other users can't sign, a signed token is useless as an API token.
- List: one folder level, folders with `id: null`, sort, search, limit, RLS-filtered.
- Move (RLS-checked, metadata only), copy (independent bytes), delete one / many (only what RLS allows).
- Orphan cleanup removes a stray file and keeps referenced ones. Path helpers return the same results as Supabase.

### Manual with Docker

```
docker compose -f docker/docker-compose.yml up -d --build
pwsh scripts/smoke-storage.ps1
```
Expected (2026-12-07 run, ids shortened):
```
POST /storage/v1/bucket -> 201 {"id" : "smoke-private", ...}
POST /storage/v1/bucket -> 201 {"id" : "smoke-public", "public" : true, "file_size_limit" : 1048576, "allowed_mime_types" : ["image/*"], ...}
POST /storage/v1/object/smoke-private/<uid>/hello.txt -> 200 {"id":"…","key":"smoke-private/<uid>/hello.txt"}
GET  /storage/v1/object/smoke-private/<uid>/hello.txt -> 200 hello from storage
GET  /storage/v1/object/smoke-private/<uid>/hello.txt (anon) -> 404 {"code":"PI-STORAGE-404",...}
POST /storage/v1/object/smoke-private/someone-else/x.txt -> 403 {"code":"42501","message":"new row violates row-level security policy ..."}
POST /storage/v1/object/smoke-public/logo.png -> 200
GET  /storage/v1/object/public/smoke-public/logo.png (no apikey) -> 200
POST /storage/v1/object/smoke-public/notes.txt -> 415 {"code":"PI-STORAGE-415",...,"hint":"Allowed: image/*"}
POST /storage/v1/object/sign/... -> 200 {"signed_url":"http://localhost:8000/storage/v1/object/sign/...?token=..."}
GET  <signed_url> (no apikey) -> 200 hello from storage
POST /storage/v1/object/list/smoke-private -> 200 [{"name" : "hello.txt", "id" : "…", "metadata" : {...}}]
POST /storage/v1/bucket/smoke-private/empty -> 200 {"message":"Emptied","deleted":1}
DELETE /storage/v1/bucket/smoke-private -> 200 {"message":"Deleted"}
```

By hand with curl:
```
curl -X POST http://localhost:8000/storage/v1/bucket -H "apikey: <SERVICE_ROLE>" -H "Content-Type: application/json" -d '{"id":"avatars"}'
curl -X POST http://localhost:8000/storage/v1/object/avatars/<USER_ID>/me.png -H "apikey: <ANON>" \
     -H "Authorization: Bearer <TOKEN>" -F file=@me.png
curl http://localhost:8000/storage/v1/object/avatars/<USER_ID>/me.png -H "apikey: <ANON>" -H "Authorization: Bearer <TOKEN>" -o me.png
```
(The `avatars` bucket needs a policy like the "own folder" example in [08](../08-storage.md).)

## Not in this milestone
S3 backend, resumable uploads, image transformations, batch signing, moving between buckets → *Later*.
The Studio storage browser comes in M7, and SDK helpers come in M7b.
