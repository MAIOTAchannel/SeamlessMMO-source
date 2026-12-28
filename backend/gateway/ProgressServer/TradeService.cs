using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Seamless.Trading;
using GatewayServer;

namespace Seamless.Progress;

internal sealed class TradeService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;
    private readonly ItemCatalog _catalog;
    private readonly SkillCatalog _skills;
    internal TradeService(ProgressDatabase database, UserCommandDispatcher dispatcher, ItemCatalog? catalog = null, SkillCatalog? skillCatalog = null)
    { _database = database; _dispatcher = dispatcher; _catalog = catalog ?? TestProofCatalog; _skills = skillCatalog ?? SkillCatalog.Empty; }
    // Existing isolated trade-proof tests construct the service directly. Production always injects
    // the shipped catalog; this fixture keeps those proof-only callers explicit and deterministic.
    private static ItemCatalog TestProofCatalog { get; } = CreateTestProofCatalog();
    private static ItemCatalog CreateTestProofCatalog()
    {
        const string json = "{\"startingGold\":0,\"items\":[{\"id\":\"potion_small\",\"category\":\"consumable\",\"definitionVersion\":1,\"tradable\":true,\"maxStack\":99,\"buyPrice\":0,\"sellPrice\":0},{\"id\":\"slime_jelly\",\"category\":\"material\",\"definitionVersion\":1,\"tradable\":false,\"maxStack\":20,\"buyPrice\":0,\"sellPrice\":0},{\"id\":\"archer_feather\",\"category\":\"material\",\"definitionVersion\":1,\"tradable\":false,\"maxStack\":20,\"buyPrice\":0,\"sellPrice\":0},{\"id\":\"guardian_core\",\"category\":\"material\",\"definitionVersion\":1,\"tradable\":false,\"maxStack\":10,\"buyPrice\":0,\"sellPrice\":0}]}";
        if (!ItemCatalog.TryParse(json, out ItemCatalog catalog, out string error)) throw new InvalidOperationException(error);
        return catalog;
    }

    internal async Task<SessionRegistrationResponse> RegisterSessionAsync(SessionRegistrationRequest request, CancellationToken cancellationToken)
    {
        if (_database.Mode == ProgressRuntimeMode.Canonical)
            return new() { Response = Fail("NormalSessionRequired", false, 0, 0, "Canonical sessions are registered through normal admission.") };
        if (request is null || !InputRules.IsUserId(request.UserId) || !InputRules.IsSessionId(request.SessionId))
            return new() { Response = Fail("InvalidInput", false, 0, 0, "Invalid session registration.") };
        var frozen = new SessionRegistrationRequest { UserId = request.UserId, SessionId = request.SessionId };
        try
        {
            return await _dispatcher.RunAsync(frozen.UserId, "TradeSession", ct => RegisterSessionInDatabaseAsync(frozen, ct), cancellationToken)
                ?? new() { Response = Fail("Busy", false, 0, 0, "Session registration queue is full.") };
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.SessionRegistration);
            return new() { Response = Fail("Unavailable", false, 0, 0, "Session registration is unavailable.") };
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.SessionRegistration);
            return new() { Response = Fail("Unavailable", false, 0, 0, "Session registration is unavailable.") };
        }
    }

    private async Task<SessionRegistrationResponse> RegisterSessionInDatabaseAsync(SessionRegistrationRequest request, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await ProgressRuntimeGate.TryEnterAsync(connection, transaction, cancellationToken))
            return new() { Response = Fail("Unavailable", false, 0, 0, "Cutover is in progress.") };
        await LockGenerationAsync(connection, transaction, cancellationToken);
        await ExecuteAsync(connection, transaction, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", cancellationToken, ("key", "trade-user:" + request.UserId));
        if (!await ProgressRuntimeGate.AllowsAsync(_database, connection, transaction, cancellationToken))
            return new() { Response = Fail("Unavailable", false, 0, 0, "Progress runtime is unavailable.") };
        long? known = await ScalarLongAsync(connection, transaction, "SELECT session_epoch FROM trade_proof.session_registration WHERE user_id=@u AND session_id=@s;", cancellationToken, ("u", request.UserId), ("s", request.SessionId));
        if (known.HasValue)
        {
            Root existingRoot = (await LockRootAsync(connection, transaction, request.UserId, cancellationToken))!;
            if (existingRoot.SessionEpoch != known.Value)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new SessionRegistrationResponse { Response = Fail("SessionExpired", false, 0, 0, "This session was superseded and cannot be reactivated.") };
            }
            long commandEpoch = await GetOrOpenEpochAsync(connection, transaction, request.UserId, existingRoot, cancellationToken);
            long nextSequence = await NextSequenceAsync(connection, transaction, request.UserId, commandEpoch, cancellationToken);
            TradePlayer player = await LoadPlayerAsync(connection, transaction, request.UserId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new SessionRegistrationResponse { SessionEpoch = known.Value, Response = Ok(player, commandEpoch, nextSequence) };
        }
        // This proof never imports the old JSON progress format. Refuse it explicitly so a
        // legacy Gateway snapshot cannot be mistaken for a newly seeded economic identity.
        bool proofRoot = await ExistsAsync(connection, transaction, "SELECT 1 FROM trade_proof.player_root WHERE user_id=@u;", cancellationToken, ("u", request.UserId));
        if (!proofRoot && _database.Mode == ProgressRuntimeMode.Canonical)
            return new() { Response = Fail("Unavailable", false, 0, 0, "Normal admission must create the canonical player first.") };
        if (!proofRoot && await HasLegacyProgressAsync(connection, transaction, request.UserId, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new SessionRegistrationResponse { Response = Fail("LegacyMigrationRequired", false, 0, 0, "Import legacy progress with the explicit migration tool before enabling trade proof mode.") };
        }
        int created = await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.player_root(user_id) VALUES (@u) ON CONFLICT DO NOTHING;", cancellationToken, ("u", request.UserId));
        if (created == 1)
        {
            await PlayerProgressStore.SeedNewUserDomainsAsync(connection, transaction, request.UserId, _skills, cancellationToken);
            await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.wallet(user_id,balance) VALUES (@u,100); INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES (@id,@u,0,'potion_small',1,5);", cancellationToken, ("u", request.UserId), ("id", Guid.NewGuid()));
        }
        long epoch = (await ScalarLongAsync(connection, transaction, "UPDATE trade_proof.player_root SET session_epoch=session_epoch+1 WHERE user_id=@u RETURNING session_epoch;", cancellationToken, ("u", request.UserId)))!.Value;
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES(@u,@s,@e);", cancellationToken, ("u", request.UserId), ("s", request.SessionId), ("e", epoch));
        Root newRoot = (await LockRootAsync(connection, transaction, request.UserId, cancellationToken))!;
        long newCommandEpoch = await GetOrOpenEpochAsync(connection, transaction, request.UserId, newRoot, cancellationToken);
        long newNextSequence = await NextSequenceAsync(connection, transaction, request.UserId, newCommandEpoch, cancellationToken);
        TradePlayer result = await LoadPlayerAsync(connection, transaction, request.UserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new SessionRegistrationResponse { SessionEpoch = epoch, Response = Ok(result, newCommandEpoch, newNextSequence) };
    }

    internal async Task<TradeResponse> ExecuteAsync(ProgressCommandRequest envelope, CancellationToken cancellationToken)
    {
        string? invalid = InputRules.Validate(envelope.Command);
        if (invalid is not null) return Fail(invalid, false, envelope.Command.CommandEpoch, envelope.Command.Sequence, "The command is invalid.");
        TradeResponse? response = await _dispatcher.RunAsync(envelope.UserId, envelope.Command.Operation, ct => ExecuteInDatabaseAsync(envelope, ct), cancellationToken);
        return response ?? Fail("Busy", false, envelope.Command.CommandEpoch, envelope.Command.Sequence, "The user queue or rate limit is full; retry the same command.");
    }

    private async Task<TradeResponse> ExecuteInDatabaseAsync(ProgressCommandRequest envelope, CancellationToken cancellationToken)
    {
        try
        {
            await using NpgsqlConnection connection = await _database.OpenConnectionAsync(cancellationToken);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(connection, transaction, cancellationToken);
            await LockGenerationAsync(connection, transaction, cancellationToken);
            if (!RequiresTradeScope(envelope.Command.Operation))
                await ExecuteAsync(connection, transaction, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", cancellationToken, ("key", "trade-user:" + envelope.UserId));
            PreparedScope? scope = RequiresTradeScope(envelope.Command.Operation)
                ? await PrepareTradeScopeAsync(connection, transaction, envelope.UserId, envelope.Command, cancellationToken)
                : null;
            if (RequiresTradeScope(envelope.Command.Operation) && scope is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Fail("Busy", false, envelope.Command.CommandEpoch, envelope.Command.Sequence, "Trade participants changed; retry the same command.");
            }
            Root? root = scope?.Roots[envelope.UserId] ?? await LockRootAsync(connection, transaction, envelope.UserId, cancellationToken);
            if (root is null || root.SessionEpoch != envelope.SessionEpoch)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Fail("SessionExpired", false, envelope.Command.CommandEpoch, envelope.Command.Sequence, "The session has been superseded.");
            }
            TradeResponse response = InputRules.IsMutation(envelope.Command.Operation)
                ? await ExecuteMutationAsync(connection, transaction, envelope.UserId, root, envelope.Command, entered, cancellationToken)
                : await ExecuteReadAsync(connection, transaction, envelope.UserId, root, envelope.Command, entered, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return response;
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            if (InputRules.IsMutation(envelope.Command.Operation)) _database.SaveMetrics.RecordFailure(ProgressSaveOperation.TradeCommand);
            return Fail("Unavailable", false, envelope.Command.CommandEpoch, envelope.Command.Sequence, "The result is unknown; retry the same command.");
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            if (InputRules.IsMutation(envelope.Command.Operation)) _database.SaveMetrics.RecordFailure(ProgressSaveOperation.TradeCommand);
            return Fail("Unavailable", false, envelope.Command.CommandEpoch, envelope.Command.Sequence, "The result is unknown; retry the same command.");
        }
    }

    private async Task<TradeResponse> ExecuteReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Root root, TradeRequest request, bool entered, CancellationToken cancellationToken)
    {
        if (request.Operation == "GetCommandResult")
        {
            TradeResponse recorded = await GetCommandResultAsync(connection, transaction, userId, root, request, cancellationToken);
            if (recorded.Recorded) return recorded;
        }
        if (!entered || !await ProgressRuntimeGate.AllowsAsync(_database, connection, transaction, cancellationToken))
            return Fail("Unavailable", false, request.CommandEpoch, request.Sequence, "Progress runtime is unavailable.");
        switch (request.Operation)
        {
            case "GetPlayer": return Ok(await LoadPlayerAsync(connection, transaction, userId, cancellationToken), root.CurrentCommandEpoch, await NextSequenceAsync(connection, transaction, userId, root.CurrentCommandEpoch, cancellationToken));
            case "GetOrOpenCommandEpoch":
                long epoch = await GetOrOpenEpochAsync(connection, transaction, userId, root, cancellationToken);
                return new TradeResponse { Outcome = "Ok", Recorded = false, CommandEpoch = epoch, NextSequence = await NextSequenceAsync(connection, transaction, userId, epoch, cancellationToken), Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
            case "GetCommandResult": return await GetCommandResultAsync(connection, transaction, userId, root, request, cancellationToken);
            case "ReadOutbox": return await ReadOutboxAsync(connection, transaction, userId, root, cancellationToken);
            case "AckOutbox": return await AckOutboxAsync(connection, transaction, userId, root, request.EventId, cancellationToken);
            case "GetTrade": return await GetTradeForUserAsync(connection, transaction, userId, request.TradeId, root, cancellationToken);
            case "GetActiveTrade":
                if (root.ActiveTradeId is null) return new TradeResponse { Outcome = "NoActiveTrade", CommandEpoch = root.CurrentCommandEpoch ?? 0, NextSequence = await NextSequenceAsync(connection, transaction, userId, root.CurrentCommandEpoch, cancellationToken), Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
                return await GetTradeForUserAsync(connection, transaction, userId, root.ActiveTradeId.Value.ToString(), root, cancellationToken);
            default: return Fail("InvalidInput", false, request.CommandEpoch, request.Sequence, "Unknown read operation.");
        }
    }

    private async Task<TradeResponse> ExecuteMutationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Root root, TradeRequest request, bool entered, CancellationToken cancellationToken)
    {
        if (root.CurrentCommandEpoch != request.CommandEpoch) return Fail("CommandEpochExpired", false, request.CommandEpoch, request.Sequence, "Open the current command epoch and retry.");
        Epoch? epoch = await LockEpochAsync(connection, transaction, userId, request.CommandEpoch, cancellationToken);
        if (epoch is null || epoch.Closed || await DatabaseTimeReachedAsync(connection, transaction, epoch.ExpiresAt, cancellationToken)) return Fail("CommandEpochExpired", false, request.CommandEpoch, request.Sequence, "The command epoch is closed.");
        string hash = InputHash(request);
        StoredResult? stored = await LoadResultAsync(connection, transaction, userId, request.CommandEpoch, request.Sequence, cancellationToken);
        if (stored is not null)
        {
            if (!string.Equals(stored.InputHash, hash, StringComparison.Ordinal)) return Fail("IdempotencyConflict", false, request.CommandEpoch, epoch.LastSequence + 1, "The sequence was already used with different input.");
            return DeserializeResponse(stored, userId, request.CommandEpoch, request.Sequence, request.Operation);
        }
        if (await NormalResultExistsAsync(connection, transaction, userId, request.CommandEpoch, request.Sequence, cancellationToken))
            return Fail("IdempotencyConflict", false, request.CommandEpoch, epoch.LastSequence + 1, "The sequence was already used by a normal progress command.");
        if (!entered || !await ProgressRuntimeGate.AllowsAsync(_database, connection, transaction, cancellationToken))
            return Fail("Unavailable", false, request.CommandEpoch, request.Sequence, "Progress runtime is unavailable.");
        if (request.Sequence != epoch.LastSequence + 1) return Fail("SequenceOutOfOrder", false, request.CommandEpoch, epoch.LastSequence + 1, "Use the next sequence or retry a known command.");
        if (!_dispatcher.TryAcceptMutation(userId, request.Operation)) return Fail("Busy", false, request.CommandEpoch, request.Sequence, "The user mutation rate limit is full; retry the same command.");

        TradeResponse response = request.Operation switch
        {
            "CreateTrade" => await CreateTradeAsync(connection, transaction, userId, root, request, cancellationToken),
            "UpdateOffer" => await UpdateOfferAsync(connection, transaction, userId, request, cancellationToken),
            "AcceptOffer" => await AcceptOfferAsync(connection, transaction, userId, request, cancellationToken),
            "CancelTrade" => await CancelTradeAsync(connection, transaction, userId, request, cancellationToken),
            _ => Fail("InvalidInput", false, request.CommandEpoch, request.Sequence, "Unknown mutation."),
        };
        response.Recorded = true;
        response.CommandEpoch = request.CommandEpoch;
        response.NextSequence = request.Sequence + 1;
        await ExecuteAsync(connection, transaction, "UPDATE trade_proof.command_epoch SET last_sequence=@s WHERE user_id=@u AND epoch=@e;", cancellationToken, ("s", request.Sequence), ("u", userId), ("e", request.CommandEpoch));
        await SaveResultAsync(connection, transaction, userId, request, hash, response, cancellationToken);
        return response;
    }

    private async Task<TradeResponse> CreateTradeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Root actorRoot, TradeRequest request, CancellationToken cancellationToken)
    {
        if (string.Equals(userId, request.PeerUserId, StringComparison.Ordinal)) return Fail("InvalidInput", false, 0, 0, "A trade requires two users.");
        Root? peer = await LockRootAsync(connection, transaction, request.PeerUserId, cancellationToken);
        if (peer is null) return Fail("PeerNotFound", false, 0, 0, "The other user has not registered.");
        // The actor root was locked before the peer. PostgreSQL re-lock is harmless; stable row ordering prevents two creates from deadlocking.
        await ClearExpiredActiveTradeAsync(connection, transaction, actorRoot.ActiveTradeId, cancellationToken);
        await ClearExpiredActiveTradeAsync(connection, transaction, peer.ActiveTradeId, cancellationToken);
        actorRoot = (await LockRootAsync(connection, transaction, userId, cancellationToken))!;
        peer = (await LockRootAsync(connection, transaction, request.PeerUserId, cancellationToken))!;
        if (actorRoot.ActiveTradeId is not null || peer.ActiveTradeId is not null) return Fail("ActiveTradeExists", false, 0, 0, "One of the users already has an active trade.");
        Guid id = Guid.NewGuid();
        string hash = OfferHash(0, 0, [], []);
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.trade(trade_id,user_a,user_b,state,offer_version,trade_revision,offer_hash,gold_a,gold_b,expires_at) VALUES(@id,@a,@b,'Open',0,0,@h,0,0,clock_timestamp()+interval '120 seconds'); UPDATE trade_proof.player_root SET active_trade_id=@id WHERE user_id IN (@a,@b);", cancellationToken, ("id", id), ("a", userId), ("b", request.PeerUserId), ("h", hash));
        TradeView trade = await LoadTradeAsync(connection, transaction, id, cancellationToken);
        await AddOutboxAsync(connection, transaction, trade, userId, null, cancellationToken);
        await AddOutboxAsync(connection, transaction, trade, request.PeerUserId, null, cancellationToken);
        return new TradeResponse { Outcome = "Created", Trade = trade, Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
    }

    private async Task<TradeResponse> UpdateOfferAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, TradeRequest request, CancellationToken cancellationToken)
    {
        TradeRow? trade = await LockTradeAsync(connection, transaction, Guid.Parse(request.TradeId), cancellationToken);
        if (trade is null) return Fail("NotFound", false, 0, 0, "The trade does not exist.");
        int side = trade.SideOf(userId);
        if (side < 0) return Fail("NotParticipant", false, 0, 0, "The user is not in this trade.");
        if (await ExpireIfNeededAsync(connection, transaction, trade, cancellationToken)) return await TerminalAsync(connection, transaction, trade.Id, userId, cancellationToken);
        if (trade.State != "Open") return await TerminalAsync(connection, transaction, trade.Id, userId, cancellationToken);
        if (request.OfferVersion != trade.OfferVersion) return await OfferChangedAsync(connection, transaction, userId, trade.Id, cancellationToken);
        List<OfferLine>? own = await ValidateOfferAsync(connection, transaction, userId, request.Gold, request.Lines, cancellationToken);
        if (own is null || own.Count != request.Lines.Length) return await AssetChangedAsync(connection, transaction, userId, trade.Id, cancellationToken);
        await ExecuteAsync(connection, transaction, "DELETE FROM trade_proof.trade_offer WHERE trade_id=@id AND side=@side;", cancellationToken, ("id", trade.Id), ("side", side));
        for (int i = 0; i < own.Count; i++)
            await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.trade_offer(trade_id,side,line_no,source_stack_id,item_definition_id,definition_version,quantity) VALUES(@id,@side,@n,@stack,@item,@ver,@q);", cancellationToken, ("id", trade.Id), ("side", side), ("n", i), ("stack", own[i].StackId), ("item", own[i].ItemId), ("ver", own[i].DefinitionVersion), ("q", own[i].Quantity));
        List<OfferLine> a = side == 0 ? own : await LoadOfferAsync(connection, transaction, trade.Id, 0, cancellationToken);
        List<OfferLine> b = side == 1 ? own : await LoadOfferAsync(connection, transaction, trade.Id, 1, cancellationToken);
        long goldA = side == 0 ? request.Gold : trade.GoldA;
        long goldB = side == 1 ? request.Gold : trade.GoldB;
        long version = checked(trade.OfferVersion + 1);
        string hash = OfferHash(goldA, goldB, a, b);
        await ExecuteAsync(connection, transaction, "UPDATE trade_proof.trade SET offer_version=@v, trade_revision=trade_revision+1, offer_hash=@h, gold_a=@ga, gold_b=@gb, accepted_a_version=NULL, accepted_b_version=NULL WHERE trade_id=@id;", cancellationToken, ("v", version), ("h", hash), ("ga", goldA), ("gb", goldB), ("id", trade.Id));
        TradeView result = await LoadTradeAsync(connection, transaction, trade.Id, cancellationToken);
        await AddOutboxAsync(connection, transaction, result, result.UserA, null, cancellationToken);
        await AddOutboxAsync(connection, transaction, result, result.UserB, null, cancellationToken);
        return new TradeResponse { Outcome = "OfferUpdated", Trade = result, Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
    }

    private async Task<TradeResponse> AcceptOfferAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, TradeRequest request, CancellationToken cancellationToken)
    {
        TradeRow? trade = await LockTradeAsync(connection, transaction, Guid.Parse(request.TradeId), cancellationToken);
        if (trade is null) return Fail("NotFound", false, 0, 0, "The trade does not exist.");
        int side = trade.SideOf(userId);
        if (side < 0) return Fail("NotParticipant", false, 0, 0, "The user is not in this trade.");
        if (await ExpireIfNeededAsync(connection, transaction, trade, cancellationToken)) return await TerminalAsync(connection, transaction, trade.Id, userId, cancellationToken);
        if (trade.State != "Open") return await TerminalAsync(connection, transaction, trade.Id, userId, cancellationToken);
        if (request.OfferVersion != trade.OfferVersion || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.OfferHash), Encoding.UTF8.GetBytes(trade.OfferHash))) return await OfferChangedAsync(connection, transaction, userId, trade.Id, cancellationToken);
        string acceptanceColumn = side == 0 ? "accepted_a_version" : "accepted_b_version";
        await ExecuteAsync(connection, transaction, $"UPDATE trade_proof.trade SET {acceptanceColumn}=@v, trade_revision=trade_revision+1 WHERE trade_id=@id;", cancellationToken, ("v", trade.OfferVersion), ("id", trade.Id));
        trade = await LockTradeAsync(connection, transaction, trade.Id, cancellationToken);
        if (trade!.AcceptedA != trade.OfferVersion || trade.AcceptedB != trade.OfferVersion)
        {
            TradeView pending = await LoadTradeAsync(connection, transaction, trade.Id, cancellationToken);
            await AddOutboxAsync(connection, transaction, pending, pending.UserA, null, cancellationToken);
            await AddOutboxAsync(connection, transaction, pending, pending.UserB, null, cancellationToken);
            return new TradeResponse { Outcome = "AcceptedAwaitingPeer", Trade = pending, Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
        }
        return await CompleteAsync(connection, transaction, trade, userId, cancellationToken);
    }

    private async Task<TradeResponse> CancelTradeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, TradeRequest request, CancellationToken cancellationToken)
    {
        TradeRow? trade = await LockTradeAsync(connection, transaction, Guid.Parse(request.TradeId), cancellationToken);
        if (trade is null) return Fail("NotFound", false, 0, 0, "The trade does not exist.");
        if (trade.SideOf(userId) < 0) return Fail("NotParticipant", false, 0, 0, "The user is not in this trade.");
        if (await ExpireIfNeededAsync(connection, transaction, trade, cancellationToken)) return await TerminalAsync(connection, transaction, trade.Id, userId, cancellationToken);
        if (trade.State != "Open") return await TerminalAsync(connection, transaction, trade.Id, userId, cancellationToken);
        await TerminalizeAsync(connection, transaction, trade, "Cancelled", cancellationToken);
        TradeView result = await LoadTradeAsync(connection, transaction, trade.Id, cancellationToken);
        return new TradeResponse { Outcome = "Cancelled", Trade = result, Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
    }

    private async Task<TradeResponse> CompleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TradeRow trade, string actor, CancellationToken cancellationToken)
    {
        Root? aRoot = await LockRootAsync(connection, transaction, trade.UserA, cancellationToken);
        Root? bRoot = await LockRootAsync(connection, transaction, trade.UserB, cancellationToken);
        if (aRoot is null || bRoot is null) throw new InvalidOperationException("Trade participant disappeared.");
        List<StackRow> a = await LoadStacksForUpdateAsync(connection, transaction, trade.UserA, cancellationToken);
        List<StackRow> b = await LoadStacksForUpdateAsync(connection, transaction, trade.UserB, cancellationToken);
        long goldA = await WalletForUpdateAsync(connection, transaction, trade.UserA, cancellationToken);
        long goldB = await WalletForUpdateAsync(connection, transaction, trade.UserB, cancellationToken);
        List<OfferLine> offerA = await LoadOfferAsync(connection, transaction, trade.Id, 0, cancellationToken);
        List<OfferLine> offerB = await LoadOfferAsync(connection, transaction, trade.Id, 1, cancellationToken);
        if (goldA < trade.GoldA || goldB < trade.GoldB || !CanRemove(a, offerA) || !CanRemove(b, offerB))
        {
            await TerminalizeAsync(connection, transaction, trade, "Rejected", cancellationToken);
            TradeView rejected = await LoadTradeAsync(connection, transaction, trade.Id, cancellationToken);
            return new TradeResponse { Outcome = "AssetChanged", Trade = rejected, Player = await LoadPlayerAsync(connection, transaction, actor, cancellationToken), Message = "Assets changed before completion." };
        }
        var aDestinations = new List<TransferChunk>();
        var bDestinations = new List<TransferChunk>();
        try
        {
            checked
            {
                long newGoldA = goldA - trade.GoldA + trade.GoldB;
                long newGoldB = goldB - trade.GoldB + trade.GoldA;
                if (newGoldA is < 0 or > ProgressOptions.MaxGold || newGoldB is < 0 or > ProgressOptions.MaxGold) throw new CapacityException();
                Remove(a, offerA); Remove(b, offerB);
                Add(a, offerB, aDestinations); Add(b, offerA, bDestinations);
                await SaveStacksAsync(connection, transaction, trade.UserA, a, cancellationToken);
                await SaveStacksAsync(connection, transaction, trade.UserB, b, cancellationToken);
                await ExecuteAsync(connection, transaction, "UPDATE trade_proof.wallet SET balance=@a WHERE user_id=@ua; UPDATE trade_proof.wallet SET balance=@b WHERE user_id=@ub;", cancellationToken, ("a", newGoldA), ("ua", trade.UserA), ("b", newGoldB), ("ub", trade.UserB));
            }
        }
        catch (Exception exception) when (exception is CapacityException or OverflowException)
        {
            await TerminalizeAsync(connection, transaction, trade, "Rejected", cancellationToken);
            TradeView rejected = await LoadTradeAsync(connection, transaction, trade.Id, cancellationToken);
            return new TradeResponse { Outcome = "CapacityExceeded", Trade = rejected, Player = await LoadPlayerAsync(connection, transaction, actor, cancellationToken), Message = "The final inventories cannot hold the trade." };
        }
        long revisionA = (await ScalarLongAsync(connection, transaction, "UPDATE trade_proof.player_root SET progress_revision=progress_revision+1, active_trade_id=NULL WHERE user_id=@u RETURNING progress_revision;", cancellationToken, ("u", trade.UserA)))!.Value;
        long revisionB = (await ScalarLongAsync(connection, transaction, "UPDATE trade_proof.player_root SET progress_revision=progress_revision+1, active_trade_id=NULL WHERE user_id=@u RETURNING progress_revision;", cancellationToken, ("u", trade.UserB)))!.Value;
        await ExecuteAsync(connection, transaction, "UPDATE trade_proof.trade SET state='Completed', trade_revision=trade_revision+1, completed_at=clock_timestamp() WHERE trade_id=@id;", cancellationToken, ("id", trade.Id));
        TradeView completed = await LoadTradeAsync(connection, transaction, trade.Id, cancellationToken);
        string resultJson = JsonSerializer.Serialize(new { Trade = completed, RevisionA = revisionA, RevisionB = revisionB });
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.trade_result(trade_id,revision_a,revision_b,payload) VALUES(@id,@a,@b,CAST(@p AS jsonb));", cancellationToken, ("id", trade.Id), ("a", revisionA), ("b", revisionB), ("p", resultJson));
        short entry = 0;
        entry = await AddLedgerAsync(connection, transaction, trade.Id, entry, trade.UserA, "Gold", null, -trade.GoldA, null, null, cancellationToken);
        entry = await AddLedgerAsync(connection, transaction, trade.Id, entry, trade.UserA, "Gold", null, trade.GoldB, null, null, cancellationToken);
        entry = await AddLedgerAsync(connection, transaction, trade.Id, entry, trade.UserB, "Gold", null, -trade.GoldB, null, null, cancellationToken);
        entry = await AddLedgerAsync(connection, transaction, trade.Id, entry, trade.UserB, "Gold", null, trade.GoldA, null, null, cancellationToken);
        foreach (OfferLine line in offerA) entry = await AddLedgerAsync(connection, transaction, trade.Id, entry, trade.UserA, "Stack", line.ItemId, -line.Quantity, line.StackId, null, cancellationToken);
        foreach (OfferLine line in offerB) entry = await AddLedgerAsync(connection, transaction, trade.Id, entry, trade.UserB, "Stack", line.ItemId, -line.Quantity, line.StackId, null, cancellationToken);
        foreach (TransferChunk chunk in aDestinations) entry = await AddLedgerAsync(connection, transaction, trade.Id, entry, trade.UserA, "Stack", chunk.ItemId, chunk.Quantity, chunk.SourceStackId, chunk.DestinationStackId, cancellationToken);
        foreach (TransferChunk chunk in bDestinations) entry = await AddLedgerAsync(connection, transaction, trade.Id, entry, trade.UserB, "Stack", chunk.ItemId, chunk.Quantity, chunk.SourceStackId, chunk.DestinationStackId, cancellationToken);
        await AddOutboxAsync(connection, transaction, completed, trade.UserA, revisionA, cancellationToken);
        await AddOutboxAsync(connection, transaction, completed, trade.UserB, revisionB, cancellationToken);
        return new TradeResponse { Outcome = "Completed", Trade = completed, Player = await LoadPlayerAsync(connection, transaction, actor, cancellationToken) };
    }

    private static bool CanRemove(List<StackRow> stacks, List<OfferLine> offers) => offers.All(line => stacks.Any(stack => stack.Id == line.StackId && stack.ItemId == line.ItemId && stack.DefinitionVersion == line.DefinitionVersion && stack.Quantity >= line.Quantity));
    private static void Remove(List<StackRow> stacks, List<OfferLine> offers)
    {
        foreach (OfferLine line in offers) { StackRow stack = stacks.Single(x => x.Id == line.StackId); stack.Quantity -= line.Quantity; }
        stacks.RemoveAll(static x => x.Quantity == 0);
    }
    private void Add(List<StackRow> stacks, List<OfferLine> offers, List<TransferChunk> destinations)
    {
        foreach (OfferLine line in offers)
        {
            if (!_catalog.TryGet(line.ItemId, out ItemDefinition definition) || definition.DefinitionVersion != line.DefinitionVersion || !definition.Tradable) throw new CapacityException();
            long left = line.Quantity;
            foreach (StackRow stack in stacks.Where(x => x.ItemId == line.ItemId && x.DefinitionVersion == line.DefinitionVersion).OrderBy(x => x.Slot))
            {
                long available = definition.MaxStack - stack.Quantity;
                long moved = Math.Min(available, left); stack.Quantity += moved; left -= moved;
                if (moved > 0) destinations.Add(new TransferChunk(line.StackId, stack.Id, line.ItemId, moved));
                if (left == 0) break;
            }
            while (left > 0)
            {
                int slot = Enumerable.Range(0, ProgressOptions.InventorySlots).FirstOrDefault(s => stacks.All(x => x.Slot != s), -1);
                if (slot < 0) throw new CapacityException();
                long quantity = Math.Min(definition.MaxStack, left);
                Guid destination = Guid.NewGuid();
                stacks.Add(new StackRow(destination, slot, line.ItemId, line.DefinitionVersion, quantity)); destinations.Add(new TransferChunk(line.StackId, destination, line.ItemId, quantity)); left -= quantity;
            }
        }
    }

    private async Task<bool> ExpireIfNeededAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TradeRow trade, CancellationToken cancellationToken)
    {
        if (trade.State != "Open" || !await DatabaseTimeReachedAsync(connection, transaction, trade.ExpiresAt, cancellationToken)) return false;
        await TerminalizeAsync(connection, transaction, trade, "Expired", cancellationToken);
        return true;
    }
    private async Task ClearExpiredActiveTradeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid? activeTradeId, CancellationToken cancellationToken)
    {
        if (activeTradeId is not Guid id) return;
        TradeRow? active = await LockTradeAsync(connection, transaction, id, cancellationToken);
        if (active is not null) await ExpireIfNeededAsync(connection, transaction, active, cancellationToken);
    }
    private static async Task<bool> DatabaseTimeReachedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DateTimeOffset time, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT clock_timestamp() >= @time;", connection, transaction);
        command.Parameters.AddWithValue("time", time);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
    private async Task TerminalizeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TradeRow trade, string state, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, "UPDATE trade_proof.trade SET state=@state, trade_revision=trade_revision+1 WHERE trade_id=@id AND state='Open'; UPDATE trade_proof.player_root SET active_trade_id=NULL WHERE user_id IN (@a,@b) AND active_trade_id=@id;", cancellationToken, ("state", state), ("id", trade.Id), ("a", trade.UserA), ("b", trade.UserB));
        TradeView view = await LoadTradeAsync(connection, transaction, trade.Id, cancellationToken);
        await AddOutboxAsync(connection, transaction, view, view.UserA, null, cancellationToken);
        await AddOutboxAsync(connection, transaction, view, view.UserB, null, cancellationToken);
    }

    private async Task<TradeResponse> GetTradeForUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, string id, Root root, CancellationToken cancellationToken)
    {
        TradeRow? trade = await LockTradeAsync(connection, transaction, Guid.Parse(id), cancellationToken);
        if (trade is null || trade.SideOf(userId) < 0) return Fail("NotParticipant", false, root.CurrentCommandEpoch ?? 0, await NextSequenceAsync(connection, transaction, userId, root.CurrentCommandEpoch, cancellationToken), "The trade is not available.");
        await ExpireIfNeededAsync(connection, transaction, trade, cancellationToken);
        TradeView view = await LoadTradeAsync(connection, transaction, trade.Id, cancellationToken);
        return new TradeResponse { Outcome = "Ok", CommandEpoch = root.CurrentCommandEpoch ?? 0, NextSequence = await NextSequenceAsync(connection, transaction, userId, root.CurrentCommandEpoch, cancellationToken), Trade = view, Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
    }
    private async Task<TradeResponse> OfferChangedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Guid tradeId, CancellationToken cancellationToken)
    {
        return new TradeResponse { Outcome = "OfferChanged", Trade = await LoadTradeAsync(connection, transaction, tradeId, cancellationToken), Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken), Message = "The offer version or hash is stale." };
    }
    private async Task<TradeResponse> TerminalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tradeId, string userId, CancellationToken cancellationToken)
    {
        TradeView view = await LoadTradeAsync(connection, transaction, tradeId, cancellationToken);
        return new TradeResponse { Outcome = view.State, Trade = view, Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
    }

    private async Task<TradeResponse> GetCommandResultAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Root root, TradeRequest request, CancellationToken cancellationToken)
    {
        StoredResult? stored = await LoadResultAsync(connection, transaction, userId, request.CommandEpoch, request.Sequence, cancellationToken);
        if (stored is null)
        {
            Epoch? epoch = await LockEpochAsync(connection, transaction, userId, request.CommandEpoch, cancellationToken);
            if (epoch is null) return Fail("ResultUnknown", false, request.CommandEpoch, request.Sequence, "The command epoch is not available.");
            bool expired = await DatabaseTimeReachedAsync(connection, transaction, epoch.ExpiresAt, cancellationToken);
            if (request.Sequence <= epoch.LastSequence)
                return Fail(expired || epoch.Closed ? "ResultExpired" : "ResultUnknown", false, request.CommandEpoch, request.Sequence, "A prior command result is not available.");
            if (root.CurrentCommandEpoch == request.CommandEpoch && !epoch.Closed && !expired && request.Sequence == epoch.LastSequence + 1)
                return Fail("RetrySameCommand", false, request.CommandEpoch, request.Sequence, "The command was not accepted; retry this exact command.");
            if (epoch.Closed || expired || root.CurrentCommandEpoch != request.CommandEpoch)
                return Fail("NotExecuted", false, request.CommandEpoch, request.Sequence, "This command cannot be executed by its old epoch.");
            return Fail("ResultUnknown", false, request.CommandEpoch, request.Sequence, "No durable result is available yet.");
        }
        return DeserializeResponse(stored, userId, request.CommandEpoch, request.Sequence, null);
    }
    private async Task<TradeResponse> ReadOutboxAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Root root, CancellationToken cancellationToken)
    {
        (Guid EventId, Guid TradeId)? notification = await OldestNotificationAsync(connection, transaction, userId, cancellationToken);
        long epoch = root.CurrentCommandEpoch ?? 0;
        long next = await NextSequenceAsync(connection, transaction, userId, root.CurrentCommandEpoch, cancellationToken);
        if (notification is null) return new TradeResponse { Outcome = "NoNotification", CommandEpoch = epoch, NextSequence = next, Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
        Guid displayTrade = root.ActiveTradeId ?? notification.Value.TradeId;
        TradeView? view = null;
        TradeRow? row = await ReadTradeAsync(connection, transaction, displayTrade, false, cancellationToken);
        if (row is not null && row.SideOf(userId) >= 0) view = await LoadTradeAsync(connection, transaction, displayTrade, cancellationToken);
        return new TradeResponse { Outcome = "Notification", CommandEpoch = epoch, NextSequence = next, NotificationEventId = notification.Value.EventId.ToString(), Trade = view, Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken) };
    }
    private async Task<TradeResponse> AckOutboxAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Root root, string eventId, CancellationToken cancellationToken)
    {
        int affected = await ExecuteAsync(connection, transaction, "UPDATE trade_proof.progress_outbox SET delivered_at=COALESCE(delivered_at,clock_timestamp()) WHERE event_id=@id AND recipient_user_id=@u;", cancellationToken, ("id", Guid.Parse(eventId)), ("u", userId));
        long epoch = root.CurrentCommandEpoch ?? 0;
        return affected == 0
            ? Fail("NotFound", false, epoch, await NextSequenceAsync(connection, transaction, userId, root.CurrentCommandEpoch, cancellationToken), "The notification is not available.")
            : new TradeResponse { Outcome = "NotificationAcknowledged", CommandEpoch = epoch, NextSequence = await NextSequenceAsync(connection, transaction, userId, root.CurrentCommandEpoch, cancellationToken), NotificationEventId = eventId };
    }
    private static async Task<(Guid EventId, Guid TradeId)?> OldestNotificationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT event_id,trade_id FROM trade_proof.progress_outbox WHERE recipient_user_id=@u AND delivered_at IS NULL ORDER BY event_sequence LIMIT 1 FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetGuid(1)) : null;
    }

    private async Task<long> GetOrOpenEpochAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Root root, CancellationToken cancellationToken)
    {
        if (root.CurrentCommandEpoch is long current)
        {
            Epoch? active = await LockEpochAsync(connection, transaction, userId, current, cancellationToken);
            if (active is { Closed: false } && !await DatabaseTimeReachedAsync(connection, transaction, active.ExpiresAt, cancellationToken)) return current;
            if (active is not null) await ExecuteAsync(connection, transaction, "UPDATE trade_proof.command_epoch SET closed=true WHERE user_id=@u AND epoch=@e;", cancellationToken, ("u", userId), ("e", current));
        }
        long epoch = checked(root.LastIssuedCommandEpoch + 1);
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.command_epoch(user_id,epoch,expires_at) VALUES(@u,@e,clock_timestamp()+interval '24 hours'); UPDATE trade_proof.player_root SET last_issued_command_epoch=@e,current_command_epoch=@e WHERE user_id=@u;", cancellationToken, ("u", userId), ("e", epoch));
        return epoch;
    }

    private async Task<List<OfferLine>?> ValidateOfferAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, long gold, TradeLine[] lines, CancellationToken cancellationToken)
    {
        long balance = await WalletForUpdateAsync(connection, transaction, userId, cancellationToken);
        if (gold > balance) return null;
        var result = new List<OfferLine>();
        foreach (TradeLine line in lines)
        {
            await using NpgsqlCommand command = new("SELECT stack_id,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE stack_id=@id AND user_id=@u FOR UPDATE;", connection, transaction);
            command.Parameters.AddWithValue("id", Guid.Parse(line.StackId)); command.Parameters.AddWithValue("u", userId);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || !_catalog.TryGet(reader.GetString(1), out ItemDefinition definition) || !definition.Tradable || definition.DefinitionVersion != reader.GetInt32(2) || reader.GetInt64(3) < line.Quantity) return null;
            result.Add(new OfferLine(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), line.Quantity));
        }
        return result;
    }

    private async Task<TradeView> LoadTradeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken cancellationToken)
    {
        TradeRow? row = await ReadTradeAsync(connection, transaction, id, false, cancellationToken) ?? throw new InvalidOperationException("Trade disappeared.");
        List<OfferLine> a = await LoadOfferAsync(connection, transaction, id, 0, cancellationToken);
        List<OfferLine> b = await LoadOfferAsync(connection, transaction, id, 1, cancellationToken);
        return new TradeView { TradeId = id.ToString(), State = row.State, Revision = row.Revision, OfferVersion = row.OfferVersion, OfferHash = row.OfferHash, UserA = row.UserA, UserB = row.UserB, GoldA = row.GoldA, GoldB = row.GoldB, LinesA = a.Select(ToContract).ToArray(), LinesB = b.Select(ToContract).ToArray(), AcceptedA = row.AcceptedA == row.OfferVersion, AcceptedB = row.AcceptedB == row.OfferVersion, ExpiresAtUnixMs = row.ExpiresAt.ToUnixTimeMilliseconds() };
    }
    private static TradeLine ToContract(OfferLine line) => new() { StackId = line.StackId.ToString(), Quantity = line.Quantity };

    private async Task<TradePlayer> LoadPlayerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        long? revision = await ScalarLongAsync(connection, transaction, "SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;", cancellationToken, ("u", userId));
        long? gold = await ScalarLongAsync(connection, transaction, "SELECT balance FROM trade_proof.wallet WHERE user_id=@u;", cancellationToken, ("u", userId));
        if (!revision.HasValue || !gold.HasValue)
            throw SchemaFailure("Canonical trade player rows are missing.");
        var stacks = new List<TradeStack>();
        await using NpgsqlCommand command = new("SELECT stack_id,slot_no,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE user_id=@u ORDER BY slot_no;", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string itemId = reader.GetString(2); int version = reader.GetInt32(3);
            if (!CatalogStateValidation.IsValidStack(_catalog, itemId, version, reader.GetInt64(4), reader.GetInt32(1)) ||
                !_catalog.TryGet(itemId, out ItemDefinition definition))
                throw CatalogFailure("Inventory does not match the catalog.");
            stacks.Add(new TradeStack { StackId = reader.GetGuid(0).ToString(), Slot = reader.GetInt32(1), ItemId = itemId, DefinitionVersion = version, Quantity = reader.GetInt64(4), MaxStack = definition.MaxStack, Tradable = definition.Tradable });
        }
        return new TradePlayer { UserId = userId, Revision = revision.Value, Gold = gold.Value, Stacks = stacks.ToArray() };
    }

    private async Task AddOutboxAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TradeView trade, string recipient, long? progressRevision, CancellationToken cancellationToken)
    {
        string payload = JsonSerializer.Serialize(trade);
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.progress_outbox(event_id,trade_id,recipient_user_id,event_kind,trade_revision,progress_revision,payload) VALUES(@e,@t,@u,'TradeChanged',@r,@p,CAST(@payload AS jsonb)) ON CONFLICT(trade_id,recipient_user_id,trade_revision,event_kind) DO NOTHING;", cancellationToken, ("e", Guid.NewGuid()), ("t", Guid.Parse(trade.TradeId)), ("u", recipient), ("r", trade.Revision), ("p", progressRevision), ("payload", payload));
    }
    private static async Task<short> AddLedgerAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid trade, short entry, string user, string kind, string? definition, long amount, Guid? source, Guid? destination, CancellationToken ct)
    {
        short no = entry;
        await ExecuteAsync(c, t, "INSERT INTO trade_proof.asset_ledger(trade_id,entry_no,user_id,asset_kind,definition_id,amount,stack_id,source_stack_id,destination_stack_id) VALUES(@t,@n,@u,@k,@d,@a,@stack,@source,@destination);", ct, ("t", trade), ("n", no), ("u", user), ("k", kind), ("d", definition), ("a", amount), ("stack", destination ?? source), ("source", source), ("destination", destination));
        return checked((short)(entry + 1));
    }

    private NpgsqlException CatalogFailure(string message)
    {
        _database.MarkCatalogInvalid();
        return new NpgsqlException(message);
    }
    private async Task<TradeResponse> AssetChangedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Guid tradeId, CancellationToken cancellationToken)
    {
        return new TradeResponse { Outcome = "AssetChanged", Trade = await LoadTradeAsync(connection, transaction, tradeId, cancellationToken), Player = await LoadPlayerAsync(connection, transaction, userId, cancellationToken), Message = "The offered assets are no longer available." };
    }
    private NpgsqlException SchemaFailure(string message)
    {
        _database.MarkSchemaInvalid();
        return new NpgsqlException(message);
    }

    private async Task LockGenerationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await _database.EnsureCurrentGenerationAsync(connection, transaction, cancellationToken);
    }
    private static bool RequiresTradeScope(string operation) => operation is "CreateTrade" or "UpdateOffer" or "AcceptOffer" or "CancelTrade" or "GetTrade" or "GetActiveTrade";
    private static async Task<PreparedScope?> PrepareTradeScopeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string actor, TradeRequest request, CancellationToken cancellationToken)
    {
        var users = new HashSet<string>(StringComparer.Ordinal) { actor };
        if (request.Operation == "CreateTrade") users.Add(request.PeerUserId);
        Guid? operationTrade = request.Operation == "GetActiveTrade" ? await ActiveTradeAsync(connection, transaction, actor, cancellationToken) : Guid.TryParse(request.TradeId, out Guid parsed) ? parsed : null;
        if (operationTrade is Guid tradeId) await AddTradeUsersAsync(connection, transaction, tradeId, users, cancellationToken);
        var activeSnapshot = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        foreach (string user in users.ToArray()) activeSnapshot[user] = await ActiveTradeAsync(connection, transaction, user, cancellationToken);
        if (request.Operation == "GetActiveTrade") activeSnapshot[actor] = operationTrade;
        // Create can encounter one prior active trade for either requested participant. Include
        // both parties of those trades before acquiring any user ownership lock (max four users).
        if (request.Operation == "CreateTrade")
            foreach (Guid active in activeSnapshot.Values.Where(static value => value.HasValue).Select(static value => value!.Value).Distinct())
                await AddTradeUsersAsync(connection, transaction, active, users, cancellationToken);
        foreach (string user in users.Where(user => !activeSnapshot.ContainsKey(user)).ToArray())
            activeSnapshot[user] = await ActiveTradeAsync(connection, transaction, user, cancellationToken);
        foreach (string user in users.OrderBy(static user => user, StringComparer.Ordinal))
            await ExecuteAsync(connection, transaction, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", cancellationToken, ("key", "trade-user:" + user));
        var roots = new Dictionary<string, Root?>(StringComparer.Ordinal);
        foreach (string user in users.OrderBy(static user => user, StringComparer.Ordinal)) roots[user] = await LockRootAsync(connection, transaction, user, cancellationToken);
        foreach ((string user, Guid? expected) in activeSnapshot)
            if ((roots[user]?.ActiveTradeId) != expected) return null;
        return new PreparedScope(roots);
    }
    private static async Task<Guid?> ActiveTradeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT active_trade_id FROM trade_proof.player_root WHERE user_id=@u;", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : value is Guid id ? id : throw new InvalidCastException("Expected a UUID canonical column.");
    }
    private static async Task AddTradeUsersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tradeId, HashSet<string> users, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT user_a,user_b FROM trade_proof.trade WHERE trade_id=@id;", connection, transaction);
        command.Parameters.AddWithValue("id", tradeId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken)) { users.Add(reader.GetString(0)); users.Add(reader.GetString(1)); }
    }
    private static async Task<Root?> LockRootAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT session_epoch,last_issued_command_epoch,current_command_epoch,active_trade_id FROM trade_proof.player_root WHERE user_id=@u FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new Root(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetGuid(3)) : null;
    }
    private static async Task<Epoch?> LockEpochAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, long value, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT expires_at,closed,last_sequence FROM trade_proof.command_epoch WHERE user_id=@u AND epoch=@e FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", userId); command.Parameters.AddWithValue("e", value);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new Epoch(reader.GetFieldValue<DateTimeOffset>(0), reader.GetBoolean(1), reader.GetInt64(2)) : null;
    }
    private static async Task<TradeRow?> LockTradeAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id, CancellationToken ct) => await ReadTradeAsync(c, t, id, true, ct);
    private static async Task<TradeRow?> ReadTradeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
        string suffix = forUpdate ? " FOR UPDATE" : string.Empty;
        await using NpgsqlCommand command = new($"SELECT trade_id,user_a,user_b,state,offer_version,trade_revision,offer_hash,gold_a,gold_b,expires_at,accepted_a_version,accepted_b_version FROM trade_proof.trade WHERE trade_id=@id{suffix};", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new TradeRow(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetString(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetFieldValue<DateTimeOffset>(9), reader.IsDBNull(10) ? null : reader.GetInt64(10), reader.IsDBNull(11) ? null : reader.GetInt64(11)) : null;
    }
    private static async Task<List<OfferLine>> LoadOfferAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid trade, int side, CancellationToken cancellationToken)
    {
        var result = new List<OfferLine>();
        await using NpgsqlCommand command = new("SELECT source_stack_id,item_definition_id,definition_version,quantity FROM trade_proof.trade_offer WHERE trade_id=@id AND side=@s ORDER BY line_no;", connection, transaction);
        command.Parameters.AddWithValue("id", trade); command.Parameters.AddWithValue("s", side);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new OfferLine(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3)));
        return result;
    }
    private async Task<List<StackRow>> LoadStacksForUpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string user, CancellationToken cancellationToken)
    {
        var result = new List<StackRow>();
        await using NpgsqlCommand command = new("SELECT stack_id,slot_no,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE user_id=@u ORDER BY slot_no FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!CatalogStateValidation.IsValidStack(_catalog, reader.GetString(2), reader.GetInt32(3), reader.GetInt64(4), reader.GetInt32(1)))
                throw CatalogFailure("Inventory does not match the catalog.");
            result.Add(new StackRow(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3), reader.GetInt64(4)));
        }
        return result;
    }
    private async Task<long> WalletForUpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string user, CancellationToken cancellationToken)
    {
        long? wallet = await ScalarLongAsync(connection, transaction, "SELECT balance FROM trade_proof.wallet WHERE user_id=@u FOR UPDATE;", cancellationToken, ("u", user));
        return wallet ?? throw SchemaFailure("Wallet row is missing for the canonical player root.");
    }
    private static async Task SaveStacksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string user, List<StackRow> stacks, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, "DELETE FROM trade_proof.inventory_stack WHERE user_id=@u;", cancellationToken, ("u", user));
        foreach (StackRow stack in stacks)
            await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@id,@u,@slot,@item,@ver,@q);", cancellationToken, ("id", stack.Id), ("u", user), ("slot", stack.Slot), ("item", stack.ItemId), ("ver", stack.DefinitionVersion), ("q", stack.Quantity));
    }
    private static async Task<StoredResult?> LoadResultAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string user, long epoch, long sequence, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT input_hash,operation,trade_id,outcome,payload::text FROM trade_proof.command_result WHERE user_id=@u AND epoch=@e AND sequence=@s FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("u", user); command.Parameters.AddWithValue("e", epoch); command.Parameters.AddWithValue("s", sequence);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new StoredResult(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetString(3), reader.GetString(4)) : null;
    }
    private static async Task<bool> NormalResultExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string user, long epoch, long sequence, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("SELECT EXISTS(SELECT 1 FROM trade_proof.normal_command_result WHERE user_id=@u AND epoch=@e AND sequence=@s);", connection, transaction);
        command.Parameters.AddWithValue("u", user); command.Parameters.AddWithValue("e", epoch); command.Parameters.AddWithValue("s", sequence);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
    private static async Task SaveResultAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string user, TradeRequest request, string hash, TradeResponse response, CancellationToken cancellationToken)
    {
        Guid? trade = response.Trade is not null && Guid.TryParse(response.Trade.TradeId, out Guid parsed) ? parsed : null;
        await ExecuteAsync(connection, transaction, "INSERT INTO trade_proof.command_result(user_id,epoch,sequence,input_hash,operation,trade_id,outcome,payload) VALUES(@u,@e,@s,@h,@o,@t,@outcome,CAST(@payload AS jsonb));", cancellationToken, ("u", user), ("e", request.CommandEpoch), ("s", request.Sequence), ("h", hash), ("o", request.Operation), ("t", trade), ("outcome", response.Outcome), ("payload", JsonSerializer.Serialize(response)));
    }
    private static async Task<long> NextSequenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string user, long? epoch, CancellationToken cancellationToken)
    {
        if (epoch is null) return 0;
        long? last = await ScalarLongAsync(connection, transaction, "SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=@u AND epoch=@e;", cancellationToken, ("u", user), ("e", epoch));
        return (last ?? 0) + 1;
    }

    private static async Task<long?> ScalarLongAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction); AddParameters(command, values);
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : value is long result ? result : throw new InvalidCastException("Expected a bigint canonical column.");
    }
    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction); AddParameters(command, values);
        return await command.ExecuteScalarAsync(cancellationToken) is not null and not DBNull;
    }
    private static async Task<bool> HasLegacyProgressAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, CancellationToken cancellationToken)
    {
        await using (NpgsqlCommand exists = new("SELECT pg_catalog.to_regclass('public.player_progress') IS NOT NULL;", connection, transaction))
            if (await exists.ExecuteScalarAsync(cancellationToken) is not true) return false;
        await using NpgsqlCommand lookup = new("SELECT EXISTS(SELECT 1 FROM public.player_progress WHERE user_id=@u);", connection, transaction);
        lookup.Parameters.AddWithValue("u", userId);
        return await lookup.ExecuteScalarAsync(cancellationToken) is true;
    }
    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction); AddParameters(command, values);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
    private static void AddParameters(NpgsqlCommand command, IEnumerable<(string Name, object? Value)> values)
    {
        foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
    private static string InputHash(TradeRequest request)
    {
        StringBuilder canonical = new();
        canonical.Append(request.Operation).Append('|').Append(request.TradeId).Append('|').Append(request.PeerUserId).Append('|').Append(request.OfferVersion).Append('|').Append(request.OfferHash).Append('|').Append(request.Gold);
        foreach (TradeLine line in request.Lines.OrderBy(static x => x.StackId, StringComparer.Ordinal)) canonical.Append('|').Append(line.StackId).Append(':').Append(line.Quantity);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }
    private static string OfferHash(long goldA, long goldB, IEnumerable<OfferLine> a, IEnumerable<OfferLine> b)
    {
        string canonical = $"A:{goldA}|" + string.Join('|', a.OrderBy(static x => x.StackId).Select(static x => $"{x.StackId:N}:{x.ItemId}:{x.DefinitionVersion}:{x.Quantity}")) + $"|B:{goldB}|" + string.Join('|', b.OrderBy(static x => x.StackId).Select(static x => $"{x.StackId:N}:{x.ItemId}:{x.DefinitionVersion}:{x.Quantity}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
    private TradeResponse DeserializeResponse(StoredResult stored, string user, long epoch, long sequence, string? operation) => StoredProgressResult.Read<TradeResponse>(stored.Payload, _database, r =>
        IsRecordedOperation(stored.Operation) && (operation is null || stored.Operation == operation) && stored.Outcome == r.Outcome && r.Recorded &&
        r.CommandEpoch == epoch && sequence < long.MaxValue && r.NextSequence == sequence + 1 && IsResponseShapeValid(r, stored.TradeId, user, stored.Operation));
    private static bool IsResponseShapeValid(TradeResponse response, Guid? storedTradeId, string user, string operation)
    {
        if (!IsRecordedOutcome(operation, response.Outcome)) return false;
        bool requiresTrade = response.Outcome is "Created" or "OfferUpdated" or "AcceptedAwaitingPeer" or "Cancelled" or "Completed" or "Rejected" or "AssetChanged" or "CapacityExceeded" or "Expired" or "OfferChanged";
        if (requiresTrade != (response.Trade is not null) || requiresTrade != (response.Player is not null)) return false;
        if (!requiresTrade) return storedTradeId is null;
        return storedTradeId is Guid tradeId && response.Trade!.TradeId == tradeId.ToString() &&
            !string.IsNullOrEmpty(response.Trade.UserA) && !string.IsNullOrEmpty(response.Trade.UserB) && response.Trade.UserA != response.Trade.UserB &&
            (response.Trade.UserA == user || response.Trade.UserB == user) && response.Player!.UserId == user && response.Player.Revision >= 0 &&
            HasExpectedTradeState(operation, response.Outcome, response.Trade.State);
    }
    private static bool HasExpectedTradeState(string operation, string outcome, string state) => outcome switch
    {
        "Created" or "OfferUpdated" or "AcceptedAwaitingPeer" or "OfferChanged" => state == "Open",
        "Cancelled" => state == "Cancelled",
        "Completed" => state == "Completed",
        "Rejected" => state == "Rejected",
        "Expired" => state == "Expired",
        "AssetChanged" => operation == "UpdateOffer" ? state == "Open" : operation == "AcceptOffer" && state == "Rejected",
        "CapacityExceeded" => state == "Rejected",
        _ => false,
    };
    private static bool IsRecordedOutcome(string operation, string outcome) => operation switch
    {
        "CreateTrade" => outcome is "Created" or "InvalidInput" or "PeerNotFound" or "ActiveTradeExists",
        "UpdateOffer" => outcome is "OfferUpdated" or "OfferChanged" or "AssetChanged" or "Expired" or "Cancelled" or "Rejected" or "Completed" or "NotFound" or "NotParticipant",
        "AcceptOffer" => outcome is "AcceptedAwaitingPeer" or "OfferChanged" or "AssetChanged" or "CapacityExceeded" or "Expired" or "Cancelled" or "Rejected" or "Completed" or "NotFound" or "NotParticipant",
        "CancelTrade" => outcome is "Cancelled" or "Expired" or "Rejected" or "Completed" or "NotFound" or "NotParticipant",
        _ => false,
    };
    private static bool IsRecordedOperation(string operation) => operation is "CreateTrade" or "UpdateOffer" or "AcceptOffer" or "CancelTrade";
    private static TradeResponse Ok(TradePlayer player, long? epoch = null, long next = 0) => new() { Outcome = "Ok", CommandEpoch = epoch ?? 0, NextSequence = next, Player = player };
    private static TradeResponse Fail(string outcome, bool recorded, long epoch, long next, string message) => new() { Outcome = outcome, Recorded = recorded, CommandEpoch = epoch, NextSequence = next, Message = message };
    private sealed record Root(long SessionEpoch, long LastIssuedCommandEpoch, long? CurrentCommandEpoch, Guid? ActiveTradeId);
    private sealed record PreparedScope(IReadOnlyDictionary<string, Root?> Roots);
    private sealed record Epoch(DateTimeOffset ExpiresAt, bool Closed, long LastSequence);
    private sealed record TradeRow(Guid Id, string UserA, string UserB, string State, long OfferVersion, long Revision, string OfferHash, long GoldA, long GoldB, DateTimeOffset ExpiresAt, long? AcceptedA, long? AcceptedB)
    { internal int SideOf(string user) => user == UserA ? 0 : user == UserB ? 1 : -1; }
    private sealed record OfferLine(Guid StackId, string ItemId, int DefinitionVersion, long Quantity);
    private sealed record TransferChunk(Guid SourceStackId, Guid DestinationStackId, string ItemId, long Quantity);
    private sealed class StackRow(Guid id, int slot, string itemId, int definitionVersion, long quantity)
    { internal Guid Id { get; } = id; internal int Slot { get; } = slot; internal string ItemId { get; } = itemId; internal int DefinitionVersion { get; } = definitionVersion; internal long Quantity { get; set; } = quantity; }
    private sealed record StoredResult(string InputHash, string Operation, Guid? TradeId, string Outcome, string Payload);
    private sealed class CapacityException : Exception { }
}
