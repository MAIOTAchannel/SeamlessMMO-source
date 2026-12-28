-- Apply explicitly to the database named by HOUSING_POSTGRES_CONNECTION_STRING before
-- deploying HousingService. It is intentionally a separate database: ProgressSchemaInspector
-- rejects extra schemas in the canonical Progress database.
CREATE SCHEMA IF NOT EXISTS seamless_housing;

CREATE TABLE IF NOT EXISTS seamless_housing.schema_state (
    id integer PRIMARY KEY CHECK (id = 1),
    schema_version integer NOT NULL CHECK (schema_version = 1)
);
INSERT INTO seamless_housing.schema_state(id, schema_version) VALUES (1, 1)
ON CONFLICT (id) DO NOTHING;

CREATE TABLE IF NOT EXISTS seamless_housing.home (
    owner_user_id text PRIMARY KEY,
    cell_slot integer NOT NULL UNIQUE CHECK (cell_slot BETWEEN 0 AND 1023),
    revision bigint NOT NULL CHECK (revision > 0),
    layout jsonb NOT NULL CHECK (jsonb_typeof(layout) = 'array'),
    visitors jsonb NOT NULL CHECK (jsonb_typeof(visitors) = 'array'),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE IF NOT EXISTS seamless_housing.operation_result (
    actor_user_id text NOT NULL,
    request_id uuid NOT NULL,
    request_sha256 bytea NOT NULL CHECK (octet_length(request_sha256) = 32),
    operation text NOT NULL,
    outcome text NOT NULL,
    response jsonb NOT NULL CHECK (jsonb_typeof(response) = 'object'),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (actor_user_id, request_id)
);
