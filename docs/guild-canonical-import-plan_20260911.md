# Guild canonical import slice

## Scope and fixed inputs

This slice adds the fixture-only canonical guild importer after the approved player and guild freeze coordinator. It does not add CLI commands, run an actual migration, alter schema V3, change a schema fingerprint, or unfreeze a source. The later joint CLI is the only production entry point.

The fixed preceding order is: freeze every player source, freeze every guild source, revalidate both manifests, run the existing player V1 importer to Ready/Completed, explicitly migrate V1 to V2 and V2 to V3 so that the guild state is Pending, then invoke this importer. This slice starts only at exact V3 Pending or an exact same-operation recovery state; it performs none of the preceding steps itself.

The implementation is limited to these files:

- `backend/gateway/LegacyProgressMigration/CanonicalGuildImporter.cs` (new)
- `backend/gateway/LegacyProgressMigration.Tests/CanonicalGuildImporterTests.cs` (new)

This document is the third changed file. SDK default compile inclusion means no project-file change is required.

The importer consumes exact, immutable snapshots of:

- the parent `CutoverPlanArtifact`;
- its bound `GuildCutoverPlanArtifact`;
- one ordered `CanonicalGuildImporterSource` per artifact source; and
- separate player and guild `LegacyReadLimits`.

`CanonicalGuildImporterSource` contains the existing `CanonicalImportSource` for the player domain plus the existing `LegacyGuildSourceFence` and `LegacyGuildSourceFenceContext`. The guild reader is `GuildContext.Reader`. At method entry, both artifacts and the input list are copied, their hashes are recalculated, `GuildCutoverPlanArtifact.ValidateParentBinding` is applied, and every ordered logical/store/reference/physical/owner tuple is checked. Caller mutation after entry must not redirect a read, fence, or row write. No private type from `GuildCutoverCoordinator`, including `TargetSession`, becomes public.

## API

`CanonicalGuildImporter.cs` defines these internal types:

```text
CanonicalGuildImporterSource(
    CanonicalImportSource ParentSource,
    LegacyGuildSourceFence GuildFence,
    LegacyGuildSourceFenceContext GuildContext)

CanonicalGuildImportResult(Outcome, ImportedGuilds, ExistingGuilds)
CanonicalGuildImportStatus(State, GuildCount, MarkerCount)
CanonicalGuildImporterHooks(AtBarrier)

CanonicalGuildImporter(targetConnection, optional hooks)
ImportAsync(parentArtifact, guildArtifact, sources, playerLimits, guildLimits, cancellationToken)
InspectAsync(parentArtifact, guildArtifact, sources, playerLimits, guildLimits, cancellationToken)
```

`Outcome` is `Applied` or `AlreadyApplied`. `State` is `Pending`, `Importing`, `Ready`, or `RecoveryRequired`. A busy advisory lock remains the existing `CutoverBusy` error rather than being classified as recovery. Validation, unavailable-source, and recovery errors retain specific `LegacyMigrationException` codes where one already exists; ambiguous persisted state uses `RecoveryRequired`.

The optional test hook accepts only these fixed barrier names: `before-claim-commit`, `after-claim-commit`, `before-ready-commit`, and `after-ready-commit`. Production constructs the importer without a hook. The hook is not exposed by the later CLI.

## Persisted hash binding

Schema V3 has no guild-plan column. Its two hash columns have this fixed meaning:

| `guild_cutover_state` column | Exact value |
| --- | --- |
| `operation_id` | `GuildCutoverPlanArtifact.GuildOperationId` |
| `source_manifest_sha256` | `CanonicalGuildImportPlan.GuildBatchManifestSha256` |
| `batch_manifest_sha256` | `CanonicalGuildImportPlan.GuildPlanSha256` |

The first assignment follows `progress_cutover_state.source_manifest_sha256`, which stores the ordered source-batch manifest. The second uses the only remaining pinned field to bind the complete guild artifact. It must not contain the parent batch hash. The exact parent operation, target identity, parent batch, and parent plan remain bound and checked in `progress_cutover_operation` plus the two artifacts.

## Shared target lock and preflight

Mutation opens one unpooled target connection, derives the resolved target identity from `current_user` and schema `trade_proof`, and acquires the exclusive session advisory lock for `ProgressCutoverSchema.AdvisoryLockName`. It holds that same connection and lock across preflight, the claim transaction, source re-review, the data transaction, final verification, and disposal. Before each target transition it verifies through `pg_catalog.pg_locks` that the connection still owns the exact lock. It never calls the player coordinator while holding the lock and therefore never nests the same lock.

Before any target write, a repeatable-read transaction verifies all of the following and rolls back:

1. Resolved target identity equals both artifacts' target identity.
2. `ProgressSchemaInspector` accepts exact `ProgressCanonicalSchema.V3`, including PostgreSQL major, recorded fingerprint, and catalog definition. V1 or V2 is `TargetSchemaMismatch`; the importer never upgrades it.
3. `progress_cutover_state` is exact Ready with the parent batch manifest.
4. `progress_cutover_operation` is exact Completed with the parent operation id, target identity, parent batch manifest, and parent plan hash.
5. `legacy_player_import` is the exact complete marker set rebuilt from the parent sources. Runtime-mutated player rows are not compared.
6. Every parent fence and guild fence is exact owned-Frozen for the bound owner.

While the exclusive target lock remains held, the importer rebuilds both source domains. It loads and revalidates the parent's catalog bytes, calls `CanonicalImportPlanner.BuildAsync` for the parent readers, and calls `CanonicalGuildImportPlanner.BuildAsync` for the guild readers. It compares the rebuilt parent batch and every player marker tuple, and compares the rebuilt guild batch and plan to the artifacts. It checks all fences again after the reads. Immediately after a newly committed Importing claim, it repeats both rebuilds and fence checks before starting the data transaction. This is the fresh-manifest boundary; cached pre-freeze reviews are insufficient.

The existing guild planner remains authoritative for bounds, physical payload accounting, global guild/user uniqueness, canonical hashes, source revision, and member order. Before SQL, the importer also rejects a planned record unless it has a positive canonical revision, a nonempty 1..N member sequence, contiguous `JoinOrdinal` values starting at 1, and exactly one member equal to `MasterUserId`.

## Transactions and transitions

The claim transaction uses repeatable read and locks `guild_cutover_state` id 1 with `FOR UPDATE`. It repeats target identity, exact V3, exact parent Ready/Completed, parent markers, and the guild state check in the same transaction.

- Exact Pending requires all five nullable tuple/time fields to be null and `guild_state`, `guild_member`, `guild_import_marker`, and `guild_command_result` all empty. It updates exactly one row to Importing with the fixed guild tuple and `started_at`; commit is the first durable transition.
- Exact Importing is resumable only for the same fixed tuple, non-null `started_at`, null `ready_at`, and all four guild tables empty. Any foreign tuple or partial/preexisting row is `RecoveryRequired`.
- Exact Ready is accepted as `AlreadyApplied` only after the Ready verification below. It is never updated.

The data transaction again locks the singleton row, requires the exact empty Importing state, and inserts all planned data in deterministic source, guild-id, and join-ordinal order:

- `guild_state`: `Active`, reviewed name/master, `revision = CanonicalRevision`, and `next_join_order = member count + 1`;
- `guild_member`: one row per member with the reviewed `JoinOrdinal`;
- `guild_import_marker`: guild id, source logical id, source identity, source revision, canonical payload hash, and canonical revision.

The deferred master-member foreign key is checked in the same transaction. No `guild_command_result` is inserted. Before readiness, exact row counts, values, order, masters, revisions, next join orders, marker tuples, and zero command results are verified. Fences are checked again. One conditional update changes the exact Importing singleton to Ready and sets `ready_at`; this update and all imported rows commit atomically.

A failure before either commit rolls back that transaction. A failure after the claim commit leaves exact Importing with empty guild tables and is forward-resumable. A failure after the final commit leaves exact Ready. `ImportAsync` resumes the same exact Importing tuple and returns `AlreadyApplied` for a verified Ready tuple. It never clears, replaces, repairs, adopts, deletes, or unfreezes data.

## Read-only inspection and Ready proof

`InspectAsync` starts a repeatable-read, read-only target transaction and takes the shared transaction advisory lock for the same key before its first snapshot read. This prevents a concurrent importer transition while target rows and sources are inspected and remains SELECT-only. It uses only source `GetStatusAsync` and source readers; it never calls either writability probe.

Pending and Importing use the exact empty-state rules above. Ready requires:

- the fixed guild operation/batch/plan tuple;
- exact V3 target identity and schema;
- the exact parent Ready/Completed tuple and complete parent marker set;
- every parent and guild source still exact owned-Frozen and both fresh manifests still matching;
- exactly one guild import marker for every planned guild, no extra marker, and every marker field matching its plan; and
- an existing `guild_state` row for every marker whose current revision is at least the imported canonical revision.

Ready verification deliberately does not require the original name, master, state, membership list, join order, next join order, timestamps, or exact revision. Normal Guild API activity may change those fields, disband an imported guild, and add guilds and members after Ready. Extra `guild_state`, `guild_member`, and `guild_command_result` rows are allowed only in Ready; extra or altered import markers are never allowed. A missing imported guild, a revision below its marker, a missing/extra/corrupt marker, a foreign state tuple, a schema/identity/parent mismatch, or a lost fence is `RecoveryRequired`.

The read-only result is the recovery authority after an unknown claim or final commit. It does not silently continue an import. The later CLI decides whether to call `ImportAsync` again for exact Pending/Importing or report verified Ready.

## Required direct tests

`CanonicalGuildImporterTests.cs` uses disposable PostgreSQL targets and SQLite/PostgreSQL legacy fixtures. It must directly cover:

1. Exact V3 Pending imports two sources and real guild batches, preserving master, ordinal order, revision, next join order, hashes, zero command results, and all fences; replay returns `AlreadyApplied`.
2. Wrong target, V1/V2, altered definition/fingerprint, parent not Ready/Completed, wrong parent operation/batch/plan, incomplete parent markers, cross-wired readers/fences, lost/foreign fences, source identity change, and fresh player or guild manifest change all fail before target DML.
3. Existing guild/member/marker/command-result data in Pending or Importing, foreign Importing/Ready tuples, duplicate users across sources, invalid master/member/order/revision, and missing singleton rows are rejected without adoption or repair.
4. `before-claim-commit` leaves Pending; `after-claim-commit` produces inspectable empty Importing and the same invocation resumes; `before-ready-commit` rolls back all imported rows and remains empty Importing; `after-ready-commit` produces inspectable Ready and replay is a no-op.
5. Marker missing/extra/field corruption, imported guild deletion, and revision rollback classify Ready as `RecoveryRequired` without changing bytes or timestamps.
6. Ready remains valid after legitimate runtime mutations: rename, membership/master/state/next-order changes with a revision increase, command results, and a new unmarked guild. These cases must not weaken marker or minimum-revision checks.
7. `InspectAsync` succeeds with `default_transaction_read_only=on`, performs no target/source DML in every state, leaves timestamps unchanged, does not invoke writability probes, and reports `CutoverBusy` while the exclusive lock is held.
8. Holding the importer at a barrier blocks a runtime shared advisory lock; old player and guild I/U/D remain rejected by their source fences. A second importer receives `CutoverBusy`.
9. Cancellation and injected source/database failures before a commit leave only the preceding durable state. Artifact/source lists mutated after entry do not change the snapped operation, source order, or output.

The focused test command is:

```powershell
dotnet test backend/gateway/LegacyProgressMigration.Tests/LegacyProgressMigration.Tests.csproj -c Release --filter FullyQualifiedName~CanonicalGuildImporterTests --logger "trx;LogFileName=guild-canonical-import.trx"
```

The implementation handoff stops after the new importer and these tests pass. Joint CLI wiring, artifact output, actual application to user data, schema migration, and any source unfreeze remain separate later work.

## Acceptance matrix completion (2026-09-11)

`CanonicalGuildImporterTests` now directly exercises the acceptance boundary:

| Group | Coverage |
| --- | --- |
| Canonical apply/replay | Pending to Ready, two guilds, rows, markers, ordinals, revisions, hashes, zero command results, replay |
| Preflight and bindings | schema/parent tuple drift, cross-wired source tuple, pending table residue, foreign/missing singleton |
| Durable barriers | all four hook boundaries, cancellation before claim, resume from empty Importing |
| Final and Ready proof | parent marker set is proved before claim and again in the importer transaction; missing/corrupt markers, deleted guild, revision rollback, and foreign Ready tuple require recovery; runtime mutation remains valid |
| Read-only and locks | read-only transaction/timestamps, shared runtime lock conflict, exclusive importer conflict, caller-list snapshot |

The data transaction remains Repeatable Read. Its final re-verification proves the same target/source snapshot before the atomic Ready commit; it does not promise to detect a cutover-lock-ignoring administrator transaction that changes parent rows or DDL after that transaction has begun. Such out-of-protocol writes are not an additional atomicity contract of this importer.
