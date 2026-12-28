-- Idempotent initialization for the gamelog database, roles, ingest table, indexes, and deduplicating view.
-- Does NOT add schemas or tables to the `progress` database.
--
-- The current target is the dedicated gamelog PostgreSQL on i3 (deploy/i3/gamelog/), which has no `progress`
-- database. The `progress` REVOKE/GRANT below runs only when that database exists (the earlier shared instance).
--
-- Usage (as a superuser, connected to any existing database such as `postgres`):
--   psql -U postgres -d postgres -v ON_ERROR_STOP=1 \
--     -v gamelog_writer_password='<secret>' -v gamelog_reader_password='<secret>' \
--     -v gamelog_cleaner_password='<secret>' -f deploy/gamelog/init-gamelog.sql
-- deploy/i3/gamelog/apply-i3.sh sets the three variables with \set on psql's standard input instead of -v,
-- so the passwords never appear on a command line.

\if :{?gamelog_writer_password}
\else
  \echo 'ERROR: gamelog_writer_password variable is required (-v gamelog_writer_password=...)'
  \quit 1
\endif
\if :{?gamelog_reader_password}
\else
  \echo 'ERROR: gamelog_reader_password variable is required (-v gamelog_reader_password=...)'
  \quit 1
\endif
\if :{?gamelog_cleaner_password}
\else
  \echo 'ERROR: gamelog_cleaner_password variable is required (-v gamelog_cleaner_password=...)'
  \quit 1
\endif

SELECT 'CREATE DATABASE gamelog'
WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'gamelog')\gexec

\c gamelog

CREATE SCHEMA IF NOT EXISTS ingest;

CREATE TABLE IF NOT EXISTS ingest.raw_events (
  tag varchar,
  "time" timestamptz,
  data jsonb
);

CREATE INDEX IF NOT EXISTS ix_raw_events_time
  ON ingest.raw_events ("time" DESC);
CREATE INDEX IF NOT EXISTS ix_raw_events_event_id
  ON ingest.raw_events ((data->>'eventId'));
CREATE INDEX IF NOT EXISTS ix_raw_events_player_time
  ON ingest.raw_events ((data->>'playerId'), "time" DESC)
  WHERE data ? 'playerId';
CREATE INDEX IF NOT EXISTS ix_raw_events_operation_id
  ON ingest.raw_events ((data->>'operationId'))
  WHERE data ? 'operationId';
CREATE INDEX IF NOT EXISTS ix_raw_events_event_type
  ON ingest.raw_events ((data->>'event'), "time" DESC);

CREATE OR REPLACE FUNCTION public.try_parse_timestamptz(val text)
RETURNS timestamptz
LANGUAGE plpgsql
STABLE
AS $$
BEGIN
  IF val IS NULL OR btrim(val) = '' THEN
    RETURN NULL;
  END IF;
  RETURN val::timestamptz;
EXCEPTION WHEN OTHERS THEN
  RETURN NULL;
END;
$$;

REVOKE ALL ON FUNCTION public.try_parse_timestamptz(text) FROM PUBLIC;

CREATE OR REPLACE VIEW public.events AS
SELECT
  (r.data->>'eventId') AS event_id,
  public.try_parse_timestamptz(r.data->>'ts') AS occurred_at,
  r."time" AS event_time,
  r.tag,
  (r.data->>'level') AS level,
  (r.data->>'source') AS source,
  (r.data->>'serverId') AS server_id,
  (r.data->>'event') AS event_type,
  (r.data->>'outcome') AS outcome,
  (r.data->>'playerId') AS player_id,
  (r.data->>'subjectPlayerId') AS subject_player_id,
  (r.data->>'operationId') AS operation_id,
  (r.data->>'sessionId') AS session_id,
  (r.data->>'zoneId') AS zone_id,
  (r.data->>'actor') AS actor,
  r.data
FROM ingest.raw_events r
WHERE (r.data->>'eventSchema') = 'seamless.v1'
  AND (r.data->>'seamlessEvent') = 'true'
  AND (r.data->>'eventId') IS NOT NULL
  AND NOT EXISTS (
    SELECT 1
    FROM ingest.raw_events prev
    WHERE (prev.data->>'eventId') = (r.data->>'eventId')
      AND (prev.data->>'eventSchema') = 'seamless.v1'
      AND (prev.data->>'seamlessEvent') = 'true'
      AND (
        prev."time" < r."time"
        OR (prev."time" IS NOT NULL AND r."time" IS NULL)
        OR (prev."time" IS NOT DISTINCT FROM r."time" AND prev.ctid < r.ctid)
      )
  );

DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gamelog_writer') THEN
    CREATE ROLE gamelog_writer LOGIN;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gamelog_reader') THEN
    CREATE ROLE gamelog_reader LOGIN;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'gamelog_cleaner') THEN
    CREATE ROLE gamelog_cleaner LOGIN;
  END IF;
END $$;

ALTER ROLE gamelog_writer WITH PASSWORD :'gamelog_writer_password';
ALTER ROLE gamelog_reader WITH PASSWORD :'gamelog_reader_password';
ALTER ROLE gamelog_cleaner WITH PASSWORD :'gamelog_cleaner_password';

-- Only on an instance that also holds the business database `progress`: keep the gamelog roles out of it.
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM pg_database WHERE datname = 'progress') THEN
    EXECUTE 'REVOKE ALL ON DATABASE progress FROM PUBLIC';
    EXECUTE 'REVOKE ALL ON DATABASE progress FROM gamelog_writer, gamelog_reader, gamelog_cleaner';
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'progress') THEN
      EXECUTE 'GRANT CONNECT, TEMPORARY ON DATABASE progress TO progress';
    END IF;
  END IF;
END $$;

REVOKE ALL ON DATABASE gamelog FROM PUBLIC;
REVOKE ALL ON SCHEMA public FROM PUBLIC;
REVOKE ALL ON SCHEMA ingest FROM PUBLIC;

GRANT CONNECT ON DATABASE gamelog TO gamelog_writer;
GRANT USAGE, CREATE ON SCHEMA ingest TO gamelog_writer;
GRANT INSERT ON TABLE ingest.raw_events TO gamelog_writer;
ALTER ROLE gamelog_writer SET search_path = ingest;

GRANT CONNECT ON DATABASE gamelog TO gamelog_reader;
GRANT USAGE ON SCHEMA public TO gamelog_reader;
GRANT SELECT ON TABLE public.events TO gamelog_reader;
GRANT EXECUTE ON FUNCTION public.try_parse_timestamptz(text) TO gamelog_reader;
ALTER ROLE gamelog_reader SET default_transaction_read_only = on;
ALTER ROLE gamelog_reader SET statement_timeout = '5s';

GRANT CONNECT ON DATABASE gamelog TO gamelog_cleaner;
GRANT USAGE ON SCHEMA ingest TO gamelog_cleaner;
GRANT SELECT, DELETE ON TABLE ingest.raw_events TO gamelog_cleaner;
ALTER ROLE gamelog_cleaner SET search_path = ingest;
