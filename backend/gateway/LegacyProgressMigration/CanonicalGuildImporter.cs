using System.Data;
using Npgsql;

namespace Seamless.LegacyProgress;

internal sealed record CanonicalGuildImporterSource(
    CanonicalImportSource ParentSource,
    LegacyGuildSourceFence GuildFence,
    LegacyGuildSourceFenceContext GuildContext);

internal sealed record CanonicalGuildImportResult(string Outcome, int ImportedGuilds, int ExistingGuilds);
internal sealed record CanonicalGuildImportStatus(string State, int GuildCount, int MarkerCount);
internal sealed record CanonicalGuildImporterHooks(Func<string, CancellationToken, Task>? AtBarrier);

/// <summary>Imports a previously frozen, reviewed guild batch into an exact V3 target.</summary>
internal sealed class CanonicalGuildImporter : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _configuredIdentity;
    private readonly CanonicalGuildImporterHooks? _hooks;

    internal CanonicalGuildImporter(string connectionString, CanonicalGuildImporterHooks? hooks = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        _configuredIdentity = SourceIdentity.ForPostgresConfig(builder);
        _dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        _hooks = hooks;
    }

    internal async Task<CanonicalGuildImportResult> ImportAsync(
        CutoverPlanArtifact parentArtifact,
        GuildCutoverPlanArtifact guildArtifact,
        IReadOnlyList<CanonicalGuildImporterSource> sources,
        LegacyReadLimits playerLimits,
        LegacyReadLimits guildLimits,
        CancellationToken cancellationToken)
    {
        SourceSet input = Snapshot(parentArtifact, guildArtifact, sources);
        await using TargetSession session = await TargetSession.OpenAsync(_dataSource, _configuredIdentity, input.Parent, cancellationToken);
        await session.AcquireAsync(cancellationToken);

        // Preflight is deliberately read-only.  This checks both snapshots after
        // the common target lock has excluded a concurrent importer transition.
        await VerifyTargetAndParentAsync(session.Connection, null, input, cancellationToken);
        (CanonicalImportPlan parentPlan, CanonicalGuildImportPlan guildPlan) = await RebuildAsync(input, playerLimits, guildLimits, cancellationToken);

        GuildState state;
        await using (NpgsqlTransaction claim = await session.Connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken))
        {
            await session.RequireLockAsync(cancellationToken);
            await VerifyTargetAndParentAsync(session.Connection, claim, input, cancellationToken);
            await VerifyParentMarkersAsync(session.Connection, claim, parentPlan, cancellationToken);
            state = await ReadGuildStateAsync(session.Connection, claim, true, cancellationToken);
            if (state.State == "Ready")
            {
                await VerifyReadyAsync(session.Connection, claim, input, parentPlan, guildPlan, state, cancellationToken);
                await claim.RollbackAsync(cancellationToken);
                return new CanonicalGuildImportResult("AlreadyApplied", 0, guildPlan.Sources.Sum(static source => source.Guilds.Count));
            }
            if (state.State == "Pending")
            {
                if (!state.IsExactPending || !await GuildTablesEmptyAsync(session.Connection, claim, cancellationToken))
                    throw Recovery("Pending guild state contains pre-existing data.");
                int updated = await ExecuteAsync(session.Connection, claim, "UPDATE trade_proof.guild_cutover_state SET state='Importing',operation_id=@operation,source_manifest_sha256=@source,batch_manifest_sha256=@batch,started_at=clock_timestamp(),updated_at=clock_timestamp() WHERE id=1 AND state='Pending';", cancellationToken,
                    ("operation", input.Guild.GuildOperationId), ("source", guildPlan.GuildBatchManifestSha256), ("batch", guildPlan.GuildPlanSha256));
                if (updated != 1) throw Recovery("The guild state changed before its claim was committed.");
            }
            else if (state.State == "Importing")
            {
                if (!state.IsExactImporting(input.Guild, guildPlan) || !await GuildTablesEmptyAsync(session.Connection, claim, cancellationToken))
                    throw Recovery("The in-progress guild state cannot be resumed safely.");
            }
            else throw Recovery("The guild state is invalid.");
            await BarrierAsync("before-claim-commit", cancellationToken);
            await claim.CommitAsync(cancellationToken);
        }
        await BarrierAsync("after-claim-commit", cancellationToken);

        // A claim is durable before a second fresh source review.  Failures here
        // intentionally leave an empty Importing state for a subsequent call.
        await session.RequireLockAsync(cancellationToken);
        (parentPlan, guildPlan) = await RebuildAsync(input, playerLimits, guildLimits, cancellationToken);

        await using (NpgsqlTransaction data = await session.Connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken))
        {
            await session.RequireLockAsync(cancellationToken);
            await VerifyTargetAndParentAsync(session.Connection, data, input, cancellationToken);
            await VerifyParentMarkersAsync(session.Connection, data, parentPlan, cancellationToken);
            state = await ReadGuildStateAsync(session.Connection, data, true, cancellationToken);
            if (!state.IsExactImporting(input.Guild, guildPlan) || !await GuildTablesEmptyAsync(session.Connection, data, cancellationToken))
                throw Recovery("The in-progress guild state changed before data import.");
            ValidatePlan(guildPlan);
            foreach (PlannedGuildSource source in guildPlan.Sources)
            foreach (PlannedGuildRecord guild in source.Guilds.OrderBy(static value => value.GuildId, StringComparer.Ordinal))
            {
                await ExecuteAsync(session.Connection, data, "INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES(@guild,'Active',@name,@master,@revision,@next);", cancellationToken,
                    ("guild", guild.GuildId), ("name", guild.Name), ("master", guild.MasterUserId), ("revision", guild.CanonicalRevision), ("next", (long)guild.Members.Count + 1));
                foreach (PlannedGuildMember member in guild.Members.OrderBy(static value => value.JoinOrdinal))
                    await ExecuteAsync(session.Connection, data, "INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES(@user,@guild,@order);", cancellationToken,
                        ("user", member.UserId), ("guild", guild.GuildId), ("order", (long)member.JoinOrdinal));
                await ExecuteAsync(session.Connection, data, "INSERT INTO trade_proof.guild_import_marker(guild_id,source_logical_id,source_identity_sha256,source_revision,payload_sha256,canonical_revision) VALUES(@guild,@logical,@identity,@revision,@payload,@canonical);", cancellationToken,
                    ("guild", guild.GuildId), ("logical", source.LogicalId), ("identity", source.SourceIdentitySha256), ("revision", guild.SourceRevision), ("payload", guild.MarkerCanonicalPayloadSha256), ("canonical", guild.CanonicalRevision));
            }
            await VerifyImportedAsync(session.Connection, data, guildPlan, false, cancellationToken);
            await VerifyFencesAsync(input, cancellationToken);
            await BarrierAsync("before-ready-commit", cancellationToken);
            // The hook is test-only, but the boundary is also the final point at
            // which a concurrent administrator could have changed the parent
            // proof without contending on the new guild rows.  Re-prove both
            // domains immediately before making Ready irreversible.
            await VerifyTargetAndParentAsync(session.Connection, data, input, cancellationToken);
            await VerifyParentMarkersAsync(session.Connection, data, parentPlan, cancellationToken);
            await VerifyImportedAsync(session.Connection, data, guildPlan, false, cancellationToken);
            await VerifyFencesAsync(input, cancellationToken);
            int ready = await ExecuteAsync(session.Connection, data, "UPDATE trade_proof.guild_cutover_state SET state='Ready',ready_at=clock_timestamp(),updated_at=clock_timestamp() WHERE id=1 AND state='Importing' AND operation_id=@operation AND source_manifest_sha256=@source AND batch_manifest_sha256=@batch;", cancellationToken,
                ("operation", input.Guild.GuildOperationId), ("source", guildPlan.GuildBatchManifestSha256), ("batch", guildPlan.GuildPlanSha256));
            if (ready != 1) throw Recovery("The guild state changed before readiness was committed.");
            await data.CommitAsync(cancellationToken);
        }
        await BarrierAsync("after-ready-commit", cancellationToken);
        return new CanonicalGuildImportResult("Applied", guildPlan.Sources.Sum(static source => source.Guilds.Count), 0);
    }

    internal async Task<CanonicalGuildImportStatus> InspectAsync(
        CutoverPlanArtifact parentArtifact,
        GuildCutoverPlanArtifact guildArtifact,
        IReadOnlyList<CanonicalGuildImporterSource> sources,
        LegacyReadLimits playerLimits,
        LegacyReadLimits guildLimits,
        CancellationToken cancellationToken)
    {
        SourceSet input = Snapshot(parentArtifact, guildArtifact, sources);
        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await ExecuteAsync(connection, transaction, "SET TRANSACTION READ ONLY;", cancellationToken);
        bool locked = await ScalarBoolAsync(connection, transaction, "SELECT pg_catalog.pg_try_advisory_xact_lock_shared(pg_catalog.hashtextextended(@key,0));", cancellationToken, ("key", Seamless.Progress.ProgressCutoverSchema.AdvisoryLockName));
        if (!locked) throw new LegacyMigrationException("CutoverBusy", "Another cutover operation is active.");
        GuildState? state = null;
        try
        {
            await VerifyTargetAndSchemaAsync(connection, transaction, input, cancellationToken);
            state = await ReadGuildStateAsync(connection, transaction, false, cancellationToken);
            await VerifyParentTupleAsync(connection, transaction, input, cancellationToken);
            (CanonicalImportPlan parentPlan, CanonicalGuildImportPlan guildPlan) = await RebuildAsync(input, playerLimits, guildLimits, cancellationToken);
            await VerifyParentMarkersAsync(connection, transaction, parentPlan, cancellationToken);
            if (state.State == "Pending")
            {
                if (!state.IsExactPending || !await GuildTablesEmptyAsync(connection, transaction, cancellationToken)) throw Recovery("Pending guild state contains data.");
            }
            else if (state.State == "Importing")
            {
                if (!state.IsExactImporting(input.Guild, guildPlan) || !await GuildTablesEmptyAsync(connection, transaction, cancellationToken)) throw Recovery("The in-progress guild state cannot be resumed safely.");
            }
            else if (state.State == "Ready") await VerifyReadyAsync(connection, transaction, input, parentPlan, guildPlan, state, cancellationToken);
            else throw Recovery("The guild state is invalid.");
        }
        catch (LegacyMigrationException exception) when ((state is null && exception.Code is "TargetIdentityConflict" or "TargetSchemaMismatch" or "TargetStateMissing") ||
            (state?.State == "Ready" && exception.Code is not ("CutoverBusy" or "LegacySourceUnavailable" or "RecoveryRequired")))
        {
            throw Recovery("Ready verification failed: " + exception.Code);
        }
        int guildCount = checked((int)await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.guild_state;", cancellationToken));
        int markerCount = checked((int)await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.guild_import_marker;", cancellationToken));
        await transaction.RollbackAsync(cancellationToken);
        return new CanonicalGuildImportStatus(state!.State, guildCount, markerCount);
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    private static SourceSet Snapshot(CutoverPlanArtifact parent, GuildCutoverPlanArtifact guild, IReadOnlyList<CanonicalGuildImporterSource> sources)
    {
        ArgumentNullException.ThrowIfNull(parent); ArgumentNullException.ThrowIfNull(guild);
        parent = parent with { ItemsCatalog = parent.ItemsCatalog with { }, QuestsCatalog = parent.QuestsCatalog with { }, SkillsCatalog = parent.SkillsCatalog with { }, CatalogIdentity = parent.CatalogIdentity with { }, Sources = Array.AsReadOnly(parent.Sources.ToArray()) };
        guild = guild with { Sources = Array.AsReadOnly(guild.Sources.ToArray()) };
        if (!Same(parent.CutoverPlanSha256, CutoverPlanArtifact.ComputeHash(parent))) throw new LegacyMigrationException("CutoverPlanHashMismatch", "The parent plan hash differs from its contents.");
        if (!Same(guild.GuildPlanSha256, GuildCutoverPlanArtifact.ComputeHash(guild))) throw new LegacyMigrationException("GuildPlanHashMismatch", "The guild plan hash differs from its contents.");
        GuildCutoverPlanArtifact.ValidateParentBinding(guild, parent);
        if (sources is null || sources.Count != parent.Sources.Count) throw new LegacyMigrationException("GuildSourceBindingConflict", "The source count differs from the artifacts.");
        CanonicalGuildImporterSource[] copy = sources.ToArray(); var logical = new HashSet<string>(StringComparer.Ordinal); var physical = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < copy.Length; i++)
        {
            CanonicalGuildImporterSource item = copy[i] ?? throw new LegacyMigrationException("GuildSourceBindingConflict", "A source is missing.");
            if (item.ParentSource is null || item.GuildFence is null || item.GuildContext is null) throw new LegacyMigrationException("GuildSourceBindingConflict", "A source is incomplete.");
            CanonicalImportSource player = item.ParentSource; player.FenceContext.Validate(); item.GuildContext.Validate();
            CutoverPlanSource expectedParent = parent.Sources[i]; GuildCutoverPlanSource expectedGuild = guild.Sources[i];
            LegacySourceFenceOwner po = player.FenceContext.Owner; LegacyGuildSourceFenceOwner go = item.GuildContext.Owner;
            if (!Same(player.LogicalId, expectedParent.LogicalId) || !Same(player.ExpectedSourceIdentitySha256, expectedParent.SourceIdentitySha256) || !Same(player.ExpectedSourceManifestSha256, expectedParent.SourceManifestSha256) || !Same(player.ExpectedPlanSha256, expectedParent.PlanSha256) || po.OperationId != parent.OperationId || !Same(po.CutoverPlanSha256, parent.CutoverPlanSha256) || po.LogicalId != expectedParent.LogicalId || po.SourceIdentitySha256 != expectedParent.SourceIdentitySha256 || po.SourceManifestSha256 != expectedParent.SourceManifestSha256 || po.SourcePlanSha256 != expectedParent.PlanSha256 || go.ParentOwner != po || go.GuildOperationId != guild.GuildOperationId || !Same(go.GuildPlanSha256, guild.GuildPlanSha256) || !Same(go.GuildManifestSha256, expectedGuild.GuildSourceManifestSha256) || !Same(item.GuildContext.Reader.SourceIdentitySha256, expectedGuild.SourceIdentitySha256) || !logical.Add(po.LogicalId) || !physical.Add(po.SourceIdentitySha256))
                throw new LegacyMigrationException("GuildSourceBindingConflict", "A source tuple differs from the artifacts.");
        }
        return new(parent, guild, Array.AsReadOnly(copy));
    }

    private static async Task<(CanonicalImportPlan Parent, CanonicalGuildImportPlan Guild)> RebuildAsync(SourceSet input, LegacyReadLimits playerLimits, LegacyReadLimits guildLimits, CancellationToken cancellationToken)
    {
        LegacyValidationContext validation = input.Parent.LoadValidatedCatalogs();
        CanonicalImportPlan parent = await CanonicalImportPlanner.BuildAsync(input.Sources.Select(static source => source.ParentSource).ToArray(), validation, playerLimits, cancellationToken);
        if (!Same(parent.BatchManifestSha256, input.Parent.BatchManifestSha256)) throw new LegacyMigrationException("ReviewedPlanConflict", "The fresh player batch differs from its artifact.");
        CanonicalGuildImportPlan guild = await CanonicalGuildImportPlanner.BuildAsync(input.Guild, input.Sources.Select(static source => new CanonicalGuildImportSource(source.GuildContext.Reader, source.ParentSource.LogicalId, source.ParentSource.ExpectedSourceIdentitySha256, source.GuildContext.Owner.GuildManifestSha256)).ToArray(), guildLimits, cancellationToken);
        await VerifyFencesAsync(input, cancellationToken);
        return (parent, guild);
    }

    private static async Task VerifyFencesAsync(SourceSet input, CancellationToken cancellationToken)
    {
        foreach (CanonicalGuildImporterSource source in input.Sources)
        {
            LegacySourceFenceStatus parent = await source.ParentSource.Fence.GetStatusAsync(source.ParentSource.FenceContext, cancellationToken);
            LegacyGuildSourceFenceStatus guild = await source.GuildFence.GetStatusAsync(source.GuildContext, cancellationToken);
            if (!parent.IsOwnedFrozen || parent.Owner != source.ParentSource.FenceContext.Owner) throw new LegacyMigrationException("LegacyWriteFenceLost", "The player source fence is lost.");
            if (!guild.IsOwnedFrozen || guild.Owner != source.GuildContext.Owner) throw new LegacyMigrationException("LegacyGuildWriteFenceLost", "The guild source fence is lost.");
        }
    }

    private async Task VerifyTargetAndParentAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, SourceSet input, CancellationToken cancellationToken)
    {
        await VerifyTargetAndSchemaAsync(connection, transaction, input, cancellationToken);
        await VerifyParentTupleAsync(connection, transaction, input, cancellationToken);
    }

    private async Task VerifyTargetAndSchemaAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, SourceSet input, CancellationToken cancellationToken)
    {
        await using (var user = new NpgsqlCommand("SELECT current_user;", connection, transaction))
        {
            string current = (string)(await user.ExecuteScalarAsync(cancellationToken))!;
            if (!Same(SourceIdentity.ForPostgresResolved(_configuredIdentity, current, "trade_proof"), input.Parent.TargetIdentitySha256)) throw new LegacyMigrationException("TargetIdentityConflict", "The target identity differs from the artifact.");
        }
        if (!await Seamless.Progress.ProgressSchemaInspector.ValidateAsync(connection, transaction, Seamless.Progress.ProgressCanonicalSchema.V3, cancellationToken)) throw new LegacyMigrationException("TargetSchemaMismatch", "The target is not exact canonical V3.");
    }

    private static async Task VerifyParentTupleAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, SourceSet input, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand("SELECT state,source_manifest_sha256 FROM trade_proof.progress_cutover_state WHERE id=1;", connection, transaction))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken) || reader.GetString(0) != "Ready" || reader.IsDBNull(1) || !Same(reader.GetString(1), input.Parent.BatchManifestSha256)) throw new LegacyMigrationException("CutoverOperationConflict", "The parent player cutover is not exact Ready.");
        }
        await using (var command = new NpgsqlCommand("SELECT operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256 FROM trade_proof.progress_cutover_operation WHERE id=1;", connection, transaction))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken) || reader.GetGuid(0) != input.Parent.OperationId || reader.GetString(1) != "Completed" || !Same(reader.GetString(2), input.Parent.TargetIdentitySha256) || !Same(reader.GetString(3), input.Parent.BatchManifestSha256) || !Same(reader.GetString(4), input.Parent.CutoverPlanSha256)) throw new LegacyMigrationException("CutoverOperationConflict", "The parent player operation is not exact Completed.");
        }
    }

    private static async Task VerifyParentMarkersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CanonicalImportPlan plan, CancellationToken cancellationToken)
    {
        var reportPayloads = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (PlannedLegacySource source in plan.Sources)
        {
            var byUser = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (LegacyManifestEntry entry in source.Report.Records)
                if (!byUser.TryAdd(entry.UserId, entry.PayloadSha256)) throw new LegacyMigrationException("ImportVerificationFailed", "The parent reviewed manifest contains duplicate users.");
            if (!reportPayloads.TryAdd(source.LogicalId, byUser)) throw new LegacyMigrationException("ImportVerificationFailed", "The parent reviewed source set contains duplicate logical IDs.");
        }
        var expected = new Dictionary<string, (string Identity, long Revision, string Payload)>(StringComparer.Ordinal);
        foreach ((PlannedLegacySource source, LegacyStoredRecord record) in plan.Records)
        {
            if (!reportPayloads.TryGetValue(source.LogicalId, out Dictionary<string, string>? byUser) || !byUser.TryGetValue(record.UserId, out string? payload) ||
                !expected.TryAdd(record.UserId, (source.SourceIdentitySha256, record.Revision, payload)))
                throw new LegacyMigrationException("ImportVerificationFailed", "The parent reviewed plan is inconsistent.");
        }
        await using var command = new NpgsqlCommand("SELECT user_id,source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision FROM trade_proof.legacy_player_import;", connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken); int count = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            string id = reader.GetString(0);
            if (!expected.Remove(id, out var planned) || !Same(reader.GetString(1), planned.Identity) || reader.GetInt64(2) != planned.Revision || !Same(reader.GetString(3), planned.Payload) || reader.GetInt64(4) != planned.Revision) throw new LegacyMigrationException("ImportVerificationFailed", "The parent import markers differ from its plan.");
            count++;
        }
        if (count != plan.Records.Count || expected.Count != 0) throw new LegacyMigrationException("ImportVerificationFailed", "The parent import marker set is incomplete.");
    }

    private static async Task<GuildState> ReadGuildStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT state,operation_id,source_manifest_sha256,batch_manifest_sha256,started_at,ready_at FROM trade_proof.guild_cutover_state WHERE id=1" + (forUpdate ? " FOR UPDATE;" : ";"), connection, transaction);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new LegacyMigrationException("TargetStateMissing", "The guild cutover state is missing.");
        return new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), !reader.IsDBNull(4), !reader.IsDBNull(5));
    }

    private static async Task<bool> GuildTablesEmptyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
        => await ScalarLongAsync(connection, transaction, "SELECT (SELECT COUNT(*) FROM trade_proof.guild_state)+(SELECT COUNT(*) FROM trade_proof.guild_member)+(SELECT COUNT(*) FROM trade_proof.guild_import_marker)+(SELECT COUNT(*) FROM trade_proof.guild_command_result);", cancellationToken) == 0;

    private static void ValidatePlan(CanonicalGuildImportPlan plan)
    {
        foreach (PlannedGuildRecord guild in plan.Sources.SelectMany(static source => source.Guilds))
        {
            if (guild.CanonicalRevision <= 0 || guild.Members.Count == 0 || guild.Members.Select(static member => member.JoinOrdinal).Order().SequenceEqual(Enumerable.Range(1, guild.Members.Count)) is false || guild.Members.Count(member => Same(member.UserId, guild.MasterUserId)) != 1) throw new LegacyMigrationException("InvalidGuildPlan", "The planned guild is not canonical.");
        }
    }

    private static async Task VerifyReadyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SourceSet input, CanonicalImportPlan parent, CanonicalGuildImportPlan guild, GuildState state, CancellationToken cancellationToken)
    {
        if (!state.IsExactReady(input.Guild, guild)) throw Recovery("The Ready guild tuple differs from the artifacts.");
        await VerifyImportedAsync(connection, transaction, guild, true, cancellationToken);
        await VerifyFencesAsync(input, cancellationToken);
    }

    private static async Task VerifyImportedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CanonicalGuildImportPlan plan, bool readyMode, CancellationToken cancellationToken)
    {
        var expected = plan.Sources.SelectMany(source => source.Guilds.Select(guild => (guild, source))).ToDictionary(value => value.guild.GuildId, StringComparer.Ordinal);
        await using var markers = new NpgsqlCommand("SELECT guild_id,source_logical_id,source_identity_sha256,source_revision,payload_sha256,canonical_revision FROM trade_proof.guild_import_marker;", connection, transaction);
        await using NpgsqlDataReader reader = await markers.ExecuteReaderAsync(cancellationToken); int markerCount = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            string id = reader.GetString(0);
            if (!expected.Remove(id, out var item) || !Same(reader.GetString(1), item.source.LogicalId) || !Same(reader.GetString(2), item.source.SourceIdentitySha256) || reader.GetInt64(3) != item.guild.SourceRevision || !Same(reader.GetString(4), item.guild.MarkerCanonicalPayloadSha256) || reader.GetInt64(5) != item.guild.CanonicalRevision)
                throw readyMode ? Recovery("A Ready guild import marker differs from the plan.") : new LegacyMigrationException("ImportVerificationFailed", "A guild import marker differs from the plan.");
            markerCount++;
        }
        await reader.DisposeAsync();
        if (expected.Count != 0 || markerCount != plan.Sources.Sum(static source => source.Guilds.Count))
            throw readyMode ? Recovery("The Ready guild import marker set is incomplete.") : new LegacyMigrationException("ImportVerificationFailed", "The guild import marker set is incomplete.");
        if (await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.guild_command_result;", cancellationToken) != 0 && !readyMode) throw new LegacyMigrationException("ImportVerificationFailed", "Guild command results existed during import.");
        if (readyMode)
        {
            foreach ((PlannedGuildRecord record, _) in plan.Sources.SelectMany(source => source.Guilds.Select(guild => (guild, source))))
                if (await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.guild_state WHERE guild_id=@guild AND revision>=@revision;", cancellationToken, ("guild", record.GuildId), ("revision", record.CanonicalRevision)) != 1) throw Recovery("An imported guild is missing or its revision rolled back.");
            return;
        }
        if (await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.guild_state;", cancellationToken) != markerCount || await ScalarLongAsync(connection, transaction, "SELECT COUNT(*) FROM trade_proof.guild_member;", cancellationToken) != plan.Sources.Sum(source => source.Guilds.Sum(guild => guild.Members.Count))) throw new LegacyMigrationException("ImportVerificationFailed", "Imported guild rows do not match the plan.");
        foreach (PlannedGuildRecord record in plan.Sources.SelectMany(static source => source.Guilds))
        {
            await using (var state = new NpgsqlCommand("SELECT state,name,master_user_id,revision,next_join_order FROM trade_proof.guild_state WHERE guild_id=@guild;", connection, transaction))
            {
                state.Parameters.AddWithValue("guild", record.GuildId);
                await using NpgsqlDataReader persisted = await state.ExecuteReaderAsync(cancellationToken);
                if (!await persisted.ReadAsync(cancellationToken) || persisted.GetString(0) != "Active" || !Same(persisted.GetString(1), record.Name) || !Same(persisted.GetString(2), record.MasterUserId) || persisted.GetInt64(3) != record.CanonicalRevision || persisted.GetInt64(4) != record.Members.Count + 1 || await persisted.ReadAsync(cancellationToken))
                    throw new LegacyMigrationException("ImportVerificationFailed", "An imported guild state differs from the plan.");
            }
            foreach (PlannedGuildMember member in record.Members)
            {
                await using var membership = new NpgsqlCommand("SELECT guild_id,join_order FROM trade_proof.guild_member WHERE user_id=@user;", connection, transaction);
                membership.Parameters.AddWithValue("user", member.UserId);
                await using NpgsqlDataReader persisted = await membership.ExecuteReaderAsync(cancellationToken);
                if (!await persisted.ReadAsync(cancellationToken) || !Same(persisted.GetString(0), record.GuildId) || persisted.GetInt64(1) != member.JoinOrdinal || await persisted.ReadAsync(cancellationToken))
                    throw new LegacyMigrationException("ImportVerificationFailed", "An imported guild member differs from the plan.");
            }
        }
    }

    private async Task BarrierAsync(string name, CancellationToken cancellationToken)
    {
        if (_hooks?.AtBarrier is not null) await _hooks.AtBarrier(name, cancellationToken);
    }
    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
    private static LegacyMigrationException Recovery(string message) => new("RecoveryRequired", message);
    private static async Task<int> ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object Value)[] values) { await using var command = new NpgsqlCommand(sql, c, tx); foreach ((string name, object value) in values) command.Parameters.AddWithValue(name, value); return await command.ExecuteNonQueryAsync(ct); }
    private static async Task<long> ScalarLongAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] values) { await using var command = new NpgsqlCommand(sql, c, tx); foreach ((string name, object value) in values) command.Parameters.AddWithValue(name, value); return Convert.ToInt64(await command.ExecuteScalarAsync(ct)); }
    private static async Task<bool> ScalarBoolAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] values) { await using var command = new NpgsqlCommand(sql, c, tx); foreach ((string name, object value) in values) command.Parameters.AddWithValue(name, value); return (bool)(await command.ExecuteScalarAsync(ct))!; }

    private sealed record SourceSet(CutoverPlanArtifact Parent, GuildCutoverPlanArtifact Guild, IReadOnlyList<CanonicalGuildImporterSource> Sources);
    private sealed record GuildState(string State, Guid? OperationId, string? SourceManifest, string? BatchManifest, bool HasStarted, bool HasReady)
    {
        internal bool IsExactPending => OperationId is null && SourceManifest is null && BatchManifest is null && !HasStarted && !HasReady;
        internal bool IsExactImporting(GuildCutoverPlanArtifact artifact, CanonicalGuildImportPlan plan) => OperationId == artifact.GuildOperationId && Same(SourceManifest, plan.GuildBatchManifestSha256) && Same(BatchManifest, plan.GuildPlanSha256) && HasStarted && !HasReady;
        internal bool IsExactReady(GuildCutoverPlanArtifact artifact, CanonicalGuildImportPlan plan) => IsExactImporting(artifact, plan) is false && OperationId == artifact.GuildOperationId && Same(SourceManifest, plan.GuildBatchManifestSha256) && Same(BatchManifest, plan.GuildPlanSha256) && HasStarted && HasReady;
    }

    private sealed class TargetSession : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection; private long _key; private bool _locked;
        private TargetSession(NpgsqlConnection connection) => _connection = connection;
        internal NpgsqlConnection Connection => _connection;
        internal static async Task<TargetSession> OpenAsync(NpgsqlDataSource dataSource, string _, CutoverPlanArtifact __, CancellationToken ct) => new(await dataSource.OpenConnectionAsync(ct));
        internal async Task AcquireAsync(CancellationToken ct)
        {
            await using var command = new NpgsqlCommand("SELECT pg_catalog.hashtextextended(@name,0),pg_catalog.pg_try_advisory_lock(pg_catalog.hashtextextended(@name,0));", _connection); command.Parameters.AddWithValue("name", Seamless.Progress.ProgressCutoverSchema.AdvisoryLockName);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || !reader.GetBoolean(1)) throw new LegacyMigrationException("CutoverBusy", "Another cutover session owns the target lock.");
            _key = reader.GetInt64(0); _locked = true;
        }
        internal async Task RequireLockAsync(CancellationToken ct)
        {
            if (!_locked) throw new LegacyMigrationException("CutoverLockLost", "The target lock was not acquired.");
            ulong bits = unchecked((ulong)_key); long high = (long)(bits >> 32); long low = (long)(bits & uint.MaxValue);
            await using var command = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_locks WHERE locktype='advisory' AND pid=pg_catalog.pg_backend_pid() AND granted AND classid=@high::oid AND objid=@low::oid AND objsubid=1);", _connection); command.Parameters.AddWithValue("high", high); command.Parameters.AddWithValue("low", low);
            if (await command.ExecuteScalarAsync(ct) is not true) throw new LegacyMigrationException("CutoverLockLost", "The target lock is no longer held.");
        }
        public async ValueTask DisposeAsync() { if (_locked) try { await using var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(@key);", _connection); command.Parameters.AddWithValue("key", _key); await command.ExecuteScalarAsync(); } catch { } await _connection.DisposeAsync(); }
    }
}
