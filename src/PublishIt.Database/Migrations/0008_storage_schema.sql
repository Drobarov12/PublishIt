-- Storage metadata (docs/08-storage.md). Bytes live in the storage backend; access control is RLS on these tables.
-- The storage schema is not exposed through /rest/v1, only through /storage/v1.
CREATE SCHEMA IF NOT EXISTS storage;
GRANT USAGE ON SCHEMA storage TO anon, authenticated, service_role;

CREATE TABLE storage.buckets (
  id                 text PRIMARY KEY CHECK (id ~ '^[a-z0-9][a-z0-9._-]{0,62}$'),
  name               text NOT NULL UNIQUE,
  owner              uuid,
  public             boolean NOT NULL DEFAULT false,
  file_size_limit    bigint CHECK (file_size_limit > 0),
  allowed_mime_types text[],
  created_at         timestamptz NOT NULL DEFAULT now(),
  updated_at         timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE storage.objects (
  id               uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  bucket_id        text NOT NULL REFERENCES storage.buckets(id),
  name             text NOT NULL,
  owner            uuid DEFAULT auth.uid(),
  metadata         jsonb NOT NULL DEFAULT '{}'::jsonb,
  -- Backend key of the current bytes. A new upload gets a new version, so readers of the old one are not disturbed.
  version          text NOT NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  updated_at       timestamptz NOT NULL DEFAULT now(),
  last_accessed_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (bucket_id, name)
);
-- Prefix listing: WHERE bucket_id = $1 AND name LIKE 'folder/%'
CREATE INDEX objects_bucket_name_prefix ON storage.objects (bucket_id, name text_pattern_ops);
CREATE INDEX objects_version ON storage.objects (version);

ALTER TABLE storage.buckets ENABLE ROW LEVEL SECURITY;
ALTER TABLE storage.objects ENABLE ROW LEVEL SECURITY;

-- Users reach objects only through policies. Buckets are managed with the service_role key;
-- users may read them only if a SELECT policy on storage.buckets allows it.
GRANT SELECT, INSERT, UPDATE, DELETE ON storage.objects TO anon, authenticated, service_role;
GRANT SELECT ON storage.buckets TO anon, authenticated;
GRANT SELECT, INSERT, UPDATE, DELETE ON storage.buckets TO service_role;

-- Path helpers for policies (same names as Supabase, so policies port easily).
-- storage.foldername('a/b/c.png') = {a,b}; storage.filename(...) = 'c.png'; storage.extension(...) = 'png'
CREATE FUNCTION storage.foldername(name text) RETURNS text[]
  LANGUAGE sql IMMUTABLE STRICT
  AS $$ SELECT (string_to_array($1, '/'))[1:cardinality(string_to_array($1, '/')) - 1] $$;

CREATE FUNCTION storage.filename(name text) RETURNS text
  LANGUAGE sql IMMUTABLE STRICT
  AS $$ SELECT (string_to_array($1, '/'))[cardinality(string_to_array($1, '/'))] $$;

CREATE FUNCTION storage.extension(name text) RETURNS text
  LANGUAGE sql IMMUTABLE STRICT
  AS $$ SELECT CASE WHEN strpos(storage.filename($1), '.') > 0
                    THEN lower(reverse(split_part(reverse(storage.filename($1)), '.', 1)))
                    ELSE '' END $$;

GRANT EXECUTE ON FUNCTION storage.foldername(text), storage.filename(text), storage.extension(text)
  TO anon, authenticated, service_role;
