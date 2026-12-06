-- Internal schema. The `publishit` schema itself and publishit.migrations are created by the migration runner.
REVOKE ALL ON SCHEMA publishit FROM PUBLIC;

-- Runtime settings that SQL code (event triggers) needs to read. Synced from config at every startup.
CREATE TABLE publishit.settings (
  key        text PRIMARY KEY,
  value      jsonb NOT NULL,
  updated_at timestamptz NOT NULL DEFAULT now()
);
