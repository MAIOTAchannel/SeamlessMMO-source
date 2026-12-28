using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Npgsql;
using Seamless.Progression;

namespace Seamless.Progress;

/// <summary>
/// Applies one server-authored kill reward to the same canonical asset rows used by trading.
/// A recorded response is returned only after its PostgreSQL transaction commits.
/// </summary>
internal sealed class KillRewardService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;
    private readonly RewardCatalog _catalog;
    private readonly GatewayServer.ItemCatalog? _items;
    private readonly bool _isolatedProofMode;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    internal KillRewardService(ProgressDatabase database, UserCommandDispatcher dispatcher, RewardCatalog catalog,
        GatewayServer.ItemCatalog? items = null, bool isolatedProofMode = false)
    {
        _database = database;
        _dispatcher = dispatcher;
        _catalog = catalog;
        _items = items;
        _isolatedProofMode = isolatedProofMode;
    }

    internal async Task<KillRewardResponse> ExecuteAsync(KillRewardRequest request, CancellationToken cancellationToken)
    {
        if (request is null) return Fail("InvalidInput", null, "The reward request is invalid.");
        request = new KillRewardRequest
        {
            ProtocolVersion = request.ProtocolVersion, EventId = NormalizeGuid(request.EventId), UserId = request.UserId,
            SessionEpoch = request.SessionEpoch, EnemyId = request.EnemyId,
        };
        if (!InputRules.IsKillReward(request)) return Fail("InvalidInput", request.EventId, "The reward request is invalid.");
        KillRewardResponse? response = await _dispatcher.RunAsync(request.UserId, "KillReward",
            ct => ExecuteInDatabaseAsync(request, ct), cancellationToken);
        return response ?? Fail("Busy", request.EventId, "The per-user queue is full; retry the same event.");
    }

    private async Task<KillRewardResponse> ExecuteInDatabaseAsync(KillRewardRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await using NpgsqlConnection connection = await _database.OpenConnectionAsync(cancellationToken);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(connection, transaction, cancellationToken);
            await LockGenerationAsync(connection, transaction, cancellationToken);
            await ExecuteSqlAsync(connection, transaction,
                "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", cancellationToken,
                ("key", "progress-event:" + Guid.Parse(request.EventId).ToString("D")));
            await ExecuteSqlAsync(connection, transaction,
                "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", cancellationToken,
                ("key", "trade-user:" + request.UserId));

            string inputHash = InputHash(request);
            StoredResult? stored = await LoadResultAsync(connection, transaction, request.EventId, cancellationToken);
            if (stored is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                if (!string.Equals(stored.InputHash, inputHash, StringComparison.Ordinal))
                    return Fail("IdempotencyConflict", request.EventId, "The event ID was already used with different input.");
                if (stored.UserId != request.UserId || stored.EventKind != "EnemyKilled" || stored.ResponseKind != nameof(KillRewardResponse) || stored.ResponseVersion != 1)
                {
                    _database.MarkSchemaInvalid();
                    return Fail("Unavailable", request.EventId, "The stored result is unavailable.");
                }
                return Deserialize(stored, request);
            }

            if (!entered || !await ProgressRuntimeGate.AllowsAsync(_database, connection, transaction, cancellationToken))
                return Fail("Unavailable", request.EventId, "Progress runtime is unavailable.");
            if (!_isolatedProofMode || _database.Mode != ProgressRuntimeMode.IsolatedProof)
                return Fail("LegacyProtocolDisabled", request.EventId, "New version 1 rewards require isolated proof mode.");

            Root? root = await LockRootAsync(connection, transaction, request.UserId, cancellationToken);
            if (root is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Fail("PlayerNotRegistered", request.EventId, "The player has no canonical Progress record.");
            }
            if (root.SessionEpoch != request.SessionEpoch)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Fail("SessionExpired", request.EventId, "The session has been superseded.");
            }
            if (!_catalog.TryGet(request.EnemyId, out KillRewardDefinition reward))
            {
                await transaction.RollbackAsync(cancellationToken);
                return Fail("UnknownEnemy", request.EventId, "The authoritative reward catalog has no matching enemy.");
            }
            if (root.ProgressRevision == long.MaxValue)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Fail("LimitReached", request.EventId, "The progress revision limit was reached.");
            }

            StatusRow status = await LockStatusAsync(connection, transaction, request.UserId, cancellationToken);
            if (_items is not null)
                await CatalogStateValidation.RequireUserAsync(_database, connection, transaction, _items, request.UserId, cancellationToken);
            int killCount = await LockKillCountAsync(connection, transaction, request.UserId, request.EnemyId, cancellationToken);
            if (status.Experience > ProgressOptions.MaxStoredExperience - reward.Experience ||
                killCount >= ProgressOptions.MaxEnemyKillCount)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Fail("LimitReached", request.EventId, "A progress value reached its supported limit.");
            }

            long experience = checked(status.Experience + reward.Experience);
            int level = status.Level;
            int points = status.UnspentSkillPoints;
            while (experience >= RequiredExperienceFor(level))
            {
                experience -= RequiredExperienceFor(level);
                level = checked(level + 1);
                points = checked(points + 1);
                if (level > 1_000_000 || points > 1_000_000)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return Fail("LimitReached", request.EventId, "The status limit was reached.");
                }
            }

            List<StackRow> stacks = await LoadStacksForUpdateAsync(connection, transaction, request.UserId, cancellationToken);
            bool dropGranted = TryGrant(stacks, reward);
            long revision = checked(root.ProgressRevision + 1);
            killCount = checked(killCount + 1);

            await ExecuteSqlAsync(connection, transaction,
                "UPDATE trade_proof.player_status SET level=@level,experience_within_level=@xp,unspent_skill_points=@points WHERE user_id=@u; " +
                "INSERT INTO trade_proof.enemy_kill_count(user_id,enemy_id,kill_count) VALUES(@u,@enemy,1) " +
                "ON CONFLICT(user_id,enemy_id) DO UPDATE SET kill_count=@kills; " +
                "UPDATE trade_proof.player_root SET progress_revision=@revision WHERE user_id=@u;",
                cancellationToken, ("level", level), ("xp", experience), ("points", points),
                ("u", request.UserId), ("enemy", request.EnemyId), ("kills", killCount), ("revision", revision));
            if (dropGranted) await SaveStacksAsync(connection, transaction, request.UserId, stacks, cancellationToken);

            var response = new KillRewardResponse
            {
                Outcome = dropGranted ? "Applied" : "AppliedWithoutDrop",
                Recorded = true,
                EventId = request.EventId,
                ProgressRevision = revision,
                ExperienceGranted = reward.Experience,
                EnemyKillCount = killCount,
                DropItemId = reward.DropItemId,
                DropGranted = dropGranted,
                Status = new ProgressStatusSnapshot { Level = level, Experience = experience, UnspentSkillPoints = points, CharacterClass = status.CharacterClass },
                Inventory = ToContract(stacks),
            };
            string payload = JsonSerializer.Serialize(response, Json);
            await ExecuteSqlAsync(connection, transaction,
                "INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload) VALUES(@id,@u,@hash,@outcome,CAST(@payload AS jsonb));",
                cancellationToken, ("id", Guid.Parse(request.EventId)), ("u", request.UserId),
                ("hash", inputHash), ("outcome", response.Outcome), ("payload", payload));
            await transaction.CommitAsync(cancellationToken);
            return response;
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.KillReward);
            return Fail("Unavailable", request.EventId, "The result is unknown; retry the same event.");
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.KillReward);
            return Fail("Unavailable", request.EventId, "The result is unknown; retry the same event.");
        }
        catch (OverflowException)
        {
            return Fail("LimitReached", request.EventId, "A progress value reached its supported limit.");
        }
    }

    private async Task LockGenerationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await _database.EnsureCurrentGenerationAsync(connection, transaction, cancellationToken);
    }
    private NpgsqlException SchemaFailure(string message)
    {
        _database.MarkSchemaInvalid();
        return new NpgsqlException(message);
    }

    private static async Task<Root?> LockRootAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT progress_revision,session_epoch FROM trade_proof.player_root WHERE user_id=@u FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new Root(reader.GetInt64(0), reader.GetInt64(1)) : null;
    }

    private async Task<StatusRow> LockStatusAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT level,experience_within_level,unspent_skill_points,character_class FROM trade_proof.player_status WHERE user_id=@u FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw SchemaFailure("Status row is missing for the canonical player root.");
        short characterClass = reader.GetInt16(3);
        if (characterClass is < 0 or > 3) throw SchemaFailure("Character class is outside the canonical range.");
        return new StatusRow(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2), characterClass);
    }

    private static async Task<int> LockKillCountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, string enemyId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT kill_count FROM trade_proof.enemy_kill_count WHERE user_id=@u AND enemy_id=@enemy FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", userId); command.Parameters.AddWithValue("enemy", enemyId);
        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0 : result is int value ? value : throw new InvalidCastException("Expected an integer canonical column.");
    }

    private static async Task<List<StackRow>> LoadStacksForUpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        var result = new List<StackRow>();
        await using NpgsqlCommand command = new("SELECT stack_id,slot_no,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE user_id=@u ORDER BY slot_no FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new StackRow(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3), reader.GetInt64(4)));
        return result;
    }

    private static bool TryGrant(List<StackRow> stacks, KillRewardDefinition reward)
    {
        if (!reward.HasDrop) return false;
        StackRow? existing = stacks.FirstOrDefault(stack => stack.ItemId == reward.DropItemId && stack.DefinitionVersion == reward.DropDefinitionVersion && stack.Quantity < reward.DropMaxStack);
        if (existing is not null)
        {
            existing.Quantity = checked(existing.Quantity + 1);
            return true;
        }
        int slot = Enumerable.Range(0, ProgressOptions.InventorySlots).FirstOrDefault(index => stacks.All(stack => stack.Slot != index), -1);
        if (slot < 0) return false;
        stacks.Add(new StackRow(Guid.NewGuid(), slot, reward.DropItemId, reward.DropDefinitionVersion, 1));
        return true;
    }

    private static async Task SaveStacksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, IEnumerable<StackRow> stacks, CancellationToken cancellationToken)
    {
        await ExecuteSqlAsync(connection, transaction, "DELETE FROM trade_proof.inventory_stack WHERE user_id=@u;", cancellationToken, ("u", userId));
        foreach (StackRow stack in stacks)
            await ExecuteSqlAsync(connection, transaction, "INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@id,@u,@slot,@item,@version,@quantity);", cancellationToken,
                ("id", stack.Id), ("u", userId), ("slot", stack.Slot), ("item", stack.ItemId), ("version", stack.DefinitionVersion), ("quantity", stack.Quantity));
    }

    private static ProgressInventoryStack[] ToContract(IEnumerable<StackRow> stacks) => stacks.OrderBy(stack => stack.Slot).Select(stack => new ProgressInventoryStack
    {
        StackId = stack.Id.ToString(), Slot = stack.Slot, ItemId = stack.ItemId,
        DefinitionVersion = stack.DefinitionVersion, Quantity = stack.Quantity,
    }).ToArray();

    private static async Task<StoredResult?> LoadResultAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string eventId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT user_id,input_hash,outcome,payload::text,event_kind,response_kind,response_version FROM trade_proof.reward_event_result WHERE event_id=@id FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("id", Guid.Parse(eventId));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new StoredResult(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6)) : null;
    }

    private static string InputHash(KillRewardRequest request)
    {
        using var canonical = new MemoryStream();
        Span<byte> number = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt32BigEndian(number[..sizeof(int)], request.ProtocolVersion);
        canonical.Write(number[..sizeof(int)]);
        WriteLengthPrefixed(canonical, request.UserId, number);
        BinaryPrimitives.WriteInt64BigEndian(number, request.SessionEpoch);
        canonical.Write(number);
        WriteLengthPrefixed(canonical, request.EnemyId, number);
        return Convert.ToHexString(SHA256.HashData(canonical.ToArray())).ToLowerInvariant();
    }

    private static void WriteLengthPrefixed(Stream destination, string value, Span<byte> buffer)
    {
        byte[] encoded = Encoding.UTF8.GetBytes(value);
        BinaryPrimitives.WriteInt32BigEndian(buffer[..sizeof(int)], encoded.Length);
        destination.Write(buffer[..sizeof(int)]);
        destination.Write(encoded);
    }

    private static string NormalizeGuid(string value) => Guid.TryParse(value, out Guid parsed) ? parsed.ToString("D") : value;

    private KillRewardResponse Deserialize(StoredResult stored, KillRewardRequest request)
        => StoredProgressResult.Read<KillRewardResponse>(stored.Payload, _database, r => _catalog.TryGet(request.EnemyId, out KillRewardDefinition reward) && stored.Outcome == r.Outcome && r.Recorded &&
            r.Outcome is "Applied" or "AppliedWithoutDrop" && r.EventId == request.EventId && r.ProgressRevision > 0 && r.ExperienceGranted >= 0 &&
            r.ExperienceGranted == reward.Experience && r.DropItemId == reward.DropItemId && r.DropGranted == (r.Outcome == "Applied") &&
            r.EnemyKillCount > 0 && r.Status is { Level: > 0, Experience: >= 0, UnspentSkillPoints: >= 0, CharacterClass: >= 0 and <= 3 } && r.Inventory is not null, Json);

    private static KillRewardResponse Fail(string outcome, string? eventId, string message) => new()
    {
        Outcome = outcome, EventId = eventId ?? string.Empty, Message = message,
    };

    private static long RequiredExperienceFor(int level) => checked(100L * level);

    private static async Task ExecuteSqlAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record Root(long ProgressRevision, long SessionEpoch);
    private sealed record StatusRow(int Level, long Experience, int UnspentSkillPoints, int CharacterClass);
    private sealed record StoredResult(string UserId, string InputHash, string Outcome, string Payload, string EventKind, string ResponseKind, int ResponseVersion);
    private sealed class StackRow(Guid id, int slot, string itemId, int definitionVersion, long quantity)
    {
        internal Guid Id { get; } = id;
        internal int Slot { get; } = slot;
        internal string ItemId { get; } = itemId;
        internal int DefinitionVersion { get; } = definitionVersion;
        internal long Quantity { get; set; } = quantity;
    }
}
