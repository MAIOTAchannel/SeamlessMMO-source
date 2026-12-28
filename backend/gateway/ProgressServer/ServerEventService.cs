using System.Security.Cryptography;
using System.Text.Json;
using GatewayServer;
using Npgsql;
using Seamless.Progression;

namespace Seamless.Progress;

/// <summary>Commits a placement-bound event and every affected progress domain together.</summary>
internal sealed class ServerEventService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;
    private readonly RewardCatalog _rewards;
    private readonly ItemCatalog _items;
    private readonly string _catalogFingerprint;
    private readonly PlayerProgressStore _players;
    private readonly NormalProgressService _normal;
    private readonly ItemAcquisitionAudit? _itemAudit;

    internal ServerEventService(ProgressDatabase database, UserCommandDispatcher dispatcher,
        RewardCatalog rewards, ItemCatalog items, QuestCatalog quests, SkillCatalog skills, ItemAcquisitionAudit? itemAudit = null)
    {
        (_database, _dispatcher, _rewards, _items) = (database, dispatcher, rewards, items);
        _itemAudit = itemAudit;
        _catalogFingerprint = ProgressCatalogBundleFingerprint.Create(items, quests, skills);
        _players = new PlayerProgressStore(quests, skills, items);
        _normal = new NormalProgressService(database, dispatcher, items, quests, skills);
        foreach (KillRewardDefinition reward in rewards.Definitions)
            if (reward.HasDrop && (!items.TryGet(reward.DropItemId, out ItemDefinition item) ||
                item.DefinitionVersion != reward.DropDefinitionVersion || item.MaxStack != reward.DropMaxStack))
                throw new InvalidOperationException("Reward and item catalogs disagree.");
    }

    // The caller supplies the Zone identity asserted by an authenticated, trusted Gateway.
    // An unauthenticated HTTP header is never sufficient authority for this argument.
    internal async Task<ProgressServerEventResponse> ExecuteAsync(ProgressServerEventEnvelope request,
        string authenticatedZoneId, CancellationToken ct)
    {
        // DTOs are mutable: freeze before queueing and hashing.
        if (request is null) return Fail("InvalidInput", null);
        ProgressServerEventEnvelope frozen = new()
        {
            ProtocolVersion = request.ProtocolVersion, EventId = NormalizeGuid(request.EventId), EventKind = request.EventKind,
            UserId = request.UserId, SessionEpoch = request.SessionEpoch, PlacementId = request.PlacementId,
            EventSequence = request.EventSequence, ZoneId = request.ZoneId, TransferId = request.EventKind == "ZoneVisited" ? NormalizeGuid(request.TransferId) : request.TransferId, EnemyId = request.EnemyId,
        };
        frozen.PlacementId = NormalizeGuid(request.PlacementId);
        if (!Valid(frozen) || !InputRules.IsUserId(authenticatedZoneId))
            return Fail("InvalidInput", frozen.EventId);
        if (!string.Equals(frozen.ZoneId, authenticatedZoneId, StringComparison.Ordinal))
            return Fail("ZoneIdentityMismatch", frozen.EventId);
        return await _dispatcher.RunAsync(frozen.UserId, "ServerEvent", token => ExecuteInDatabaseAsync(frozen, token), ct)
            ?? Fail("Busy", frozen.EventId);
    }

    /// <summary>Runs the existing event transaction with an exact lifecycle claim check under its established locks.</summary>
    internal Task<ProgressServerEventResponse> ExecuteRecoveredAsync(ProgressServerEventEnvelope request,
        LifecycleRecoveryRecoveredService.EventTransactionAuthority authority,
        CancellationToken ct) => ExecuteInDatabaseAsync(request, ct, authority);

    private async Task<ProgressServerEventResponse> ExecuteInDatabaseAsync(ProgressServerEventEnvelope request, CancellationToken ct,
        LifecycleRecoveryRecoveredService.EventTransactionAuthority? recoveredAuthority = null)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await _database.EnsureCurrentGenerationAsync(c, t, ct);
            // Global event identity precedes the shared user lock in both protocol versions.
            await ExecuteAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@k,0));", ct,
                ("k", "progress-event:" + Guid.Parse(request.EventId).ToString("D")));
            await ExecuteAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@k,0));", ct, ("k", "trade-user:" + request.UserId));
            if (recoveredAuthority is not null && !await recoveredAuthority.AuthorizeAsync(c, t, ct))
                return Fail("Unavailable", request.EventId);
            string hash = InputHash(request);
            ProgressServerEventResponse? replay = null;
            await using (NpgsqlCommand result = new("SELECT user_id,input_hash,outcome,event_kind,response_kind,response_version,placement_id,event_sequence,payload::text FROM trade_proof.reward_event_result WHERE event_id=@id FOR UPDATE;", c, t))
            {
                result.Parameters.AddWithValue("id", Guid.Parse(request.EventId));
                await using NpgsqlDataReader reader = await result.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    if (reader.GetString(1) != hash)
                        return Fail("IdempotencyConflict", request.EventId);
                    if (reader.GetString(0) != request.UserId || reader.GetString(3) != request.EventKind ||
                        reader.GetString(4) != nameof(ProgressServerEventResponse) || reader.GetInt32(5) != 2 ||
                        reader.IsDBNull(6) || reader.GetGuid(6) != Guid.Parse(request.PlacementId) || reader.IsDBNull(7) || reader.GetInt64(7) != request.EventSequence)
                    {
                        _database.MarkSchemaInvalid();
                        return Fail("Unavailable", request.EventId);
                    }
                    replay = StoredProgressResult.Read<ProgressServerEventResponse>(reader.GetString(8), _database, r => reader.GetString(2) == r.Outcome &&
                        r.Recorded && r.EventId == request.EventId && r.ProgressRevision >= 0 && IsResponseShapeValid(r, request));
                }
            }
            if (replay is not null)
            {
                if (recoveredAuthority is not null && !await recoveredAuthority.AuthorizeAsync(c, t, ct))
                    return Fail("Unavailable", request.EventId);
                return replay;
            }
            if (!entered || _database.Mode != ProgressRuntimeMode.Canonical || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) return Fail("Unavailable", request.EventId);
            long? revision = await ScalarLongAsync(c, t, "SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u FOR UPDATE;", ct, ("u", request.UserId));
            if (!revision.HasValue) return Fail("PlayerNotRegistered", request.EventId);
            if (await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.reward_event_result WHERE user_id=@u AND placement_id=@p AND event_sequence=@s;", ct,
                    ("u", request.UserId), ("p", Guid.Parse(request.PlacementId)), ("s", request.EventSequence)))
                return Fail("IdempotencyConflict", request.EventId);

            string? invalidPlacement = "PlacementNotRegistered";
            string zoneName = string.Empty;
            await using (NpgsqlCommand placement = new("SELECT session_epoch,zone_id,state,final_event_sequence,zone_name FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p FOR UPDATE;", c, t))
            {
                placement.Parameters.AddWithValue("u", request.UserId);
                placement.Parameters.AddWithValue("p", Guid.Parse(request.PlacementId));
                await using NpgsqlDataReader r = await placement.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    zoneName = r.GetString(4);
                    invalidPlacement = r.GetInt64(0) != request.SessionEpoch || r.GetString(1) != request.ZoneId
                        ? "PlacementMismatch"
                        : r.GetString(2) == "Active" || r.GetString(2) == "Closed" && !r.IsDBNull(3) && request.EventSequence <= r.GetInt64(3)
                            ? null : "PlacementInactive";
                }
            }
            if (invalidPlacement is not null)
                return await RecordAsync(c, t, request, hash, new() { Outcome = invalidPlacement, ProgressRevision = revision.Value }, recoveredAuthority, ct);

            // Full snapshot validation also checks wallet, inventory/equipment and UUID integrity.
            PlayerSnapshot before = await _normal.LoadSnapshotAsync(c, t, request.UserId, ct);
            PlayerProgressAggregate? aggregate = await _players.LoadAsync(c, t, request.UserId, ct);
            if (aggregate is null)
            {
                _database.MarkCatalogInvalid();
                throw new NpgsqlException("Invalid canonical progress.");
            }
            CanonicalOperationResult applied;
            Drop? drop = null;
            if (request.EventKind == "EnemyKilled")
            {
                if (!_rewards.TryGet(request.EnemyId, out KillRewardDefinition reward))
                    return await RecordAsync(c, t, request, hash, new() { Outcome = "UnknownEnemy", ProgressRevision = revision.Value }, recoveredAuthority, ct);
                drop = PlanDrop(before.Inventory, reward);
                _items.TryGet(reward.DropItemId, out ItemDefinition definition);
                applied = aggregate.ApplyEnemyKilled(request.EnemyId, reward.Experience, drop is null ? null : definition);
            }
            else applied = aggregate.ApplyZoneVisited(zoneName);
            if (!applied.Changed && applied.Outcome == "LimitReached")
                return await RecordAsync(c, t, request, hash, new() { Outcome = "LimitReached", ProgressRevision = revision.Value }, recoveredAuthority, ct);
            if (applied.Changed && revision == long.MaxValue)
                return await RecordAsync(c, t, request, hash, new() { Outcome = "LimitReached", ProgressRevision = revision.Value }, recoveredAuthority, ct);
            if (applied.Changed)
            {
                if (!await ProgressInvalidationService.HasCapacityAsync(c, t, request.UserId, ct))
                    return Fail("OutboxBackpressure", request.EventId);
                await _players.SaveAsync(c, t, request.UserId, aggregate, ct);
                if (drop is not null)
                    await ExecuteAsync(c, t, drop.Existing
                        ? "UPDATE trade_proof.inventory_stack SET quantity=@q WHERE user_id=@u AND stack_id=@id;"
                        : "INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@id,@u,@slot,@item,@v,@q);", ct,
                        ("id", drop.Id), ("u", request.UserId), ("slot", drop.Slot), ("item", drop.ItemId), ("v", drop.Version), ("q", drop.Quantity));
                await ExecuteAsync(c, t, "UPDATE trade_proof.player_root SET progress_revision=progress_revision+1 WHERE user_id=@u;", ct, ("u", request.UserId));
                await ProgressInvalidationService.EnqueueAsync(c, t, request.UserId, revision.Value + 1,
                    request.EventKind, Guid.Parse(request.EventId), ct);
            }
            IReadOnlyList<ItemAcquisitionAudit.Acquisition>? acquired = CommittedDropAcquisition(applied.Changed, drop?.ItemId, drop?.Version ?? 0);
            return await RecordAsync(c, t, request, hash, new()
            {
                Outcome = applied.Outcome,
                ProgressRevision = revision.Value + (applied.Changed ? 1 : 0),
                ChangedDomains = applied.Changed && drop is not null ? applied.ChangedDomains.Append("Inventory").Order(StringComparer.Ordinal).ToArray() : applied.ChangedDomains,
                Player = applied.Outcome == "LimitReached" ? null : applied.Changed ? await _normal.LoadSnapshotAsync(c, t, request.UserId, ct) : before,
            }, recoveredAuthority, ct, acquired is not null && _itemAudit is not null
                ? () => _itemAudit.WriteServerEvent(request.UserId, Guid.Parse(request.EventId), request.EventSequence, revision.Value + 1, acquired)
                : null);
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ServerEvent);
            return Fail("Unavailable", request.EventId);
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ServerEvent);
            return Fail("Unavailable", request.EventId);
        }
        catch (JsonException)
        {
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ServerEvent);
            return Fail("Unavailable", request.EventId);
        }
    }

    private static async Task<ProgressServerEventResponse> RecordAsync(NpgsqlConnection c, NpgsqlTransaction t,
        ProgressServerEventEnvelope request, string hash, ProgressServerEventResponse response,
        LifecycleRecoveryRecoveredService.EventTransactionAuthority? recoveredAuthority, CancellationToken ct, Action? onCommitted = null)
    {
        response.EventId = request.EventId;
        response.Recorded = true;
        await ExecuteAsync(c, t, "INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,event_kind,response_kind,response_version,placement_id,event_sequence) VALUES(@id,@u,@h,@o,CAST(@payload AS jsonb),@kind,@response,2,@p,@s);", ct,
            ("id", Guid.Parse(request.EventId)), ("u", request.UserId), ("h", hash), ("o", response.Outcome),
            ("payload", JsonSerializer.Serialize(response)), ("kind", request.EventKind), ("response", nameof(ProgressServerEventResponse)),
            ("p", Guid.Parse(request.PlacementId)), ("s", request.EventSequence));
        if (recoveredAuthority is not null && !await recoveredAuthority.AuthorizeForCommitAsync(c, t, ct))
        {
            await t.RollbackAsync(ct);
            return Fail("Unavailable", request.EventId);
        }
        await t.CommitAsync(ct);
        onCommitted?.Invoke();
        return response;
    }

    // A planned drop is written to inventory only inside the applied.Changed branch. Report an acquisition
    // only in that case so an unchanged result never logs an item that is not in the inventory.
    internal static IReadOnlyList<ItemAcquisitionAudit.Acquisition>? CommittedDropAcquisition(bool changed, string? dropItemId, int dropVersion) =>
        changed && dropItemId is not null ? [new(dropItemId, dropVersion, 1)] : null;

    private static Drop? PlanDrop(ProgressInventoryStack[] stacks, KillRewardDefinition reward)
    {
        if (!reward.HasDrop) return null;
        ProgressInventoryStack? existing = stacks.FirstOrDefault(s => s.ItemId == reward.DropItemId && s.DefinitionVersion == reward.DropDefinitionVersion && s.Quantity < reward.DropMaxStack);
        if (existing is not null) return new(Guid.Parse(existing.StackId), existing.Slot, existing.ItemId, existing.DefinitionVersion, existing.Quantity + 1, true);
        int slot = Enumerable.Range(0, ProgressOptions.InventorySlots).FirstOrDefault(n => stacks.All(s => s.Slot != n), -1);
        return slot < 0 ? null : new(Guid.NewGuid(), slot, reward.DropItemId, reward.DropDefinitionVersion, 1, false);
    }

    private static bool Valid(ProgressServerEventEnvelope? r) => r is not null && r.ProtocolVersion == 2 &&
        Guid.TryParse(r.EventId, out _) && Guid.TryParse(r.PlacementId, out _) && InputRules.IsUserId(r.UserId) &&
        InputRules.IsUserId(r.ZoneId) && r.SessionEpoch > 0 && r.EventSequence > 0 &&
        (r.EventKind == "EnemyKilled" && InputRules.IsUserId(r.EnemyId) && r.TransferId == string.Empty ||
         r.EventKind == "ZoneVisited" && Guid.TryParse(r.TransferId, out Guid transfer) && transfer == Guid.Parse(r.EventId) && r.EnemyId == string.Empty);

    private static string InputHash(ProgressServerEventEnvelope r) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { Domain = "progress-server-event-v2", r.ProtocolVersion, r.EventKind,
            r.UserId, r.SessionEpoch, PlacementId = Guid.Parse(r.PlacementId).ToString("D"), r.EventSequence,
            r.ZoneId, TransferId = r.EventKind == "ZoneVisited" ? Guid.Parse(r.TransferId).ToString("D") : string.Empty, r.EnemyId })));
    private static string NormalizeGuid(string value) => Guid.TryParse(value, out Guid parsed) ? parsed.ToString("D") : value;
    private static ProgressServerEventResponse Fail(string outcome, string? eventId) => new() { Outcome = outcome, EventId = eventId ?? string.Empty };
    private bool IsResponseShapeValid(ProgressServerEventResponse response, ProgressServerEventEnvelope request)
    {
        bool playerRequired = response.Outcome is "Ok" or "NoChange";
        bool allowed = request.EventKind == "EnemyKilled"
            ? response.Outcome is "Ok" or "UnknownEnemy" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive"
            : response.Outcome is "Ok" or "NoChange" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive";
        if (!allowed || response.ChangedDomains is null || playerRequired != (response.Player is not null) || !HasExpectedChangedDomains(response, request)) return false;
        return response.Player is null || response.Player.UserId == request.UserId && response.Player.ProgressRevision == response.ProgressRevision &&
            response.Player.CatalogVersion == _items.CatalogVersion && response.Player.CatalogFingerprint == _catalogFingerprint;
    }
    private bool HasExpectedChangedDomains(ProgressServerEventResponse response, ProgressServerEventEnvelope request)
    {
        if (response.Outcome != "Ok") return response.ChangedDomains.Length == 0;
        if (request.EventKind == "ZoneVisited") return response.ChangedDomains.SequenceEqual(["Quest"]);
        if (!_rewards.TryGet(request.EnemyId, out KillRewardDefinition reward)) return false;
        string[] domains = response.ChangedDomains;
        if (domains.Length == 0 || domains.Distinct(StringComparer.Ordinal).Count() != domains.Length ||
            !domains.SequenceEqual(domains.Order(StringComparer.Ordinal)) || !domains.Contains("Compendium", StringComparer.Ordinal) ||
            domains.Any(domain => domain is not ("Compendium" or "Inventory" or "Quest" or "Status"))) return false;
        return reward.Experience > 0 ? domains.Contains("Status", StringComparer.Ordinal) : !domains.Contains("Status", StringComparer.Ordinal);
    }
    private static async Task<long?> ScalarLongAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using NpgsqlCommand q = Command(c, t, sql, values);
        object? value = await q.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : value is long result ? result : throw new InvalidCastException("Expected a bigint canonical column.");
    }
    private static async Task<bool> ExistsAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using NpgsqlCommand q = Command(c, t, sql, values);
        return await q.ExecuteScalarAsync(ct) is not null and not DBNull;
    }
    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using NpgsqlCommand q = Command(c, t, sql, values);
        await q.ExecuteNonQueryAsync(ct);
    }
    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction t, string sql, (string Name, object Value)[] values)
    {
        NpgsqlCommand q = new(sql, c, t);
        foreach (var value in values) q.Parameters.AddWithValue(value.Name, value.Value);
        return q;
    }
    private sealed record Drop(Guid Id, int Slot, string ItemId, int Version, long Quantity, bool Existing);
}
