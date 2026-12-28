using System;
using System.Collections.Generic;

namespace Seamless.ZoneProgress
{
    /// <summary>
    /// Bounded logical normal-close ledger.  Begin fences only new production work; it does not
    /// retire the lifecycle or physical journal.  The matching 6A Close request owns that later step.
    /// </summary>
    internal sealed class ZoneNormalCloseCoordinator : IDisposable
    {
        private sealed class Entry
        {
            internal ZoneNormalCloseBegin2Packet Begin;
            internal ZoneLifecycleFullC2 OriginalC2;
            internal ZoneOutboxTrustedConnectionContext Trusted;
            internal Phase State;
            internal Phase? DurableCompletion;
            internal bool SealRequested;
            internal bool Ready;
            internal bool ReadyQueued;
            internal bool ReadyDelivered;
            internal long FinalEventSequence;
        }

        private enum Phase
        {
            DrainIntentDeferred,
            DrainIntentPending,
            DrainIntentDurable,
            RuntimeFenced,
            DrainingPending,
            DrainingDurable,
            DrainReadyPending,
            DrainReadyDurable,
            LifecycleIntentPending,
            LifecycleIntentDurable,
            Ready,
            RecoveryRequired
        }

        private readonly object _gate = new object();
        private readonly ZoneOutboxRuntimeHost _host;
        private readonly int _maximumEntries;
        private readonly Dictionary<string, Entry> _byPlacement = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly Queue<Entry> _newReady = new Queue<Entry>();
        private bool _disposed;

        internal ZoneNormalCloseCoordinator(ZoneOutboxRuntimeHost host, int maximumEntries)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            if (maximumEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
            _maximumEntries = maximumEntries;
        }

        internal bool TryBegin(ZoneNormalCloseBegin2Packet packet, ZoneOutboxTrustedConnectionContext trusted, out ZoneNormalCloseReady2Packet ready)
        {
            ready = null;
            if (!ZoneNormalClosePacketValidation.IsValid(packet) || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate)
            {
                if (_disposed) return false;
                if (_byPlacement.TryGetValue(packet.PlacementId, out Entry existing))
                {
                    if (!Same(existing.Begin, packet) || !IsCurrent(packet, trusted)) return false;
                    if (!ReferenceEquals(existing.Trusted, trusted))
                    {
                        if (existing.Trusted != null && existing.Trusted.IsCurrentAuthenticated()) return false;
                        existing.Trusted = trusted;
                        _host.Runtime.RebindNormalCloseLease(existing.OriginalC2, existing.Begin.RetirementId, trusted);
                    }
                    if (existing.Ready) ready = Ready(existing);
                    return true;
                }
                if (_byPlacement.Count >= _maximumEntries || !_host.TryGetActiveLifecycleBySession(packet.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) || !Same(lifecycle, packet)) return false;
                if (!TryC2(packet, out ZoneLifecycleFullC2 originalC2)) return false;
                var entry = new Entry { Begin = Copy(packet), OriginalC2 = originalC2, Trusted = trusted };
                ZoneNormalCloseStartResult start = _host.Runtime.TryStartNormalClose(entry.OriginalC2,
                    packet.RetirementId, trusted, completion => OnPersisted(entry, Phase.DrainIntentDurable, completion));
                if (start == ZoneNormalCloseStartResult.Rejected) return false;
                entry.State = start == ZoneNormalCloseStartResult.Deferred ? Phase.DrainIntentDeferred : Phase.DrainIntentPending;
                _byPlacement.Add(packet.PlacementId, entry);
                return true;
            }
        }

        internal bool HasPlacement(string placementId)
        {
            lock (_gate) return !_disposed && !string.IsNullOrEmpty(placementId) && _byPlacement.ContainsKey(placementId);
        }

        /// <summary>6A is allowed only after this exact CloseReady, never for a conflicting Switch/ID/final sequence.</summary>
        internal bool AllowsSourceRetirement(ZoneSourceRetire2Packet packet)
        {
            if (packet == null) return false;
            lock (_gate)
            {
                return !_disposed && _byPlacement.TryGetValue(packet.PlacementId, out Entry entry) && entry.Ready &&
                    packet.RetirementReason == "Close" && Same(entry.Begin, packet) && packet.FinalEventSequence == entry.FinalEventSequence;
            }
        }

        /// <summary>Called only after 6A TryRequest actually accepted the exact Close operation, including its accepted duplicate.</summary>
        internal bool NotifySourceRetirementAccepted(ZoneSourceRetire2Packet packet)
        {
            lock (_gate)
            {
                if (_disposed || !_byPlacement.TryGetValue(packet?.PlacementId ?? string.Empty, out Entry entry) || !entry.Ready || !AllowsSourceRetirementNoLock(entry, packet)) return false;
                _byPlacement.Remove(packet.PlacementId);
                return true;
            }
        }

        internal bool TryDequeueNewReady(out ZoneNormalCloseReady2Packet ready)
        {
            lock (_gate)
            {
                ready = null;
                while (_newReady.Count != 0)
                {
                    Entry entry = _newReady.Dequeue();
                    if (_disposed || entry == null || !entry.Ready || !_byPlacement.TryGetValue(entry.Begin.PlacementId, out Entry current) || !ReferenceEquals(current, entry)) continue;
                    if (!IsCurrent(entry.Begin, entry.Trusted))
                    {
                        entry.ReadyQueued = false;
                        continue;
                    }
                    entry.ReadyQueued = false; entry.ReadyDelivered = true;
                    ready = Ready(entry);
                    return true;
                }
                return false;
            }
        }

        internal int CountForTests { get { lock (_gate) return _byPlacement.Count; } }

        internal void DrainMainLoop()
        {
            lock (_gate)
            {
                if (_disposed) return;
                foreach (Entry entry in _byPlacement.Values)
                {
                    if (!IsCurrent(entry.Begin, entry.Trusted)) continue;
                    if (entry.DurableCompletion.HasValue)
                    {
                        Phase durable = entry.DurableCompletion.Value;
                        ZoneLifecycleAuthorityPhase expected = AuthorityPhase(durable);
                        if (!_host.Runtime.IsCurrentNormalCloseLifecycle(entry.OriginalC2,
                                entry.Begin.RetirementId, expected))
                        {
                            entry.DurableCompletion = null;
                            entry.State = Phase.RecoveryRequired;
                            continue;
                        }
                        entry.DurableCompletion = null;
                        entry.State = durable;
                    }
                    if (entry.State == Phase.DrainIntentDeferred)
                    {
                        ZoneNormalCloseStartResult start = _host.Runtime.TryStartNormalClose(entry.OriginalC2,
                            entry.Begin.RetirementId, entry.Trusted, completion => OnPersisted(entry, Phase.DrainIntentDurable, completion));
                        if (start == ZoneNormalCloseStartResult.PersistPending) entry.State = Phase.DrainIntentPending;
                        else if (start == ZoneNormalCloseStartResult.Rejected) entry.State = Phase.RecoveryRequired;
                        continue;
                    }
                    if (entry.State == Phase.DrainIntentDurable)
                    {
                        if (_host.Runtime.TryBeginNormalCloseDrain(entry.Begin.PlacementId)) entry.State = Phase.RuntimeFenced;
                        continue;
                    }
                    if (entry.State == Phase.RuntimeFenced)
                    {
                        if (_host.Runtime.TryAdvanceNormalCloseLifecycle(entry.OriginalC2, entry.Begin.RetirementId,
                            ZoneLifecycleAuthorityPhase.DrainIntent, ZoneLifecycleAuthorityPhase.Draining,
                            completion => OnPersisted(entry, Phase.DrainingDurable, completion)))
                            entry.State = Phase.DrainingPending;
                        continue;
                    }
                    if (entry.State == Phase.DrainReadyDurable)
                    {
                        if (_host.Runtime.TryAdvanceNormalCloseLifecycle(entry.OriginalC2, entry.Begin.RetirementId,
                            ZoneLifecycleAuthorityPhase.DrainReady, ZoneLifecycleAuthorityPhase.LifecycleIntent,
                            completion => OnPersisted(entry, Phase.LifecycleIntentDurable, completion)))
                            entry.State = Phase.LifecycleIntentPending;
                        continue;
                    }
                    if (entry.State == Phase.LifecycleIntentDurable)
                    {
                        if (_host.Runtime.TryGetNormalCloseDrainStatus(entry.Begin.PlacementId,
                                out bool outstanding, out bool eligible, out long final) &&
                            !outstanding && eligible && final == entry.FinalEventSequence)
                            MarkReady(entry);
                        continue;
                    }
                    if (entry.State != Phase.DrainingDurable) continue;
                    if (!_host.Runtime.TryGetNormalCloseDrainStatus(entry.Begin.PlacementId,
                        out bool productionOutstanding, out bool closeEligible, out long finalSequence)) continue;
                    if (!entry.SealRequested && !productionOutstanding)
                    {
                        if (_host.Runtime.RequestSeal(entry.Begin.PlacementId)) entry.SealRequested = true;
                        continue;
                    }
                    if (!entry.SealRequested || !closeEligible || finalSequence < 0) continue;
                    entry.FinalEventSequence = finalSequence;
                    if (_host.Runtime.TryAdvanceNormalCloseLifecycle(entry.OriginalC2, entry.Begin.RetirementId,
                        ZoneLifecycleAuthorityPhase.Draining, ZoneLifecycleAuthorityPhase.DrainReady,
                        completion => OnPersisted(entry, Phase.DrainReadyDurable, completion)))
                        entry.State = Phase.DrainReadyPending;
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (Entry entry in _byPlacement.Values) _host.Runtime.CancelNormalCloseLease(entry.OriginalC2, entry.Begin.RetirementId);
                _byPlacement.Clear(); _newReady.Clear();
            }
        }

        private bool AllowsSourceRetirementNoLock(Entry entry, ZoneSourceRetire2Packet packet) => packet != null && packet.RetirementReason == "Close" && Same(entry.Begin, packet) && packet.FinalEventSequence == entry.FinalEventSequence;
        private void OnPersisted(Entry entry, Phase success, ZonePlacementOutboxCompletion completion)
        {
            lock (_gate)
            {
                if (_disposed || !_byPlacement.TryGetValue(entry.Begin.PlacementId, out Entry current) ||
                    !ReferenceEquals(current, entry)) return;
                if (completion == null || completion.Kind != ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted ||
                    completion.Authority == null)
                {
                    entry.DurableCompletion = null;
                    entry.State = Phase.RecoveryRequired;
                    return;
                }
                ZoneLifecycleAuthorityRecord authority = completion.Authority.Current;
                ZoneLifecycleAuthorityPhase expected = success == Phase.DrainIntentDurable ? ZoneLifecycleAuthorityPhase.DrainIntent :
                    success == Phase.DrainingDurable ? ZoneLifecycleAuthorityPhase.Draining :
                    success == Phase.DrainReadyDurable ? ZoneLifecycleAuthorityPhase.DrainReady : ZoneLifecycleAuthorityPhase.LifecycleIntent;
                if (!authority.OriginalC2.Equals(entry.OriginalC2) || authority.Phase != expected ||
                    authority.OperationIntent != ZoneLifecycleOperationIntent.Close ||
                    authority.Correlations.RetirementId != entry.Begin.RetirementId ||
                    success == Phase.LifecycleIntentDurable &&
                    (authority.Outbox.SealState != ZoneLifecycleOutboxSealState.Sealed ||
                     authority.Outbox.FinalSequence != entry.FinalEventSequence))
                {
                    entry.DurableCompletion = null;
                    entry.State = Phase.RecoveryRequired;
                    return;
                }
                entry.DurableCompletion = success;
            }
        }
        private void MarkReady(Entry entry)
        {
            entry.State = Phase.Ready; entry.Ready = true;
            if (!entry.ReadyQueued && !entry.ReadyDelivered)
            {
                entry.ReadyQueued = true;
                _newReady.Enqueue(entry);
            }
        }
        private bool IsCurrent(ZoneNormalCloseBegin2Packet packet, ZoneOutboxTrustedConnectionContext trusted) =>
            trusted != null && trusted.IsCurrentAuthenticated() &&
            _host.TryGetActiveLifecycleBySession(packet.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) &&
            Same(lifecycle, packet);
        private static ZoneLifecycleAuthorityPhase AuthorityPhase(Phase phase) => phase switch
        {
            Phase.DrainIntentDurable => ZoneLifecycleAuthorityPhase.DrainIntent,
            Phase.DrainingDurable => ZoneLifecycleAuthorityPhase.Draining,
            Phase.DrainReadyDurable => ZoneLifecycleAuthorityPhase.DrainReady,
            Phase.LifecycleIntentDurable => ZoneLifecycleAuthorityPhase.LifecycleIntent,
            _ => throw new ArgumentOutOfRangeException(nameof(phase))
        };
        private static ZoneNormalCloseReady2Packet Ready(Entry entry) => new ZoneNormalCloseReady2Packet
        {
            ProtocolVersion = entry.Begin.ProtocolVersion, SessionId = entry.Begin.SessionId, UserId = entry.Begin.UserId, AuthSessionId = entry.Begin.AuthSessionId,
            SessionEpoch = entry.Begin.SessionEpoch, ConsumerEpoch = entry.Begin.ConsumerEpoch, ConsumerClaimId = entry.Begin.ConsumerClaimId,
            GatewayInstanceId = entry.Begin.GatewayInstanceId, RoutingOwnerFencingToken = entry.Begin.RoutingOwnerFencingToken, PlacementId = entry.Begin.PlacementId,
            ZoneId = entry.Begin.ZoneId, ZoneName = entry.Begin.ZoneName, ZoneGeneration = entry.Begin.ZoneGeneration, AdmissionAttemptId = entry.Begin.AdmissionAttemptId,
            AdmissionPurpose = entry.Begin.AdmissionPurpose, TransferId = entry.Begin.TransferId, RetirementId = entry.Begin.RetirementId, FinalEventSequence = entry.FinalEventSequence
        };
        private static ZoneNormalCloseBegin2Packet Copy(ZoneNormalCloseBegin2Packet p) => new ZoneNormalCloseBegin2Packet
        {
            ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch,
            ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId,
            ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose,
            TransferId=p.TransferId, RetirementId=p.RetirementId
        };
        private static bool TryC2(ZoneNormalCloseBegin2Packet p, out ZoneLifecycleFullC2 value)
        {
            value = null;
            try
            {
                value = new ZoneLifecycleFullC2(p.ProtocolVersion, p.SessionId, p.UserId, p.AuthSessionId,
                    p.SessionEpoch, p.ConsumerEpoch, p.ConsumerClaimId, p.GatewayInstanceId,
                    p.RoutingOwnerFencingToken, p.PlacementId, p.ZoneId, p.ZoneName, p.ZoneGeneration,
                    p.AdmissionAttemptId, p.AdmissionPurpose, p.TransferId);
                return true;
            }
            catch (ArgumentException) { return false; }
        }
        private static bool Same(ZoneOutboxLifecycleSnapshot value, ZoneNormalCloseBegin2Packet p) => value != null && value.ProtocolVersion == p.ProtocolVersion && value.SessionId == p.SessionId && value.UserId == p.UserId && value.AuthSessionId == p.AuthSessionId && value.SessionEpoch == p.SessionEpoch && value.ConsumerEpoch == p.ConsumerEpoch && value.ConsumerClaimId == p.ConsumerClaimId && value.GatewayInstanceId == p.GatewayInstanceId && value.RoutingOwnerFencingToken == p.RoutingOwnerFencingToken && value.PlacementId == p.PlacementId && value.ZoneId == p.ZoneId && value.ZoneName == p.ZoneName && value.ZoneGeneration == p.ZoneGeneration && value.AdmissionAttemptId == p.AdmissionAttemptId && value.AdmissionPurpose == p.AdmissionPurpose && value.TransferId == p.TransferId;
        private static bool Same(ZoneNormalCloseBegin2Packet a, ZoneNormalCloseBegin2Packet b) => a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.RetirementId == b.RetirementId;
        private static bool Same(ZoneNormalCloseBegin2Packet a, ZoneSourceRetire2Packet b) => a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.RetirementId == b.RetirementId;
    }
}
