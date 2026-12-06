-- Tell the API that the schema changed, so the REST schema cache can reload (docs/03-database.md).
CREATE OR REPLACE FUNCTION publishit.notify_schema_reload() RETURNS event_trigger
  LANGUAGE plpgsql
AS $$
BEGIN
  PERFORM pg_notify('publishit_schema_reload', tg_tag);
END
$$;

CREATE EVENT TRIGGER publishit_ddl_watch ON ddl_command_end
  EXECUTE FUNCTION publishit.notify_schema_reload();

CREATE EVENT TRIGGER publishit_drop_watch ON sql_drop
  EXECUTE FUNCTION publishit.notify_schema_reload();
