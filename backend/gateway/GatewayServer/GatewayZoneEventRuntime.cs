using System.Diagnostics;
using System.Security.Cryptography;
using Seamless.Progression;

namespace GatewayServer;

/// <summary>Owns E2a's immutable admission-commit obligations. Network ownership is supplied by the host.</summary>
internal sealed class GatewayZoneEventRuntime : IDisposable
{
    internal const int MaximumCommitObligations = 32;
    internal const int MaximumReliableControlQueue = 64;
    private readonly Func<GatewayZoneEventAuthority, bool> _isCurrentOrigin;
    private readonly Func<ZoneAdmissionCommitted2Packet, GatewayZoneEventAuthority?> _resolveCurrentTransport;
    private readonly Func<GatewayZoneEventAuthority, ZoneAdmissionCommitted2Packet, bool> _send;
    private readonly Func<long> _monotonicTimestamp;
    private readonly int _maximumActivePlacementsPerZone;
    private readonly int _maximumActiveAdmissions;
    private readonly Dictionary<string, PendingAdmissionCommit> _commits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ZoneAdmissionCommitted2Packet> _activeAdmissions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _activePlacementsByUser = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _disposed;

    internal GatewayZoneEventRuntime(Func<GatewayZoneEventAuthority, bool> isCurrentOrigin,
        Func<ZoneAdmissionCommitted2Packet, GatewayZoneEventAuthority?> resolveCurrentTransport,
        Func<GatewayZoneEventAuthority, ZoneAdmissionCommitted2Packet, bool> send,
        Func<long>? monotonicTimestamp = null,
        int maximumActivePlacementsPerZone = MaximumCommitObligations,
        int maximumRegisteredZones = 1)
    {
        if (maximumActivePlacementsPerZone <= 0) throw new ArgumentOutOfRangeException(nameof(maximumActivePlacementsPerZone));
        if (maximumRegisteredZones <= 0) throw new ArgumentOutOfRangeException(nameof(maximumRegisteredZones));
        _isCurrentOrigin = isCurrentOrigin ?? throw new ArgumentNullException(nameof(isCurrentOrigin));
        _resolveCurrentTransport = resolveCurrentTransport ?? throw new ArgumentNullException(nameof(resolveCurrentTransport));
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _monotonicTimestamp = monotonicTimestamp ?? Stopwatch.GetTimestamp;
        _maximumActivePlacementsPerZone = maximumActivePlacementsPerZone;
        try { _maximumActiveAdmissions = checked(maximumActivePlacementsPerZone * maximumRegisteredZones); }
        catch (OverflowException) { throw new ArgumentOutOfRangeException(nameof(maximumRegisteredZones)); }
    }

    internal int PendingCommitCount { get { lock (_gate) return _commits.Values.Count(value => value.Active); } }
    internal int ReservedCommitCount { get { lock (_gate) return _commits.Values.Count(value => !value.Active); } }
    internal int ActiveAdmissionCount { get { lock (_gate) return _activeAdmissions.Count; } }

    /// <summary>Immutable copy of the one active C2 authority used by Gather permit packets.</summary>
    internal readonly record struct ActiveAdmissionSnapshot(
        string SessionId, string UserId, string AuthSessionId, long SessionEpoch, long ConsumerEpoch,
        string ConsumerClaimId, string GatewayInstanceId, long RoutingOwnerFencingToken,
        string PlacementId, string ZoneId, string ZoneName, long ZoneGeneration,
        string AdmissionAttemptId, string AdmissionPurpose, string TransferId, object ZonePeer)
    {
        internal ZoneAdmissionCommitted2Packet CopyCommit() => new()
        {
            SessionId = SessionId, UserId = UserId, AuthSessionId = AuthSessionId, SessionEpoch = SessionEpoch,
            ConsumerEpoch = ConsumerEpoch, ConsumerClaimId = ConsumerClaimId, GatewayInstanceId = GatewayInstanceId,
            RoutingOwnerFencingToken = RoutingOwnerFencingToken, PlacementId = PlacementId, ZoneId = ZoneId,
            ZoneName = ZoneName, ZoneGeneration = ZoneGeneration, AdmissionAttemptId = AdmissionAttemptId,
            AdmissionPurpose = AdmissionPurpose, TransferId = TransferId,
        };
    }

    internal sealed class EventSourceLease : IDisposable
    {
        private GatewayZoneEventRuntime? _owner;
        private readonly string _placementId;
        private readonly ZoneAdmissionCommitted2Packet _packet;
        private readonly GatewayZoneEventAuthority _authority;
        private readonly long _expiresUnixMilliseconds;
        private readonly bool _allowTransferReservation;
        internal EventSourceLease(GatewayZoneEventRuntime owner, string placementId, ZoneAdmissionCommitted2Packet packet,
            GatewayZoneEventAuthority authority, long expiresUnixMilliseconds,bool allowTransferReservation=false)
        { _owner = owner; _placementId = placementId; _packet = packet; _authority=authority; _expiresUnixMilliseconds=expiresUnixMilliseconds;_allowTransferReservation=allowTransferReservation; }
        internal bool IsCurrent => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < _expiresUnixMilliseconds &&
            Volatile.Read(ref _owner)?.IsCurrent(_placementId, _packet, _authority,_allowTransferReservation) == true;
        public void Dispose() => Interlocked.Exchange(ref _owner, null);
    }

    /// <summary>
    /// Opaque authority minted from one completed, terminal event-ingress operation.  Callers cannot
    /// combine an envelope, payload hash, response, and lease from different requests.
    /// </summary>
    internal sealed class ValidatedEventCompletion : IDisposable
    {
        private EventSourceLease? _sourceLease;
        private readonly ProgressServerEventEnvelope _envelope;

        private ValidatedEventCompletion(EventSourceLease sourceLease, ActiveAdmissionSnapshot destination,
            ProgressServerEventEnvelope envelope, string savedBytesSha256)
        {
            _sourceLease = sourceLease;
            Destination = destination;
            _envelope = CopyEnvelope(envelope);
            SavedBytesSha256 = savedBytesSha256;
        }

        internal ActiveAdmissionSnapshot Destination { get; }
        internal ProgressServerEventEnvelope Envelope => CopyEnvelope(_envelope);
        internal string SavedBytesSha256 { get; }
        internal bool IsCurrent => Volatile.Read(ref _sourceLease)?.IsCurrent == true;

        internal static bool TryCreate(GatewayZoneEventRuntime owner, ZoneEventTransportCompletion completion,
            GatewayZoneEventAuthority authority, out ValidatedEventCompletion? validated,bool allowTransferReservation=false)
        {
            validated = null;
            if (!owner.TryValidateCompletedEventCore(completion, authority, out EventSourceLease? sourceLease,
                out ActiveAdmissionSnapshot destination, out ProgressServerEventEnvelope envelope, out string savedBytesSha256,allowTransferReservation) || sourceLease is null)
                return false;
            validated = new ValidatedEventCompletion(sourceLease, destination, envelope, savedBytesSha256);
            return true;
        }

        public void Dispose() => Interlocked.Exchange(ref _sourceLease, null)?.Dispose();
    }

    /// <summary>
    /// Revalidates a complete production ingress result against the current registered Zone and
    /// active destination C2 immediately before it can become transfer-retirement authority.
    /// </summary>
    internal bool TryValidateCompletedEvent(ZoneEventTransportCompletion completion, GatewayZoneEventAuthority authority,
        out ValidatedEventCompletion? validated) => ValidatedEventCompletion.TryCreate(this, completion, authority, out validated);

    internal bool TryValidateCompletedTransferEvent(ZoneEventTransportCompletion completion,GatewayZoneEventAuthority authority,
        out ValidatedEventCompletion? validated)=>ValidatedEventCompletion.TryCreate(this,completion,authority,out validated,allowTransferReservation:true);

    private bool TryValidateCompletedEventCore(ZoneEventTransportCompletion completion, GatewayZoneEventAuthority authority,
        out EventSourceLease? sourceLease, out ActiveAdmissionSnapshot destination,
        out ProgressServerEventEnvelope envelope, out string savedBytesSha256,bool allowTransferReservation)
    {
        sourceLease = null; destination = default; envelope = new ProgressServerEventEnvelope(); savedBytesSha256 = string.Empty;
        if (completion is null || authority is null || !completion.IsCurrent || completion.Ack is not ZoneOutboxTerminalAck ack ||
            completion.Response is not ProgressServerEventResponse response || !response.Recorded || response.EventId != ack.EventId)
            return false;

        ZoneEventTransportSource source = completion.Source;
        byte[] savedBytes = source.SavedBytes;
        string computedHash = Convert.ToHexString(SHA256.HashData(savedBytes)).ToLowerInvariant();
        if (computedHash != source.SavedBytesSha256 || computedHash != ack.SavedBytesSha256 || !ack.Recorded ||
            ack.AttemptId != source.AttemptId || ack.PlacementId != source.Envelope.PlacementId ||
            ack.RuntimeGeneration != source.Lease.RuntimeGeneration || ack.FencingToken != source.Lease.FencingToken ||
            ack.EventId != source.Envelope.EventId || ack.EventSequence != source.Envelope.EventSequence ||
            ack.EventKind != source.Envelope.EventKind || ack.Outcome != response.Outcome ||
            !ProgressEventClient.IsAckEligible(response, source.Envelope) ||
            !ZoneProgressEventDecoder.TryDecode(savedBytes, out ProgressServerEventEnvelope decoded) || !SameEnvelope(decoded, source.Envelope) ||
            !(allowTransferReservation?TryAcquireTransferEventSource(source,authority,out destination,out sourceLease):TryAcquireEventSource(source, authority, out destination, out sourceLease)) || sourceLease is null)
            return false;

        envelope = decoded; savedBytesSha256 = computedHash;
        return true;
    }

    /// <summary>Resolves durable producer authority without requiring a connected client session.</summary>
    internal bool TryAcquireEventSource(ZoneEventTransportSource source, GatewayZoneEventAuthority authority,
        out ActiveAdmissionSnapshot snapshot, out EventSourceLease? lease)
    {
        snapshot = default; lease = null;
        if (source is null || authority is null || !_isCurrentOrigin(authority) ||
            !ReferenceEquals(source.Authority.RegisteredPeer, authority.Peer) || !ReferenceEquals(source.Authority.RegisteredZone, authority.RegisteredZone) ||
            source.Authority.ConnectionAttempt != authority.ConnectionAttempt || source.Authority.ZoneReference != authority.RegistrationReference.ToString("D") ||
            source.Authority.CurrentZoneId != authority.ZoneManagerId || source.Authority.RegistryGeneration != authority.ZoneGeneration ||
            source.Authority.HostGeneration != authority.HostGeneration || source.Lease.Mode != "Active" ||
            source.Lease.RuntimeGeneration != authority.ZoneGeneration || source.Lease.ExpiresUnixMilliseconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            return false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            ProgressServerEventEnvelope envelope = source.Envelope;
            if (!_activeAdmissions.TryGetValue(envelope.PlacementId, out ZoneAdmissionCommitted2Packet? packet) ||
                packet.UserId != envelope.UserId || packet.SessionEpoch != envelope.SessionEpoch || packet.ZoneId != envelope.ZoneId ||
                packet.ZoneName != authority.ZoneName || packet.ZoneGeneration != authority.ZoneGeneration ||
                source.Lease.UserId != packet.UserId || source.Lease.SessionEpoch != packet.SessionEpoch ||
                source.Lease.PlacementId != packet.PlacementId || source.Lease.ZoneId != packet.ZoneId)
                return false;
            snapshot = new ActiveAdmissionSnapshot(packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch,
                packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId,
                packet.AdmissionPurpose, packet.TransferId, authority.Peer);
            lease = new EventSourceLease(this, packet.PlacementId, packet, authority, source.Lease.ExpiresUnixMilliseconds);
            return true;
        }
    }

    private bool IsCurrent(string placementId, ZoneAdmissionCommitted2Packet packet)
    {
        lock (_gate) return Volatile.Read(ref _disposed) == 0 && _activeAdmissions.TryGetValue(placementId, out ZoneAdmissionCommitted2Packet? current) &&
            ReferenceEquals(current, packet);
    }
    private bool IsCurrent(string placementId,ZoneAdmissionCommitted2Packet packet,GatewayZoneEventAuthority authority)
    {return _isCurrentOrigin(authority)&&IsCurrent(placementId,packet);}

    private bool IsCurrent(string placementId,ZoneAdmissionCommitted2Packet packet,GatewayZoneEventAuthority authority,bool allowTransferReservation)
    {
        if(!allowTransferReservation)return IsCurrent(placementId,packet,authority);
        lock(_gate)
        {
            if(Volatile.Read(ref _disposed)!=0||!_isCurrentOrigin(authority))return false;
            if(_activeAdmissions.TryGetValue(placementId,out ZoneAdmissionCommitted2Packet? active)&&active.EqualsTuple(packet))return true;
            return _commits.TryGetValue(packet.SessionId,out PendingAdmissionCommit? pending)&&!pending.Active&&
                ReferenceEquals(pending.Packet,packet)&&pending.Packet.EqualsTuple(packet);
        }
    }

    private bool TryAcquireTransferEventSource(ZoneEventTransportSource source,GatewayZoneEventAuthority authority,
        out ActiveAdmissionSnapshot snapshot,out EventSourceLease? lease)
    {
        if(TryAcquireEventSource(source,authority,out snapshot,out lease))return true;
        snapshot=default;lease=null;
        if(source is null||authority is null||!_isCurrentOrigin(authority)||
            !ReferenceEquals(source.Authority.RegisteredPeer,authority.Peer)||!ReferenceEquals(source.Authority.RegisteredZone,authority.RegisteredZone)||
            source.Authority.ConnectionAttempt!=authority.ConnectionAttempt||source.Authority.ZoneReference!=authority.RegistrationReference.ToString("D")||
            source.Authority.CurrentZoneId!=authority.ZoneManagerId||source.Authority.RegistryGeneration!=authority.ZoneGeneration||
            source.Authority.HostGeneration!=authority.HostGeneration||source.Lease.Mode!="Active"||
            source.Lease.RuntimeGeneration!=authority.ZoneGeneration||source.Lease.ExpiresUnixMilliseconds<=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())return false;
        lock(_gate)
        {
            if(Volatile.Read(ref _disposed)!=0)return false;
            ProgressServerEventEnvelope envelope=source.Envelope;
            PendingAdmissionCommit[] matches=_commits.Values.Where(value=>!value.Active&&value.Packet.PlacementId==envelope.PlacementId).Take(2).ToArray();
            if(matches.Length!=1)return false;
            ZoneAdmissionCommitted2Packet packet=matches[0].Packet;
            if(packet.AdmissionPurpose!="Transfer"||string.IsNullOrEmpty(packet.TransferId)||packet.UserId!=envelope.UserId||packet.SessionEpoch!=envelope.SessionEpoch||
                packet.ZoneId!=envelope.ZoneId||packet.ZoneName!=authority.ZoneName||packet.ZoneGeneration!=authority.ZoneGeneration||
                source.Lease.UserId!=packet.UserId||source.Lease.SessionEpoch!=packet.SessionEpoch||source.Lease.PlacementId!=packet.PlacementId||source.Lease.ZoneId!=packet.ZoneId)return false;
            snapshot=new ActiveAdmissionSnapshot(packet.SessionId,packet.UserId,packet.AuthSessionId,packet.SessionEpoch,packet.ConsumerEpoch,packet.ConsumerClaimId,
                packet.GatewayInstanceId,packet.RoutingOwnerFencingToken,packet.PlacementId,packet.ZoneId,packet.ZoneName,packet.ZoneGeneration,
                packet.AdmissionAttemptId,packet.AdmissionPurpose,packet.TransferId,authority.Peer);
            lease=new EventSourceLease(this,packet.PlacementId,packet,authority,source.Lease.ExpiresUnixMilliseconds,allowTransferReservation:true);
            return true;
        }
    }

    private static bool SameEnvelope(ProgressServerEventEnvelope left, ProgressServerEventEnvelope right) =>
        left.ProtocolVersion == right.ProtocolVersion && left.EventId == right.EventId && left.EventKind == right.EventKind &&
        left.UserId == right.UserId && left.SessionEpoch == right.SessionEpoch && left.PlacementId == right.PlacementId &&
        left.EventSequence == right.EventSequence && left.ZoneId == right.ZoneId && left.TransferId == right.TransferId &&
        left.EnemyId == right.EnemyId;

    private static ProgressServerEventEnvelope CopyEnvelope(ProgressServerEventEnvelope value) => new()
    {
        ProtocolVersion = value.ProtocolVersion, EventId = value.EventId, EventKind = value.EventKind,
        UserId = value.UserId, SessionEpoch = value.SessionEpoch, PlacementId = value.PlacementId,
        EventSequence = value.EventSequence, ZoneId = value.ZoneId, TransferId = value.TransferId, EnemyId = value.EnemyId,
    };

    internal bool HasActiveAdmission(ZoneAdmissionCommitted2Packet packet)
    {
        if (packet is null) return false;
        lock (_gate) return Volatile.Read(ref _disposed) == 0 && _activeAdmissions.TryGetValue(packet.PlacementId, out ZoneAdmissionCommitted2Packet? active) &&
            active.EqualsTuple(packet);
    }

    /// <summary>
    /// Main-thread-only view of an active C2.  The runtime remains the sole storage location: pending,
    /// retired, stale, or authority-mismatched commits never become a permit source.
    /// </summary>
    internal bool TryGetCurrentActiveAdmissionSnapshot(GatewaySession session, GatewayZoneEventAuthority authority, out ActiveAdmissionSnapshot snapshot)
    {
        snapshot = default;
        if (session is null || authority is null || !_isCurrentOrigin(authority) || !ReferenceEquals(session.ZonePeer, authority.Peer) ||
            session.RemoteProgressConsumer is not RemoteProgressConsumer consumer) return false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            ZoneAdmissionCommitted2Packet[] matches = _activeAdmissions.Values.Where(packet => packet.SessionId == session.SessionId &&
                packet.UserId == session.UserId && packet.UserId == consumer.UserId && packet.AuthSessionId == consumer.AuthSessionId &&
                packet.SessionEpoch == consumer.SessionEpoch && packet.ConsumerEpoch == consumer.ConsumerEpoch &&
                packet.ConsumerClaimId == consumer.ConsumerClaimId && packet.GatewayInstanceId == consumer.GatewayInstanceId &&
                packet.RoutingOwnerFencingToken == consumer.RoutingOwnerFencingToken && packet.ZoneId == authority.ZoneManagerId &&
                packet.ZoneGeneration == authority.ZoneGeneration).Take(2).ToArray();
            if (matches.Length != 1) return false;
            ZoneAdmissionCommitted2Packet packet = matches[0];
            if (packet.SessionId != session.SessionId || packet.UserId != session.UserId || packet.UserId != consumer.UserId ||
                packet.AuthSessionId != consumer.AuthSessionId || packet.SessionEpoch != consumer.SessionEpoch ||
                packet.ConsumerEpoch != consumer.ConsumerEpoch || packet.ConsumerClaimId != consumer.ConsumerClaimId ||
                packet.GatewayInstanceId != consumer.GatewayInstanceId || packet.RoutingOwnerFencingToken != consumer.RoutingOwnerFencingToken ||
                packet.ZoneId != authority.ZoneManagerId || packet.ZoneName != authority.ZoneName || packet.ZoneGeneration != authority.ZoneGeneration)
                return false;
            snapshot = new ActiveAdmissionSnapshot(packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch,
                packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId,
                packet.AdmissionPurpose, packet.TransferId, authority.Peer);
            return true;
        }
    }

    // This creates an inactive exact-tuple reservation before SessionAccepted crosses the client
    // boundary. The existing admission slot remains authoritative until ActivateReserved succeeds;
    // the pending commit itself never retains the old transport authority.
    internal bool TryReserveAccepted(ZoneAdmissionCommitted2Packet packet, GatewayZoneEventAuthority authority)
    {
        lock (_gate)
        {
            if (!CanReserveAcceptedCore(packet, authority)) return false;
            if (_commits.TryGetValue(packet.SessionId, out PendingAdmissionCommit? existing)) return existing.Packet.EqualsTuple(packet);
            _commits.Add(packet.SessionId, new PendingAdmissionCommit(packet.Copy(), active: false, _monotonicTimestamp()));
            return true;
        }
    }

    private bool CanReserveAcceptedCore(ZoneAdmissionCommitted2Packet packet, GatewayZoneEventAuthority authority)
    {
        if (Volatile.Read(ref _disposed) != 0 || !ZoneEventTransportPacketValidation.IsValid(packet) || authority is null || !_isCurrentOrigin(authority)) return false;
        if (_commits.TryGetValue(packet.SessionId, out PendingAdmissionCommit? existing)) return existing.Packet.EqualsTuple(packet);
        if (_commits.Count >= MaximumCommitObligations) return false;
        if (_activeAdmissions.TryGetValue(packet.PlacementId, out ZoneAdmissionCommitted2Packet? active) && !active.EqualsTuple(packet)) return false;
        if (_commits.Values.Any(commit => commit.Packet.PlacementId == packet.PlacementId)) return false;

        var projected = new Dictionary<string, ZoneAdmissionCommitted2Packet>(_activeAdmissions, StringComparer.Ordinal);
        foreach (PendingAdmissionCommit commit in _commits.Values) projected[commit.Packet.PlacementId] = commit.Packet;
        projected[packet.PlacementId] = packet;
        return projected.Count <= _maximumActiveAdmissions &&
            projected.Values.Count(value => value.ZoneId == packet.ZoneId) <= _maximumActivePlacementsPerZone;
    }

    // The Accepted send is preceded by a reservation while the original remote-admission slot remains
    // intact.  A failed send can therefore cancel this inactive record and use the existing Cancel/proof
    // cleanup path.  A successful send only flips this exact immutable record active.
    internal bool IsReservedCurrent(ZoneAdmissionCommitted2Packet packet, GatewayZoneEventAuthority authority)
    {
        lock (_gate) return Volatile.Read(ref _disposed) == 0 && authority is not null && _isCurrentOrigin(authority) &&
            _commits.TryGetValue(packet.SessionId, out PendingAdmissionCommit? existing) && !existing.Active && existing.Packet.EqualsTuple(packet);
    }

    internal bool ActivateReserved(ZoneAdmissionCommitted2Packet packet, DateTime utcNow)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_commits.TryGetValue(packet.SessionId, out PendingAdmissionCommit? existing) || !existing.Packet.EqualsTuple(packet)) return false;
            if (!existing.Active)
            {
                if (_activeAdmissions.TryGetValue(packet.PlacementId, out ZoneAdmissionCommitted2Packet? active) && !active.EqualsTuple(packet)) return false;
                _activeAdmissions[packet.PlacementId] = packet.Copy();
                if (!_activePlacementsByUser.TryGetValue(packet.UserId, out HashSet<string>? placements))
                    _activePlacementsByUser.Add(packet.UserId, placements = new HashSet<string>(StringComparer.Ordinal));
                placements.Add(packet.PlacementId);
                existing.Activate(_monotonicTimestamp());
            }
            return true;
        }
    }

    /// <summary>
    /// Completes a destination that the Transfer Commit already activated in the Zone.  The inactive
    /// reservation is consumed without creating a second Committed delivery obligation: the destination
    /// lifecycle opened only through the signed orchestration Commit and its Activated receipt.
    /// </summary>
    internal bool ActivateTransferredReservation(ZoneAdmissionCommitted2Packet packet, GatewayZoneEventAuthority authority, DateTime utcNow)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || authority is null || !_isCurrentOrigin(authority) ||
                !_commits.TryGetValue(packet.SessionId, out PendingAdmissionCommit? existing) || existing.Active ||
                !existing.Packet.EqualsTuple(packet)) return false;
            if (_activeAdmissions.TryGetValue(packet.PlacementId, out ZoneAdmissionCommitted2Packet? active) && !active.EqualsTuple(packet)) return false;
            _activeAdmissions[packet.PlacementId] = packet.Copy();
            if (!_activePlacementsByUser.TryGetValue(packet.UserId, out HashSet<string>? placements))
                _activePlacementsByUser.Add(packet.UserId, placements = new HashSet<string>(StringComparer.Ordinal));
            placements.Add(packet.PlacementId);
            _commits.Remove(packet.SessionId);
            return true;
        }
    }

    internal void CancelReserved(ZoneAdmissionCommitted2Packet packet)
    {
        lock (_gate)
            if (_commits.TryGetValue(packet.SessionId, out PendingAdmissionCommit? existing) && !existing.Active && existing.Packet.EqualsTuple(packet)) _commits.Remove(packet.SessionId);
    }

    // Test and host bootstrap convenience. Production admission uses Reserve -> client Accepted -> Activate.
    internal bool TryCommitAccepted(ZoneAdmissionCommitted2Packet packet, GatewayZoneEventAuthority authority, DateTime utcNow)
    {
        if (!TryReserveAccepted(packet, authority)) return false;
        return ActivateReserved(packet, utcNow);
    }

    internal void Tick(DateTime utcNow)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            foreach (PendingAdmissionCommit pending in _commits.Values.ToArray())
            {
                if (!pending.Active) continue;
                long now = _monotonicTimestamp();
                if (now < pending.NextSendTimestamp) continue;
                GatewayZoneEventAuthority? current = _resolveCurrentTransport(pending.Packet);
                if (current is null) { pending.Schedule(now); continue; }
                // The host checks queue capacity and rechecks the same registration directly before UDP send.
                _send(current, pending.Packet.Copy());
                pending.Schedule(now);
            }
        }
    }

    // A registration may replace a disconnected peer while retaining the same Zone identity.
    // Such an obligation is eligible immediately, but its C2 tuple and consumer fields remain frozen.
    internal void NotifyCurrentRegistration(string zoneManagerId, string zoneName, long zoneGeneration, DateTime utcNow)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            long now = _monotonicTimestamp();
            foreach (PendingAdmissionCommit pending in _commits.Values)
                if (pending.Packet.ZoneId == zoneManagerId && pending.Packet.ZoneName == zoneName && pending.Packet.ZoneGeneration == zoneGeneration)
                    pending.MakeEligibleNow(now);
            // A prior receipt settles delivery only for the former connection. The Zone uses an
            // exact Committed replay to move its session-owner binding to a newly authenticated peer,
            // and NormalClose remains ordered behind that replay on the same control channel.
            foreach (ZoneAdmissionCommitted2Packet active in _activeAdmissions.Values)
                if (active.ZoneId == zoneManagerId && active.ZoneName == zoneName && active.ZoneGeneration == zoneGeneration &&
                    !_commits.ContainsKey(active.SessionId))
                    _commits.Add(active.SessionId, new PendingAdmissionCommit(active.Copy(), active: true, now));
        }
    }

    /// <summary>
    /// Resolves the immutable C2 source independently of transport registration. A disconnected Zone may
    /// reauthenticate with the same generation, so losing its peer must not turn the durable source into a
    /// fresh Recovery admission before the exact commit replay has rebound the Zone's session owner.
    /// </summary>
    internal bool TryGetFrozenActiveAdmission(GatewaySession session,out ZoneAdmissionCommitted2Packet packet)
    {
        packet=null!;
        if(session is null || session.RemoteProgressConsumer is not RemoteProgressConsumer consumer) return false;
        lock(_gate)
        {
            if(Volatile.Read(ref _disposed)!=0 ||
               !_activePlacementsByUser.TryGetValue(session.UserId,out HashSet<string>? placements) || placements.Count!=1 ||
               !_activeAdmissions.TryGetValue(placements.First(),out ZoneAdmissionCommitted2Packet? active) ||
               active.SessionId!=session.SessionId || active.UserId!=session.UserId || active.AuthSessionId!=consumer.AuthSessionId ||
               active.SessionEpoch!=consumer.SessionEpoch || active.ConsumerEpoch!=consumer.ConsumerEpoch ||
               active.ConsumerClaimId!=consumer.ConsumerClaimId || active.GatewayInstanceId!=consumer.GatewayInstanceId ||
               active.RoutingOwnerFencingToken!=consumer.RoutingOwnerFencingToken ||
               active.ZoneId!=session.CurrentZoneManagerId || active.ZoneName!=session.CurrentZoneName)
                return false;
            packet=active.Copy();
            return true;
        }
    }

    internal bool HasSettledCurrentOwnerBinding(ZoneAdmissionCommitted2Packet packet, object peer,
        string zoneManagerId,string zoneName,long zoneGeneration)
    {
        if(packet is null || peer is null) return false;
        lock(_gate)
        {
            if(Volatile.Read(ref _disposed)!=0 || !_activeAdmissions.TryGetValue(packet.PlacementId,out ZoneAdmissionCommitted2Packet? active) ||
               !active.EqualsTuple(packet) || _commits.ContainsKey(packet.SessionId)) return false;
            GatewayZoneEventAuthority? current=_resolveCurrentTransport(active);
            return current is not null && _isCurrentOrigin(current) && ReferenceEquals(current.Peer,peer) &&
                   current.ZoneManagerId==zoneManagerId && current.ZoneName==zoneName && current.ZoneGeneration==zoneGeneration;
        }
    }

    internal bool TryRetire(ZoneAdmissionCommittedReceipt2Packet receipt, GatewayZoneEventAuthority authority)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !ZoneEventTransportPacketValidation.IsValid(receipt) || authority is null ||
                !_commits.TryGetValue(receipt.SessionId, out PendingAdmissionCommit? pending) || !pending.Active || !pending.Packet.EqualsTuple(receipt)) return false;
            GatewayZoneEventAuthority? current = _resolveCurrentTransport(pending.Packet);
            if (current is null || current != authority) return false;
            _commits.Remove(receipt.SessionId);
            return true;
        }
    }

    /// <summary>Future placement-close orchestration retires only the exact durable C2 source.</summary>
    internal bool TryRetireActive(ZoneAdmissionCommitted2Packet packet)
    {
        if (packet is null) return false;
        lock (_gate)
        {
            if (!_activeAdmissions.TryGetValue(packet.PlacementId, out ZoneAdmissionCommitted2Packet? active) || !active.EqualsTuple(packet)) return false;
            _activeAdmissions.Remove(packet.PlacementId);
            if (_activePlacementsByUser.TryGetValue(packet.UserId, out HashSet<string>? placements))
            {
                placements.Remove(packet.PlacementId);
                if (placements.Count == 0) _activePlacementsByUser.Remove(packet.UserId);
            }
            return true;
        }
    }

    /// <summary>O(1) user lookup succeeds only when exactly one active normal source exists.</summary>
    internal bool TryGetUniqueActiveAdmissionByUser(string userId, out ActiveAdmissionSnapshot snapshot)
    {
        snapshot = default;
        if (string.IsNullOrWhiteSpace(userId)) return false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_activePlacementsByUser.TryGetValue(userId, out HashSet<string>? placements) ||
                placements.Count != 1 || !_activeAdmissions.TryGetValue(placements.First(), out ZoneAdmissionCommitted2Packet? packet)) return false;
            GatewayZoneEventAuthority? authority = _resolveCurrentTransport(packet);
            if (authority is null || !_isCurrentOrigin(authority)) return false;
            snapshot = new ActiveAdmissionSnapshot(packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch,
                packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId,
                packet.AdmissionPurpose, packet.TransferId, authority.Peer);
            return true;
        }
    }

    internal bool HasActiveAdmissionByUser(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return false;
        lock (_gate)
            return Volatile.Read(ref _disposed) == 0 &&
                _activePlacementsByUser.TryGetValue(userId, out HashSet<string>? placements) && placements.Count > 0;
    }

    public void Dispose()
    {
        lock (_gate)
            if (Interlocked.Exchange(ref _disposed, 1) == 0) { _commits.Clear(); _activeAdmissions.Clear(); _activePlacementsByUser.Clear(); }
    }

    internal sealed record GatewayZoneEventAuthority(object Peer, object RegisteredZone, Guid RegistrationReference, long ConnectionAttempt,
        string ZoneManagerId, long ZoneGeneration, string ZoneName, long HostGeneration);

    private sealed class PendingAdmissionCommit
    {
        internal PendingAdmissionCommit(ZoneAdmissionCommitted2Packet packet, bool active, long now)
        { Packet = packet; Active = active; NextSendTimestamp = now; }
        internal ZoneAdmissionCommitted2Packet Packet { get; }
        internal bool Active { get; private set; }
        internal long NextSendTimestamp { get; private set; }
        private int _exponent;
        internal void Activate(long now)
        {
            Active = true;
            NextSendTimestamp = now;
            _exponent = 0;
        }
        internal void MakeEligibleNow(long now)
        {
            NextSendTimestamp = now;
            _exponent = 0;
        }
        internal void Schedule(long now)
        {
            int exponent = Math.Min(_exponent, 5);
            long delayTimestamp = Math.Min((Stopwatch.Frequency / 10L) << exponent, Stopwatch.Frequency * 2L);
            NextSendTimestamp = now > long.MaxValue - delayTimestamp ? long.MaxValue : now + delayTimestamp;
            _exponent = Math.Min(exponent + 1, 5);
        }
    }
}

internal static class GatewayZoneEventPacketExtensions
{
    internal static ZoneAdmissionCommitted2Packet Copy(this ZoneAdmissionCommitted2Packet value) => new()
    { ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId, SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId, GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken, PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration, AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId };
    internal static bool EqualsTuple(this ZoneAdmissionCommitted2Packet left, ZoneAdmissionCommitted2Packet right) =>
        left.ProtocolVersion == right.ProtocolVersion && left.SessionId == right.SessionId && left.UserId == right.UserId && left.AuthSessionId == right.AuthSessionId && left.SessionEpoch == right.SessionEpoch && left.ConsumerEpoch == right.ConsumerEpoch && left.ConsumerClaimId == right.ConsumerClaimId && left.GatewayInstanceId == right.GatewayInstanceId && left.RoutingOwnerFencingToken == right.RoutingOwnerFencingToken && left.PlacementId == right.PlacementId && left.ZoneId == right.ZoneId && left.ZoneName == right.ZoneName && left.ZoneGeneration == right.ZoneGeneration && left.AdmissionAttemptId == right.AdmissionAttemptId && left.AdmissionPurpose == right.AdmissionPurpose && left.TransferId == right.TransferId;
    internal static bool EqualsTuple(this ZoneAdmissionCommitted2Packet left, ZoneAdmissionCommittedReceipt2Packet right) =>
        left.ProtocolVersion == right.ProtocolVersion && left.SessionId == right.SessionId && left.UserId == right.UserId && left.AuthSessionId == right.AuthSessionId && left.SessionEpoch == right.SessionEpoch && left.ConsumerEpoch == right.ConsumerEpoch && left.ConsumerClaimId == right.ConsumerClaimId && left.GatewayInstanceId == right.GatewayInstanceId && left.RoutingOwnerFencingToken == right.RoutingOwnerFencingToken && left.PlacementId == right.PlacementId && left.ZoneId == right.ZoneId && left.ZoneName == right.ZoneName && left.ZoneGeneration == right.ZoneGeneration && left.AdmissionAttemptId == right.AdmissionAttemptId && left.AdmissionPurpose == right.AdmissionPurpose && left.TransferId == right.TransferId;
}
