using System;
using System.Collections.Generic;

namespace Seamless.ZoneProgress
{
    public enum ZoneOutboxLifecycleAdoption { Rejected, Full, Adopted, DuplicateExact }

    /// <summary>Preallocated neutral sender state. E2a-2 stores it but does not start a sender.</summary>
    public sealed class ZoneOutboxLifecycleSenderState { }

    /// <summary>Opaque receive-side connection context. Only the authenticated receive adapter may construct this from its current peer.</summary>
    public sealed class ZoneOutboxTrustedConnectionContext
    {
        private readonly object _connectionIdentity;
        private readonly Func<object, ClientJoin2Packet, bool> _isCurrentAuthenticated;
        internal ZoneOutboxTrustedConnectionContext(object connectionIdentity, Func<object, ClientJoin2Packet, bool> isCurrentAuthenticated)
        { _connectionIdentity = connectionIdentity ?? throw new ArgumentNullException(nameof(connectionIdentity)); _isCurrentAuthenticated = isCurrentAuthenticated ?? throw new ArgumentNullException(nameof(isCurrentAuthenticated)); }
        internal bool IsCurrentAuthenticated(ClientJoin2Packet join) => _isCurrentAuthenticated(_connectionIdentity, join);
        internal bool IsCurrentAuthenticated() => _isCurrentAuthenticated(_connectionIdentity, null);
    }

    /// <summary>Immutable active-placement record. It copies all packet identity fields at admission.</summary>
    public sealed class ZoneOutboxLifecycleEntry
    {
        internal ZoneOutboxLifecycleEntry(ClientJoin2Packet join, ZoneOutboxIdentity identity, ZoneOutboxLifecycleSenderState senderState)
        {
            JoinValue = Copy(join); IdentityValue = new ZoneOutboxIdentity(identity.ZoneId, identity.RuntimeGeneration, identity.UserId, identity.SessionEpoch, identity.PlacementId); SenderState = senderState;
        }
        private ClientJoin2Packet JoinValue { get; set; }
        private ZoneOutboxIdentity IdentityValue { get; set; }
        internal ZoneOutboxLifecycleSenderState SenderState { get; private set; }
        public ClientJoin2Packet Join { get { return Copy(JoinValue); } }
        internal ZoneOutboxIdentity Identity { get { return new ZoneOutboxIdentity(IdentityValue.ZoneId, IdentityValue.RuntimeGeneration, IdentityValue.UserId, IdentityValue.SessionEpoch, IdentityValue.PlacementId); } }
        internal static ClientJoin2Packet Copy(ClientJoin2Packet p) => new ClientJoin2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    }

    /// <summary>Defensive, immutable copy of one committed Active lifecycle.</summary>
    internal sealed class ZoneOutboxLifecycleSnapshot
    {
        internal ZoneOutboxLifecycleSnapshot(ZoneOutboxLifecycleEntry entry)
        {
            ClientJoin2Packet join = entry.Join; ZoneOutboxIdentity identity = entry.Identity;
            ProtocolVersion = join.ProtocolVersion; SessionId = join.SessionId; UserId = join.UserId; AuthSessionId = join.AuthSessionId; SessionEpoch = join.SessionEpoch;
            ConsumerEpoch = join.ConsumerEpoch; ConsumerClaimId = join.ConsumerClaimId; GatewayInstanceId = join.GatewayInstanceId;
            RoutingOwnerFencingToken = join.RoutingOwnerFencingToken; PlacementId = identity.PlacementId; ZoneId = identity.ZoneId;
            ZoneName = join.ZoneName; ZoneGeneration = identity.RuntimeGeneration; AdmissionAttemptId = join.AdmissionAttemptId;
            AdmissionPurpose = join.AdmissionPurpose; TransferId = join.TransferId;
        }
        internal int ProtocolVersion { get; } internal string SessionId { get; } internal string UserId { get; } internal string AuthSessionId { get; }
        internal long SessionEpoch { get; } internal long ConsumerEpoch { get; } internal string ConsumerClaimId { get; }
        internal string GatewayInstanceId { get; } internal long RoutingOwnerFencingToken { get; } internal string PlacementId { get; }
        internal string ZoneId { get; } internal string ZoneName { get; } internal long ZoneGeneration { get; }
        internal string AdmissionAttemptId { get; } internal string AdmissionPurpose { get; } internal string TransferId { get; }
    }

    /// <summary>Bounded owner of active lifecycle slots. Slots are retired only by future normal-close or recovery work.</summary>
    public sealed class ZoneOutboxLifecycleRegistry : IDisposable
    {
        private readonly object _gate = new object();
        private readonly int _maximumEntries;
        private readonly Dictionary<string, ZoneOutboxLifecycleEntry> _active = new Dictionary<string, ZoneOutboxLifecycleEntry>(StringComparer.Ordinal);
        private bool _disposed;
        public ZoneOutboxLifecycleRegistry(int maximumEntries) { if (maximumEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maximumEntries)); _maximumEntries = maximumEntries; }
        public int Count { get { lock (_gate) return _active.Count; } }
        internal ZoneOutboxLifecycleAdoption TryAdoptActive(ClientJoin2Packet packet, ZoneOutboxIdentity identity, ZoneOutboxLifecycleSenderState senderState, ZoneOutboxTrustedConnectionContext trustedConnection, out ZoneOutboxLifecycleEntry entry)
        {
            entry = null;
            if (packet == null || identity == null || senderState == null || trustedConnection == null) return ZoneOutboxLifecycleAdoption.Rejected;
            lock (_gate)
            {
                if (_disposed) return ZoneOutboxLifecycleAdoption.Rejected;
                if (_active.TryGetValue(packet.AdmissionAttemptId, out ZoneOutboxLifecycleEntry existing))
                {
                    if (!Matches(existing.Join, packet) || !SameIdentity(existing.Identity, identity) || !trustedConnection.IsCurrentAuthenticated(existing.Join)) return ZoneOutboxLifecycleAdoption.Rejected;
                    entry = existing; return ZoneOutboxLifecycleAdoption.DuplicateExact;
                }
                if (_active.Count >= _maximumEntries) return ZoneOutboxLifecycleAdoption.Full;
                if (!trustedConnection.IsCurrentAuthenticated(packet)) return ZoneOutboxLifecycleAdoption.Rejected;
                entry = new ZoneOutboxLifecycleEntry(packet, identity, senderState); _active.Add(entry.Join.AdmissionAttemptId, entry);
                return ZoneOutboxLifecycleAdoption.Adopted;
            }
        }
        internal bool TryGetActive(ZoneAdmissionCommitted2Packet packet, out ZoneOutboxLifecycleEntry entry)
        {
            entry = null;
            if (packet == null) return false;
            lock (_gate) return !_disposed && _active.TryGetValue(packet.AdmissionAttemptId, out entry) && Matches(entry.Join, packet);
        }
        internal bool CanAcceptEvent(ClientJoin2Packet packet)
        {
            if (packet == null) return false;
            lock (_gate) return !_disposed && _active.TryGetValue(packet.AdmissionAttemptId, out ZoneOutboxLifecycleEntry entry) && Matches(entry.Join, packet);
        }
        internal bool HasSession(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return false;
            lock (_gate) { if (_disposed) return false; foreach (ZoneOutboxLifecycleEntry entry in _active.Values) if (entry.Join.SessionId == sessionId) return true; return false; }
        }
        internal List<ZoneOutboxLifecycleEntry> SnapshotActive()
        {
            lock (_gate) return _disposed ? new List<ZoneOutboxLifecycleEntry>() : new List<ZoneOutboxLifecycleEntry>(_active.Values);
        }
        internal bool TryGetActiveBySession(string sessionId, out ZoneOutboxLifecycleSnapshot snapshot)
        {
            snapshot = null;
            if (string.IsNullOrEmpty(sessionId)) return false;
            lock (_gate)
            {
                if (_disposed) return false;
                ZoneOutboxLifecycleEntry found = null;
                foreach (ZoneOutboxLifecycleEntry entry in _active.Values)
                {
                    if (entry.Join.SessionId != sessionId) continue;
                    if (found != null) return false;
                    found = entry;
                }
                if (found == null) return false;
                snapshot = new ZoneOutboxLifecycleSnapshot(found);
                return true;
            }
        }
        /// <summary>Physical journal retirement completed on the runtime worker. Remove only the exact active C2 tuple.</summary>
        internal bool TryRetireActive(ZoneSourceRetire2Packet packet)
        {
            if (packet == null) return false;
            lock (_gate)
            {
                if (_disposed || !_active.TryGetValue(packet.AdmissionAttemptId, out ZoneOutboxLifecycleEntry entry) || !Matches(entry.Join, packet)) return false;
                _active.Remove(packet.AdmissionAttemptId);
                return true;
            }
        }
        /// <summary>Recovery is intentionally unavailable until its opaque capability contract is implemented in E2b.</summary>
        internal bool TryAdoptRecovery(object capability) { return false; }
        public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; _active.Clear(); } }
        private static bool Matches(ClientJoin2Packet p, ClientJoin2Packet q) => p.ProtocolVersion == q.ProtocolVersion && p.SessionId == q.SessionId && p.UserId == q.UserId && p.AuthSessionId == q.AuthSessionId && p.SessionEpoch == q.SessionEpoch && p.ConsumerEpoch == q.ConsumerEpoch && p.ConsumerClaimId == q.ConsumerClaimId && p.GatewayInstanceId == q.GatewayInstanceId && p.RoutingOwnerFencingToken == q.RoutingOwnerFencingToken && p.PlacementId == q.PlacementId && p.ZoneId == q.ZoneId && p.ZoneName == q.ZoneName && p.ZoneGeneration == q.ZoneGeneration && p.AdmissionAttemptId == q.AdmissionAttemptId && p.AdmissionPurpose == q.AdmissionPurpose && p.TransferId == q.TransferId;
        private static bool Matches(ClientJoin2Packet p, ZoneAdmissionCommitted2Packet q) => p.ProtocolVersion == q.ProtocolVersion && p.SessionId == q.SessionId && p.UserId == q.UserId && p.AuthSessionId == q.AuthSessionId && p.SessionEpoch == q.SessionEpoch && p.ConsumerEpoch == q.ConsumerEpoch && p.ConsumerClaimId == q.ConsumerClaimId && p.GatewayInstanceId == q.GatewayInstanceId && p.RoutingOwnerFencingToken == q.RoutingOwnerFencingToken && p.PlacementId == q.PlacementId && p.ZoneId == q.ZoneId && p.ZoneName == q.ZoneName && p.ZoneGeneration == q.ZoneGeneration && p.AdmissionAttemptId == q.AdmissionAttemptId && p.AdmissionPurpose == q.AdmissionPurpose && p.TransferId == q.TransferId;
        private static bool Matches(ClientJoin2Packet p, ZoneSourceRetire2Packet q) => p.ProtocolVersion == q.ProtocolVersion && p.SessionId == q.SessionId && p.UserId == q.UserId && p.AuthSessionId == q.AuthSessionId && p.SessionEpoch == q.SessionEpoch && p.ConsumerEpoch == q.ConsumerEpoch && p.ConsumerClaimId == q.ConsumerClaimId && p.GatewayInstanceId == q.GatewayInstanceId && p.RoutingOwnerFencingToken == q.RoutingOwnerFencingToken && p.PlacementId == q.PlacementId && p.ZoneId == q.ZoneId && p.ZoneName == q.ZoneName && p.ZoneGeneration == q.ZoneGeneration && p.AdmissionAttemptId == q.AdmissionAttemptId && p.AdmissionPurpose == q.AdmissionPurpose && p.TransferId == q.TransferId;
        private static bool SameIdentity(ZoneOutboxIdentity a, ZoneOutboxIdentity b) => a.ZoneId == b.ZoneId && a.RuntimeGeneration == b.RuntimeGeneration && a.UserId == b.UserId && a.SessionEpoch == b.SessionEpoch && a.PlacementId == b.PlacementId;
    }
}
