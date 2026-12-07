# 08 – Storage

Base path: `/storage/v1`. Inspired by the Supabase Storage API, but this is our own API (D-002b): JSON is
snake_case like the rest of PublishIt (D-021). Implemented in M5 (`src/PublishIt.Storage`).

## Model

Metadata lives in Postgres and bytes live in a backend. **Access control is RLS on `storage.objects`.**

```sql
storage.buckets (
  id text primary key,          -- = name, e.g. 'avatars' (lower-case, 1-63 chars)
  name text unique not null,
  owner uuid,
  public boolean default false, -- public buckets: anyone can download by URL
  file_size_limit bigint,       -- bytes, null = global limit
  allowed_mime_types text[],    -- e.g. {image/png,image/*}
  created_at, updated_at timestamptz
)

storage.objects (
  id uuid primary key default gen_random_uuid(),
  bucket_id text references storage.buckets(id),
  name text not null,           -- full path inside bucket: 'user1/avatar.png'
  owner uuid default auth.uid(),
  metadata jsonb,               -- size, mimetype, etag (md5), cache_control, last_modified
  version text,                 -- backend key of the current bytes
  created_at, updated_at, last_accessed_at timestamptz,
  unique (bucket_id, name)
)
-- RLS is enabled on both tables. Users get no access until policies exist.
```

Helper functions (same names as Supabase, so policies are easy to port): `storage.foldername(name) → text[]`,
`storage.filename(name)`, `storage.extension(name)` (lower case, `''` without a dot).

Example policy: each user can manage files in their own folder:
```sql
CREATE POLICY "own folder" ON storage.objects FOR ALL TO authenticated
  USING (bucket_id = 'avatars' AND (storage.foldername(name))[1] = auth.uid()::text)
  WITH CHECK (bucket_id = 'avatars' AND (storage.foldername(name))[1] = auth.uid()::text);
```

Which policy each operation needs:

| Operation | Policies on `storage.objects` |
|---|---|
| Upload | INSERT (`WITH CHECK`) |
| Upload with `x-upsert: true` (existing object) | INSERT + SELECT + UPDATE |
| Replace (PUT) | UPDATE (+ SELECT to find the row) |
| Download, info, sign, list | SELECT |
| Move | UPDATE (`USING` old name, `WITH CHECK` new name) |
| Copy | SELECT on the source, INSERT on the destination |
| Delete | DELETE + SELECT |

Buckets are managed with the **service_role** key. Users can list buckets only if a SELECT policy on
`storage.buckets` allows it.

## Endpoints

All need the `apikey` (+ user token) except the two download routes marked *open*.

| Method | Path | Description |
|---|---|---|
| GET / POST | `/bucket` | List (RLS) / create `{id, public?, file_size_limit?, allowed_mime_types?}` (service_role) → 201 |
| GET / PUT / DELETE | `/bucket/{id}` | Get / update (only the given fields; `null` clears) / delete (must be empty → else 409) |
| POST | `/bucket/{id}/empty` | Delete all objects → `{message, deleted}` (service_role) |
| POST | `/object/{bucket}/{*path}` | Upload, raw body or `multipart/form-data`. 409 if it exists, unless `x-upsert: true` → `{id, key}` |
| PUT | `/object/{bucket}/{*path}` | Replace an existing object (404 if missing) |
| GET / HEAD | `/object/{bucket}/{*path}` | Download as the caller (RLS). Alias: `/object/authenticated/...` |
| GET / HEAD | `/object/public/{bucket}/{*path}` | *Open.* Download from a public bucket |
| POST | `/object/sign/{bucket}/{*path}` | `{expires_in}` (seconds, max 1 year) → `{signed_url}`. Needs read access now |
| GET / HEAD | `/object/sign/{bucket}/{*path}?token=` | *Open.* Download via signed URL |
| GET | `/object/info/{bucket}/{*path}` | `{id, bucket_id, name, owner, metadata, created_at, updated_at}` |
| POST | `/object/list/{bucket}` | `{prefix?, limit? (100, max 1000), offset?, sort_by?: {column: name\|created_at\|updated_at, order: asc\|desc}, search?}` → one folder level; folders have `id: null` |
| DELETE | `/object/{bucket}/{*path}` | Delete one (404 if missing or not visible) |
| DELETE | `/object/{bucket}` | `{names: [...]}` (max 1000) → the names that were deleted |
| POST | `/object/move`, `/object/copy` | `{bucket_id, source_key, destination_key}` (same bucket) |

Bucket ids `public`, `authenticated`, `sign`, `list`, `info`, `move`, `copy`, `upload` are reserved (they are route words).

Upload details: the content type comes from the request (`Content-Type`, or the file part's type in multipart).
Cache control from the `x-cache-control` header or a `cache_control` form field before the file part
(default `max-age=3600`). Downloads support `Range`, `ETag`/`If-None-Match`, `Last-Modified`, and `?download`
(or `?download=name.ext`) for `Content-Disposition: attachment`.

## Upload flow (order matters)

```
1. Bucket exists? (admin lookup) Content-Length ≤ limit? MIME allowed?
2. Stream bytes to a NEW backend key {bucket}/{xx}/{guid}, counting size and MD5. > limit → 413, key deleted
3. DbSession as the user (one transaction):
     INSERT INTO storage.objects (id, bucket_id, name, version, metadata) ...   ← RLS decides here
     (ON CONFLICT DO UPDATE with x-upsert; UPDATE for PUT)
4. Denied or failed → delete the new key → 403/409/...
5. Committed → delete the previous version's key (upsert/replace)
```

No temp files or renames are needed: the new key is invisible until the row points to it, and readers of the
old version keep working (the file is opened with delete sharing). Leftovers from crashes are removed by the
**orphan cleanup** job (hourly; files older than 1 h that no row references).

## Download flow
- **Caller:** `SELECT ... FROM storage.objects WHERE bucket_id=$1 AND name=$2` as the user. No row means 404 (not 403, so existence is not leaked). The transaction ends **before** streaming.
- **Public bucket:** bucket must be `public`; lookup via the admin pool (no RLS). Non-public → the same 404.
- **Signed URL:** token checked, then lookup via the admin pool.
- Every download sends `X-Content-Type-Options: nosniff` and `Content-Security-Policy: default-src 'none'; sandbox`,
  so an uploaded HTML or SVG file cannot run scripts on the API's origin (D-022). Non-public downloads get `Cache-Control: private, ...`.

## Signed URLs
Token = `base64url({"b":bucket,"n":name,"exp":unix}) . base64url(HMAC-SHA256)`. The HMAC key is
`SHA-256("publishit-storage-signed-url:" + JWT secret)`, so signed-URL tokens and API JWTs can never be swapped.
A token is bound to one bucket + name. Rotating the JWT secret invalidates all signed URLs.

## Backends

```csharp
public interface IStorageBackend
{
    Stream OpenWrite(string key);           // new key only, never overwritten
    Stream? OpenRead(string key);           // seekable, for Range
    Task CopyAsync(string from, string to, CancellationToken ct);
    Task DeleteAsync(IEnumerable<string> keys, CancellationToken ct);
    IAsyncEnumerable<string> ListKeysAsync(DateTimeOffset olderThan, CancellationToken ct);  // cleanup
}
```

| Backend | Config | Notes |
|---|---|---|
| `Disk` | `PUBLISHIT_STORAGE_PATH=/data/storage` | Default and only backend for now |
| `S3` | *Later* (D-019) | AWS S3, MinIO, Cloudflare R2, etc. |

Backend keys are `{bucket_id}/{first 2 hex chars}/{guid}` (D-020). **User-provided names never become file
paths**: no path traversal, no case-insensitivity or reserved-name problems (Windows/macOS), and a move is a
metadata update.

## Limits & safety
- Global max file size (`PUBLISHIT_STORAGE_MAX_FILE_SIZE`, default 50 MB, accepts `50MB`). The bucket limit applies if lower.
- Object names: at most 1024 UTF-8 bytes, no control characters or backslashes, no empty / `.` / `..` segments, no leading or trailing `/`.
- MIME allow lists support `type/*`.

## Later
S3 backend, resumable uploads (TUS), image transformations, batch signing, S3-compatible protocol endpoint,
per-object custom metadata, quotas per user, moving between buckets.
