namespace Seamless.Progress;

/// <summary>Canonical progress cutover state and operation tables shared by migration and runtime.</summary>
internal static class ProgressCutoverSchema
{
    internal const string AdvisoryLockName = "legacy-progress-import-cutover";
    internal const string Sql = """
        CREATE SCHEMA IF NOT EXISTS trade_proof;
        CREATE TABLE IF NOT EXISTS trade_proof.legacy_player_import (
          user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id),
          source_identity_sha256 text NOT NULL CHECK (source_identity_sha256 ~ '^[0-9a-f]{64}$'),
          source_revision bigint NOT NULL CHECK (source_revision > 0),
          source_payload_sha256 text NOT NULL CHECK (source_payload_sha256 ~ '^[0-9a-f]{64}$'),
          imported_progress_revision bigint NOT NULL CHECK (imported_progress_revision = source_revision),
          imported_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE TABLE IF NOT EXISTS trade_proof.progress_cutover_state (
          id smallint PRIMARY KEY CHECK (id = 1),
          state text NOT NULL CHECK (state IN ('Legacy','Importing','Ready')),
          source_manifest_sha256 text NULL,
          CHECK ((state = 'Legacy' AND source_manifest_sha256 IS NULL) OR
                 (state IN ('Importing','Ready') AND source_manifest_sha256 ~ '^[0-9a-f]{64}$')),
          updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        INSERT INTO trade_proof.progress_cutover_state(id,state)
        VALUES(1,'Legacy') ON CONFLICT(id) DO NOTHING;
        CREATE TABLE IF NOT EXISTS trade_proof.progress_cutover_operation (
          id smallint PRIMARY KEY CHECK (id = 1),
          operation_id uuid NOT NULL,
          phase text NOT NULL CHECK (phase IN
            ('Freezing','Frozen','Applying','RollingBack','RecoveryRequired','Completed','RolledBack')),
          target_identity_sha256 text NOT NULL CHECK (target_identity_sha256 ~ '^[0-9a-f]{64}$'),
          batch_manifest_sha256 text NOT NULL CHECK (batch_manifest_sha256 ~ '^[0-9a-f]{64}$'),
          cutover_plan_sha256 text NOT NULL CHECK (cutover_plan_sha256 ~ '^[0-9a-f]{64}$'),
          updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        """;
}
