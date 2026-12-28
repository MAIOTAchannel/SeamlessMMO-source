using GatewayServer;
using Npgsql;

namespace Seamless.LegacyProgress;

internal sealed record CanonicalImportResult(string Outcome, int ImportedUsers, int ExistingUsers);

internal sealed class CanonicalProgressImporter : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _configuredIdentity;
    private readonly Func<string, CancellationToken, Task>? _afterUserPersisted;

    internal CanonicalProgressImporter(string connectionString, Func<string, CancellationToken, Task>? afterUserPersisted = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        _configuredIdentity = SourceIdentity.ForPostgresConfig(builder);
        _dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        _afterUserPersisted = afterUserPersisted;
    }

    internal Task<CanonicalImportResult> ImportAsync(
        IReadOnlyList<CanonicalImportSource> sources,
        LegacyValidationContext validation,
        LegacyReadLimits limits,
        CancellationToken cancellationToken)
        => throw new LegacyMigrationException("UnclaimedImport", "Canonical import requires a reviewed Frozen cutover claim.");

    internal async Task<CanonicalImportResult> ImportAsync(
        CutoverOperationClaim claim,
        IReadOnlyList<CanonicalImportSource> sources,
        LegacyValidationContext validation,
        LegacyReadLimits limits,
        CancellationToken cancellationToken)
    {
        claim.Validate();
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        bool acquired = await ScalarBoolAsync(connection, transaction, "SELECT pg_catalog.pg_try_advisory_xact_lock(pg_catalog.hashtextextended(@key, 0));", cancellationToken, ("key", Seamless.Progress.ProgressCutoverSchema.AdvisoryLockName));
        if (!acquired) throw new LegacyMigrationException("CutoverBusy", "Another cutover operation is active.");
        await VerifyTargetAsync(connection, transaction, claim, cancellationToken);
        CutoverState state = await LockCutoverStateAsync(connection, transaction, cancellationToken);
        OperationState operation = await LockOperationAsync(connection, transaction, claim, cancellationToken);
        CanonicalImportPlanner.VerifyClaimBindings(sources, claim);
        if (state.State == "Ready")
        {
            if (operation.Phase != "Completed") throw new LegacyMigrationException("CutoverOperationConflict", "Ready requires the exact completed claim.");
        }
        else
        {
            if (state.State != "Legacy" || state.BatchManifestSha256 is not null)
                throw new LegacyMigrationException("CutoverConflict", "Canonical cutover is not in its initial legacy state.");
            if (operation.Phase != "Frozen") throw new LegacyMigrationException("CutoverOperationConflict", "The operation is not Frozen.");
        }
        CanonicalImportPlan plan = await CanonicalImportPlanner.BuildAsync(sources, validation, limits, cancellationToken);
        if (!string.Equals(claim.BatchManifestSha256, plan.BatchManifestSha256, StringComparison.Ordinal))
            throw new LegacyMigrationException("CutoverOperationConflict", "The claimed operation batch differs from the rebuilt import plan.");
        if (state.State == "Ready")
        {
            await ValidateAppliedStateAsync(connection, transaction, claim, state, operation, plan, sources, validation, true, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new CanonicalImportResult("AlreadyApplied", 0, plan.Records.Count);
        }

        await ClaimFrozenOperationAsync(connection, transaction, claim, cancellationToken);

        await ExecuteAsync(
            connection,
            transaction,
            "UPDATE trade_proof.progress_cutover_state SET state='Importing',source_manifest_sha256=@hash,updated_at=clock_timestamp() WHERE id=1;",
            cancellationToken,
            ("hash", plan.BatchManifestSha256));

        int imported = 0;
        foreach ((PlannedLegacySource source, LegacyStoredRecord record) in plan.Records)
        {
            await TakeUserLockAsync(connection, transaction, record.UserId, cancellationToken);
            LegacyManifestEntry entry = FindEntry(source, record.UserId);
            if (await ReadMarkerAsync(connection, transaction, record.UserId, cancellationToken) is { } marker)
            {
                if (MarkerMatches(marker, source.SourceIdentitySha256, record.Revision, entry.PayloadSha256))
                    throw new LegacyMigrationException("CutoverConflict", "An import marker exists before the atomic cutover batch is Ready.");
                throw new LegacyMigrationException("ImportMarkerConflict", "A user import marker differs from the reviewed source.");
            }
            if (await UserExistsAsync(connection, transaction, record.UserId, cancellationToken))
                throw new LegacyMigrationException("CanonicalUserConflict", "A legacy user already has canonical state without an import marker.");

            LegacyPlayerProgressSnapshotV1 snapshot = LegacySnapshotDecoder.Decode(record.Payload);
            await PersistUserAsync(connection, transaction, record, snapshot, entry, validation.Items, source.SourceIdentitySha256, entry.PayloadSha256, cancellationToken);
            if (_afterUserPersisted is not null)
                await _afterUserPersisted(record.UserId, cancellationToken);
            await ValidatePersistedStateAsync(connection, transaction, record, snapshot, entry, validation.Items, cancellationToken);
            imported++;
        }

        if (!await AllMarkersMatchAsync(connection, transaction, plan, cancellationToken))
            throw new LegacyMigrationException("ImportVerificationFailed", "Canonical import markers did not match the reviewed batch.");
        await CanonicalImportPlanner.VerifyFencesAsync(plan, sources, claim, cancellationToken);
        int updated = await ExecuteAsync(
            connection,
            transaction,
            "UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=@hash,updated_at=clock_timestamp() WHERE id=1 AND state='Importing' AND source_manifest_sha256=@hash;",
            cancellationToken,
            ("hash", plan.BatchManifestSha256));
        if (updated != 1)
            throw new LegacyMigrationException("CutoverConflict", "Canonical cutover state changed before readiness was committed.");
        await CompleteOperationAsync(connection, transaction, claim, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new CanonicalImportResult("Applied", imported, 0);
    }

    /// <summary>Read-only proof that a Completed cutover still exactly matches its reviewed plan.</summary>
    internal async Task<CanonicalImportResult> VerifyAppliedAsync(
        CutoverOperationClaim claim,
        IReadOnlyList<CanonicalImportSource> sources,
        LegacyValidationContext validation,
        LegacyReadLimits limits,
        CancellationToken cancellationToken)
    {
        claim.Validate();
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        try
        {
            await ExecuteAsync(connection, transaction, "SET TRANSACTION READ ONLY;", cancellationToken);
            bool acquired = await ScalarBoolAsync(connection, transaction, "SELECT pg_catalog.pg_try_advisory_xact_lock(pg_catalog.hashtextextended(@key, 0));", cancellationToken, ("key", Seamless.Progress.ProgressCutoverSchema.AdvisoryLockName));
            if (!acquired) throw new LegacyMigrationException("CutoverBusy", "Another cutover operation is active.");
            await VerifyTargetAsync(connection, transaction, claim, cancellationToken);
            CutoverState state = await ReadCutoverStateAsync(connection, transaction, cancellationToken);
            OperationState operation = await ReadOperationAsync(connection, transaction, claim, cancellationToken);
            if (state.State != "Ready" || operation.Phase != "Completed")
                throw new LegacyMigrationException("CutoverOperationConflict", "The operation is not the exact completed Ready cutover.");
            CanonicalImportPlanner.VerifyClaimBindings(sources, claim);
            CanonicalImportPlan plan = await CanonicalImportPlanner.BuildAsync(sources, validation, limits, cancellationToken);
            if (!string.Equals(claim.BatchManifestSha256, plan.BatchManifestSha256, StringComparison.Ordinal))
                throw new LegacyMigrationException("CutoverOperationConflict", "The claimed operation batch differs from the rebuilt import plan.");
            await ValidateAppliedStateAsync(connection, transaction, claim, state, operation, plan, sources, validation, false, cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
            return new CanonicalImportResult("AlreadyApplied", 0, plan.Records.Count);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    private static LegacyManifestEntry FindEntry(PlannedLegacySource source, string userId)
        => source.Report.Records.Single(entry => string.Equals(entry.UserId, userId, StringComparison.Ordinal));

    private static async Task ValidateAppliedStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CutoverOperationClaim claim,
        CutoverState state,
        OperationState operation,
        CanonicalImportPlan plan,
        IReadOnlyList<CanonicalImportSource> sources,
        LegacyValidationContext validation,
        bool acquireUserLocks,
        CancellationToken cancellationToken)
    {
        if (state.State != "Ready" || operation.Phase != "Completed" ||
            !string.Equals(state.BatchManifestSha256, plan.BatchManifestSha256, StringComparison.Ordinal) ||
            !await AllMarkersMatchAsync(connection, transaction, plan, cancellationToken))
            throw new LegacyMigrationException("ImportVerificationFailed", "Ready cutover state differs from the reviewed import batch.");
        foreach ((PlannedLegacySource source, LegacyStoredRecord record) in plan.Records)
        {
            if (acquireUserLocks) await TakeUserLockAsync(connection, transaction, record.UserId, cancellationToken);
            LegacyPlayerProgressSnapshotV1 snapshot = LegacySnapshotDecoder.Decode(record.Payload);
            await ValidatePersistedStateAsync(connection, transaction, record, snapshot, FindEntry(source, record.UserId), validation.Items, cancellationToken);
        }
        await CanonicalImportPlanner.VerifyFencesAsync(plan, sources, claim, cancellationToken);
        await VerifyCompletedOperationAsync(connection, transaction, claim, cancellationToken);
    }

    private static async Task PersistUserAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LegacyStoredRecord record,
        LegacyPlayerProgressSnapshotV1 snapshot,
        LegacyManifestEntry entry,
        ItemCatalog items,
        string sourceIdentity,
        string payloadHash,
        CancellationToken cancellationToken)
    {
        LegacyStatusV1 status = snapshot.Status!;
        LegacyInventoryV1 inventory = snapshot.Inventory!;
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_root(user_id,progress_revision) VALUES(@u,@r);", cancellationToken, ("u", record.UserId), ("r", record.Revision));
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.wallet(user_id,balance) VALUES(@u,@v);", cancellationToken, ("u", record.UserId), ("v", (long)inventory.Gold));
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_status(user_id,level,experience_within_level,unspent_skill_points,character_class) VALUES(@u,@l,@x,@p,@c);", cancellationToken,
            ("u", record.UserId), ("l", status.Level), ("x", (long)status.Experience), ("p", status.UnspentSkillPoints), ("c", (short)status.CharacterClass));

        foreach (LegacyAssetIdentity asset in entry.Assets)
        {
            if (!items.TryGet(asset.ItemId, out ItemDefinition definition))
                throw new LegacyMigrationException("CatalogChanged", "An import asset no longer exists in the reviewed catalog.");
            if (asset.Location == "inventory")
            {
                await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@id,@u,@slot,@item,@version,@quantity);", cancellationToken,
                    ("id", asset.AssetId), ("u", record.UserId), ("slot", asset.Slot), ("item", asset.ItemId), ("version", definition.DefinitionVersion), ("quantity", (long)asset.Quantity));
            }
            else if (asset.Location == "equipment")
            {
                await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_equipment(user_id,equipment_slot,stack_id,item_definition_id,definition_version) VALUES(@u,@slot,@id,@item,@version);", cancellationToken,
                    ("u", record.UserId), ("slot", (short)asset.Slot), ("id", asset.AssetId), ("item", asset.ItemId), ("version", definition.DefinitionVersion));
            }
            else
            {
                throw new LegacyMigrationException("InvalidAssetLocation", "An import asset has an unknown location.");
            }
        }

        LegacyQuestStateV1 quests = snapshot.Quests!;
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_quest_summary(user_id,claimed_experience) VALUES(@u,@x);", cancellationToken, ("u", record.UserId), ("x", (long)quests.ClaimedExperience));
        foreach (LegacyQuestProgressV1 quest in quests.Quests!.Cast<LegacyQuestProgressV1>())
        {
            await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_quest(user_id,quest_id,status) VALUES(@u,@q,@s);", cancellationToken, ("u", record.UserId), ("q", quest.QuestId!), ("s", (short)quest.Status));
            for (int index = 0; index < quest.ObjectiveCounts!.Count; index++)
                await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_quest_objective(user_id,quest_id,objective_index,objective_count) VALUES(@u,@q,@i,@c);", cancellationToken,
                    ("u", record.UserId), ("q", quest.QuestId!), ("i", (short)index), ("c", quest.ObjectiveCounts[index]));
        }

        LegacySkillStateV1 skills = snapshot.Skills!;
        foreach (string skillId in skills.LearnedSkillIds!.Cast<string>())
            await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_learned_skill(user_id,skill_id) VALUES(@u,@s);", cancellationToken, ("u", record.UserId), ("s", skillId));
        for (int slot = 0; slot < 6; slot++)
        {
            string skillId = slot < skills.Loadout!.Count ? skills.Loadout[slot] ?? string.Empty : string.Empty;
            await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_skill_loadout(user_id,slot_no,skill_id) VALUES(@u,@slot,NULLIF(@s,''));", cancellationToken,
                ("u", record.UserId), ("slot", (short)slot), ("s", skillId));
        }

        LegacyCompendiumV1 compendium = snapshot.Compendium!;
        foreach (string itemId in compendium.DiscoveredItemIds!.Cast<string>())
        {
            if (!items.TryGet(itemId, out ItemDefinition definition))
                throw new LegacyMigrationException("CatalogChanged", "A discovered item no longer exists in the reviewed catalog.");
            await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_discovered_item(user_id,item_definition_id,definition_version) VALUES(@u,@item,@version);", cancellationToken,
                ("u", record.UserId), ("item", itemId), ("version", definition.DefinitionVersion));
        }
        foreach (LegacyEnemyKillCountV1 kill in compendium.Kills!.Cast<LegacyEnemyKillCountV1>())
            await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.enemy_kill_count(user_id,enemy_id,kill_count) VALUES(@u,@enemy,@count);", cancellationToken,
                ("u", record.UserId), ("enemy", kill.EnemyId!), ("count", kill.Count));

        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.legacy_player_import(user_id,source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision,imported_at) VALUES(@u,@source,@revision,@payload,@progress,clock_timestamp());", cancellationToken,
            ("u", record.UserId), ("source", sourceIdentity), ("revision", record.Revision), ("payload", payloadHash), ("progress", record.Revision));
    }

    private static async Task ValidatePersistedStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LegacyStoredRecord record,
        LegacyPlayerProgressSnapshotV1 snapshot,
        LegacyManifestEntry entry,
        ItemCatalog items,
        CancellationToken cancellationToken)
    {
        long expectedObjectives = snapshot.Quests!.Quests!.Cast<LegacyQuestProgressV1>().Sum(static quest => (long)quest.ObjectiveCounts!.Count);
        (string Table, long Count)[] expectedCounts =
        [
            ("player_root", 1), ("wallet", 1), ("player_status", 1), ("player_quest_summary", 1),
            ("inventory_stack", entry.Assets.Count(static asset => asset.Location == "inventory")),
            ("player_equipment", entry.Assets.Count(static asset => asset.Location == "equipment")),
            ("player_quest", snapshot.Quests!.Quests!.Count), ("player_quest_objective", expectedObjectives),
            ("player_learned_skill", snapshot.Skills!.LearnedSkillIds!.Count), ("player_skill_loadout", 6),
            ("player_discovered_item", snapshot.Compendium!.DiscoveredItemIds!.Count),
            ("enemy_kill_count", snapshot.Compendium.Kills!.Count), ("legacy_player_import", 1),
        ];
        foreach ((string table, long expected) in expectedCounts)
        {
            long actual = await ScalarLongAsync(connection, transaction, $"SELECT COUNT(*) FROM trade_proof.{table} WHERE user_id=@u;", cancellationToken, ("u", record.UserId));
            if (actual != expected)
                throw new LegacyMigrationException("ImportVerificationFailed", "Canonical row counts do not match the reviewed import plan.");
        }

        (string Table, string UserColumn)[] expectedEmpty =
        [
            ("session_registration", "user_id"), ("command_epoch", "user_id"),
            ("command_result", "user_id"), ("normal_command_result", "user_id"),
            ("player_gather_cooldown", "user_id"), ("player_progress_outbox", "user_id"),
            ("reward_event_result", "user_id"), ("player_zone_placement", "user_id"),
            ("progress_outbox", "recipient_user_id"), ("asset_ledger", "user_id"),
        ];
        foreach ((string table, string userColumn) in expectedEmpty)
        {
            long actual = await ScalarLongAsync(connection, transaction,
                $"SELECT COUNT(*) FROM trade_proof.{table} WHERE {userColumn}=@u;", cancellationToken, ("u", record.UserId));
            if (actual != 0)
                throw new LegacyMigrationException("ImportVerificationFailed", "Canonical runtime state exists for an imported legacy user.");
        }
        if (await ScalarLongAsync(connection, transaction,
                "SELECT COUNT(*) FROM trade_proof.trade WHERE user_a=@u OR user_b=@u;", cancellationToken, ("u", record.UserId)) != 0)
            throw new LegacyMigrationException("ImportVerificationFailed", "Canonical trade state exists for an imported legacy user.");

        LegacyStatusV1 status = snapshot.Status!;
        LegacyInventoryV1 inventory = snapshot.Inventory!;
        if (!await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.player_root WHERE user_id=@u AND progress_revision=@r AND session_epoch=0 AND last_issued_command_epoch=0 AND current_command_epoch IS NULL AND active_trade_id IS NULL);", cancellationToken, ("u", record.UserId), ("r", record.Revision)) ||
            !await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.wallet WHERE user_id=@u AND balance=@v);", cancellationToken, ("u", record.UserId), ("v", (long)inventory.Gold)) ||
            !await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.player_status WHERE user_id=@u AND level=@l AND experience_within_level=@x AND unspent_skill_points=@p AND character_class=@c);", cancellationToken,
                ("u", record.UserId), ("l", status.Level), ("x", (long)status.Experience), ("p", status.UnspentSkillPoints), ("c", (short)status.CharacterClass)) ||
            !await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.player_quest_summary WHERE user_id=@u AND claimed_experience=@x);", cancellationToken, ("u", record.UserId), ("x", (long)snapshot.Quests.ClaimedExperience)))
            throw new LegacyMigrationException("ImportVerificationFailed", "Canonical scalar state does not match the reviewed source.");

        foreach (LegacyAssetIdentity asset in entry.Assets)
        {
            if (!items.TryGet(asset.ItemId, out ItemDefinition definition))
                throw new LegacyMigrationException("CatalogChanged", "An import asset no longer exists in the reviewed catalog.");
            string sql = asset.Location == "inventory"
                ? "SELECT EXISTS(SELECT 1 FROM trade_proof.inventory_stack WHERE user_id=@u AND slot_no=@slot AND stack_id=@id AND item_definition_id=@item AND definition_version=@version AND quantity=@quantity);"
                : "SELECT EXISTS(SELECT 1 FROM trade_proof.player_equipment WHERE user_id=@u AND equipment_slot=@slot AND stack_id=@id AND item_definition_id=@item AND definition_version=@version);";
            if (!await RowExistsAsync(connection, transaction, sql, cancellationToken,
                    ("u", record.UserId), ("slot", asset.Slot), ("id", asset.AssetId), ("item", asset.ItemId), ("version", definition.DefinitionVersion), ("quantity", (long)asset.Quantity)))
                throw new LegacyMigrationException("ImportVerificationFailed", "Canonical assets do not match the reviewed import plan.");
        }

        foreach (LegacyQuestProgressV1 quest in snapshot.Quests.Quests.Cast<LegacyQuestProgressV1>())
        {
            if (!await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.player_quest WHERE user_id=@u AND quest_id=@q AND status=@s);", cancellationToken,
                    ("u", record.UserId), ("q", quest.QuestId!), ("s", (short)quest.Status)))
                throw new LegacyMigrationException("ImportVerificationFailed", "Canonical quest state does not match the reviewed source.");
            for (int index = 0; index < quest.ObjectiveCounts!.Count; index++)
            {
                if (!await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.player_quest_objective WHERE user_id=@u AND quest_id=@q AND objective_index=@i AND objective_count=@c);", cancellationToken,
                        ("u", record.UserId), ("q", quest.QuestId!), ("i", (short)index), ("c", quest.ObjectiveCounts[index])))
                    throw new LegacyMigrationException("ImportVerificationFailed", "Canonical quest objectives do not match the reviewed source.");
            }
        }

        foreach (string skillId in snapshot.Skills!.LearnedSkillIds!.Cast<string>())
        {
            if (!await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.player_learned_skill WHERE user_id=@u AND skill_id=@s);", cancellationToken,
                    ("u", record.UserId), ("s", skillId)))
                throw new LegacyMigrationException("ImportVerificationFailed", "Canonical learned skills do not match the reviewed source.");
        }
        for (int slot = 0; slot < 6; slot++)
        {
            string skillId = slot < snapshot.Skills.Loadout!.Count ? snapshot.Skills.Loadout[slot] ?? string.Empty : string.Empty;
            if (!await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.player_skill_loadout WHERE user_id=@u AND slot_no=@slot AND skill_id IS NOT DISTINCT FROM NULLIF(@s,''));", cancellationToken,
                    ("u", record.UserId), ("slot", (short)slot), ("s", skillId)))
                throw new LegacyMigrationException("ImportVerificationFailed", "Canonical skill loadout does not match the reviewed source.");
        }

        foreach (string itemId in snapshot.Compendium!.DiscoveredItemIds!.Cast<string>())
        {
            items.TryGet(itemId, out ItemDefinition definition);
            if (!await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.player_discovered_item WHERE user_id=@u AND item_definition_id=@item AND definition_version=@version);", cancellationToken,
                    ("u", record.UserId), ("item", itemId), ("version", definition.DefinitionVersion)))
                throw new LegacyMigrationException("ImportVerificationFailed", "Canonical discovered items do not match the reviewed source.");
        }
        foreach (LegacyEnemyKillCountV1 kill in snapshot.Compendium.Kills!.Cast<LegacyEnemyKillCountV1>())
        {
            if (!await RowExistsAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM trade_proof.enemy_kill_count WHERE user_id=@u AND enemy_id=@enemy AND kill_count=@count);", cancellationToken,
                    ("u", record.UserId), ("enemy", kill.EnemyId!), ("count", kill.Count)))
                throw new LegacyMigrationException("ImportVerificationFailed", "Canonical enemy kill counts do not match the reviewed source.");
        }
    }

    private static async Task<bool> AllMarkersMatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CanonicalImportPlan plan, CancellationToken cancellationToken)
    {
        if (await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.legacy_player_import;", cancellationToken) != plan.Records.Count)
            return false;
        foreach ((PlannedLegacySource source, LegacyStoredRecord record) in plan.Records)
        {
            ImportMarker? marker = await ReadMarkerAsync(connection, transaction, record.UserId, cancellationToken);
            if (marker is null || !MarkerMatches(marker, source.SourceIdentitySha256, record.Revision, FindEntry(source, record.UserId).PayloadSha256))
                return false;
        }
        return true;
    }

    private static bool MarkerMatches(ImportMarker marker, string sourceIdentity, long revision, string payloadHash)
        => string.Equals(marker.SourceIdentity, sourceIdentity, StringComparison.Ordinal) && marker.SourceRevision == revision &&
           string.Equals(marker.PayloadHash, payloadHash, StringComparison.Ordinal) && marker.ProgressRevision == revision;

    private static async Task<CutoverState> LockCutoverStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT state,source_manifest_sha256 FROM trade_proof.progress_cutover_state WHERE id=1 FOR UPDATE;", connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new LegacyMigrationException("CutoverStateMissing", "The cutover state row is missing.");
        return new CutoverState(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static async Task<CutoverState> ReadCutoverStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT state,source_manifest_sha256 FROM trade_proof.progress_cutover_state WHERE id=1;", connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new LegacyMigrationException("CutoverStateMissing", "The cutover state row is missing.");
        return new CutoverState(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static async Task ClaimFrozenOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CutoverOperationClaim claim, CancellationToken cancellationToken)
    {
        int updated = await ExecuteAsync(connection, transaction, "UPDATE trade_proof.progress_cutover_operation SET phase='Applying',updated_at=clock_timestamp() WHERE id=1 AND operation_id=@id AND phase='Frozen' AND target_identity_sha256=@target AND batch_manifest_sha256=@batch AND cutover_plan_sha256=@plan;", cancellationToken, ("id", claim.OperationId), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));
        if (updated != 1) throw new LegacyMigrationException("CutoverOperationConflict", "The operation is not the claimed Frozen operation.");
    }

    private static async Task CompleteOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CutoverOperationClaim claim, CancellationToken cancellationToken)
    {
        int updated = await ExecuteAsync(connection, transaction, "UPDATE trade_proof.progress_cutover_operation SET phase='Completed',updated_at=clock_timestamp() WHERE id=1 AND operation_id=@id AND phase='Applying' AND target_identity_sha256=@target AND batch_manifest_sha256=@batch AND cutover_plan_sha256=@plan;", cancellationToken, ("id", claim.OperationId), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));
        if (updated != 1) throw new LegacyMigrationException("CutoverOperationConflict", "The claimed operation changed before completion.");
    }

    private static async Task VerifyCompletedOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CutoverOperationClaim claim, CancellationToken cancellationToken)
    {
        long matches = await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.progress_cutover_operation WHERE id=1 AND operation_id=@id AND phase='Completed' AND target_identity_sha256=@target AND batch_manifest_sha256=@batch AND cutover_plan_sha256=@plan;", cancellationToken, ("id", claim.OperationId), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));
        if (matches != 1) throw new LegacyMigrationException("CutoverOperationConflict", "The completed operation differs from the claim.");
    }

    private async Task VerifyTargetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CutoverOperationClaim claim, CancellationToken ct)
    {
        await using var user = new NpgsqlCommand("SELECT current_user;", connection, transaction);
        string currentUser = (string)(await user.ExecuteScalarAsync(ct))!;
        if (!string.Equals(SourceIdentity.ForPostgresResolved(_configuredIdentity, currentUser, "trade_proof"), claim.TargetIdentitySha256, StringComparison.Ordinal))
            throw new LegacyMigrationException("TargetIdentityConflict", "The canonical target differs from the claim.");
        if (!await Seamless.Progress.ProgressSchemaInspector.ValidateAsync(connection, transaction, ct))
            throw new LegacyMigrationException("TargetSchemaMismatch", "The canonical target schema is not v1.");
    }

    private static async Task<OperationState> LockOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CutoverOperationClaim claim, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1 AND operation_id=@id AND target_identity_sha256=@target AND batch_manifest_sha256=@batch AND cutover_plan_sha256=@plan FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("id", claim.OperationId); command.Parameters.AddWithValue("target", claim.TargetIdentitySha256); command.Parameters.AddWithValue("batch", claim.BatchManifestSha256); command.Parameters.AddWithValue("plan", claim.CutoverPlanSha256);
        object? phase = await command.ExecuteScalarAsync(ct);
        if (phase is not string value) throw new LegacyMigrationException("CutoverOperationConflict", "The operation tuple differs from the claim.");
        return new OperationState(value);
    }

    private static async Task<OperationState> ReadOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CutoverOperationClaim claim, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1 AND operation_id=@id AND target_identity_sha256=@target AND batch_manifest_sha256=@batch AND cutover_plan_sha256=@plan;", connection, transaction);
        command.Parameters.AddWithValue("id", claim.OperationId); command.Parameters.AddWithValue("target", claim.TargetIdentitySha256); command.Parameters.AddWithValue("batch", claim.BatchManifestSha256); command.Parameters.AddWithValue("plan", claim.CutoverPlanSha256);
        object? phase = await command.ExecuteScalarAsync(ct);
        if (phase is not string value) throw new LegacyMigrationException("CutoverOperationConflict", "The operation tuple differs from the claim.");
        return new OperationState(value);
    }

    private static async Task<ImportMarker?> ReadMarkerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision FROM trade_proof.legacy_player_import WHERE user_id=@u;", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ImportMarker(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3))
            : null;
    }

    private static async Task<bool> UserExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
        => await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.player_root WHERE user_id=@u;", cancellationToken, ("u", userId)) != 0;

    private static Task TakeUserLockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
        => ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended('trade-user:' || @u, 0));", cancellationToken, ("u", userId));

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach ((string name, object value) in values)
            command.Parameters.AddWithValue(name, value);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> ScalarBoolAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction); foreach ((string name, object value) in values) command.Parameters.AddWithValue(name, value); return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<long> ScalarLongAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach ((string name, object value) in values)
            command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<bool> RowExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach ((string name, object value) in values)
            command.Parameters.AddWithValue(name, value);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private sealed record CutoverState(string State, string? BatchManifestSha256);
    private sealed record OperationState(string Phase);
    private sealed record ImportMarker(string SourceIdentity, long SourceRevision, string PayloadHash, long ProgressRevision);
}
