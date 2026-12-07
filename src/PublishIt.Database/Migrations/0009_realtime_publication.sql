-- Realtime Postgres Changes (docs/09-realtime.md). Tables are enabled with:
--   ALTER PUBLICATION publishit_realtime ADD TABLE public.messages;
-- The server reads this publication through a temporary logical replication slot (needs wal_level=logical).
CREATE PUBLICATION publishit_realtime;
