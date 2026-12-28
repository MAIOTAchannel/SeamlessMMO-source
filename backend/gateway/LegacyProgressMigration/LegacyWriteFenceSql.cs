namespace Seamless.LegacyProgress;

internal static class LegacyWriteFenceSql
{
    // Guild cutover is deliberately separate from the player fence.  The
    // parent row remains the authority for player data while this row binds a
    // reviewed guild plan to that exact parent ownership tuple.
    internal const string SqliteCreateGuildMetadataTable = """
        CREATE TABLE IF NOT EXISTS legacy_guild_cutover (
            id INTEGER PRIMARY KEY CHECK(id = 1),
            state TEXT NOT NULL CHECK(state IN ('Legacy', 'Frozen')),
            frozen_at_utc TEXT NULL,
            guild_operation_id TEXT NULL,
            guild_plan_sha256 TEXT NULL,
            parent_operation_id TEXT NULL,
            parent_cutover_plan_sha256 TEXT NULL,
            parent_logical_id TEXT NULL,
            parent_source_identity_sha256 TEXT NULL,
            parent_source_manifest_sha256 TEXT NULL,
            parent_source_plan_sha256 TEXT NULL,
            guild_manifest_sha256 TEXT NULL
        );
        """;

    // sqlite_master stores CREATE TABLE without IF NOT EXISTS or the terminal
    // semicolon. Existing metadata must match this byte-for-byte apart from
    // line ending normalization and outer whitespace.
    internal const string SqliteGuildMetadataStoredDefinition = """
        CREATE TABLE legacy_guild_cutover (
            id INTEGER PRIMARY KEY CHECK(id = 1),
            state TEXT NOT NULL CHECK(state IN ('Legacy', 'Frozen')),
            frozen_at_utc TEXT NULL,
            guild_operation_id TEXT NULL,
            guild_plan_sha256 TEXT NULL,
            parent_operation_id TEXT NULL,
            parent_cutover_plan_sha256 TEXT NULL,
            parent_logical_id TEXT NULL,
            parent_source_identity_sha256 TEXT NULL,
            parent_source_manifest_sha256 TEXT NULL,
            parent_source_plan_sha256 TEXT NULL,
            guild_manifest_sha256 TEXT NULL
        )
        """;

    internal static string PostgresCreateGuildMetadataTableFor(string metadata) => $"""
        CREATE TABLE IF NOT EXISTS {metadata} (
            id smallint PRIMARY KEY CHECK(id = 1),
            state text NOT NULL CHECK(state IN ('Legacy', 'Frozen')),
            frozen_at_utc timestamptz NULL,
            guild_operation_id uuid NULL,
            guild_plan_sha256 text NULL,
            parent_operation_id uuid NULL,
            parent_cutover_plan_sha256 text NULL,
            parent_logical_id text NULL,
            parent_source_identity_sha256 text NULL,
            parent_source_manifest_sha256 text NULL,
            parent_source_plan_sha256 text NULL,
            guild_manifest_sha256 text NULL
        );
        """;
    // The compatibility lists remain usable by the existing reader tests.  The
    // source-fence primitive supplies the ownership tuple before committing a
    // Frozen row; callers of these low-level lists intentionally create an
    // unowned fence, which the primitive treats as foreign and never adopts.
    internal static IReadOnlyList<string> SqliteStatements { get; } =
    [
        SqliteCreateMetadataTable,
        "DROP TRIGGER IF EXISTS legacy_player_progress_frozen_insert;",
        "DROP TRIGGER IF EXISTS legacy_player_progress_frozen_update;",
        "DROP TRIGGER IF EXISTS legacy_player_progress_frozen_delete;",
        """
        CREATE TRIGGER legacy_player_progress_frozen_insert
        BEFORE INSERT ON player_progress
        WHEN (SELECT state FROM legacy_progress_cutover WHERE id = 1) = 'Frozen'
        BEGIN SELECT RAISE(ABORT, 'legacy player_progress writes are frozen'); END;
        """,
        """
        CREATE TRIGGER legacy_player_progress_frozen_update
        BEFORE UPDATE ON player_progress
        WHEN (SELECT state FROM legacy_progress_cutover WHERE id = 1) = 'Frozen'
        BEGIN SELECT RAISE(ABORT, 'legacy player_progress writes are frozen'); END;
        """,
        """
        CREATE TRIGGER legacy_player_progress_frozen_delete
        BEFORE DELETE ON player_progress
        WHEN (SELECT state FROM legacy_progress_cutover WHERE id = 1) = 'Frozen'
        BEGIN SELECT RAISE(ABORT, 'legacy player_progress writes are frozen'); END;
        """,
        """
        INSERT INTO legacy_progress_cutover(id, state, frozen_at_utc)
        VALUES(1, 'Frozen', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
        ON CONFLICT(id) DO UPDATE SET state = 'Frozen', frozen_at_utc = excluded.frozen_at_utc;
        """,
    ];

    internal static IReadOnlyList<string> PostgresStatements { get; } =
    [
        "LOCK TABLE player_progress IN ACCESS EXCLUSIVE MODE;",
        PostgresCreateMetadataTable,
        """
        CREATE OR REPLACE FUNCTION reject_frozen_legacy_player_progress_write()
        RETURNS trigger LANGUAGE plpgsql AS $function$
        BEGIN
            IF (SELECT state FROM legacy_progress_cutover WHERE id = 1) = 'Frozen' THEN
                RAISE EXCEPTION 'legacy player_progress writes are frozen' USING ERRCODE = '55000';
            END IF;
            RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
        END;
        $function$;
        """,
        "DROP TRIGGER IF EXISTS legacy_player_progress_frozen_write ON player_progress;",
        """
        CREATE TRIGGER legacy_player_progress_frozen_write
        BEFORE INSERT OR UPDATE OR DELETE ON player_progress
        FOR EACH ROW EXECUTE FUNCTION reject_frozen_legacy_player_progress_write();
        """,
        """
        INSERT INTO legacy_progress_cutover(id, state, frozen_at_utc)
        VALUES(1, 'Frozen', pg_catalog.clock_timestamp())
        ON CONFLICT(id) DO UPDATE SET state = 'Frozen', frozen_at_utc = excluded.frozen_at_utc;
        """,
    ];

    internal const string SqliteCreateMetadataTable = """
        CREATE TABLE IF NOT EXISTS legacy_progress_cutover (
            id INTEGER PRIMARY KEY CHECK(id = 1),
            state TEXT NOT NULL CHECK(state IN ('Legacy', 'Frozen')),
            frozen_at_utc TEXT NULL,
            operation_id TEXT NULL,
            cutover_plan_sha256 TEXT NULL,
            logical_id TEXT NULL,
            source_identity_sha256 TEXT NULL,
            source_manifest_sha256 TEXT NULL,
            source_plan_sha256 TEXT NULL
        );
        """;

    internal const string PostgresCreateMetadataTable = """
        CREATE TABLE IF NOT EXISTS legacy_progress_cutover (
            id smallint PRIMARY KEY CHECK(id = 1),
            state text NOT NULL CHECK(state IN ('Legacy', 'Frozen')),
            frozen_at_utc timestamptz NULL,
            operation_id uuid NULL,
            cutover_plan_sha256 text NULL,
            logical_id text NULL,
            source_identity_sha256 text NULL,
            source_manifest_sha256 text NULL,
            source_plan_sha256 text NULL
        );
        """;

    internal static IReadOnlyList<string> SqliteUnfreezeStatements { get; } =
    [
        "DROP TRIGGER IF EXISTS legacy_player_progress_frozen_insert;",
        "DROP TRIGGER IF EXISTS legacy_player_progress_frozen_update;",
        "DROP TRIGGER IF EXISTS legacy_player_progress_frozen_delete;",
    ];

    internal static IReadOnlyList<string> PostgresUnfreezeStatements { get; } =
    [
        "DROP TRIGGER IF EXISTS legacy_player_progress_frozen_write ON player_progress;",
        "DROP FUNCTION IF EXISTS reject_frozen_legacy_player_progress_write();",
    ];

    internal static string PostgresLockTable(string playerProgress) => $"LOCK TABLE {playerProgress} IN ACCESS EXCLUSIVE MODE;";

    internal static string PostgresCreateMetadataTableFor(string metadata) => $"""
        CREATE TABLE IF NOT EXISTS {metadata} (
            id smallint PRIMARY KEY CHECK(id = 1),
            state text NOT NULL CHECK(state IN ('Legacy', 'Frozen')),
            frozen_at_utc timestamptz NULL,
            operation_id uuid NULL,
            cutover_plan_sha256 text NULL,
            logical_id text NULL,
            source_identity_sha256 text NULL,
            source_manifest_sha256 text NULL,
            source_plan_sha256 text NULL
        );
        """;

    internal static string PostgresAddOwnershipColumns(string metadata) =>
        $"ALTER TABLE {metadata} ADD COLUMN IF NOT EXISTS operation_id uuid NULL, ADD COLUMN IF NOT EXISTS cutover_plan_sha256 text NULL, ADD COLUMN IF NOT EXISTS logical_id text NULL, ADD COLUMN IF NOT EXISTS source_identity_sha256 text NULL, ADD COLUMN IF NOT EXISTS source_manifest_sha256 text NULL, ADD COLUMN IF NOT EXISTS source_plan_sha256 text NULL;";

    internal static string PostgresCreateFunction(string function, string metadata) => $"""
        CREATE OR REPLACE FUNCTION {function}()
        RETURNS trigger LANGUAGE plpgsql AS $function$
        BEGIN
            IF (SELECT state FROM {metadata} WHERE id = 1) = 'Frozen' THEN
                RAISE EXCEPTION 'legacy player_progress writes are frozen' USING ERRCODE = '55000';
            END IF;
            RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
        END;
        $function$;
        """;

    internal static string PostgresDropTrigger(string playerProgress) =>
        $"DROP TRIGGER IF EXISTS legacy_player_progress_frozen_write ON {playerProgress};";

    internal static string PostgresCreateTrigger(string playerProgress, string function) => $"""
        CREATE TRIGGER legacy_player_progress_frozen_write
        BEFORE INSERT OR UPDATE OR DELETE ON {playerProgress}
        FOR EACH ROW EXECUTE FUNCTION {function}();
        """;

    internal static string PostgresDropFunction(string function) => $"DROP FUNCTION IF EXISTS {function}();";
}
