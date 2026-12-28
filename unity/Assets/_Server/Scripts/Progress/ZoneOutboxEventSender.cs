using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Seamless.ZoneProgress
{
    /// <summary>Adapter-neutral outbound queue. The concrete Gateway transport is deliberately deferred.</summary>
    public interface IZoneOutboxEventTransport
    {
        bool CanQueue(ZoneOutboxTransportConnectionContext peer);
        bool TryEnqueue(ZoneOutboxTransportConnectionContext peer, ZoneProgressEventRequest2Packet request);
    }

    /// <summary>Opaque authenticated peer identity. Only a receive/connection adapter in this assembly can construct it.</summary>
    public sealed class ZoneOutboxTransportConnectionContext
    {
        private readonly object _identity;
        private readonly Func<object, ClientJoin2Packet, bool> _isCurrentAuthenticated;
        internal ZoneOutboxTransportConnectionContext(object identity, Func<object, ClientJoin2Packet, bool> isCurrentAuthenticated)
        {
            _identity = identity ?? throw new ArgumentNullException(nameof(identity));
            _isCurrentAuthenticated = isCurrentAuthenticated ?? throw new ArgumentNullException(nameof(isCurrentAuthenticated));
        }
        internal bool IsCurrentAuthenticated(ClientJoin2Packet join) => _isCurrentAuthenticated(_identity, join);
    }

    /// <summary>One bounded Active-placement sender state machine. Runtime I/O is only scheduled from the host drain.</summary>
    public sealed class ZoneOutboxEventSender
    {
        private enum State { Idle, Reading, AwaitTerminal, Refreshing, Acknowledging, Faulted }
        private sealed class Inflight
        {
            internal Inflight(ZoneOutboxLifecycleEntry entry) { Entry = entry; }
            internal readonly ZoneOutboxLifecycleEntry Entry;
            internal State State;
            internal ZoneProgressEvent Event;
            internal string AttemptId;
            internal byte[] SavedBytes;
            internal string SavedBytesSha256;
            internal ZoneOutboxLeaseProof Proof;
            internal ZoneProgressEventTerminal2Packet Terminal;
            internal ZoneOutboxTransportConnectionContext LastSuccessfulPeer;
            internal DateTime NextRetryUtc;
            internal int ProofRefreshRetryExponent;
        }

        private readonly ZoneOutboxRuntimeHost _host;
        private readonly ZonePlacementOutboxRuntime _runtime;
        private readonly ZoneOutboxLifecycleRegistry _lifecycle;
        private readonly IZoneOutboxEventTransport _transport;
        private readonly Func<DateTime> _utcNow;
        private readonly IZoneOutboxUuidSource _uuidSource;
        private readonly int _maximumPeers;
        private readonly Dictionary<string, Inflight> _placements = new Dictionary<string, Inflight>(StringComparer.Ordinal);
        private readonly List<ZoneOutboxTransportConnectionContext> _peers = new List<ZoneOutboxTransportConnectionContext>();
        private int _placementCursor, _peerCursor;
        private bool _stopping;

        internal ZoneOutboxEventSender(ZoneOutboxRuntimeHost host, IZoneOutboxEventTransport transport, int maximumPeers, Func<DateTime> utcNow = null)
            : this(host, transport, maximumPeers, new SystemZoneOutboxUuidSource(), utcNow) { }
        internal ZoneOutboxEventSender(ZoneOutboxRuntimeHost host, IZoneOutboxEventTransport transport, int maximumPeers, IZoneOutboxUuidSource uuidSource, Func<DateTime> utcNow = null)
        {
            if (host == null || transport == null || uuidSource == null || maximumPeers <= 0) throw new ArgumentException("A host, bounded transport, UUID source and peer capacity are required.");
            _host = host; _runtime = host.Runtime; _lifecycle = host.Lifecycle; _transport = transport; _maximumPeers = maximumPeers; _uuidSource = uuidSource; _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _host.AttachEventSender(this);
        }

        internal bool TryAttachPeer(ZoneOutboxTransportConnectionContext peer)
        {
            if (peer == null || _stopping || _peers.Contains(peer) || _peers.Count >= _maximumPeers) return false;
            _peers.Add(peer); return true;
        }
        internal void NotifyDisconnected(ZoneOutboxTransportConnectionContext peer)
        {
            if (peer == null) return;
            _peers.Remove(peer);
            foreach (Inflight value in _placements.Values)
            {
                if (!object.ReferenceEquals(value.LastSuccessfulPeer, peer)) continue;
                value.LastSuccessfulPeer = null;
                if (value.State == State.AwaitTerminal) value.NextRetryUtc = Now();
            }
        }
        internal bool TryReceiveTerminal(ZoneOutboxTransportConnectionContext peer, ZoneProgressEventTerminal2Packet terminal)
        {
            Inflight value = FindAttempt(terminal == null ? null : terminal.AttemptId);
            if (_stopping || peer == null || terminal == null || value == null || value.State != State.AwaitTerminal || value.Event == null || value.Proof == null || !object.ReferenceEquals(value.LastSuccessfulPeer, peer) || !Current(peer, value.Entry.Join) || !ZoneEventTransportPacketValidation.IsAcknowledgable(terminal) || !Matches(value, terminal)) return false;
            value.Terminal = Copy(terminal); value.NextRetryUtc = Now(); return true;
        }
        internal void OnHostDrain()
        {
            if (_stopping) return;
            ReconcileLifecycle(); PumpOne();
        }
        internal void NotifyEventSubmitted(string placementId)
        {
            if (_stopping || string.IsNullOrEmpty(placementId)) return;
            foreach (Inflight value in _placements.Values)
            {
                if (value.Entry.Identity.PlacementId != placementId) continue;
                if (value.State == State.Idle) value.NextRetryUtc = Now();
            }
        }
        internal void StopNewSends() { _stopping = true; }
        internal bool IsAttachedPeer(ZoneOutboxTransportConnectionContext peer) => peer != null && _peers.Contains(peer);
        internal int InflightCount => _placements.Count;
        /// <summary>Source cleanup discards only the sender state for the exact frozen lifecycle.</summary>
        internal bool RetirePlacement(ZoneSourceRetire2Packet request)
        {
            if (request == null) return false;
            if (!_placements.TryGetValue(request.AdmissionAttemptId, out Inflight value)) return true;
            ClientJoin2Packet join = value.Entry.Join;
            if (join.ProtocolVersion != request.ProtocolVersion || join.SessionId != request.SessionId || join.UserId != request.UserId || join.AuthSessionId != request.AuthSessionId || join.SessionEpoch != request.SessionEpoch || join.ConsumerEpoch != request.ConsumerEpoch || join.ConsumerClaimId != request.ConsumerClaimId || join.GatewayInstanceId != request.GatewayInstanceId || join.RoutingOwnerFencingToken != request.RoutingOwnerFencingToken || join.PlacementId != request.PlacementId || join.ZoneId != request.ZoneId || join.ZoneName != request.ZoneName || join.ZoneGeneration != request.ZoneGeneration || join.AdmissionAttemptId != request.AdmissionAttemptId || join.AdmissionPurpose != request.AdmissionPurpose || join.TransferId != request.TransferId) return false;
            _placements.Remove(request.AdmissionAttemptId); return true;
        }

        private void ReconcileLifecycle()
        {
            foreach (ZoneOutboxLifecycleEntry entry in _lifecycle.SnapshotActive())
            {
                ClientJoin2Packet join = entry.Join;
                if (!_placements.ContainsKey(join.AdmissionAttemptId)) _placements.Add(join.AdmissionAttemptId, new Inflight(entry));
            }
        }
        private void PumpOne()
        {
            if (_placements.Count == 0) return;
            List<Inflight> values = new List<Inflight>(_placements.Values);
            int count = values.Count;
            for (int offset = 0; offset < count; offset++)
            {
                int index = (_placementCursor + offset) % count;
                Inflight value = values[index];
                if (!CanPump(value)) continue;
                _placementCursor = (index + 1) % count;
                Pump(value); return;
            }
        }
        private bool CanPump(Inflight value)
        {
            ZonePlacementOutboxState placementState = _runtime.GetState(value.Entry.Join.PlacementId);
            if (placementState != ZonePlacementOutboxState.Active && placementState != ZonePlacementOutboxState.SealRequested && placementState != ZonePlacementOutboxState.Draining) return false;
            DateTime now = Now();
            return (value.State == State.Idle || value.State == State.AwaitTerminal) && now >= value.NextRetryUtc;
        }
        private void Pump(Inflight value)
        {
            if (value.State == State.Idle) { StartRead(value); return; }
            if (value.Terminal != null) { StartAcknowledgement(value); return; }
            if (Remaining(value.Proof) < TimeSpan.FromSeconds(5)) { StartRefresh(value); return; }
            Send(value);
        }
        private void StartRead(Inflight value)
        {
            value.State = State.Reading;
            if (!_runtime.TryReadOldestPendingForTransport(value.Entry.Identity.PlacementId, completion => OnRead(value, completion))) { value.State = State.Idle; value.NextRetryUtc = Now().AddSeconds(5); }
        }
        private void OnRead(Inflight value, ZonePlacementOutboxCompletion completion)
        {
            if (_stopping || value.State != State.Reading) return;
            if (completion == null || completion.Kind != ZonePlacementOutboxCompletionKind.ReadOldestPending || completion.Error != null) { value.State = State.Faulted; return; }
            if (completion.Event == null) { value.State = State.Idle; value.NextRetryUtc = Now().AddSeconds(5); return; }
            ZoneOutboxLeaseProof proof = completion.LeaseProof; byte[] bytes = completion.TransportBytes;
            if (!ValidProof(value.Entry, proof) || bytes == null || bytes.Length == 0) { value.State = State.Faulted; return; }
            string attempt;
            try { attempt = _uuidSource.NewCanonicalUuid(); }
            catch { value.State = State.Faulted; return; }
            if (!CanonicalD(attempt)) { value.State = State.Faulted; return; }
            value.Event = completion.Event; value.AttemptId = attempt; value.SavedBytes = Copy(bytes); value.SavedBytesSha256 = Hash(bytes); value.Proof = proof; value.Terminal = null; value.NextRetryUtc = Now(); value.ProofRefreshRetryExponent = 0; value.State = State.AwaitTerminal;
        }
        private void StartRefresh(Inflight value)
        {
            value.State = State.Refreshing;
            if (!_runtime.TryRefreshTransportProof(value.Entry.Identity, TimeSpan.FromSeconds(11), completion => OnRefresh(value, completion)))
            {
                value.State = State.AwaitTerminal;
                value.NextRetryUtc = Now().Add(NextProofRefreshRetry(value));
            }
        }
        private void OnRefresh(Inflight value, ZonePlacementOutboxCompletion completion)
        {
            if (_stopping || value.State != State.Refreshing) return;
            if (completion != null && completion.Kind == ZonePlacementOutboxCompletionKind.TransportProofRefreshUnavailable)
            {
                value.State = State.AwaitTerminal;
                value.NextRetryUtc = Now().Add(NextProofRefreshRetry(value));
                return;
            }
            if (completion == null || completion.Kind != ZonePlacementOutboxCompletionKind.TransportProofRefreshed || completion.Error != null || !SameProofExceptExpiry(value.Proof, completion.LeaseProof) || !ValidProof(value.Entry, completion.LeaseProof)) { value.State = State.Faulted; return; }
            value.Proof = completion.LeaseProof; value.ProofRefreshRetryExponent = 0; value.State = State.AwaitTerminal; value.NextRetryUtc = Now();
        }
        private static TimeSpan NextProofRefreshRetry(Inflight value)
        {
            int exponent = Math.Min(value.ProofRefreshRetryExponent, 5);
            value.ProofRefreshRetryExponent = Math.Min(value.ProofRefreshRetryExponent + 1, 5);
            return TimeSpan.FromMilliseconds(Math.Min(2000, 100 * (1 << exponent)));
        }
        private void Send(Inflight value)
        {
            ZoneOutboxTransportConnectionContext peer = NextPeer(value.Entry.Join);
            bool capacity;
            try { capacity = peer != null && _transport.CanQueue(peer); }
            catch { capacity = false; }
            if (!capacity) { value.NextRetryUtc = Now().AddSeconds(5); return; }
            ZoneProgressEventRequest2Packet request = Request(value);
            if (!ZoneEventTransportPacketValidation.IsValid(request)) { value.State = State.Faulted; return; }
            bool sent;
            try { sent = _transport.TryEnqueue(peer, request); }
            catch { sent = false; }
            if (sent) value.LastSuccessfulPeer = peer;
            value.NextRetryUtc = Now().AddSeconds(5);
        }
        private void StartAcknowledgement(Inflight value)
        {
            ZoneOutboxTerminalAck acknowledgement;
            try { acknowledgement = ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value.Event, true, value.Terminal.Outcome, value.Terminal.EventId); }
            catch { value.Terminal = null; return; }
            value.State = State.Acknowledging;
            if (!_runtime.TryAcknowledgeTerminal(value.Entry.Identity.PlacementId, acknowledgement, completion => OnAcknowledged(value, completion))) { value.State = State.AwaitTerminal; value.NextRetryUtc = Now().AddSeconds(5); }
        }
        private void OnAcknowledged(Inflight value, ZonePlacementOutboxCompletion completion)
        {
            if (value.State != State.Acknowledging) return;
            if (completion == null || completion.Kind != ZonePlacementOutboxCompletionKind.TerminalAcknowledged || completion.Error != null) { value.State = State.Faulted; return; }
            value.Event = null; value.AttemptId = null; value.SavedBytes = null; value.SavedBytesSha256 = null; value.Proof = null; value.Terminal = null; value.LastSuccessfulPeer = null; value.State = State.Idle; value.NextRetryUtc = Now();
        }
        private ZoneOutboxTransportConnectionContext NextPeer(ClientJoin2Packet join)
        {
            int count = _peers.Count;
            for (int offset = 0; offset < count; offset++)
            {
                int index = (_peerCursor + offset) % count; ZoneOutboxTransportConnectionContext peer = _peers[index];
                if (!Current(peer, join)) continue;
                _peerCursor = (index + 1) % count; return peer;
            }
            return null;
        }
        private static ZoneProgressEventRequest2Packet Request(Inflight value)
        {
            ClientJoin2Packet join = value.Entry.Join; ZoneOutboxIdentity identity = value.Entry.Identity; ZoneOutboxLeaseProof proof = value.Proof;
            return new ZoneProgressEventRequest2Packet { AttemptId = value.AttemptId, HolderId = proof.HolderId, RequestId = proof.RequestId, ZoneId = identity.ZoneId, RuntimeGeneration = identity.RuntimeGeneration, UserId = identity.UserId, SessionEpoch = identity.SessionEpoch, PlacementId = identity.PlacementId, Mode = "Active", FencingToken = proof.FencingToken, ExpiresUnixMilliseconds = new DateTimeOffset(proof.ExpiresUtc).ToUnixTimeMilliseconds(), SavedBytes = Copy(value.SavedBytes) };
        }
        private bool ValidProof(ZoneOutboxLifecycleEntry entry, ZoneOutboxLeaseProof proof)
        {
            if (proof == null || proof.Mode != ZoneOutboxOwnershipMode.Active || proof.FencingToken <= 0 || string.IsNullOrEmpty(proof.HolderId) || string.IsNullOrEmpty(proof.RequestId) || proof.ExpiresUtc.Kind != DateTimeKind.Utc || proof.ExpiresUtc <= Now()) return false;
            ZoneOutboxIdentity identity = entry.Identity; ZoneOutboxIdentity found = proof.Identity;
            return found != null && found.ZoneId == identity.ZoneId && found.RuntimeGeneration == identity.RuntimeGeneration && found.UserId == identity.UserId && found.SessionEpoch == identity.SessionEpoch && found.PlacementId == identity.PlacementId;
        }
        private static bool SameProofExceptExpiry(ZoneOutboxLeaseProof oldProof, ZoneOutboxLeaseProof refreshed)
        {
            if (oldProof == null || refreshed == null || refreshed.ExpiresUtc <= oldProof.ExpiresUtc || oldProof.Mode != refreshed.Mode || oldProof.FencingToken != refreshed.FencingToken || oldProof.HolderId != refreshed.HolderId || oldProof.RequestId != refreshed.RequestId) return false;
            ZoneOutboxIdentity a = oldProof.Identity, b = refreshed.Identity;
            return a != null && b != null && a.ZoneId == b.ZoneId && a.RuntimeGeneration == b.RuntimeGeneration && a.UserId == b.UserId && a.SessionEpoch == b.SessionEpoch && a.PlacementId == b.PlacementId;
        }
        private static bool Matches(Inflight value, ZoneProgressEventTerminal2Packet terminal)
        {
            ZoneOutboxIdentity identity = value.Entry.Identity; ZoneProgressEvent e = value.Event; ZoneOutboxLeaseProof proof = value.Proof; ClientJoin2Packet join = value.Entry.Join;
            return terminal.AttemptId == value.AttemptId && terminal.RuntimeGeneration == identity.RuntimeGeneration && terminal.FencingToken == proof.FencingToken && terminal.PlacementId == identity.PlacementId && terminal.EventId == e.EventId && terminal.EventSequence == e.EventSequence && terminal.EventKind == e.EventKind.ToString() && terminal.SavedBytesSha256 == value.SavedBytesSha256;
        }
        private Inflight FindAttempt(string attempt)
        {
            if (string.IsNullOrEmpty(attempt)) return null;
            foreach (Inflight value in _placements.Values) if (value.AttemptId == attempt) return value;
            return null;
        }
        private static bool Current(ZoneOutboxTransportConnectionContext peer, ClientJoin2Packet join) { try { return peer.IsCurrentAuthenticated(join); } catch { return false; } }
        private static bool CanonicalD(string value) { Guid id; return Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && id.ToString("D") == value; }
        private DateTime Now() { DateTime now = _utcNow(); return now.Kind == DateTimeKind.Utc ? now : now.ToUniversalTime(); }
        private DateTime NowUtc => Now();
        private TimeSpan Remaining(ZoneOutboxLeaseProof proof) => proof == null ? TimeSpan.Zero : proof.ExpiresUtc - NowUtc;
        private static ZoneProgressEventTerminal2Packet Copy(ZoneProgressEventTerminal2Packet value) => new ZoneProgressEventTerminal2Packet { ProtocolVersion = value.ProtocolVersion, AttemptId = value.AttemptId, RuntimeGeneration = value.RuntimeGeneration, FencingToken = value.FencingToken, PlacementId = value.PlacementId, EventId = value.EventId, EventSequence = value.EventSequence, EventKind = value.EventKind, SavedBytesSha256 = value.SavedBytesSha256, Recorded = value.Recorded, Outcome = value.Outcome };
        private static byte[] Copy(byte[] value) { if (value == null) return null; byte[] copy = new byte[value.Length]; Buffer.BlockCopy(value, 0, copy, 0, value.Length); return copy; }
        private static string Hash(byte[] bytes) { using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant(); }
    }
}
