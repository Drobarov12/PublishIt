# 08 – Storage

Base path: `/storage/v1`. Inspired by the Supabase Storage API, but this is our own API (D-002b).

## Model

Metadata lives in Postgres and bytes live in a backend. **Access control is RLS on `storage.objects`.**

```sql
storage.buckets (
  id text primary key,          -- = name, e.g. 'avatars'
  name text unique not null,
  owner uuid,
  public boolean default false, -- public buckets: anyone can download by URL
  file_size_limit bigint,       -- bytes, null = global default
  allowed_mime_types text[],    -- e.g. {image/png,image/jpeg}
  created_at, updated_at timestamptz
)

storage.objects (
  id uuid primary key default gen_random_uuid(),
  bucket_id text references storage.buckets(id),
  name text not null,           -- full path inside bucket: 'user1/avatar.png'
  owner uuid default auth.uid(),
  metadata jsonb,               -- size, mimetype, etag, cacheControl
  version text,                 -- backend object version/key
  created_at, updated_at, last_accessed_at timestamptz,
  unique (bucket_id, name)
)
ALTER TABLE storage.objects ENABLE ROW LEVEL SECURITY;
```

Helper functions (same names as Supabase, so policies are easy to port): `storage.foldername(name) → text[]`, `storage.filename(name)`, `storage.extension(name)`.

Example policy: each user can manage files in their own folder:
```sql
CREATE POLICY "own folder" ON storage.objects FOR ALL TO authenticated
  USING (bucket_id = 'avatars' AND (storage.foldername(name))[1] = auth.uid()::text)
  WITH CHECK (bucket_id = 'avatars' AND (storage.foldername(name))[1] = auth.uid()::text);
```

## Endpoints (MVP)

| Method | Path | Description |
|---|---|---|
| GET/POST | `/bucket` | List / create buckets (service_role, or RLS on `storage.buckets`) |
| GET/PUT/DELETE | `/bucket/{id}` | Get / update / delete bucket (must be empty) |
| POST | `/bucket/{id}/empty` | Delete all objects |
| POST | `/object/{bucket}/{*path}` | Upload (multipart or raw body). `x-upsert: true` to overwrite |
| PUT | `/object/{bucket}/{*path}` | Replace existing |
| GET | `/object/{bucket}/{*path}` | Download (authenticated) |
| GET | `/object/public/{bucket}/{*path}` | Download from public bucket (no auth) |
| GET | `/object/authenticated/{bucket}/{*path}` | Download with auth |
| DELETE | `/object/{bucket}` | Delete many: body `{prefixes: [...]}` |
| POST | `/object/list/{bucket}` | List: `{prefix, limit, offset, sortBy, search}` |
| POST | `/object/move`, `/object/copy` | `{bucketId, sourceKey, destinationKey}` |
| POST | `/object/sign/{bucket}/{*path}` | Create signed URL `{expiresIn}` |
| GET | `/object/sign/{bucket}/{*path}?token=` | Download via signed URL |
| GET | `/object/info/{bucket}/{*path}` | Metadata |

## Upload flow (order matters)

```
1. Validate bucket exists, size ≤ limit, mime allowed
2. Stream bytes to backend under a temp key  (uploads/{uuid})
3. DbSession as user:
     INSERT INTO storage.objects (bucket_id, name, metadata, version) ... 
     (ON CONFLICT DO UPDATE if x-upsert)       ← RLS decides here
4. If the insert is denied → delete the temp object → 403
5. If allowed → move temp to the final key (or use version-keyed storage), COMMIT
```

Doing the RLS check **inside the same transaction** as the metadata write keeps the DB and the files consistent.
Orphaned temp files (from a crash between steps) are removed by a cleanup job.

## Download flow
- **Private:** `SELECT ... FROM storage.objects WHERE bucket_id=$1 AND name=$2` as the user. No row means 404 (not 403, so we don't leak existence). Then stream from the backend.
- **Public bucket:** skip RLS and look up via the admin pool.
- Support `Range` requests, `ETag`/`If-None-Match`, `Cache-Control` from metadata.

## Signed URLs
A token is a JWT `{url: "bucket/path", exp}` signed with the JWT secret. Creating one requires SELECT access
(an RLS check) at signing time.

## Backends

```csharp
public interface IStorageBackend
{
    Task PutAsync(string key, Stream content, string contentType, CancellationToken ct);
    Task<StoredObject?> GetAsync(string key, ByteRange? range, CancellationToken ct);
    Task DeleteAsync(IEnumerable<string> keys, CancellationToken ct);
    Task CopyAsync(string from, string to, CancellationToken ct);
}
```

| Backend | Config | Notes |
|---|---|---|
| `Disk` | `PUBLISHIT_STORAGE_PATH=/data/storage` | Default. Key maps to a safe path (no `..`, normalized) |
| `S3` | endpoint, region, bucket, access key/secret | AWS S3, MinIO, Cloudflare R2, etc. |

Backend key layout: `{bucket_id}/{object_name}/{version}`. Versioned keys make upsert and replace safe while a read is in progress.

## Limits & safety
- Global max file size (`PUBLISHIT_STORAGE_MAX_FILE_SIZE`, default 50 MB).
- Object names: valid UTF-8, no control chars, max 1024 bytes, no `..` segments.
- Content-Type is sniffed or validated. Downloads from private buckets use `Content-Disposition` when `?download` is set.

## Later
Resumable uploads (TUS), image transformations (resize/format), S3-compatible protocol endpoint,
per-object custom metadata, quotas per user.
