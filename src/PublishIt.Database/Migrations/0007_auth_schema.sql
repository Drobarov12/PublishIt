-- Auth tables (docs/06-auth.md). Only the Auth module touches these, through the admin pool.
-- anon/authenticated/service_role get no privileges on them, so they are not reachable through REST.
-- Emails are stored lower-cased (normalized by the Auth module), so a plain unique index is enough.

CREATE TABLE auth.users (
  id                 uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  email              text UNIQUE CHECK (email = lower(email)),
  encrypted_password text,
  email_confirmed_at timestamptz,
  last_sign_in_at    timestamptz,
  raw_app_meta_data  jsonb NOT NULL DEFAULT '{}'::jsonb,
  raw_user_meta_data jsonb NOT NULL DEFAULT '{}'::jsonb,
  role               text NOT NULL DEFAULT 'authenticated',
  banned_until       timestamptz,
  created_at         timestamptz NOT NULL DEFAULT now(),
  updated_at         timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE auth.sessions (
  id         uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  user_id    uuid NOT NULL REFERENCES auth.users (id) ON DELETE CASCADE,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  not_after  timestamptz,
  user_agent text,
  ip         inet
);
CREATE INDEX sessions_user_id_idx ON auth.sessions (user_id);

-- Only SHA-256 hashes are stored. The raw token is given to the client once.
CREATE TABLE auth.refresh_tokens (
  id         bigserial PRIMARY KEY,
  token_hash text NOT NULL UNIQUE,
  session_id uuid NOT NULL REFERENCES auth.sessions (id) ON DELETE CASCADE,
  user_id    uuid NOT NULL REFERENCES auth.users (id) ON DELETE CASCADE,
  parent_id  bigint REFERENCES auth.refresh_tokens (id) ON DELETE SET NULL,
  revoked    boolean NOT NULL DEFAULT false,
  revoked_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX refresh_tokens_session_id_idx ON auth.refresh_tokens (session_id);

-- Email links (signup confirmation, password recovery, email change). One active token per user and type.
CREATE TABLE auth.one_time_tokens (
  id         uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  user_id    uuid NOT NULL REFERENCES auth.users (id) ON DELETE CASCADE,
  token_type text NOT NULL CHECK (token_type IN ('signup', 'recovery', 'email_change')),
  token_hash text NOT NULL UNIQUE,
  relates_to text,
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  UNIQUE (user_id, token_type)
);
