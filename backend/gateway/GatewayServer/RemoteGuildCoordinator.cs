using System.Text.Json;
using Seamless.Progression;

namespace GatewayServer;

/// <summary>Authenticated consumer tuple used for every canonical guild call.</summary>
internal readonly record struct RemoteGuildConsumer(
    string UserId,
    string AuthSessionId,
    long SessionEpoch,
    long ConsumerEpoch,
    string ConsumerClaimId,
    string GatewayInstanceId,
    long RoutingOwnerFencingToken);

/// <summary>Result of an invite acceptance, including the frozen Redis claim and whether its cleanup completed.</summary>
internal readonly record struct GuildInviteAcceptanceResult(
    GuildInviteAcceptanceClaim Claim,
    GuildResponse Response,
    bool ClaimCompleted);

internal sealed record RemoteGuildCoordinatorOptions(int MaximumTrackedUsers = 32768, TimeSpan? QueueTimeout = null)
{
    internal TimeSpan EffectiveQueueTimeout => QueueTimeout ?? TimeSpan.FromSeconds(1);
    internal void Validate()
    {
        if (MaximumTrackedUsers is < 1 or > 32768 || EffectiveQueueTimeout <= TimeSpan.Zero || EffectiveQueueTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(MaximumTrackedUsers));
    }
}

/// <summary>
/// Holds one durable guild operation per user/authentication identity. A transport-unknown result deliberately
/// remains pending: only the same operation and immutable business payload can be resent after readmission.
/// </summary>
internal sealed class RemoteGuildCoordinator
{
    private sealed class UserState
    {
        internal readonly SemaphoreSlim Serial = new(1, 1);
        internal int ActiveLeases;
        internal int Waiting;
        internal string? PendingAuthSessionId;
        internal string? PendingOperationId;
        internal string? PendingPayload;
    }

    private sealed class StateLease
    {
        private RemoteGuildCoordinator? _owner;
        internal StateLease(RemoteGuildCoordinator owner, string userId, UserState state) => (_owner, UserId, State) = (owner, userId, state);
        internal string UserId { get; }
        internal UserState State { get; }
        internal void Release() => Interlocked.Exchange(ref _owner, null)?.ReleaseLease(UserId, State);
    }

    private readonly IRemoteGuildTransport _transport;
    private readonly RemoteGuildCoordinatorOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, UserState> _users = new(StringComparer.Ordinal);

    internal RemoteGuildCoordinator(IRemoteGuildTransport transport, RemoteGuildCoordinatorOptions? options = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options ?? new RemoteGuildCoordinatorOptions();
        _options.Validate();
    }

    internal async Task<GuildResponse> ExecuteAsync(RemoteGuildConsumer consumer, GuildCommandRequest command, CancellationToken cancellationToken)
    {
        if (command is null) return GuildProgressClient.Fail("InvalidInput", string.Empty);
        RemoteGuildConsumer frozenConsumer = consumer;
        GuildCommandRequest frozenCommand = Freeze(command);
        if (!ValidConsumer(frozenConsumer) || !Matches(frozenConsumer, frozenCommand) || !GuildProgressClient.ValidCommand(frozenCommand))
            return GuildProgressClient.Fail("InvalidInput", frozenCommand.OperationId);
        if (cancellationToken.IsCancellationRequested) return GuildProgressClient.Fail("Canceled", frozenCommand.OperationId);
        if (!TryAcquireStateLease(frozenConsumer.UserId, out StateLease? lease)) return GuildProgressClient.Fail("Busy", frozenCommand.OperationId);
        UserState state = lease!.State;
        string immutablePayload = ImmutablePayload(frozenCommand);
        bool acquired = false;
        try
        {
            if (!await EnterAsync(state, cancellationToken).ConfigureAwait(false))
                return GuildProgressClient.Fail(cancellationToken.IsCancellationRequested ? "Canceled" : "Busy", frozenCommand.OperationId);
            acquired = true;
            if (cancellationToken.IsCancellationRequested) return GuildProgressClient.Fail("Canceled", frozenCommand.OperationId);
            lock (_gate)
            {
                if (state.PendingOperationId is null)
                {
                    state.PendingAuthSessionId = frozenConsumer.AuthSessionId;
                    state.PendingOperationId = frozenCommand.OperationId;
                    state.PendingPayload = immutablePayload;
                }
                else if (!string.Equals(state.PendingAuthSessionId, frozenConsumer.AuthSessionId, StringComparison.Ordinal))
                {
                    return GuildProgressClient.Fail("ConsumerSuperseded", frozenCommand.OperationId);
                }
                else if (!string.Equals(state.PendingOperationId, frozenCommand.OperationId, StringComparison.Ordinal) ||
                         !string.Equals(state.PendingPayload, immutablePayload, StringComparison.Ordinal))
                {
                    return GuildProgressClient.Fail("Unknown", frozenCommand.OperationId);
                }
            }

            GuildResponse response = await DispatchAsync(frozenCommand, cancellationToken).ConfigureAwait(false);
            if (!GuildProgressClient.ValidCommandResponse(response, frozenCommand))
                response = GuildProgressClient.Fail("Unavailable", frozenCommand.OperationId);
            // A transport implementation may return a malformed response; it must never release a pending key.
            if (response.Recorded || response.Outcome == "InvalidInput")
            {
                lock (_gate)
                {
                    if (state.PendingOperationId == frozenCommand.OperationId && state.PendingPayload == immutablePayload && state.PendingAuthSessionId == frozenConsumer.AuthSessionId)
                    {
                        state.PendingOperationId = null;
                        state.PendingPayload = null;
                        state.PendingAuthSessionId = null;
                    }
                }
            }
            return GuildProgressClient.Clone(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation after dispatch is observationally unknown; preserve the pending operation.
            return GuildProgressClient.Fail("Canceled", frozenCommand.OperationId);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            return GuildProgressClient.Fail("Unavailable", frozenCommand.OperationId);
        }
        finally { if (acquired) state.Serial.Release(); lease.Release(); }
    }

    /// <summary>Claims the store's currently signed tuple. Caller-supplied inviter/revision are never accepted.</summary>
    internal async Task<GuildInviteAcceptanceResult> AcceptInviteAsync(RemoteGuildConsumer consumer, string operationId, IGuildInviteStore invites, DateTime nowUtc,
        CancellationToken cancellationToken, bool completeClaim = true)
    {
        if (!ValidConsumer(consumer) || invites is null || !CanonicalGuid(operationId))
            return new(default, GuildProgressClient.Fail("InvalidInput", operationId ?? string.Empty), false);
        GuildInviteAcceptanceClaim claim;
        if (!invites.TryGetPendingAcceptance(consumer.UserId, consumer.AuthSessionId, operationId, out claim))
        {
            if (!invites.TryGet(consumer.UserId, nowUtc, out GuildInviteRecord offered) ||
                !invites.TryClaimAcceptance(consumer.UserId, offered.GuildId, offered.FromUserId, offered.Revision, consumer.AuthSessionId, operationId, nowUtc, out claim))
                return new(default, GuildProgressClient.Fail("InviteExpired", operationId), false);
        }
        GuildCommandRequest command = new()
        {
            ProtocolVersion = 2, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch, AuthSessionId = consumer.AuthSessionId,
            ConsumerEpoch = consumer.ConsumerEpoch, ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId,
            RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken, OperationId = claim.OperationId, Operation = "AcceptInvite",
            GuildId = claim.GuildId, FromUserId = claim.FromUserId, InviteRevision = claim.InviteRevision,
        };
        GuildResponse response = await ExecuteAsync(consumer, command, cancellationToken).ConfigureAwait(false);
        // A failed cleanup makes a recorded acceptance observationally unknown.  The claim remains the only
        // durable replay authority, so callers must hold rather than publish a snapshot or terminal result.
        bool completed = false;
        if (response.Recorded && completeClaim)
        {
            try { completed = invites.TryCompleteAcceptance(claim); }
            // Cleanup uncertainty is not a transport failure: retain the frozen claim so only the identical
            // authenticated operation can converge on a later retry.
            catch (Exception) { completed = false; }
        }
        return new(claim, response, completed);
    }

    internal Task<GuildResponse> OwnSnapshotAsync(RemoteGuildConsumer consumer, CancellationToken cancellationToken)
        => ReadAsync(consumer, new GuildReadRequest { ProtocolVersion = 2, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch, AuthSessionId = consumer.AuthSessionId, ConsumerEpoch = consumer.ConsumerEpoch, ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId, RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken, ReadKind = "OwnSnapshot" }, cancellationToken);

    internal Task<GuildResponse> InviteEligibilityAsync(RemoteGuildConsumer consumer, string targetUserId, CancellationToken cancellationToken)
        => ReadAsync(consumer, new GuildReadRequest { ProtocolVersion = 2, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch, AuthSessionId = consumer.AuthSessionId, ConsumerEpoch = consumer.ConsumerEpoch, ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId, RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken, ReadKind = "InviteEligibility", TargetUserId = targetUserId }, cancellationToken);

    /// <summary>Reads only an existing durable result. It is intentionally separate from ExecuteAsync.</summary>
    internal async Task<GuildResponse> ReplayRecordedAsync(RemoteGuildConsumer consumer, GuildCommandRequest command, CancellationToken ct)
    {
        GuildCommandRequest frozen = Freeze(command);
        if (!ValidConsumer(consumer) || !Matches(consumer, frozen) || !GuildProgressClient.ValidCommand(frozen))
            return GuildProgressClient.Fail("InvalidInput", frozen.OperationId);
        if (ct.IsCancellationRequested) return GuildProgressClient.Fail("Canceled", frozen.OperationId);
        if (!TryAcquireStateLease(consumer.UserId, out StateLease? lease)) return GuildProgressClient.Fail("Busy", frozen.OperationId);
        UserState state = lease!.State;
        bool acquired = false;
        try
        {
            if (!await EnterAsync(state, ct).ConfigureAwait(false))
                return GuildProgressClient.Fail(ct.IsCancellationRequested ? "Canceled" : "Busy", frozen.OperationId);
            acquired = true;
            if (ct.IsCancellationRequested) return GuildProgressClient.Fail("Canceled", frozen.OperationId);
            lock (_gate)
                if (state.PendingAuthSessionId is not null && !string.Equals(state.PendingAuthSessionId, consumer.AuthSessionId, StringComparison.Ordinal))
                    return GuildProgressClient.Fail("ConsumerSuperseded", frozen.OperationId);
            GuildResponse response = await _transport.ReplayRecordedAsync(frozen, ct).ConfigureAwait(false);
            return GuildProgressClient.ValidReplayResponse(response, frozen)
                ? GuildProgressClient.Clone(response)
                : GuildProgressClient.Fail("Unavailable", frozen.OperationId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return GuildProgressClient.Fail("Canceled", frozen.OperationId); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException) { return GuildProgressClient.Fail("Unavailable", frozen.OperationId); }
        finally { if (acquired) state.Serial.Release(); lease.Release(); }
    }

    private async Task<GuildResponse> ReadAsync(RemoteGuildConsumer consumer, GuildReadRequest read, CancellationToken ct)
    {
        RemoteGuildConsumer frozenConsumer = consumer;
        GuildReadRequest frozenRead = Freeze(read);
        if (!ValidConsumer(frozenConsumer) || !Matches(frozenConsumer, frozenRead) || !GuildProgressClient.ValidRead(frozenRead)) return GuildProgressClient.Fail("InvalidInput", string.Empty);
        try
        {
            GuildResponse response = frozenRead.ReadKind == "OwnSnapshot"
                ? await _transport.OwnSnapshotAsync(frozenRead, ct).ConfigureAwait(false)
                : await _transport.InviteEligibilityAsync(frozenRead, ct).ConfigureAwait(false);
            if (!GuildProgressClient.ValidReadResponse(response, frozenRead))
                return GuildProgressClient.Fail("Unavailable", string.Empty);
            return GuildProgressClient.Clone(response);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return GuildProgressClient.Fail("Canceled", string.Empty); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException) { return GuildProgressClient.Fail("Unavailable", string.Empty); }
    }

    private Task<GuildResponse> DispatchAsync(GuildCommandRequest command, CancellationToken ct) => command.Operation switch
    {
        "Create" => _transport.CreateAsync(command, ct),
        "AcceptInvite" => _transport.AcceptInviteAsync(command, ct),
        "Leave" => _transport.LeaveAsync(command, ct),
        "Kick" => _transport.KickAsync(command, ct),
        _ => Task.FromResult(GuildProgressClient.Fail("InvalidInput", command.OperationId)),
    };

    private bool TryAcquireStateLease(string userId, out StateLease? lease)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out UserState? state))
            {
                if (_users.Count >= _options.MaximumTrackedUsers) { lease = null; return false; }
                state = new UserState(); _users.Add(userId, state);
            }
            state.ActiveLeases++;
            lease = new StateLease(this, userId, state);
            return true;
        }
    }

    private async Task<bool> EnterAsync(UserState state, CancellationToken cancellationToken)
    {
        lock (_gate) state.Waiting++;
        try { return await state.Serial.WaitAsync(_options.EffectiveQueueTimeout, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return false; }
        finally { lock (_gate) state.Waiting--; }
    }

    private void ReleaseLease(string userId, UserState state)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out UserState? current) || !ReferenceEquals(current, state)) return;
            if (state.ActiveLeases <= 0) throw new InvalidOperationException("Guild user-state lease was released more than once.");
            state.ActiveLeases--;
            if (state.ActiveLeases == 0 && state.Waiting == 0 && state.Serial.CurrentCount == 1 && IsPristine(state))
                _users.Remove(userId);
        }
    }

    private static string ImmutablePayload(GuildCommandRequest command) => string.Join("\u001f", command.UserId, command.OperationId, command.Operation, command.Name, command.GuildId, command.FromUserId, command.InviteRevision.ToString(System.Globalization.CultureInfo.InvariantCulture), command.TargetUserId);
    private static bool IsPristine(UserState state) => state.PendingAuthSessionId is null && state.PendingOperationId is null && state.PendingPayload is null;
    private static GuildCommandRequest Freeze(GuildCommandRequest command) => new() { ProtocolVersion = command.ProtocolVersion, UserId = command.UserId, SessionEpoch = command.SessionEpoch, AuthSessionId = command.AuthSessionId, ConsumerEpoch = command.ConsumerEpoch, ConsumerClaimId = command.ConsumerClaimId, GatewayInstanceId = command.GatewayInstanceId, RoutingOwnerFencingToken = command.RoutingOwnerFencingToken, OperationId = command.OperationId, Operation = command.Operation, Name = command.Name, GuildId = command.GuildId, FromUserId = command.FromUserId, InviteRevision = command.InviteRevision, TargetUserId = command.TargetUserId };
    private static GuildReadRequest Freeze(GuildReadRequest read) => new() { ProtocolVersion = read.ProtocolVersion, UserId = read.UserId, SessionEpoch = read.SessionEpoch, AuthSessionId = read.AuthSessionId, ConsumerEpoch = read.ConsumerEpoch, ConsumerClaimId = read.ConsumerClaimId, GatewayInstanceId = read.GatewayInstanceId, RoutingOwnerFencingToken = read.RoutingOwnerFencingToken, ReadKind = read.ReadKind, TargetUserId = read.TargetUserId };
    private static bool Matches(RemoteGuildConsumer consumer, GuildCommandRequest command) => consumer.UserId == command.UserId && consumer.AuthSessionId == command.AuthSessionId && consumer.SessionEpoch == command.SessionEpoch && consumer.ConsumerEpoch == command.ConsumerEpoch && consumer.ConsumerClaimId == command.ConsumerClaimId && consumer.GatewayInstanceId == command.GatewayInstanceId && consumer.RoutingOwnerFencingToken == command.RoutingOwnerFencingToken;
    private static bool Matches(RemoteGuildConsumer consumer, GuildReadRequest read) => consumer.UserId == read.UserId && consumer.AuthSessionId == read.AuthSessionId && consumer.SessionEpoch == read.SessionEpoch && consumer.ConsumerEpoch == read.ConsumerEpoch && consumer.ConsumerClaimId == read.ConsumerClaimId && consumer.GatewayInstanceId == read.GatewayInstanceId && consumer.RoutingOwnerFencingToken == read.RoutingOwnerFencingToken;
    private static bool ValidConsumer(RemoteGuildConsumer consumer) => consumer.SessionEpoch > 0 && consumer.ConsumerEpoch > 0 && consumer.RoutingOwnerFencingToken > 0 && CanonicalGuid(consumer.AuthSessionId) && CanonicalGuid(consumer.ConsumerClaimId) && !string.IsNullOrWhiteSpace(consumer.UserId) && !string.IsNullOrWhiteSpace(consumer.GatewayInstanceId);
    private static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
}
