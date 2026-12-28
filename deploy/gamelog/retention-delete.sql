-- Deletes rows older than :retention_days (default 14) from ingest.raw_events in bounded batches
-- so WAL writes and locks stay small on low-I/O storage.
--
-- After the delete, it checks pg_database_size('gamelog') and fails (non-zero exit) when the size is over
-- :max_database_bytes (default 6 GiB of the dedicated 8 GiB volume on i3). The failed Job is what the
-- GamelogRetentionNotSucceeding alert (deploy/k8s/monitoring/prometheus-rules.yaml) watches.
--
-- Usage:
--   psql -h <host> -U gamelog_cleaner -d gamelog -v ON_ERROR_STOP=1 [-v retention_days=14] \
--     [-v max_database_bytes=6442450944] -f deploy/gamelog/retention-delete.sql

\if :{?retention_days}
\else
  \set retention_days 14
\endif
\if :{?max_database_bytes}
\else
  \set max_database_bytes 6442450944
\endif

SELECT set_config('gamelog.retention_days', :'retention_days', false);
SELECT set_config('gamelog.max_database_bytes', :'max_database_bytes', false);

DO $$
DECLARE
  v_retention_days integer := current_setting('gamelog.retention_days')::integer;
  v_deleted integer;
  v_total integer := 0;
BEGIN
  IF v_retention_days < 1 OR v_retention_days > 365 THEN
    RAISE EXCEPTION 'Invalid retention_days: % (must be between 1 and 365)', v_retention_days;
  END IF;

  LOOP
    WITH victims AS (
      SELECT ctid
      FROM ingest.raw_events
      WHERE "time" < clock_timestamp() - make_interval(days => v_retention_days)
      LIMIT 10000
    ),
    deleted AS (
      DELETE FROM ingest.raw_events target
      USING victims
      WHERE target.ctid = victims.ctid
      RETURNING 1
    )
    SELECT count(*) INTO v_deleted FROM deleted;

    v_total := v_total + v_deleted;
    COMMIT;
    EXIT WHEN v_deleted < 10000;
  END LOOP;

  RAISE NOTICE 'gamelog retention delete completed: retention_days=%, deleted_rows=%', v_retention_days, v_total;
END $$;

-- Deleted rows are reused by autovacuum but the files do not shrink, so this is the space actually held on disk.
DO $$
DECLARE
  v_limit bigint := current_setting('gamelog.max_database_bytes')::bigint;
  v_size bigint := pg_database_size(current_database());
BEGIN
  RAISE NOTICE 'gamelog database size: % bytes (limit % bytes)', v_size, v_limit;
  IF v_size > v_limit THEN
    RAISE EXCEPTION 'gamelog database size % bytes exceeds limit % bytes', v_size, v_limit;
  END IF;
END $$;
