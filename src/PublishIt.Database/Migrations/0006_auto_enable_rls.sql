-- D-007: new tables in exposed schemas get RLS enabled automatically, so they are locked until policies exist.
-- Controlled by publishit.settings('auto_enable_rls') and ('rest_schemas'), which are synced from config at startup.
-- SECURITY DEFINER: a non-admin role that creates a table can't read publishit.settings, and must not be blocked.
CREATE OR REPLACE FUNCTION publishit.auto_enable_rls() RETURNS event_trigger
  LANGUAGE plpgsql
  SECURITY DEFINER
  SET search_path = pg_catalog
AS $$
DECLARE
  obj      record;
  enabled  boolean;
  schemas  text[];
BEGIN
  SELECT coalesce((SELECT value::boolean FROM publishit.settings WHERE key = 'auto_enable_rls'), true)
    INTO enabled;
  IF NOT enabled THEN
    RETURN;
  END IF;

  schemas := ARRAY(
    SELECT jsonb_array_elements_text(value) FROM publishit.settings WHERE key = 'rest_schemas'
  );
  IF cardinality(schemas) = 0 THEN
    schemas := ARRAY['public'];
  END IF;

  FOR obj IN
    SELECT * FROM pg_event_trigger_ddl_commands()
    WHERE object_type = 'table' AND schema_name = ANY (schemas)
  LOOP
    EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', obj.object_identity);
  END LOOP;
END
$$;

CREATE EVENT TRIGGER publishit_auto_enable_rls ON ddl_command_end
  WHEN TAG IN ('CREATE TABLE', 'CREATE TABLE AS', 'SELECT INTO')
  EXECUTE FUNCTION publishit.auto_enable_rls();
