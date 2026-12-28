using System.Collections.Concurrent;
using System.Text.Json;
using Seamless.Progression;
using ContractGuildMember = Seamless.Progression.GuildMemberSnapshot;

namespace GatewayServer;

/// <summary>One runtime-wide cap covering mutation completions and correlated guild reads until their callbacks finish.</summary>
internal sealed class RemoteGuildOperationBudget(int maximum)
{
    private int _count;
    internal int Count => Volatile.Read(ref _count);
    internal bool TryAcquire()
    {
        while (true)
        {
            int current = Volatile.Read(ref _count);
            if (current >= maximum) return false;
            if (Interlocked.CompareExchange(ref _count, current + 1, current) == current) return true;
        }
    }
    internal void Release()
    {
        if (Interlocked.Decrement(ref _count) < 0) throw new InvalidOperationException("Guild operation permit released more than once.");
    }
}

/// <summary>
/// Moves one frozen remote-guild mutation across the worker/main-loop boundary.  B1 intentionally has no
/// GatewayServer/MainTick composition: callers consume a completion and must validate it before any packet,
/// cache write, or realtime publish.
/// </summary>
internal sealed class RemoteGuildGatewayBridge : IDisposable
{
    internal const int MaximumMainLoopCompletions = 32;

    private sealed record Pending(
        GatewaySession Session,
        NetPeerIdentity Peer,
        long AttemptGeneration,
        long OwnershipFencingToken,
        RemoteGuildConsumer Consumer,
        GuildCommandRequest Command,
        GuildInviteAcceptanceClaim? AcceptanceClaim);

    private sealed class Reservation
    {
        internal required GatewaySession Session;
        internal required NetPeerIdentity Peer;
        internal required long AttemptGeneration;
        internal required long OwnershipFencingToken;
        internal required RemoteGuildConsumer Consumer;
        internal string? AcceptanceIdentity;
        internal Pending? Pending;
        internal bool WorkerStarted;
    }

    private readonly RemoteGuildCoordinator _coordinator;
    private readonly IGuildInviteStore _invites;
    private readonly RemoteGuildOperationBudget _budget;
    private readonly object _gate = new();
    private readonly Dictionary<GatewaySession, Reservation> _reservations = [];
    private readonly ConcurrentQueue<RemoteGuildGatewayCompletion> _completions = new();
    private int _disposed;

    // Test-only seam for the one interval that must remain side-effect free if shutdown wins before admission.
    internal Action? BeforeAcceptClaim { get; set; }
    internal Action? BeforeWorkerStart { get; set; }

    internal RemoteGuildGatewayBridge(RemoteGuildCoordinator coordinator, IGuildInviteStore invites,
        RemoteGuildOperationBudget? budget = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _invites = invites ?? throw new ArgumentNullException(nameof(invites));
        _budget = budget ?? new RemoteGuildOperationBudget(MaximumMainLoopCompletions);
    }

    internal int OutstandingCompletionPermits => _budget.Count;
    internal int QueuedCompletionCount => _completions.Count;

    internal bool TryBegin(GatewaySession session, GuildCommandRequest command, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(command);
        if (session.RemoteGuildConsumer is not RemoteGuildConsumer consumer)
            return false;

        GuildCommandRequest frozen = Freeze(command);
        if (frozen.Operation == "AcceptInvite" || !GuildProgressClient.ValidCommand(frozen) || !Matches(consumer, frozen))
            return false;
        Pending pending = new(session, new NetPeerIdentity(session.ClientPeer), session.RemoteAttemptGeneration,
            session.OwnershipFencingToken, consumer, frozen, null);
        if (!TryReserveCommand(pending, out Reservation? reservation)) return false;
        if (reservation is null) return true;
        return Start(reservation!, pending, nowUtc);
    }

    /// <summary>
    /// The packet tuple is checked before a Redis claim is created.  The coordinator recreates the command solely
    /// from that frozen claim, so a later packet cannot rewrite inviter, guild, or revision.
    /// </summary>
    internal bool TryBeginAccept(GatewaySession session, GuildAcceptInviteRequest2Packet packet, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(packet);
        if (session.RemoteGuildConsumer is not RemoteGuildConsumer consumer ||
            packet.ProtocolVersion != 2 || !CanonicalGuid(packet.CanonicalOperationId) ||
            string.IsNullOrWhiteSpace(packet.GuildId) || string.IsNullOrWhiteSpace(packet.FromUserId) || packet.InviteRevision <= 0)
            return false;

        string acceptanceIdentity = string.Join("\u001f", packet.CanonicalOperationId, packet.GuildId, packet.FromUserId,
            packet.InviteRevision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!TryReserveAccept(session, consumer, acceptanceIdentity, out Reservation? reservation, out bool alreadyReserved))
            return false;
        if (alreadyReserved) return true;

        try { BeforeAcceptClaim?.Invoke(); }
        catch
        {
            ReleaseReservation(reservation!);
            return false;
        }
        if (!StillReserved(reservation!))
            return false;

        bool claimed;
        GuildInviteAcceptanceClaim claim;
        try
        {
            claimed = _invites.TryClaimAcceptance(consumer.UserId, packet.GuildId, packet.FromUserId, packet.InviteRevision,
                consumer.AuthSessionId, packet.CanonicalOperationId, nowUtc, out claim);
        }
        catch
        {
            // This reservation owns the only acquired budget permit until it is activated or released.
            ReleaseReservation(reservation!);
            return false;
        }
        // A matching offer or pending claim takes the existing mutation path. A different newly offered/pending
        // invite is never authority for an older operation: its bytes stay untouched while that operation may only
        // read its own recorded result.

        GuildCommandRequest command = new()
        {
            ProtocolVersion = 2, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch,
            AuthSessionId = consumer.AuthSessionId, ConsumerEpoch = consumer.ConsumerEpoch,
            ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId,
            RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken, OperationId = claimed ? claim.OperationId : packet.CanonicalOperationId,
            Operation = "AcceptInvite", GuildId = claimed ? claim.GuildId : packet.GuildId, FromUserId = claimed ? claim.FromUserId : packet.FromUserId,
            InviteRevision = claimed ? claim.InviteRevision : packet.InviteRevision
        };
        Pending pending = new(session, new NetPeerIdentity(session.ClientPeer), session.RemoteAttemptGeneration,
            session.OwnershipFencingToken, consumer, command, claimed ? claim : null);
        if (!TryActivate(reservation!, pending))
            return false;
        return Start(reservation!, pending, nowUtc);
    }

    internal bool TryDequeue(out RemoteGuildGatewayCompletion? completion) => _completions.TryDequeue(out completion);

    /// <summary>Runs at most the fixed callback budget and releases every completion even if a caller callback throws.</summary>
    internal int Drain(Action<RemoteGuildGatewayCompletion> apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        int drained = 0;
        while (drained < MaximumMainLoopCompletions && TryDequeue(out RemoteGuildGatewayCompletion? completion))
        {
            try { apply(completion!); }
            catch { }
            finally { completion!.Dispose(); }
            drained++;
        }
        return drained;
    }

    private bool TryReserveCommand(Pending pending, out Reservation? reservation)
    {
        lock (_gate)
        {
            reservation = null;
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (_reservations.TryGetValue(pending.Session, out Reservation? existing))
                return existing.Pending is not null && ExactlyEqual(existing.Pending, pending);
            if (!_budget.TryAcquire()) return false;
            reservation = Reserve(pending.Session, pending.Peer, pending.AttemptGeneration, pending.OwnershipFencingToken, pending.Consumer);
            reservation.Pending = pending;
            _reservations.Add(pending.Session, reservation);
            return true;
        }
    }

    private bool TryReserveAccept(GatewaySession session, RemoteGuildConsumer consumer, string identity,
        out Reservation? reservation, out bool alreadyReserved)
    {
        lock (_gate)
        {
            reservation = null;
            alreadyReserved = false;
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (_reservations.TryGetValue(session, out Reservation? existing))
            {
                alreadyReserved = existing.AcceptanceIdentity == identity;
                return alreadyReserved;
            }
            if (!_budget.TryAcquire()) return false;
            reservation = Reserve(session, new NetPeerIdentity(session.ClientPeer), session.RemoteAttemptGeneration,
                session.OwnershipFencingToken, consumer);
            reservation.AcceptanceIdentity = identity;
            _reservations.Add(session, reservation);
            return true;
        }
    }

    private static Reservation Reserve(GatewaySession session, NetPeerIdentity peer, long generation, long ownership, RemoteGuildConsumer consumer)
        => new() { Session = session, Peer = peer, AttemptGeneration = generation, OwnershipFencingToken = ownership, Consumer = consumer };

    private bool StillReserved(Reservation reservation)
    {
        lock (_gate)
            return Volatile.Read(ref _disposed) == 0 && _reservations.TryGetValue(reservation.Session, out Reservation? current) && ReferenceEquals(current, reservation);
    }

    private bool TryActivate(Reservation reservation, Pending pending)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_reservations.TryGetValue(reservation.Session, out Reservation? current) ||
                !ReferenceEquals(current, reservation) || reservation.Pending is not null)
                return false;
            reservation.Pending = pending;
            return true;
        }
    }

    private bool Start(Reservation reservation, Pending pending, DateTime nowUtc)
    {
        try { BeforeWorkerStart?.Invoke(); }
        catch
        {
            ReleaseReservation(reservation);
            return false;
        }
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_reservations.TryGetValue(reservation.Session, out Reservation? current) ||
                !ReferenceEquals(current, reservation) || reservation.Pending != pending || reservation.WorkerStarted)
                return false;
            reservation.WorkerStarted = true;
        }
        _ = CollectAsync(reservation, pending, nowUtc);
        return true;
    }

    private async Task CollectAsync(Reservation reservation, Pending pending, DateTime nowUtc)
    {
        GuildResponse response;
        GuildInviteAcceptanceClaim? claim = pending.AcceptanceClaim;
        bool claimCompleted = false;
        try
        {
            if (pending.Command.Operation == "AcceptInvite" && pending.AcceptanceClaim is not null)
            {
                GuildInviteAcceptanceResult accepted = await _coordinator.AcceptInviteAsync(
                    pending.Consumer, pending.Command.OperationId, _invites, nowUtc, CancellationToken.None,
                    completeClaim: false).ConfigureAwait(false);
                response = accepted.Response;
                claim = accepted.Claim;
                claimCompleted = accepted.ClaimCompleted;
            }
            else if (pending.Command.Operation == "AcceptInvite")
                response = await _coordinator.ReplayRecordedAsync(pending.Consumer, pending.Command, CancellationToken.None).ConfigureAwait(false);
            else
                response = await _coordinator.ExecuteAsync(pending.Consumer, pending.Command, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            response = GuildProgressClient.Fail("Unavailable", pending.Command.OperationId);
        }

        var completion = new RemoteGuildGatewayCompletion(pending.Session, pending.Peer, pending.AttemptGeneration,
            pending.OwnershipFencingToken, pending.Consumer, pending.Command, claim, claimCompleted,
            GuildProgressClient.Clone(response), () => ReleaseReservation(reservation));
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _completions.Enqueue(completion);
                return;
            }
        }
        completion.Dispose();
    }

    private void ReleaseReservation(Reservation reservation)
    {
        lock (_gate)
        {
            if (!_reservations.TryGetValue(reservation.Session, out Reservation? current) || !ReferenceEquals(current, reservation)) return;
            _reservations.Remove(reservation.Session);
            _budget.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        int releaseCount;
        lock (_gate)
        {
            releaseCount = _reservations.Count;
            _reservations.Clear();
        }
        for (int i = 0; i < releaseCount; i++) _budget.Release();
        while (_completions.TryDequeue(out RemoteGuildGatewayCompletion? completion)) completion.Dispose();
    }

    private static bool ExactlyEqual(Pending a, Pending b) => a.Consumer == b.Consumer && a.AcceptanceClaim == b.AcceptanceClaim &&
        JsonSerializer.Serialize(a.Command) == JsonSerializer.Serialize(b.Command);
    private static GuildCommandRequest Freeze(GuildCommandRequest r) => new()
    {
        ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId,
        ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId,
        RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, OperationId = r.OperationId, Operation = r.Operation,
        Name = r.Name, GuildId = r.GuildId, FromUserId = r.FromUserId, InviteRevision = r.InviteRevision, TargetUserId = r.TargetUserId
    };
    private static bool Matches(RemoteGuildConsumer c, GuildCommandRequest r) => c.UserId == r.UserId && c.AuthSessionId == r.AuthSessionId &&
        c.SessionEpoch == r.SessionEpoch && c.ConsumerEpoch == r.ConsumerEpoch && c.ConsumerClaimId == r.ConsumerClaimId &&
        c.GatewayInstanceId == r.GatewayInstanceId && c.RoutingOwnerFencingToken == r.RoutingOwnerFencingToken;
    private static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
}

/// <summary>Immutable worker result. <see cref="CanApplyTo"/> is required before any externally visible effect.</summary>
internal sealed class RemoteGuildGatewayCompletion : IDisposable
{
    private Action? _release;
    internal RemoteGuildGatewayCompletion(GatewaySession session, NetPeerIdentity peer, long generation, long ownership,
        RemoteGuildConsumer consumer, GuildCommandRequest command, GuildInviteAcceptanceClaim? claim, bool claimCompleted,
        GuildResponse response, Action release)
    {
        Session = session; Peer = peer; AttemptGeneration = generation; OwnershipFencingToken = ownership;
        Consumer = consumer; Command = command; AcceptanceClaim = claim; ClaimCompleted = claimCompleted;
        Response = response; _release = release;
    }
    internal GatewaySession Session { get; }
    internal NetPeerIdentity Peer { get; }
    internal long AttemptGeneration { get; }
    internal long OwnershipFencingToken { get; }
    internal RemoteGuildConsumer Consumer { get; }
    internal GuildCommandRequest Command { get; }
    internal GuildInviteAcceptanceClaim? AcceptanceClaim { get; }
    internal bool ClaimCompleted { get; }
    internal GuildResponse Response { get; }

    internal bool CanApplyTo(GatewaySession session) => ReferenceEquals(Session, session) && Peer.Matches(session.ClientPeer) &&
        AttemptGeneration == session.RemoteAttemptGeneration && OwnershipFencingToken > 0 &&
        OwnershipFencingToken == session.OwnershipFencingToken && session.RemoteGuildConsumer is RemoteGuildConsumer current && current == Consumer;

    /// <summary>Transfers this single completion lease to the correlated post-command read exactly once.</summary>
    internal Action? DetachRelease()
    {
        Action? release = Interlocked.Exchange(ref _release, null);
        if (release is null) return null;
        int released = 0;
        // The caller may retry cleanup after a ReadBridge admission failure.  The transferred API boundary
        // remains a lease: every holder can invoke it, but only the first invocation reaches its reservation.
        return () => { if (Interlocked.Exchange(ref released, 1) == 0) release(); };
    }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

/// <summary>Pure v2 guild framing and canonical-cache rules. Presence is an output overlay and is never cached.</summary>
internal sealed record RemoteGuildSnapshot(
    string GuildId,
    string Name,
    string MasterUserId,
    long Revision,
    IReadOnlyList<RemoteGuildMember> Members);

internal readonly record struct RemoteGuildMember(string UserId, long JoinOrder);

internal static class RemoteGuildWire
{
    internal static bool TryCreateOwnSnapshotCandidate(GatewaySession session, GuildResponse incoming,
        out RemoteGuildSnapshot? candidate, out bool absence)
    {
        candidate = null; absence = false;
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.Outcome == "InvalidState" && !incoming.Recorded && incoming.OperationId.Length == 0 &&
            incoming.GuildId.Length == 0 && incoming.GuildName.Length == 0 && incoming.MasterUserId.Length == 0 &&
            incoming.Revision == 0 && incoming.Members.Length == 0 && incoming.Message is not null && incoming.Message.Length <= 1024)
        {
            absence = true;
            return true;
        }
        if (!ValidSnapshot(incoming)) return false;
        RemoteGuildSnapshot canonical = Canonicalize(incoming);
        RemoteGuildSnapshot? current = session.RemoteGuildSnapshot;
        if (current is not null)
        {
            if (canonical.Revision < current.Revision || canonical.Revision == current.Revision && !ExactlyEqual(current, canonical)) return false;
            if (canonical.Revision == current.Revision) canonical = current;
        }
        candidate = canonical;
        return true;
    }

    internal static void CommitOwnSnapshotCandidate(GatewaySession session, RemoteGuildSnapshot? candidate, bool absence)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (absence) session.RemoteGuildSnapshot = null; else session.RemoteGuildSnapshot = candidate ?? throw new ArgumentNullException(nameof(candidate));
    }

    internal static bool TryInstallSnapshot(GatewaySession session, GuildResponse incoming)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(incoming);
        if (!TryCreateOwnSnapshotCandidate(session, incoming, out RemoteGuildSnapshot? canonical, out bool absence) || absence) return false;
        CommitOwnSnapshotCandidate(session, canonical, false);
        return true;
    }

    internal static bool TryCreateStateFrames(GatewaySession session, RemoteGuildSnapshot snapshot,
        Func<string, (string ZoneName, bool IsOnline)> presence, out IReadOnlyList<object> frames, string sourceOperationId = "")
    {
        frames = Array.Empty<object>();
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(presence);
        if (!ValidSnapshot(snapshot) || session.RemoteGuildBatchSequence == long.MaxValue ||
            sourceOperationId.Length != 0 && !CanonicalGuid(sourceOperationId)) return false;
        long sequence = checked(session.RemoteGuildBatchSequence + 1);
        RemoteGuildMember[] members = snapshot.Members.OrderBy(member => member.JoinOrder).ToArray();
        if (members.Length > 50) return false;
        var emitted = new List<object>(members.Length + 2)
        {
            new GuildState2BeginPacket { ProtocolVersion = 2, BatchSequence = sequence, GuildId = snapshot.GuildId,
                Revision = snapshot.Revision, Name = snapshot.Name, MasterUserId = snapshot.MasterUserId, MemberCount = members.Length,
                SourceOperationId = sourceOperationId }
        };
        for (int index = 0; index < members.Length; index++)
        {
            RemoteGuildMember member = members[index];
            (string zone, bool online) = presence(member.UserId);
            emitted.Add(new GuildState2MemberPacket { ProtocolVersion = 2, BatchSequence = sequence, GuildId = snapshot.GuildId,
                Revision = snapshot.Revision, MemberIndex = index, JoinOrder = member.JoinOrder, UserId = member.UserId,
                ZoneName = zone ?? string.Empty, IsOnline = online });
        }
        emitted.Add(new GuildState2EndPacket { ProtocolVersion = 2, BatchSequence = sequence, GuildId = snapshot.GuildId,
            Revision = snapshot.Revision, MemberCount = members.Length, SourceOperationId = sourceOperationId });
        session.RemoteGuildBatchSequence = sequence;
        frames = emitted;
        return true;
    }

    /// <summary>Materializes and validates the full batch without consuming a sequence.</summary>
    internal static bool TryPrebuildStateFrames(GatewaySession session, RemoteGuildSnapshot snapshot,
        Func<string, (string ZoneName, bool IsOnline)> presence, out IReadOnlyList<object> frames, string sourceOperationId = "")
    {
        long saved = session.RemoteGuildBatchSequence;
        if (!TryCreateStateFrames(session, snapshot, presence, out frames, sourceOperationId)) return false;
        session.RemoteGuildBatchSequence = saved;
        return true;
    }

    /// <summary>Projects a current caller which is no longer a member.  No remote guild identity is retained.</summary>
    internal static bool TryCreateEmptyStateFrames(GatewaySession session, out IReadOnlyList<object> frames, string sourceOperationId = "")
    {
        frames = Array.Empty<object>();
        ArgumentNullException.ThrowIfNull(session);
        if (session.RemoteGuildBatchSequence == long.MaxValue || sourceOperationId.Length != 0 && !CanonicalGuid(sourceOperationId)) return false;
        long sequence = checked(session.RemoteGuildBatchSequence + 1);
        frames = new object[]
        {
            new GuildState2BeginPacket { ProtocolVersion = 2, BatchSequence = sequence, GuildId = string.Empty,
                Revision = 0, Name = string.Empty, MasterUserId = string.Empty, MemberCount = 0, SourceOperationId = sourceOperationId },
            new GuildState2EndPacket { ProtocolVersion = 2, BatchSequence = sequence, GuildId = string.Empty,
                Revision = 0, MemberCount = 0, SourceOperationId = sourceOperationId },
        };
        session.RemoteGuildBatchSequence = sequence;
        return true;
    }

    internal static bool TryPrebuildEmptyStateFrames(GatewaySession session, out IReadOnlyList<object> frames, string sourceOperationId = "")
    {
        long saved = session.RemoteGuildBatchSequence;
        if (!TryCreateEmptyStateFrames(session, out frames, sourceOperationId)) return false;
        session.RemoteGuildBatchSequence = saved;
        return true;
    }

    internal static GuildTerminal2Packet Terminal(GuildCommandRequest command, GuildResponse response) => new()
    {
        ProtocolVersion = 2, OperationId = command.OperationId, Operation = command.Operation, Outcome = response.Outcome,
        Recorded = response.Recorded, GuildId = response.GuildId, Revision = response.Revision, Message = response.Message
    };

    private static bool ValidSnapshot(GuildResponse snapshot)
    {
        if (snapshot.GuildId.Length == 0 || snapshot.GuildName.Length == 0 || snapshot.Revision <= 0 || snapshot.Members is null ||
            snapshot.Members.Length > 50 || snapshot.Message.Length != 0) return false;
        if (snapshot.Members.Length == 0) return snapshot.MasterUserId == string.Empty;
        if (snapshot.Members[0] is null || snapshot.Members[0].UserId != snapshot.MasterUserId) return false;
        long previous = 0;
        var users = new HashSet<string>(StringComparer.Ordinal);
        foreach (ContractGuildMember member in snapshot.Members)
            if (member is null || string.IsNullOrWhiteSpace(member.UserId) || member.JoinOrder <= previous || !users.Add(member.UserId)) return false;
            else previous = member.JoinOrder;
        return true;
    }

    private static bool ValidSnapshot(RemoteGuildSnapshot snapshot)
    {
        if (snapshot.GuildId.Length == 0 || snapshot.Name.Length == 0 || snapshot.Revision <= 0 || snapshot.Members.Count > 50) return false;
        if (snapshot.Members.Count == 0) return snapshot.MasterUserId == string.Empty;
        if (snapshot.Members[0].UserId != snapshot.MasterUserId) return false;
        long previous = 0;
        var users = new HashSet<string>(StringComparer.Ordinal);
        foreach (RemoteGuildMember member in snapshot.Members)
            if (string.IsNullOrWhiteSpace(member.UserId) || member.JoinOrder <= previous || !users.Add(member.UserId)) return false;
            else previous = member.JoinOrder;
        return true;
    }

    private static RemoteGuildSnapshot Canonicalize(GuildResponse source) => new(source.GuildId, source.GuildName,
        source.MasterUserId, source.Revision, source.Members.OrderBy(member => member.JoinOrder)
            .Select(member => new RemoteGuildMember(member.UserId, member.JoinOrder)).ToArray());
    private static bool ExactlyEqual(RemoteGuildSnapshot a, RemoteGuildSnapshot b) => a.GuildId == b.GuildId && a.Name == b.Name &&
        a.MasterUserId == b.MasterUserId && a.Revision == b.Revision && a.Members.SequenceEqual(b.Members);
    private static bool CanonicalGuid(string value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
}

/// <summary>
/// B1 read/effect seam. It performs no UDP or Redis realtime wiring itself; B2 consumes its completions on the
/// main loop, verifies the captured tuple, then supplies the publishing delegate.
/// </summary>
internal sealed record RemoteGuildPostCommand(GuildCommandRequest Command, GuildResponse TerminalResponse,
    GuildInviteAcceptanceClaim? AcceptanceClaim);

internal sealed class RemoteGuildReadBridge : IDisposable
{
    internal const int MaximumMainLoopCompletions = 32;
    private enum Kind { OwnSnapshot, InviteEligibility }
    private sealed record Pending(GatewaySession Session, NetPeerIdentity Peer, long AttemptGeneration,
        long OwnershipFencingToken, RemoteGuildConsumer Consumer, long ReadGeneration, Kind Kind, string TargetUserId,
        RemoteGuildPostCommand? PostCommand, Action? TransferredRelease);
    private readonly RemoteGuildCoordinator _coordinator;
    private readonly IGuildInviteStore _invites;
    private readonly RemoteGuildOperationBudget _budget;
    private readonly object _gate = new();
    private readonly Dictionary<GatewaySession, Pending> _pending = [];
    private readonly Dictionary<GatewaySession, Pending> _postPending = [];
    private readonly ConcurrentQueue<RemoteGuildReadCompletion> _completions = new();
    private int _disposed;

    internal Action? BeforeWorkerStart { get; set; }
    internal RemoteGuildReadBridge(RemoteGuildCoordinator coordinator, IGuildInviteStore invites,
        RemoteGuildOperationBudget? budget = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _invites = invites ?? throw new ArgumentNullException(nameof(invites));
        _budget = budget ?? new RemoteGuildOperationBudget(MaximumMainLoopCompletions);
    }
    internal int OutstandingCompletionPermits => _budget.Count;
    internal int QueuedCompletionCount => _completions.Count;

    internal bool TryBeginOwnSnapshot(GatewaySession session) => TryBegin(session, Kind.OwnSnapshot, string.Empty, null);
    /// <summary>A GuildChanged hint is never authoritative: it always re-queries OwnSnapshot.</summary>
    internal bool TryBeginGuildChangedHint(GatewaySession session) => TryBeginOwnSnapshot(session);
    /// <summary>Starts the only read allowed to project a recorded mutation and defer its exact terminal.</summary>
    internal bool TryBeginPostCommandOwnSnapshot(GatewaySession session, GuildCommandRequest command, GuildResponse response,
        GuildInviteAcceptanceClaim? acceptanceClaim, Action transferredRelease)
    {
        ArgumentNullException.ThrowIfNull(command); ArgumentNullException.ThrowIfNull(response);
        if (response.Outcome != "Changed" || !response.Recorded || response.OperationId != command.OperationId) return false;
        return TryBegin(session, Kind.OwnSnapshot, string.Empty,
            new RemoteGuildPostCommand(Clone(command), GuildProgressClient.Clone(response), acceptanceClaim), transferredRelease);
    }
    internal bool TryBeginInviteEligibility(GatewaySession session, GuildInviteRequest2Packet packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        return packet.ProtocolVersion == 2 && TryBegin(session, Kind.InviteEligibility, packet.TargetUserId, null);
    }

    internal bool TryDecline(GatewaySession session, GuildDeclineInviteRequest2Packet packet)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(packet);
        if (packet.ProtocolVersion != 2 || session.RemoteGuildConsumer is null || packet.InviteRevision <= 0 ||
            string.IsNullOrWhiteSpace(packet.GuildId) || string.IsNullOrWhiteSpace(packet.FromUserId)) return false;
        try { return _invites.TryRemoveExact(session.UserId, packet.GuildId, packet.FromUserId, packet.InviteRevision); }
        catch { return false; }
    }

    internal bool TryDequeue(out RemoteGuildReadCompletion? completion) => _completions.TryDequeue(out completion);

    private bool TryBegin(GatewaySession session, Kind kind, string targetUserId, RemoteGuildPostCommand? postCommand, Action? transferredRelease = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.RemoteGuildConsumer is not RemoteGuildConsumer consumer ||
            kind == Kind.InviteEligibility && (string.IsNullOrWhiteSpace(targetUserId) || targetUserId == consumer.UserId)) return false;
        Pending? pending;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (postCommand is null)
            {
                if (_postPending.ContainsKey(session) || session.RemoteGuildPostCommand is not null) return false;
                if (_pending.TryGetValue(session, out Pending? existing))
                    return existing.Kind == kind && existing.TargetUserId == targetUserId && existing.Consumer == consumer;
            }
            else
            {
                if (_postPending.ContainsKey(session) || session.RemoteGuildPostCommand is not null) return false;
            }
            if (session.RemoteGuildReadGeneration == long.MaxValue || transferredRelease is null && !_budget.TryAcquire()) return false;
            pending = new Pending(session, new NetPeerIdentity(session.ClientPeer), session.RemoteAttemptGeneration,
                session.OwnershipFencingToken, consumer, checked(session.RemoteGuildReadGeneration + 1), kind, targetUserId, postCommand, transferredRelease);
            session.RemoteGuildReadGeneration = pending.ReadGeneration;
            if (postCommand is null) _pending.Add(session, pending); else { _postPending.Add(session, pending); session.RemoteGuildPostCommand = postCommand; }
        }
        try { BeforeWorkerStart?.Invoke(); }
        catch { Release(pending!); return false; }
        lock (_gate)
        {
            Dictionary<GatewaySession, Pending> owner = pending!.PostCommand is null ? _pending : _postPending;
            if (Volatile.Read(ref _disposed) != 0 || !owner.TryGetValue(session, out Pending? current) || !ReferenceEquals(current, pending)) return false;
        }
        _ = CollectAsync(pending!);
        return true;
    }

    private async Task CollectAsync(Pending pending)
    {
        GuildResponse response;
        try
        {
            response = pending.Kind == Kind.OwnSnapshot
                ? await _coordinator.OwnSnapshotAsync(pending.Consumer, CancellationToken.None).ConfigureAwait(false)
                : await _coordinator.InviteEligibilityAsync(pending.Consumer, pending.TargetUserId, CancellationToken.None).ConfigureAwait(false);
        }
        catch { response = GuildProgressClient.Fail("Unavailable", string.Empty); }
        var completion = new RemoteGuildReadCompletion(pending.Session, pending.Peer, pending.AttemptGeneration,
            pending.OwnershipFencingToken, pending.Consumer, pending.ReadGeneration, pending.Kind == Kind.OwnSnapshot, pending.TargetUserId, pending.PostCommand,
            GuildProgressClient.Clone(response), () => Release(pending));
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) == 0) { _completions.Enqueue(completion); return; }
        }
        completion.Dispose();
    }

    private void Release(Pending pending)
    {
        lock (_gate)
        {
            Dictionary<GatewaySession, Pending> owner = pending.PostCommand is null ? _pending : _postPending;
            if (!owner.TryGetValue(pending.Session, out Pending? current) || !ReferenceEquals(current, pending)) return;
            owner.Remove(pending.Session);
            if (pending.PostCommand is not null && ReferenceEquals(pending.Session.RemoteGuildPostCommand, pending.PostCommand))
                pending.Session.RemoteGuildPostCommand = null;
            if (pending.TransferredRelease is null) _budget.Release(); else pending.TransferredRelease();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        int releaseCount; List<Action> transferred = [];
        lock (_gate)
        {
            Pending[] all = [.. _pending.Values, .. _postPending.Values];
            releaseCount = all.Count(pending => pending.TransferredRelease is null);
            transferred.AddRange(all.Where(pending => pending.TransferredRelease is not null).Select(pending => pending.TransferredRelease!));
            _pending.Clear(); _postPending.Clear();
        }
        for (int i = 0; i < releaseCount; i++) _budget.Release();
        foreach (Action release in transferred) release();
        while (_completions.TryDequeue(out RemoteGuildReadCompletion? completion)) completion.Dispose();
    }

    private static GuildCommandRequest Clone(GuildCommandRequest r) => new()
    {
        ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId,
        ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId,
        RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, OperationId = r.OperationId, Operation = r.Operation,
        Name = r.Name, GuildId = r.GuildId, FromUserId = r.FromUserId, InviteRevision = r.InviteRevision, TargetUserId = r.TargetUserId,
    };
}

internal sealed class RemoteGuildReadCompletion : IDisposable
{
    private Action? _release;
    internal RemoteGuildReadCompletion(GatewaySession session, NetPeerIdentity peer, long generation, long ownership,
        RemoteGuildConsumer consumer, long readGeneration, bool isOwnSnapshot, string targetUserId, RemoteGuildPostCommand? postCommand,
        GuildResponse response, Action release)
    {
        Session = session; Peer = peer; AttemptGeneration = generation; OwnershipFencingToken = ownership; Consumer = consumer;
        ReadGeneration = readGeneration; IsOwnSnapshot = isOwnSnapshot; TargetUserId = targetUserId; PostCommand = postCommand; Response = response; _release = release;
    }
    internal GatewaySession Session { get; }
    internal NetPeerIdentity Peer { get; }
    internal long AttemptGeneration { get; }
    internal long OwnershipFencingToken { get; }
    internal RemoteGuildConsumer Consumer { get; }
    internal long ReadGeneration { get; }
    internal bool IsOwnSnapshot { get; }
    internal string TargetUserId { get; }
    internal RemoteGuildPostCommand? PostCommand { get; }
    internal GuildResponse Response { get; }
    internal bool CanApplyTo(GatewaySession session) => ReferenceEquals(Session, session) && Peer.Matches(session.ClientPeer) &&
        AttemptGeneration == session.RemoteAttemptGeneration && ReadGeneration == session.RemoteGuildReadGeneration && OwnershipFencingToken > 0 && OwnershipFencingToken == session.OwnershipFencingToken &&
        session.RemoteGuildConsumer is RemoteGuildConsumer current && current == Consumer;

    internal bool TryApplyOwnSnapshot(GatewaySession session)
    {
        if (!IsOwnSnapshot || !CanApplyTo(session)) return false;
        if (!RemoteGuildWire.TryCreateOwnSnapshotCandidate(session, Response, out RemoteGuildSnapshot? candidate, out bool absence)) return false;
        RemoteGuildWire.CommitOwnSnapshotCandidate(session, candidate, absence);
        return true;
    }

    /// <summary>Issues the exact delivery first, then invokes the realtime publisher with that issued identity.</summary>
    internal bool TryIssueAndPublishInvite(GatewaySession session, IGuildInviteStore invites, DateTime nowUtc,
        TimeSpan lifetime, Action<GuildInviteDelivery2Packet> publish)
    {
        ArgumentNullException.ThrowIfNull(invites); ArgumentNullException.ThrowIfNull(publish);
        if (IsOwnSnapshot || !CanApplyTo(session) || Response.Outcome != "Changed" || Response.Recorded ||
            Response.GuildId.Length == 0 || Response.GuildName.Length == 0 || Response.MasterUserId != Consumer.UserId ||
            Response.Revision <= 0 || Response.Members.Length != 0 || lifetime <= TimeSpan.Zero) return false;
        try
        {
            if (!invites.TryIssue(TargetUserId, Response.GuildId, Consumer.UserId, nowUtc.Add(lifetime), nowUtc, out GuildInviteRecord issued, out _)) return false;
            publish(new GuildInviteDelivery2Packet { ProtocolVersion = 2, GuildId = issued.GuildId, GuildName = Response.GuildName,
                FromUserId = issued.FromUserId, InviteRevision = issued.Revision,
                ExpiresInSec = checked((int)Math.Ceiling(lifetime.TotalSeconds)) });
            return true;
        }
        catch { return false; }
    }
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
