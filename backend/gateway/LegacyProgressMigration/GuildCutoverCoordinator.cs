using System.Data;
using Npgsql;
using Seamless.Progress;

namespace Seamless.LegacyProgress;

internal sealed record GuildCutoverCoordinatorSource(LegacySourceFence ParentFence, LegacySourceFenceContext ParentContext, LegacyGuildSourceFence GuildFence, LegacyGuildSourceFenceContext GuildContext);
internal sealed record GuildCutoverCoordinatorStatus(string Phase, int SchemaVersion, IReadOnlyList<LegacyGuildSourceFenceStatus> GuildSources);
internal sealed record GuildCutoverCoordinatorHooks(Func<string, int, NpgsqlConnection, CancellationToken, Task>? BeforeSource = null);

/// <summary>Coordinates guild fencing under one exactly frozen player cutover.</summary>
internal sealed class GuildCutoverCoordinator
{
    private readonly string _connection;
    private readonly string _identity;
    private readonly GuildCutoverCoordinatorHooks _hooks;

    internal GuildCutoverCoordinator(string targetConnection, GuildCutoverCoordinatorHooks? hooks = null)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(targetConnection) { Pooling = false };
            _connection = builder.ConnectionString;
            _identity = SourceIdentity.ForPostgresConfig(builder);
        }
        catch (ArgumentException exception) { throw new LegacyMigrationException("InvalidTargetConnection", "The canonical target connection is invalid.", exception); }
        _hooks = hooks ?? new GuildCutoverCoordinatorHooks();
    }

    internal async Task FreezeAsync(CutoverPlanArtifact parent, GuildCutoverPlanArtifact guild, IReadOnlyList<GuildCutoverCoordinatorSource> input, string journalPath, CancellationToken ct)
    {
        SourceSet sources = Snapshot(parent, guild, input);
        await using TargetSession target = await TargetSession.OpenAsync(_connection, _identity, sources.Parent, ct);
        await target.AcquireAsync(ct);
        await RequireParentAsync(target, sources.Parent, sources.Items, false, ct);
        await RequireFreshPlanAsync(sources.Guild, sources.Items, ct);
        CutoverJournalInspection inspection = File.Exists(journalPath) ? await CutoverJournal.InspectAsync(journalPath, sources.Context, ct) : EmptyJournal();
        await ValidateFreezePrefixAsync(inspection, sources.Items, ct); // all writable suffixes are probed before any DDL
        await using CutoverJournal journal = File.Exists(journalPath) ? await CutoverJournal.OpenForResumeAsync(journalPath, sources.Context, ct) : await CutoverJournal.CreateNewAsync(journalPath, sources.Context, ct);
        for (int index = 0; index < sources.Items.Count; ++index)
        {
            await RequireParentAsync(target, sources.Parent, sources.Items, false, ct);
            if (_hooks.BeforeSource is not null) await _hooks.BeforeSource("freeze", index, target.Connection, ct);
            try { await RequireParentAsync(target, sources.Parent, sources.Items, false, ct); }
            catch (LegacyMigrationException exception) when (exception.Code is "CutoverConflict" or "CutoverLockLost") { throw Recovery("The parent cutover changed while a guild prefix was being processed."); }
            // A source which was already fenced remains fenced when a later
            // source's fresh review changes.  Check the reviewed manifest at
            // every prefix boundary before any subsequent guild DDL.
            await RequireFreshPlanAsync(sources.Guild, sources.Items, ct);
            GuildCutoverCoordinatorSource source = sources.Items[index];
            CutoverJournalInspection current = await CutoverJournal.InspectAsync(journalPath, sources.Context, ct);
            string? prior = current.LastKind(source.ParentContext.Owner.LogicalId, source.ParentContext.Owner.SourceIdentitySha256);
            LegacyGuildSourceFenceStatus status = await source.GuildFence.GetStatusAsync(source.GuildContext, ct);
            if (prior == "Frozen")
            {
                if (!status.IsOwnedFrozen) throw Recovery("A journaled guild source is no longer owned-frozen.");
                continue;
            }
            if (prior is not null) throw Recovery("The guild freeze journal stage is invalid.");
            if (status.IsOwnedFrozen) // source COMMIT succeeded immediately before its frame
            {
                await journal.AppendAsync("Frozen", source.ParentContext.Owner.LogicalId, source.ParentContext.Owner.SourceIdentitySha256, ct);
                continue;
            }
            if (!IsLegacy(status)) throw Recovery("A guild source expected to be writable is ambiguous.");
            await source.GuildFence.FreezeAsync(source.GuildContext, ct);
            await journal.AppendAsync("Frozen", source.ParentContext.Owner.LogicalId, source.ParentContext.Owner.SourceIdentitySha256, ct);
        }
        await RequireParentAsync(target, sources.Parent, sources.Items, false, ct);
        await RequireFrozenAsync(await CutoverJournal.InspectAsync(journalPath, sources.Context, ct), sources.Items, ct);
        await RequireFreshPlanAsync(sources.Guild, sources.Items, ct);
    }

    internal async Task RollbackAsync(CutoverPlanArtifact parent, GuildCutoverPlanArtifact guild, IReadOnlyList<GuildCutoverCoordinatorSource> input, string journalPath, CancellationToken ct)
    {
        SourceSet sources = Snapshot(parent, guild, input);
        await using TargetSession target = await TargetSession.OpenAsync(_connection, _identity, sources.Parent, ct);
        await target.AcquireAsync(ct);
        await RequireParentAsync(target, sources.Parent, sources.Items, true, ct);
        if (!File.Exists(journalPath)) throw Recovery("A guild rollback requires its freeze journal.");
        CutoverJournalInspection inspection = await CutoverJournal.InspectAsync(journalPath, sources.Context, ct);
        await ValidateRollbackPrefixAsync(inspection, sources.Items, ct);
        await using CutoverJournal journal = await CutoverJournal.OpenForResumeAsync(journalPath, sources.Context, ct);
        await ReconcileNextCommittedFreezeAsync(journal, journalPath, sources, ct);
        for (int index = 0; index < sources.Items.Count; ++index)
        {
            await RequireParentAsync(target, sources.Parent, sources.Items, true, ct);
            if (_hooks.BeforeSource is not null) await _hooks.BeforeSource("rollback", index, target.Connection, ct);
            try { await RequireParentAsync(target, sources.Parent, sources.Items, true, ct); }
            catch (LegacyMigrationException exception) when (exception.Code is "RollbackDenied" or "CutoverLockLost") { throw Recovery("The parent cutover changed while a guild rollback prefix was being processed."); }
            GuildCutoverCoordinatorSource source = sources.Items[index];
            CutoverJournalInspection current = await CutoverJournal.InspectAsync(journalPath, sources.Context, ct);
            string? prior = current.LastKind(source.ParentContext.Owner.LogicalId, source.ParentContext.Owner.SourceIdentitySha256);
            LegacyGuildSourceFenceStatus status = await source.GuildFence.GetStatusAsync(source.GuildContext, ct);
            if (prior == "Unfrozen")
            {
                if (!IsLegacy(status)) throw Recovery("A journaled guild rollback source is not Legacy.");
                await source.GuildFence.VerifyUnfencedWritableAsync(source.GuildContext, ct);
                continue;
            }
            if (prior == "Frozen")
            {
                if (IsLegacy(status)) // unfreeze COMMIT preceded its frame
                {
                    await source.GuildFence.VerifyUnfencedWritableAsync(source.GuildContext, ct);
                    await journal.AppendAsync("Unfrozen", source.ParentContext.Owner.LogicalId, source.ParentContext.Owner.SourceIdentitySha256, ct);
                    continue;
                }
                if (!status.IsOwnedFrozen) throw Recovery("A guild rollback source is not owned-frozen.");
                await source.GuildFence.UnfreezeAsync(source.GuildContext, ct);
                await journal.AppendAsync("Unfrozen", source.ParentContext.Owner.LogicalId, source.ParentContext.Owner.SourceIdentitySha256, ct);
                continue;
            }
            if (status.IsOwnedFrozen) throw Recovery("An unjournaled frozen guild source is beyond the recoverable prefix.");
            if (!IsLegacy(status)) throw Recovery("An unjournaled guild rollback source is ambiguous.");
            await source.GuildFence.VerifyUnfencedWritableAsync(source.GuildContext, ct);
        }
        await RequireParentAsync(target, sources.Parent, sources.Items, true, ct);
        CutoverJournalInspection complete = await CutoverJournal.InspectAsync(journalPath, sources.Context, ct);
        int count = complete.Records.TakeWhile(static x => x.Kind == "Frozen").Count();
        if (complete.HasPartialTail || count > sources.Items.Count || complete.Records.Count != count * 2 || complete.Records.Take(count).Any(static x => x.Kind != "Frozen") || complete.Records.Skip(count).Any(static x => x.Kind != "Unfrozen")) throw Recovery("The guild rollback journal is incomplete.");
        foreach (GuildCutoverCoordinatorSource source in sources.Items)
        {
            LegacyGuildSourceFenceStatus status = await source.GuildFence.GetStatusAsync(source.GuildContext, ct);
            if (!IsLegacy(status)) throw Recovery("A guild source remained fenced after rollback.");
            await source.GuildFence.VerifyUnfencedWritableAsync(source.GuildContext, ct);
        }
        await RequireParentAsync(target, sources.Parent, sources.Items, true, ct);
    }

    /// <summary>Pure status: source fence GetStatus calls only, with no source probe or target DML.</summary>
    internal async Task<GuildCutoverCoordinatorStatus> StatusAsync(CutoverPlanArtifact parent, GuildCutoverPlanArtifact guild, IReadOnlyList<GuildCutoverCoordinatorSource> input, string journalPath, CancellationToken ct)
    {
        SourceSet sources = Snapshot(parent, guild, input);
        int schemaVersion = 0;
        try
        {
            await using TargetSession target = await TargetSession.OpenAsync(_connection, _identity, sources.Parent, ct);
            TargetParentSnapshot targetState = await target.ReadStatusAsync(ct);
            schemaVersion = targetState.SchemaVersion;
            var statuses = new List<LegacyGuildSourceFenceStatus>(sources.Items.Count);
            bool parentsFrozen = true;
            foreach (GuildCutoverCoordinatorSource source in sources.Items)
            {
                parentsFrozen &= (await source.ParentFence.GetStatusAsync(source.ParentContext, ct)).IsOwnedFrozen;
                statuses.Add(await source.GuildFence.GetStatusAsync(source.GuildContext, ct));
            }
            if (!File.Exists(journalPath)) return new(targetState.IsFrozen(sources.Parent) && parentsFrozen && statuses.All(IsLegacy) ? "Unstarted" : "RecoveryRequired", targetState.SchemaVersion, statuses);
            CutoverJournalInspection journal = await CutoverJournal.InspectAsync(journalPath, sources.Context, ct);
            return new(parentsFrozen ? Classify(targetState, sources.Parent, journal, statuses) : "RecoveryRequired", targetState.SchemaVersion, statuses);
        }
        catch (LegacyMigrationException exception) when (exception.Code is "JournalCorrupt" or "LegacyGuildWriteFenceMismatch" or "LegacyGuildWriteFenceMissing" or "LegacyGuildWriteFenceOwned" or "LegacyWriteFenceMismatch" or "LegacyWriteFenceMissing" or "LegacyWriteFenceOwned" or "ParentFenceRequired")
        { return new("RecoveryRequired", schemaVersion, []); }
    }

    private static string Classify(TargetParentSnapshot target, CutoverPlanArtifact parent, CutoverJournalInspection journal, IReadOnlyList<LegacyGuildSourceFenceStatus> statuses)
    {
        if (journal.HasPartialTail) return "RecoveryRequired";
        int frozen = journal.Records.TakeWhile(static x => x.Kind == "Frozen").Count(); int unfrozen = journal.Records.Count - frozen;
        if (frozen > statuses.Count || unfrozen > frozen || journal.Records.Skip(frozen).Any(static x => x.Kind != "Unfrozen")) return "RecoveryRequired";
        if (target.IsCompleted(parent)) return frozen == statuses.Count && unfrozen == 0 && statuses.All(static x => x.IsOwnedFrozen) ? "ForwardRequired" : "RecoveryRequired";
        if (!target.IsFrozen(parent)) return "RecoveryRequired";
        for (int index = 0; index < statuses.Count; ++index)
        {
            LegacyGuildSourceFenceStatus status = statuses[index];
            if (index < unfrozen) { if (!IsLegacy(status)) return "RecoveryRequired"; continue; }
            if (index < frozen) { if (!status.IsOwnedFrozen && !(index == unfrozen && IsLegacy(status))) return "RecoveryRequired"; continue; }
            if (index == frozen && unfrozen == 0 && status.IsOwnedFrozen) continue;
            if (!IsLegacy(status)) return "RecoveryRequired";
        }
        if (frozen == 0) return statuses.Count != 0 && statuses[0].IsOwnedFrozen ? "Freezing" : "Unstarted";
        if (unfrozen == 0)
        {
            if (frozen == statuses.Count && statuses.All(static x => x.IsOwnedFrozen)) return "Frozen";
            return IsLegacy(statuses[0]) ? "RollingBack" : "Freezing";
        }
        return unfrozen == frozen && statuses.All(IsLegacy) ? "RolledBack" : "RollingBack";
    }

    private static async Task RequireParentAsync(TargetSession target, CutoverPlanArtifact parent, IReadOnlyList<GuildCutoverCoordinatorSource> sources, bool rollback, CancellationToken ct)
    {
        await target.RequireParentAsync(parent, rollback, ct);
        foreach (GuildCutoverCoordinatorSource source in sources)
            if (!(await source.ParentFence.GetStatusAsync(source.ParentContext, ct)).IsOwnedFrozen) throw Recovery("The parent player source is not exactly owned-frozen.");
    }

    private static async Task RequireFreshPlanAsync(GuildCutoverPlanArtifact artifact, IReadOnlyList<GuildCutoverCoordinatorSource> sources, CancellationToken ct)
    {
        CanonicalGuildImportSource[] readers = sources.Select(static source => new CanonicalGuildImportSource(
            source.GuildContext.Reader,
            source.ParentContext.Owner.LogicalId,
            source.ParentContext.Owner.SourceIdentitySha256,
            source.GuildContext.Owner.GuildManifestSha256)).ToArray();
        CanonicalGuildImportPlan fresh = await CanonicalGuildImportPlanner.BuildAsync(artifact, readers, new LegacyReadLimits(), ct);
        if (!Same(fresh.GuildBatchManifestSha256, artifact.GuildBatchManifestSha256) || !Same(fresh.GuildPlanSha256, artifact.GuildPlanSha256))
            throw Recovery("The fresh guild import plan differs from the reviewed artifact.");
    }

    private static async Task ValidateFreezePrefixAsync(CutoverJournalInspection journal, IReadOnlyList<GuildCutoverCoordinatorSource> sources, CancellationToken ct)
    {
        // A frame which was not durably confirmed is discarded only by the
        // append opener.  Its confirmed prefix is still useful recovery
        // evidence, so do not reject a torn final frame before reconciliation.
        if (journal.Records.Any(static x => x.Kind != "Frozen") || journal.Records.Count > sources.Count) throw Recovery("The guild freeze journal is invalid.");
        int prefix = journal.Records.Count;
        for (int index = 0; index < sources.Count; ++index)
        {
            LegacyGuildSourceFenceStatus status = await sources[index].GuildFence.GetStatusAsync(sources[index].GuildContext, ct);
            if (index < prefix) { if (!status.IsOwnedFrozen) throw Recovery("The frozen guild prefix is inconsistent."); continue; }
            if (index == prefix && status.IsOwnedFrozen) continue;
            if (!IsLegacy(status)) throw Recovery("A guild source is neither writable nor owned-frozen.");
            await sources[index].GuildFence.VerifyUnfencedWritableAsync(sources[index].GuildContext, ct);
        }
    }

    private static async Task ValidateRollbackPrefixAsync(CutoverJournalInspection journal, IReadOnlyList<GuildCutoverCoordinatorSource> sources, CancellationToken ct)
    {
        int frozen = journal.Records.TakeWhile(static x => x.Kind == "Frozen").Count(); int unfrozen = journal.Records.Count - frozen;
        if (frozen > sources.Count || unfrozen > frozen || journal.Records.Skip(frozen).Any(static x => x.Kind != "Unfrozen")) throw Recovery("The guild rollback journal is invalid.");
        for (int index = 0; index < sources.Count; ++index)
        {
            LegacyGuildSourceFenceStatus status = await sources[index].GuildFence.GetStatusAsync(sources[index].GuildContext, ct);
            if (index < unfrozen) { if (!IsLegacy(status)) throw Recovery("The unfrozen guild prefix is inconsistent."); continue; }
            if (index < frozen) { if (!status.IsOwnedFrozen && !(index == unfrozen && IsLegacy(status))) throw Recovery("The frozen guild prefix is inconsistent."); continue; }
            if (index == frozen && unfrozen == 0 && status.IsOwnedFrozen) continue;
            if (!IsLegacy(status)) throw Recovery("The guild rollback suffix is ambiguous.");
        }
    }

    private static async Task ReconcileNextCommittedFreezeAsync(CutoverJournal journal, string journalPath, SourceSet sources, CancellationToken ct)
    {
        CutoverJournalInspection current = await CutoverJournal.InspectAsync(journalPath, sources.Context, ct);
        int frozen = current.Records.TakeWhile(static x => x.Kind == "Frozen").Count();
        int unfrozen = current.Records.Count - frozen;
        if (unfrozen != 0 || frozen == sources.Items.Count) return;
        GuildCutoverCoordinatorSource next = sources.Items[frozen];
        LegacyGuildSourceFenceStatus status = await next.GuildFence.GetStatusAsync(next.GuildContext, ct);
        if (status.IsOwnedFrozen)
        {
            // A source commit can precede its durable Frozen frame.  Reconcile
            // that one successor before appending any Unfrozen record.
            await journal.AppendAsync("Frozen", next.ParentContext.Owner.LogicalId, next.ParentContext.Owner.SourceIdentitySha256, ct);
            return;
        }
        if (!IsLegacy(status)) throw Recovery("The next unjournaled guild source is ambiguous.");
    }

    private static async Task RequireFrozenAsync(CutoverJournalInspection journal, IReadOnlyList<GuildCutoverCoordinatorSource> sources, CancellationToken ct)
    {
        if (journal.HasPartialTail || journal.Records.Count != sources.Count || journal.Records.Any(static x => x.Kind != "Frozen")) throw Recovery("The guild freeze journal is incomplete.");
        foreach (GuildCutoverCoordinatorSource source in sources) if (!(await source.GuildFence.GetStatusAsync(source.GuildContext, ct)).IsOwnedFrozen) throw Recovery("A guild source did not remain frozen.");
    }

    private static SourceSet Snapshot(CutoverPlanArtifact parent, GuildCutoverPlanArtifact guild, IReadOnlyList<GuildCutoverCoordinatorSource> input)
    {
        ArgumentNullException.ThrowIfNull(parent); ArgumentNullException.ThrowIfNull(guild);
        // The entry tuple is the sole authority for an invocation.  In
        // particular, callers can replace their artifact/input lists while a
        // source operation is in flight; that must never redirect a later
        // source or the final validation.
        parent = parent with
        {
            ItemsCatalog = parent.ItemsCatalog with { }, QuestsCatalog = parent.QuestsCatalog with { }, SkillsCatalog = parent.SkillsCatalog with { },
            Sources = Array.AsReadOnly(parent.Sources.ToArray())
        };
        guild = guild with { Sources = Array.AsReadOnly(guild.Sources.ToArray()) };
        if (!Same(parent.CutoverPlanSha256, CutoverPlanArtifact.ComputeHash(parent))) throw new LegacyMigrationException("CutoverPlanHashMismatch", "The parent plan hash differs from its contents.");
        if (!Same(guild.GuildPlanSha256, GuildCutoverPlanArtifact.ComputeHash(guild))) throw new LegacyMigrationException("GuildPlanHashMismatch", "The guild plan hash differs from its contents.");
        GuildCutoverPlanArtifact.ValidateParentBinding(guild, parent);
        if (input is null || input.Count != parent.Sources.Count || input.Count != guild.Sources.Count) throw new LegacyMigrationException("GuildSourceBindingConflict", "The guild source count differs from the reviewed artifacts.");
        GuildCutoverCoordinatorSource[] items = input.ToArray(); var logical = new HashSet<string>(StringComparer.Ordinal); var physical = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < items.Length; ++index)
        {
            GuildCutoverCoordinatorSource source = items[index] ?? throw new LegacyMigrationException("GuildSourceBindingConflict", "A guild source is missing.");
            if (source.ParentFence is null || source.ParentContext is null || source.GuildFence is null || source.GuildContext is null) throw new LegacyMigrationException("GuildSourceBindingConflict", "A guild source is incomplete.");
            source.ParentContext.Validate(); source.GuildContext.Validate();
            CutoverPlanSource player = parent.Sources[index]; GuildCutoverPlanSource child = guild.Sources[index]; LegacySourceFenceOwner p = source.ParentContext.Owner; LegacyGuildSourceFenceOwner g = source.GuildContext.Owner;
            if (p.OperationId != parent.OperationId || !Same(p.CutoverPlanSha256, parent.CutoverPlanSha256) || !Same(p.LogicalId, player.LogicalId) || !Same(p.SourceIdentitySha256, player.SourceIdentitySha256) || !Same(p.SourceManifestSha256, player.SourceManifestSha256) || !Same(p.SourcePlanSha256, player.PlanSha256) || !Equals(g.ParentOwner, p) || g.GuildOperationId != guild.GuildOperationId || !Same(g.GuildPlanSha256, guild.GuildPlanSha256) || !Same(g.GuildManifestSha256, child.GuildSourceManifestSha256) || !logical.Add(p.LogicalId) || !physical.Add(p.SourceIdentitySha256)) throw new LegacyMigrationException("GuildSourceBindingConflict", "A guild source owner differs from the reviewed artifacts.");
        }
        JournalContext context = new(guild.GuildOperationId, guild.GuildPlanSha256, items.Select(static s => new JournalSource(s.ParentContext.Owner.LogicalId, s.ParentContext.Owner.SourceIdentitySha256)).ToArray());
        if (!CutoverJournal.ContextMatches(context, context)) throw new LegacyMigrationException("CutoverJournalMismatch", "The guild journal context is invalid.");
        return new(parent, guild, Array.AsReadOnly(items), context);
    }

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
    private static bool IsLegacy(LegacyGuildSourceFenceStatus status) => status.State == "Legacy" && status.Owner is null;
    private static CutoverJournalInspection EmptyJournal() => new([], 0, false, new byte[32]);
    private static LegacyMigrationException Recovery(string message) => new("RecoveryRequired", message);
    private sealed record SourceSet(CutoverPlanArtifact Parent, GuildCutoverPlanArtifact Guild, IReadOnlyList<GuildCutoverCoordinatorSource> Items, JournalContext Context);

    private sealed record TargetParentSnapshot(string State, string? Manifest, long MarkerCount, Guid OperationId, string Phase, string Identity, string Batch, string Plan, int SchemaVersion)
    {
        internal bool IsFrozen(CutoverPlanArtifact p) => State == "Legacy" && Manifest is null && MarkerCount == 0 && Phase == "Frozen" && Matches(p);
        internal bool IsCompleted(CutoverPlanArtifact p) => State == "Ready" && Manifest == p.BatchManifestSha256 && Phase == "Completed" && Matches(p);
        internal bool Matches(CutoverPlanArtifact p) => OperationId == p.OperationId && Same(Identity, p.TargetIdentitySha256) && Same(Batch, p.BatchManifestSha256) && Same(Plan, p.CutoverPlanSha256);
    }

    private sealed class TargetSession : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection; private readonly string _configured; private readonly CutoverPlanArtifact _parent; private long _key; private bool _locked;
        private TargetSession(NpgsqlConnection connection, string configured, CutoverPlanArtifact parent) => (_connection, _configured, _parent) = (connection, configured, parent);
        internal NpgsqlConnection Connection => _connection;
        internal static async Task<TargetSession> OpenAsync(string cs, string configured, CutoverPlanArtifact parent, CancellationToken ct) { var c = new NpgsqlConnection(cs); try { await c.OpenAsync(ct); return new(c, configured, parent); } catch { await c.DisposeAsync(); throw; } }
        internal async Task AcquireAsync(CancellationToken ct)
        {
            await using var command = new NpgsqlCommand("SELECT pg_catalog.hashtextextended(@name,0),pg_catalog.pg_try_advisory_lock(pg_catalog.hashtextextended(@name,0));", _connection); command.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || !reader.GetBoolean(1)) throw new LegacyMigrationException("CutoverBusy", "Another cutover session owns the target lock.");
            _key = reader.GetInt64(0); _locked = true;
        }
        internal async Task RequireParentAsync(CutoverPlanArtifact parent, bool rollback, CancellationToken ct)
        {
            if (!await HoldsLockAsync(ct)) throw new LegacyMigrationException("CutoverLockLost", "The guild cutover session no longer owns the target lock.");
            TargetParentSnapshot snapshot = await ReadAsync(ct);
            if (!snapshot.IsFrozen(parent) && !(rollback && snapshot.State == "Legacy" && snapshot.Manifest is null && snapshot.MarkerCount == 0 && snapshot.Phase == "RecoveryRequired" && snapshot.Matches(parent))) throw new LegacyMigrationException(rollback ? "RollbackDenied" : "CutoverConflict", "The parent player operation is not an exact frozen cutover.");
        }
        internal async Task<TargetParentSnapshot> ReadAsync(CancellationToken ct)
        {
            await VerifyAsync(ct);
            await using NpgsqlTransaction tx = await _connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            string state; string? manifest; long markers; Guid id; string phase; string identity; string batch; string plan;
            await using (var command = new NpgsqlCommand("SELECT state,source_manifest_sha256 FROM trade_proof.progress_cutover_state WHERE id=1;", _connection, tx)) { await using NpgsqlDataReader r = await command.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) throw new LegacyMigrationException("TargetStateMissing", "The canonical target state is missing."); state = r.GetString(0); manifest = r.IsDBNull(1) ? null : r.GetString(1); }
            await using (var command = new NpgsqlCommand("SELECT COUNT(*) FROM trade_proof.legacy_player_import;", _connection, tx)) markers = (long)(await command.ExecuteScalarAsync(ct))!;
            await using (var command = new NpgsqlCommand("SELECT operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256 FROM trade_proof.progress_cutover_operation WHERE id=1;", _connection, tx)) { await using NpgsqlDataReader r = await command.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) throw new LegacyMigrationException("RollbackDenied", "The parent player operation is missing."); id = r.GetGuid(0); phase = r.GetString(1); identity = r.GetString(2); batch = r.GetString(3); plan = r.GetString(4); }
            await tx.RollbackAsync(ct); return new(state, manifest, markers, id, phase, identity, batch, plan, 1);
        }
        internal async Task<TargetParentSnapshot> ReadStatusAsync(CancellationToken ct)
        {
            // Status must establish identity, exact schema revision, and the
            // parent snapshot from one read-only MVCC view.  Mutation paths
            // deliberately retain their strict V1 VerifyAsync precondition.
            await using NpgsqlTransaction tx = await _connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY;", _connection, tx)) await readOnly.ExecuteNonQueryAsync(ct);
            await using (var user = new NpgsqlCommand("SELECT current_user;", _connection, tx))
            {
                string currentUser = (string)(await user.ExecuteScalarAsync(ct))!;
                if (!Same(SourceIdentity.ForPostgresResolved(_configured, currentUser, "trade_proof"), _parent.TargetIdentitySha256))
                    throw new LegacyMigrationException("TargetIdentityConflict", "The target identity differs from the reviewed parent artifact.");
            }
            int version;
            await using (var schema = new NpgsqlCommand("SELECT schema_version FROM trade_proof.progress_schema_state WHERE id=1;", _connection, tx))
            {
                object? value = await schema.ExecuteScalarAsync(ct);
                if (value is not int schemaVersion) throw new LegacyMigrationException("TargetSchemaMismatch", "The target schema version is missing.");
                version = schemaVersion;
            }
            ProgressSchemaDescriptor descriptor = version switch
            {
                1 => ProgressCanonicalSchema.V1,
                2 => ProgressCanonicalSchema.V2,
                3 => ProgressCanonicalSchema.V3,
                _ => throw new LegacyMigrationException("TargetSchemaMismatch", "The target schema version is unsupported.")
            };
            if (!await ProgressSchemaInspector.ValidateAsync(_connection, tx, descriptor, ct))
                throw new LegacyMigrationException("TargetSchemaMismatch", "The target schema is not an exact supported canonical revision.");
            string state; string? manifest; long markers; Guid id; string phase; string identity; string batch; string plan;
            await using (var command = new NpgsqlCommand("SELECT state,source_manifest_sha256 FROM trade_proof.progress_cutover_state WHERE id=1;", _connection, tx)) { await using NpgsqlDataReader r = await command.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) throw new LegacyMigrationException("TargetStateMissing", "The canonical target state is missing."); state = r.GetString(0); manifest = r.IsDBNull(1) ? null : r.GetString(1); }
            await using (var command = new NpgsqlCommand("SELECT COUNT(*) FROM trade_proof.legacy_player_import;", _connection, tx)) markers = (long)(await command.ExecuteScalarAsync(ct))!;
            await using (var command = new NpgsqlCommand("SELECT operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256 FROM trade_proof.progress_cutover_operation WHERE id=1;", _connection, tx)) { await using NpgsqlDataReader r = await command.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) throw new LegacyMigrationException("RollbackDenied", "The parent player operation is missing."); id = r.GetGuid(0); phase = r.GetString(1); identity = r.GetString(2); batch = r.GetString(3); plan = r.GetString(4); }
            await tx.RollbackAsync(ct);
            return new(state, manifest, markers, id, phase, identity, batch, plan, version);
        }
        private async Task VerifyAsync(CancellationToken ct)
        {
            await using NpgsqlTransaction tx = await _connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await using var command = new NpgsqlCommand("SELECT current_user;", _connection, tx); string user = (string)(await command.ExecuteScalarAsync(ct))!;
            if (!Same(SourceIdentity.ForPostgresResolved(_configured, user, "trade_proof"), _parent.TargetIdentitySha256)) throw new LegacyMigrationException("TargetIdentityConflict", "The target identity differs from the reviewed parent artifact.");
            if (!await ProgressSchemaInspector.ValidateAsync(_connection, tx, ct)) throw new LegacyMigrationException("TargetSchemaMismatch", "The target is not strict canonical V1.");
            await tx.RollbackAsync(ct);
        }
        private async Task<bool> HoldsLockAsync(CancellationToken ct)
        {
            if (!_locked) return false; ulong bits = unchecked((ulong)_key); long high = (long)(bits >> 32); long low = (long)(bits & uint.MaxValue);
            await using var command = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_locks WHERE locktype='advisory' AND pid=pg_catalog.pg_backend_pid() AND granted AND classid=@high::oid AND objid=@low::oid AND objsubid=1);", _connection); command.Parameters.AddWithValue("high", high); command.Parameters.AddWithValue("low", low); return await command.ExecuteScalarAsync(ct) is true;
        }
        public async ValueTask DisposeAsync() { if (_locked) try { await using var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(@key);", _connection); command.Parameters.AddWithValue("key", _key); await command.ExecuteScalarAsync(); } catch { } await _connection.DisposeAsync(); }
    }
}
