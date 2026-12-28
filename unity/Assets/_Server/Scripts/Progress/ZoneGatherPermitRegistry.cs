using System;
using System.Collections.Generic;

namespace Seamless.ZoneProgress
{
    /// <summary>Host-owned, bounded state for opaque Gather permits. It never interprets command bytes or hashes.</summary>
    internal sealed class ZoneGatherPermitRegistry : IDisposable
    {
        private enum EntryPhase
        {
            GrantIntentPending,
            GrantIntentDurable,
            GrantedPending,
            Granted,
            ReleaseIntentPending,
            ReleaseIntentDurable,
            PermitReleasePending,
            PermitReleased,
            ReleasedPending,
            Released,
            RecoveryRequired,
        }

        private readonly object _gate = new object();
        private readonly ZoneOutboxRuntimeHost _host;
        private readonly int _maximumActive;
        private readonly Func<DateTime> _utcNow;
        private readonly Dictionary<string, Entry> _activeByPlacement = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly Dictionary<string, Entry> _activeByPermit = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly Dictionary<string, Tombstone> _tombstoneByPlacement = new Dictionary<string, Tombstone>(StringComparer.Ordinal);
        private readonly Queue<Outbound> _outbound = new Queue<Outbound>();
        private const int MaximumRecoveryOfferRetryExponent = 5;
        private static readonly TimeSpan RecoveryOfferRetryBaseDelay = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan RecoveryOfferRetryMaxDelay = TimeSpan.FromSeconds(2);
        private long _recoveryOfferCursor;
        private bool _recoveryOffersEnabled;
        private bool _disposed;

        internal ZoneGatherPermitRegistry(ZoneOutboxRuntimeHost host, int maximumActive, Func<DateTime> utcNow = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            if (maximumActive <= 0) throw new ArgumentOutOfRangeException(nameof(maximumActive));
            _maximumActive = maximumActive;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        internal bool TryRequest(ZoneGatherPermitRequest2Packet packet, ZoneOutboxTrustedConnectionContext trusted, out ZoneGatherPermitGrant2Packet grant)
            => TryRequest(packet, trusted, false, out grant);

        internal bool TryRequest(ZoneGatherPermitRequest2Packet packet, ZoneOutboxTrustedConnectionContext trusted,
            bool currentTransportOwner, out ZoneGatherPermitGrant2Packet grant)
            => TryRequest(packet,trusted,currentTransportOwner,out grant,out _);

        internal bool TryRequest(ZoneGatherPermitRequest2Packet packet, ZoneOutboxTrustedConnectionContext trusted,
            bool currentTransportOwner, out ZoneGatherPermitGrant2Packet grant,out string supersededRecoveryPermitId)
        {
            grant = null;
            supersededRecoveryPermitId=null;
            if (!ZoneGatherPermitPacketValidation.IsValid(packet) || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate)
            {
                if (_disposed || !_host.TryGetActiveLifecycleBySession(packet.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) || !Same(lifecycle, packet)) return false;
                if (_activeByPlacement.TryGetValue(packet.PlacementId, out Entry existing))
                {
                    if (!Same(existing.Request, packet) || existing.RecoveryClaim != null ||
                        !Current(existing, trusted)) return false;
                    if (!ReferenceEquals(existing.Trusted, trusted))
                    {
                        // A live authenticated binding cannot be displaced by a replay.  Once that
                        // binding is gone, the exact current tuple may rebind without creating a new
                        // permit or changing the durable lifecycle.
                        if (!currentTransportOwner) return false;
                    }
                    if (existing.Phase == EntryPhase.RecoveryRequired && !TryResumeKnownDurable(existing, trusted)) return false;
                    existing.Trusted = trusted;
                    if (existing.Phase == EntryPhase.Granted && existing.Release == null &&
                        _host.Runtime.IsCurrentGatherPermitGrantPublication(existing.Permit.OriginalC2, existing.Permit))
                    {
                        grant = Grant(existing.Request);
                        return true;
                    }
                    // Exact duplicates coalesce while their durable transition is pending.  In
                    // particular a ReleaseIntent can never be turned back into another Grant.
                    return existing.Phase is EntryPhase.GrantIntentPending or EntryPhase.GrantIntentDurable or EntryPhase.GrantedPending or
                        EntryPhase.ReleaseIntentPending or EntryPhase.ReleaseIntentDurable or EntryPhase.PermitReleasePending or
                        EntryPhase.PermitReleased or EntryPhase.ReleasedPending;
                }
                if (_activeByPermit.ContainsKey(packet.PermitId) || _activeByPlacement.Count >= _maximumActive) return false;
                Tombstone replacingTombstone = null;
                if (_tombstoneByPlacement.TryGetValue(packet.PlacementId, out Tombstone tombstone))
                {
                    // Current lifecycle exactness was checked above.  A placement keeps only its latest
                    // released command, even if a later lifecycle has a new admission attempt.
                    if (packet.PermitId == tombstone.Request.PermitId || !IsStrictlySubsequent(tombstone.Request, packet)) return false;
                    replacingTombstone = tombstone;
                }
                ZoneLifecycleGatherPermit permit;
                ZoneOperationPermitTicket ticket;
                Entry entry = null;
                try
                {
                    permit = ZoneLifecycleAuthorityAdapters.FromPermit(packet);
                    if (!_host.Runtime.TryStartGatherPermit(permit.OriginalC2, permit, out ticket,
                        completion => CompleteLifecycle(entry, ZoneLifecyclePermitPhase.GrantIntent, completion))) return false;
                }
                catch { return false; }
                entry = new Entry(Copy(packet), permit, ticket, trusted);
                _activeByPlacement.Add(packet.PlacementId, entry); _activeByPermit.Add(packet.PermitId, entry);
                if (replacingTombstone != null)
                {
                    _tombstoneByPlacement.Remove(packet.PlacementId);
                    supersededRecoveryPermitId=replacingTombstone.Request.PermitId;
                }
                return true;
            }
        }

        internal bool TryClaimRecovery(ZoneGatherPermitRecoveryClaim2 packet,ZoneOutboxTrustedConnectionContext trusted) =>
            TryClaimRecovery(packet, trusted, out _);

        internal bool TryClaimRecovery(ZoneGatherPermitRecoveryClaim2 packet, ZoneOutboxTrustedConnectionContext trusted,
            out ZoneGatherPermitReleaseReceipt2Packet releasedReceipt)
        {
            releasedReceipt = null;
            if(packet==null||trusted==null||!trusted.IsCurrentAuthenticated())return false;
            lock(_gate)
            {
                if (_disposed) return false;
                if (_tombstoneByPlacement.TryGetValue(packet.PlacementId, out Tombstone tombstone))
                {
                    // A semantic Release receipt no longer depends on the old transport lease expiry.
                    // Exact equality with the claim which was validated before release is the authority.
                    if (tombstone.RecoveryClaim == null || !Same(tombstone.RecoveryClaim, packet)) return false;
                    releasedReceipt = Receipt(tombstone.Request);
                    return true;
                }
                if(!ZoneGatherPermitRecoveryPacketValidation.IsValid(packet))return false;
                if(!_activeByPermit.TryGetValue(packet.PermitId,out Entry entry)||!Same(entry.Request,packet)||
                   entry.LastRecoveryOffer==null||!Same(entry.LastRecoveryOffer,packet)||
                   !_host.TryGetActiveLifecycleBySession(packet.SessionId,out ZoneOutboxLifecycleSnapshot lifecycle)||!Same(lifecycle,entry.Request)||
                   !SameProof(Identity(lifecycle),Proof(packet),_utcNow()))return false;
                bool releaseInProgress=entry.Release!=null;
                bool recoverableKnownGrant=!releaseInProgress&&entry.Phase==EntryPhase.RecoveryRequired&&
                    entry.KnownDurablePhase==ZoneLifecyclePermitPhase.Granted&&CanResumeKnownDurable(entry);
                if(!releaseInProgress&&entry.Phase!=EntryPhase.Granted&&!recoverableKnownGrant)return false;
                if(releaseInProgress&&(!entry.ReleaseRecovery||entry.RecoveryClaim==null))return false;
                if(!(releaseInProgress?CurrentRecoveryReleaseAuthority(entry):
                     _host.Runtime.IsCurrentGatherPermitGrantPublication(entry.Permit.OriginalC2,entry.Permit)))return false;
                if(releaseInProgress&&entry.Phase==EntryPhase.RecoveryRequired&&!CanResumeKnownDurable(entry))return false;
                if(entry.RecoveryClaim!=null)
                {
                    bool exact=Same(entry.RecoveryClaim,packet);
                    bool sameConsumerRefresh=SameRecoveryConsumer(entry.RecoveryClaim,packet)&&IsStrictlyNewerProof(entry.RecoveryClaim,packet);
                    if(!exact&&!sameConsumerRefresh)
                    {
                        // Before a Release is accepted, an unbound 8A claim may be replaced by the
                        // current Gateway's newly validated consumer.  Once Release starts, that
                        // consumer is immutable and only a fresh proof for it may rebind.
                        if(!entry.RecoveryClaimUnbound||releaseInProgress)return false;
                    }
                }
                if(entry.Phase==EntryPhase.RecoveryRequired&&!TryResumeKnownDurable(entry,trusted))return false;
                if(releaseInProgress)
                {
                    entry.ReleaseTrusted=trusted;
                }
                entry.RecoveryClaim=Copy(packet);
                entry.RecoveryClaimUnbound=false;
                entry.RecoveryOfferRetryExponent=0;
                entry.NextRecoveryOfferUtc=ProofExpiry(packet);
                return true;
            }
        }

        /// <summary>
        /// Drops only the exact disconnected transport binding. The permit, its capacity charge and
        /// its frozen source command remain live so a current authenticated Gateway can re-claim it.
        /// </summary>
        internal bool TryUnbindRecoveryClaim(ZoneGatherPermitRecoveryClaim2 packet)
        {
            if (packet == null) return false;
            lock (_gate)
            {
                if (_disposed || !_activeByPermit.TryGetValue(packet.PermitId, out Entry entry) ||
                    entry.RecoveryClaim == null || !Same(entry.RecoveryClaim, packet))
                    return false;
                entry.RecoveryClaimUnbound = true;
                entry.NextRecoveryOfferUtc = _utcNow();
                entry.RecoveryOfferRetryExponent = 0;
                return true;
            }
        }

        internal bool TryRelease(ZoneGatherPermitRelease2Packet packet, ZoneOutboxTrustedConnectionContext trusted, out ZoneGatherPermitReleaseReceipt2Packet receipt)=>
            TryRelease(packet,trusted,false,false,out receipt);

        internal bool TryReleaseFromCurrentTransportOwner(ZoneGatherPermitRelease2Packet packet,
            ZoneOutboxTrustedConnectionContext trusted,out ZoneGatherPermitReleaseReceipt2Packet receipt)=>
            TryRelease(packet,trusted,false,true,out receipt);

        internal bool TryReleaseRecovery(ZoneGatherPermitRelease2Packet packet,ZoneOutboxTrustedConnectionContext trusted,out ZoneGatherPermitReleaseReceipt2Packet receipt)=>
            TryRelease(packet,trusted,true,false,out receipt);

        private bool TryRelease(ZoneGatherPermitRelease2Packet packet, ZoneOutboxTrustedConnectionContext trusted,bool recovery,
            bool currentTransportOwner,out ZoneGatherPermitReleaseReceipt2Packet receipt)
        {
            receipt = null;
            if (!ZoneGatherPermitPacketValidation.IsValid(packet) || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate)
            {
                if (_disposed || !_host.TryGetActiveLifecycleBySession(packet.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) || !Same(lifecycle, packet)) return false;
                if (_tombstoneByPlacement.TryGetValue(packet.PlacementId, out Tombstone tombstone))
                {
                    if (!Same(tombstone.Request, packet)||recovery!=(tombstone.RecoveryClaim!=null)) return false;
                    receipt = Receipt(tombstone.Request);
                    return true;
                }
                if (!_activeByPermit.TryGetValue(packet.PermitId, out Entry entry) || !Same(entry.Request, packet)||recovery!=(entry.RecoveryClaim!=null)) return false;
                if (recovery && ProofExpiry(entry.RecoveryClaim) <= _utcNow()) return false;
                if (entry.Release != null)
                {
                    if(!Same(entry.Release,packet)||entry.ReleaseRecovery!=recovery)return false;
                    if(entry.Phase==EntryPhase.RecoveryRequired&&!CanResumeKnownDurable(entry))return false;
                    if(!ReferenceEquals(entry.ReleaseTrusted,trusted))
                    {
                        if(recovery||!currentTransportOwner)return false;
                    }
                    if(entry.Phase==EntryPhase.RecoveryRequired&&!TryResumeKnownDurable(entry,trusted))return false;
                    entry.ReleaseTrusted=trusted;
                    return entry.Phase!=EntryPhase.RecoveryRequired;
                }
                if (entry.Phase != EntryPhase.Granted || !Current(entry, trusted) ||
                    !_host.Runtime.IsCurrentGatherPermitLifecycle(entry.Permit.OriginalC2, entry.Permit,
                        ZoneLifecyclePermitPhase.Granted)) return false;
                ZoneGatherPermitRelease2Packet frozen = Copy(packet);
                try
                {
                    if (!_host.Runtime.TryAdvanceGatherPermitLifecycle(entry.Permit.OriginalC2, entry.Permit,
                        ZoneLifecyclePermitPhase.Granted, ZoneLifecyclePermitPhase.ReleaseIntent,
                        completion => CompleteLifecycle(entry, ZoneLifecyclePermitPhase.ReleaseIntent, completion))) return false;
                    entry.Release = frozen;
                    entry.ReleaseTrusted = trusted;
                    entry.ReleaseRecovery = recovery;
                    entry.RecoveryClaimUnbound = false;
                    entry.Phase = EntryPhase.ReleaseIntentPending;
                    return true;
                }
                catch { return false; }
            }
        }

        internal void DrainMainLoop()
        {
            lock (_gate)
            {
                if (_disposed) return;
                foreach (Entry entry in new List<Entry>(_activeByPermit.Values)) Advance(entry);
                if (_recoveryOffersEnabled) TryStartDueRecoveryOffer(_utcNow());
            }
        }

        /// <summary>Schedules one bounded worker proof refresh.  The 11-second minimum is the existing transport-proof contract, not a permit TTL.</summary>
        internal void RequestRecoveryOffers()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _recoveryOffersEnabled = true;
                foreach (Entry entry in _activeByPermit.Values)
                    if (entry.NextRecoveryOfferUtc == DateTime.MinValue) entry.NextRecoveryOfferUtc = _utcNow();
                TryStartDueRecoveryOffer(_utcNow());
            }
        }

        private void TryStartDueRecoveryOffer(DateTime now)
        {
            if (_activeByPermit.Count == 0) return;
            Entry[] values = new List<Entry>(_activeByPermit.Values).ToArray();
            int count = values.Length;
            int start = (int)(_recoveryOfferCursor % count);
            for (int offset = 0; offset < count; offset++)
            {
                Entry entry = values[(start + offset) % count];
                if (entry.RecoveryOfferPending || entry.NextRecoveryOfferUtc > now ||
                    !_host.TryGetActiveLifecycleBySession(entry.Request.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) || !Same(lifecycle, entry.Request) ||
                    !CanRefreshRecoveryOffer(entry))
                    continue;
                if(entry.LastRecoveryOffer!=null&&!entry.RecoveryClaimUnbound&&SameProof(entry.LastRecoveryOffer,entry.RecoveryClaim)&&ProofExpiry(entry.LastRecoveryOffer)>now)
                {
                    entry.NextRecoveryOfferUtc=ProofExpiry(entry.LastRecoveryOffer);
                    continue;
                }
                if(entry.LastRecoveryOffer!=null&&!entry.RecoveryOfferQueued&&ProofExpiry(entry.LastRecoveryOffer)>now)
                {
                    entry.RecoveryOfferQueued=true;
                    _outbound.Enqueue(new Outbound(Copy(entry.LastRecoveryOffer),entry));
                    _recoveryOfferCursor=(start+offset+1L)%count;
                    ScheduleRecoveryOffer(entry,now);
                    return;
                }
                entry.RecoveryOfferPending = true;
                _recoveryOfferCursor = (start + offset + 1L) % count;
                ZoneOutboxIdentity identity = Identity(lifecycle);
                if (!_host.Runtime.TryRefreshTransportProof(identity, TimeSpan.FromSeconds(11), completion => CompleteRecoveryOffer(entry, lifecycle, completion)))
                {
                    entry.RecoveryOfferPending = false;
                    ScheduleRecoveryOffer(entry, now);
                }
                return;
            }
        }

        private void CompleteRecoveryOffer(Entry entry, ZoneOutboxLifecycleSnapshot expectedLifecycle, ZonePlacementOutboxCompletion completion)
        {
            lock (_gate)
            {
                entry.RecoveryOfferPending = false;
                DateTime now = _utcNow();
                if (_disposed || completion == null || completion.Kind != ZonePlacementOutboxCompletionKind.TransportProofRefreshed ||
                    !_activeByPermit.TryGetValue(entry.Request.PermitId, out Entry current) || !ReferenceEquals(current, entry) ||
                    !_host.TryGetActiveLifecycleBySession(entry.Request.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) ||
                    !Same(lifecycle, entry.Request) || !SameLifecycle(expectedLifecycle, lifecycle) ||
                    !CanRefreshRecoveryOffer(entry) ||
                    !SameProof(Identity(lifecycle), completion.LeaseProof, now))
                {
                    if (!_disposed && _activeByPermit.TryGetValue(entry.Request.PermitId, out current) && ReferenceEquals(current, entry) && CanRefreshRecoveryOffer(entry))
                        ScheduleRecoveryOffer(entry, now);
                    return;
                }
                ZoneGatherPermitRecoveryOffer2 offer=Offer(entry.Request,completion.LeaseProof);
                if(entry.LastRecoveryOffer==null||IsStrictlyNewerProof(entry.LastRecoveryOffer,offer))
                {
                    entry.LastRecoveryOffer=Copy(offer);
                    if(!entry.RecoveryOfferQueued){entry.RecoveryOfferQueued=true;_outbound.Enqueue(new Outbound(Copy(offer),entry));}
                }
                if(entry.RecoveryClaim!=null&&SameProof(entry.LastRecoveryOffer,entry.RecoveryClaim))entry.NextRecoveryOfferUtc=ProofExpiry(entry.LastRecoveryOffer);
                else ScheduleRecoveryOffer(entry, now);
            }
        }

        private static void ScheduleRecoveryOffer(Entry entry, DateTime now)
        {
            long milliseconds = Math.Min((long)RecoveryOfferRetryBaseDelay.TotalMilliseconds << entry.RecoveryOfferRetryExponent, (long)RecoveryOfferRetryMaxDelay.TotalMilliseconds);
            entry.RecoveryOfferRetryExponent = Math.Min(entry.RecoveryOfferRetryExponent + 1, MaximumRecoveryOfferRetryExponent);
            entry.NextRecoveryOfferUtc = now.AddMilliseconds(milliseconds);
        }

        internal int ActiveCountForTests { get { lock (_gate) return _activeByPermit.Count; } }
        /// <summary>
        /// Captures a finite main-loop drain budget. Controls requeued by an authority race are
        /// deliberately deferred to the next tick instead of being consumed again in this tick.
        /// </summary>
        internal int PendingOutboundCountForDrain { get { lock (_gate) return _outbound.Count; } }
        internal int PendingRecoveryOfferCountForTests
        {
            get
            {
                lock (_gate)
                {
                    int count = 0;
                    foreach (Entry entry in _activeByPermit.Values) if (entry.RecoveryOfferPending) count++;
                    return count;
                }
            }
        }
        /// <summary>Close admission checks only live permits; released tombstones do not hold a source slot.</summary>
        internal int ActiveCountForPlacement(string placementId)
        {
            if (string.IsNullOrEmpty(placementId)) return 0;
            lock (_gate) return _activeByPlacement.ContainsKey(placementId) ? 1 : 0;
        }
        /// <summary>Physical source retirement removes only its exact released tombstone; a live permit is never reclaimed here.</summary>
        internal bool TryRetirePlacement(ZoneSourceRetire2Packet packet)
        {
            if (packet == null) return false;
            lock (_gate)
            {
                if (_activeByPlacement.ContainsKey(packet.PlacementId)) return false;
                if (_tombstoneByPlacement.TryGetValue(packet.PlacementId, out Tombstone tombstone))
                {
                    if (!Same(tombstone.Request, packet)) return false;
                    _tombstoneByPlacement.Remove(packet.PlacementId);
                }
                return true;
            }
        }

        internal bool TryDequeueOutbound(out object packet)
        {
            if(!TryDequeueOutbound(out packet,out Action<bool> complete))return false;
            complete?.Invoke(true);
            return true;
        }

        private bool CanRefreshRecoveryOffer(Entry entry)
        {
            if(entry==null||entry.Ticket.State==ZoneOperationPermitTicketState.Faulted)return false;
            if(entry.Release==null)
                return (entry.Phase==EntryPhase.Granted||entry.Phase==EntryPhase.RecoveryRequired&&
                        entry.KnownDurablePhase==ZoneLifecyclePermitPhase.Granted&&CanResumeKnownDurable(entry))&&
                    entry.Ticket.State==ZoneOperationPermitTicketState.Reserved&&
                    _host.Runtime.IsCurrentGatherPermitGrantPublication(entry.Permit.OriginalC2,entry.Permit);
            return entry.ReleaseRecovery&&entry.RecoveryClaim!=null&&entry.RecoveryClaimUnbound&&
                entry.Phase==EntryPhase.RecoveryRequired&&CanResumeKnownDurable(entry);
        }

        internal bool TryDequeueOutbound(out object packet,out Action<bool> complete)
        {
            lock (_gate)
            {
                complete=null;
                while(_outbound.Count!=0)
                {
                    Outbound outbound=_outbound.Dequeue();
                    if(outbound.Entry!=null)
                    {
                        Entry entry=outbound.Entry;
                        if(outbound.Kind==OutboundKind.RecoveryOffer)entry.RecoveryOfferQueued=false;
                        if(!_activeByPermit.TryGetValue(entry.Request.PermitId,out Entry current)||!ReferenceEquals(current,entry))continue;
                        if(outbound.Kind==OutboundKind.Grant)
                        {
                            bool recoverable=entry.Phase==EntryPhase.RecoveryRequired&&entry.KnownDurablePhase==ZoneLifecyclePermitPhase.Granted&&CanResumeKnownDurable(entry);
                            if(entry.Phase!=EntryPhase.Granted&&!recoverable||entry.Release!=null||entry.RecoveryClaim!=null)
                            {entry.GrantQueued=false;continue;}
                            if(!_host.Runtime.IsCurrentGatherPermitGrantPublication(entry.Permit.OriginalC2,entry.Permit))
                            {_outbound.Enqueue(outbound);packet=null;return false;}
                        }
                        if(outbound.Kind==OutboundKind.Receipt)
                        {
                            bool recoverable=entry.Phase==EntryPhase.RecoveryRequired&&entry.KnownDurablePhase==ZoneLifecyclePermitPhase.Released&&CanResumeKnownDurable(entry);
                            if(entry.Phase!=EntryPhase.Released&&!recoverable){entry.ReceiptQueued=false;continue;}
                            if(!_host.Runtime.IsCurrentGatherPermitLifecycle(entry.Permit.OriginalC2,entry.Permit,ZoneLifecyclePermitPhase.Released))
                            {_outbound.Enqueue(outbound);packet=null;return false;}
                        }
                        if(outbound.Kind is OutboundKind.Grant or OutboundKind.Receipt)
                            complete=accepted=>CompleteOutbound(outbound,accepted);
                    }
                    packet=outbound.Packet;return true;
                }
                packet=null;return false;
            }
        }

        /// <summary>
        /// Revalidates a retained transport control immediately before each send attempt.  The
        /// connector's retry ledger is transport state only and cannot outlive the durable permit
        /// authority or the exact authenticated connection which accepted the operation.
        /// </summary>
        internal bool IsCurrentOutboundControl(object packet, ZoneOutboxTrustedConnectionContext trusted) =>
            IsCurrentOutboundControl(packet, trusted, false);

        internal bool IsCurrentOutboundControl(object packet, ZoneOutboxTrustedConnectionContext trusted,
            bool currentTransportOwner)
        {
            if (packet == null || trusted == null || !trusted.IsCurrentAuthenticated()) return false;
            lock (_gate)
            {
                if (_disposed) return false;
                if (packet is ZoneGatherPermitGrant2Packet grant)
                {
                    if (!_activeByPermit.TryGetValue(grant.PermitId, out Entry entry) ||
                        !Same(entry.Request, grant) || entry.Release != null || entry.RecoveryClaim != null ||
                        !Current(entry, trusted)) return false;
                    if (!ReferenceEquals(entry.Trusted, trusted))
                    {
                        if (!currentTransportOwner) return false;
                        if(entry.Phase==EntryPhase.RecoveryRequired&&!CanResumeKnownDurable(entry))return false;
                    }
                    if(entry.Phase==EntryPhase.RecoveryRequired&&!TryResumeKnownDurable(entry,trusted))return false;
                    entry.Trusted = trusted;
                    if(entry.Phase!=EntryPhase.Granted||
                       !_host.Runtime.IsCurrentGatherPermitGrantPublication(entry.Permit.OriginalC2,entry.Permit))return false;
                    return true;
                }
                if (packet is not ZoneGatherPermitReleaseReceipt2Packet receipt) return false;
                if (_activeByPermit.TryGetValue(receipt.PermitId, out Entry active))
                {
                    if (!Same(active.Request, receipt) || !Current(active, trusted)) return false;
                    ZoneOutboxTrustedConnectionContext bound = TrustedFor(active);
                    if (!ReferenceEquals(bound, trusted))
                    {
                        if (!currentTransportOwner) return false;
                        if(active.Phase==EntryPhase.RecoveryRequired&&!CanResumeKnownDurable(active))return false;
                    }
                    if(active.Phase==EntryPhase.RecoveryRequired&&!TryResumeKnownDurable(active,trusted))return false;
                    active.ReleaseTrusted = trusted;
                    if(active.Phase!=EntryPhase.Released||
                       !_host.Runtime.IsCurrentGatherPermitLifecycle(active.Permit.OriginalC2,active.Permit,
                           ZoneLifecyclePermitPhase.Released))return false;
                    return true;
                }
                if (!_tombstoneByPlacement.TryGetValue(receipt.PlacementId, out Tombstone tombstone) ||
                    !Same(tombstone.Request, receipt) ||
                    !_host.TryGetActiveLifecycleBySession(receipt.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) ||
                    !Same(lifecycle, tombstone.Request)) return false;
                ZoneLifecycleGatherPermit permit = ZoneLifecycleAuthorityAdapters.FromPermit(tombstone.Request);
                return _host.Runtime.IsCurrentGatherPermitLifecycle(permit.OriginalC2, permit,
                    ZoneLifecyclePermitPhase.Released);
            }
        }

        internal bool IsObsoleteOutboundControl(object packet)
        {
            lock (_gate)
            {
                if (_disposed || packet == null) return true;
                if (packet is ZoneGatherPermitGrant2Packet grant)
                    return !_activeByPermit.TryGetValue(grant.PermitId, out Entry entry) || !Same(entry.Request, grant) ||
                        entry.RecoveryClaim != null || entry.Release != null || entry.Phase > EntryPhase.Granted;
                if (packet is ZoneGatherPermitReleaseReceipt2Packet receipt)
                    return !_activeByPermit.ContainsKey(receipt.PermitId) &&
                        (!_tombstoneByPlacement.TryGetValue(receipt.PlacementId, out Tombstone tombstone) || !Same(tombstone.Request, receipt));
                return true;
            }
        }

        private void Advance(Entry entry)
        {
            if(entry==null||!_activeByPermit.TryGetValue(entry.Request.PermitId,out Entry current)||!ReferenceEquals(current,entry))return;
            if(entry.Ticket.State==ZoneOperationPermitTicketState.Faulted)
            {
                BlockResume(entry);
                return;
            }
            if(entry.DurableCompletion.HasValue)
            {
                ZoneLifecyclePermitPhase durable=entry.DurableCompletion.Value;
                entry.DurableCompletion=null;
                if(!CurrentDurableAuthority(entry,durable))
                {
                    BlockResume(entry);
                    return;
                }
                if(!CurrentPeer(TrustedFor(entry)))
                {
                    entry.Phase=EntryPhase.RecoveryRequired;
                    return;
                }
                entry.Phase=durable switch
                {
                    ZoneLifecyclePermitPhase.GrantIntent=>EntryPhase.GrantIntentDurable,
                    ZoneLifecyclePermitPhase.Granted=>EntryPhase.Granted,
                    ZoneLifecyclePermitPhase.ReleaseIntent=>EntryPhase.ReleaseIntentDurable,
                    ZoneLifecyclePermitPhase.Released=>EntryPhase.Released,
                    _=>EntryPhase.RecoveryRequired,
                };
            }
            if(entry.Phase==EntryPhase.GrantIntentDurable)
            {
                if(!CurrentDurableAuthority(entry,ZoneLifecyclePermitPhase.GrantIntent))
                {BlockResume(entry);return;}
                if(!CurrentPeer(entry.Trusted)){entry.Phase=EntryPhase.RecoveryRequired;return;}
                if(_host.Runtime.TryAdvanceGatherPermitLifecycle(entry.Permit.OriginalC2,entry.Permit,ZoneLifecyclePermitPhase.GrantIntent,ZoneLifecyclePermitPhase.Granted,
                    completion=>CompleteLifecycle(entry,ZoneLifecyclePermitPhase.Granted,completion)))entry.Phase=EntryPhase.GrantedPending;
                return;
            }
            if(entry.Phase==EntryPhase.Granted)
            {
                if(entry.Release==null&&!entry.GrantQueued&&!entry.GrantPublished&&Current(entry,entry.Trusted)&&
                   _host.Runtime.IsCurrentGatherPermitGrantPublication(entry.Permit.OriginalC2,entry.Permit))
                {entry.GrantQueued=true;_outbound.Enqueue(new Outbound(Grant(entry.Request),entry,OutboundKind.Grant));}
                return;
            }
            if(entry.Phase==EntryPhase.ReleaseIntentDurable)
            {
                if(!CurrentDurableAuthority(entry,ZoneLifecyclePermitPhase.ReleaseIntent))
                {BlockResume(entry);return;}
                if(!CurrentPeer(TrustedFor(entry))){entry.Phase=EntryPhase.RecoveryRequired;return;}
                if(_host.Runtime.TryReleaseOperationPermit(entry.Ticket,completion=>CompletePermitRelease(entry,completion)))entry.Phase=EntryPhase.PermitReleasePending;
                return;
            }
            if(entry.Phase==EntryPhase.PermitReleased)
            {
                if(!CurrentDurableAuthority(entry,ZoneLifecyclePermitPhase.ReleaseIntent))
                {BlockResume(entry);return;}
                if(!CurrentPeer(TrustedFor(entry))){entry.Phase=EntryPhase.RecoveryRequired;return;}
                if(_host.Runtime.TryAdvanceGatherPermitLifecycle(entry.Permit.OriginalC2,entry.Permit,ZoneLifecyclePermitPhase.ReleaseIntent,ZoneLifecyclePermitPhase.Released,
                    completion=>CompleteLifecycle(entry,ZoneLifecyclePermitPhase.Released,completion)))entry.Phase=EntryPhase.ReleasedPending;
                return;
            }
            if(entry.Phase==EntryPhase.Released)
            {
                if(!CurrentDurableAuthority(entry,ZoneLifecyclePermitPhase.Released))
                {BlockResume(entry);return;}
                if(!CurrentPeer(TrustedFor(entry))){entry.Phase=EntryPhase.RecoveryRequired;return;}
                if(!entry.ReceiptQueued)
                {entry.ReceiptQueued=true;_outbound.Enqueue(new Outbound(Receipt(entry.Request),entry,OutboundKind.Receipt));}
            }
        }

        private void CompleteOutbound(Outbound outbound,bool accepted)
        {
            lock(_gate)
            {
                Entry entry=outbound?.Entry;
                if(_disposed||entry==null||outbound.Completed||!_activeByPermit.TryGetValue(entry.Request.PermitId,out Entry current)||!ReferenceEquals(current,entry))return;
                outbound.Completed=true;
                if(outbound.Kind==OutboundKind.Grant)
                {
                    if(entry.RecoveryClaim!=null||entry.Release!=null||entry.Phase!=EntryPhase.Granted)
                    {entry.GrantQueued=false;return;}
                    if(!accepted)
                    {
                        if(entry.GrantQueued)_outbound.Enqueue(new Outbound(outbound.Packet,entry,OutboundKind.Grant));
                        return;
                    }
                    if(!Current(entry,entry.Trusted)||!_host.Runtime.IsCurrentGatherPermitGrantPublication(entry.Permit.OriginalC2,entry.Permit))
                    {_outbound.Enqueue(new Outbound(outbound.Packet,entry,OutboundKind.Grant));return;}
                    entry.GrantQueued=false;entry.GrantPublished=true;
                    return;
                }
                if(outbound.Kind!=OutboundKind.Receipt)return;
                if(!accepted)
                {
                    if(entry.Phase==EntryPhase.Released&&entry.ReceiptQueued)_outbound.Enqueue(new Outbound(outbound.Packet,entry,OutboundKind.Receipt));
                    return;
                }
                if(!Current(entry,TrustedFor(entry))||
                   !_host.Runtime.IsCurrentGatherPermitLifecycle(entry.Permit.OriginalC2,entry.Permit,ZoneLifecyclePermitPhase.Released))
                {_outbound.Enqueue(new Outbound(outbound.Packet,entry,OutboundKind.Receipt));return;}
                entry.ReceiptQueued=false;
                RemoveActive(entry);
                _tombstoneByPlacement[entry.Request.PlacementId]=new Tombstone(entry.Request,entry.RecoveryClaim);
            }
        }

        private void CompleteLifecycle(Entry entry,ZoneLifecyclePermitPhase expected,ZonePlacementOutboxCompletion completion)
        {
            lock(_gate)
            {
                if(_disposed||entry==null||!_activeByPermit.TryGetValue(entry.Request.PermitId,out Entry current)||!ReferenceEquals(current,entry))return;
                if(completion==null||completion.Kind!=ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted||completion.Authority==null||
                   !Pending(entry,expected)||!CurrentDurableAuthority(entry,expected))
                {BlockResume(entry);return;}
                entry.KnownDurablePhase=expected;
                if(!CurrentPeer(TrustedFor(entry)))
                {entry.Phase=EntryPhase.RecoveryRequired;return;}
                entry.DurableCompletion=expected;
            }
        }

        private void CompletePermitRelease(Entry entry,ZonePlacementOutboxCompletion completion)
        {
            lock(_gate)
            {
                if(_disposed||entry==null||!_activeByPermit.TryGetValue(entry.Request.PermitId,out Entry current)||!ReferenceEquals(current,entry))return;
                if(completion==null||completion.Kind!=ZonePlacementOutboxCompletionKind.OperationPermitReleased||entry.Ticket.State!=ZoneOperationPermitTicketState.Released||
                   !CurrentDurableAuthority(entry,ZoneLifecyclePermitPhase.ReleaseIntent))
                {BlockResume(entry);return;}
                entry.KnownOperationPermitReleased=true;
                if(!CurrentPeer(TrustedFor(entry)))
                {entry.Phase=EntryPhase.RecoveryRequired;return;}
                entry.Phase=EntryPhase.PermitReleased;
            }
        }

        private void RemoveActive(Entry entry)
        {
            if (entry == null) return;
            _activeByPermit.Remove(entry.Request.PermitId);
            _activeByPlacement.Remove(entry.Request.PlacementId);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true; _activeByPlacement.Clear(); _activeByPermit.Clear(); _tombstoneByPlacement.Clear(); _outbound.Clear();
            }
        }

        private sealed class Entry
        {
            internal Entry(ZoneGatherPermitRequest2Packet request, ZoneLifecycleGatherPermit permit,ZoneOperationPermitTicket ticket,ZoneOutboxTrustedConnectionContext trusted)
            { Request = request;Permit=permit;Ticket=ticket;Trusted=trusted;Phase=EntryPhase.GrantIntentPending; }
            internal ZoneGatherPermitRequest2Packet Request { get; }
            internal ZoneLifecycleGatherPermit Permit { get; }
            internal ZoneOperationPermitTicket Ticket { get; }
            internal ZoneOutboxTrustedConnectionContext Trusted { get; set; }
            internal EntryPhase Phase { get; set; }
            internal ZoneLifecyclePermitPhase? DurableCompletion { get; set; }
            internal ZoneGatherPermitRelease2Packet Release { get; set; }
            internal ZoneOutboxTrustedConnectionContext ReleaseTrusted { get; set; }
            internal bool ReleaseRecovery { get; set; }
            internal bool GrantQueued { get; set; }
            internal bool GrantPublished { get; set; }
            internal bool ReceiptQueued { get; set; }
            internal bool RecoveryOfferPending { get; set; }
            internal int RecoveryOfferRetryExponent { get; set; }
            internal DateTime NextRecoveryOfferUtc { get; set; }
            internal ZoneGatherPermitRecoveryClaim2 RecoveryClaim { get; set; }
            internal bool RecoveryClaimUnbound { get; set; }
            internal ZoneGatherPermitRecoveryOffer2 LastRecoveryOffer{get;set;}
            internal bool RecoveryOfferQueued{get;set;}
            internal ZoneLifecyclePermitPhase? KnownDurablePhase{get;set;}
            internal bool KnownOperationPermitReleased{get;set;}
            internal bool ResumeBlocked{get;set;}
        }
        private sealed class Tombstone { internal Tombstone(ZoneGatherPermitRequest2Packet request,ZoneGatherPermitRecoveryClaim2 recoveryClaim) { Request = request;RecoveryClaim=recoveryClaim; } internal ZoneGatherPermitRequest2Packet Request { get; } internal ZoneGatherPermitRecoveryClaim2 RecoveryClaim{get;} }
        private enum OutboundKind { None,Grant,RecoveryOffer,Receipt }
        private sealed class Outbound
        {
            internal Outbound(object packet,Entry entry=null,OutboundKind kind=OutboundKind.RecoveryOffer) { Packet=packet;Entry=entry;Kind=entry==null?OutboundKind.None:kind; }
            internal object Packet { get; } internal Entry Entry{get;} internal OutboundKind Kind{get;} internal bool Completed{get;set;}
        }

        private ZoneOutboxTrustedConnectionContext TrustedFor(Entry entry)=>entry.Release==null?entry.Trusted:entry.ReleaseTrusted;
        private static bool CurrentPeer(ZoneOutboxTrustedConnectionContext trusted)=>trusted!=null&&trusted.IsCurrentAuthenticated();
        private bool CurrentDurableAuthority(Entry entry,ZoneLifecyclePermitPhase phase)=>entry!=null&&
            _host.TryGetActiveLifecycleBySession(entry.Request.SessionId,out ZoneOutboxLifecycleSnapshot lifecycle)&&Same(lifecycle,entry.Request)&&
            _host.Runtime.IsCurrentGatherPermitLifecycle(entry.Permit.OriginalC2,entry.Permit,phase);
        private void BlockResume(Entry entry){entry.ResumeBlocked=true;entry.DurableCompletion=null;entry.Phase=EntryPhase.RecoveryRequired;}
        private bool CanResumeKnownDurable(Entry entry)=>entry!=null&&!entry.ResumeBlocked&&entry.KnownDurablePhase.HasValue&&
            CurrentDurableAuthority(entry,entry.KnownDurablePhase.Value);
        private bool CurrentRecoveryReleaseAuthority(Entry entry)=>entry!=null&&entry.ReleaseRecovery&&entry.Release!=null&&
            (CurrentDurableAuthority(entry,ZoneLifecyclePermitPhase.Granted)||
             CurrentDurableAuthority(entry,ZoneLifecyclePermitPhase.ReleaseIntent)||
             CurrentDurableAuthority(entry,ZoneLifecyclePermitPhase.Released));
        private bool TryResumeKnownDurable(Entry entry,ZoneOutboxTrustedConnectionContext trusted)
        {
            if(entry==null||entry.Phase!=EntryPhase.RecoveryRequired||!CurrentPeer(trusted)||!CanResumeKnownDurable(entry))return false;
            entry.Phase=entry.KnownDurablePhase.Value switch
            {
                ZoneLifecyclePermitPhase.GrantIntent=>EntryPhase.GrantIntentDurable,
                ZoneLifecyclePermitPhase.Granted=>EntryPhase.Granted,
                ZoneLifecyclePermitPhase.ReleaseIntent=>entry.KnownOperationPermitReleased||entry.Ticket.State==ZoneOperationPermitTicketState.Released?
                    EntryPhase.PermitReleased:EntryPhase.ReleaseIntentDurable,
                ZoneLifecyclePermitPhase.Released=>EntryPhase.Released,
                _=>EntryPhase.RecoveryRequired,
            };
            return entry.Phase!=EntryPhase.RecoveryRequired;
        }
        private bool Current(Entry entry,ZoneOutboxTrustedConnectionContext trusted)=>entry!=null&&trusted!=null&&trusted.IsCurrentAuthenticated()&&
            _host.TryGetActiveLifecycleBySession(entry.Request.SessionId,out ZoneOutboxLifecycleSnapshot lifecycle)&&Same(lifecycle,entry.Request);
        private static bool Pending(Entry entry,ZoneLifecyclePermitPhase phase)=>
            phase==ZoneLifecyclePermitPhase.GrantIntent&&entry.Phase==EntryPhase.GrantIntentPending||
            phase==ZoneLifecyclePermitPhase.Granted&&entry.Phase==EntryPhase.GrantedPending||
            phase==ZoneLifecyclePermitPhase.ReleaseIntent&&entry.Phase==EntryPhase.ReleaseIntentPending||
            phase==ZoneLifecyclePermitPhase.Released&&entry.Phase==EntryPhase.ReleasedPending;

        private static bool Same(ZoneOutboxLifecycleSnapshot value, ZoneGatherPermitRequest2Packet p) => value != null && value.ProtocolVersion == p.ProtocolVersion && value.SessionId == p.SessionId && value.UserId == p.UserId && value.AuthSessionId == p.AuthSessionId && value.SessionEpoch == p.SessionEpoch && value.ConsumerEpoch == p.ConsumerEpoch && value.ConsumerClaimId == p.ConsumerClaimId && value.GatewayInstanceId == p.GatewayInstanceId && value.RoutingOwnerFencingToken == p.RoutingOwnerFencingToken && value.PlacementId == p.PlacementId && value.ZoneId == p.ZoneId && value.ZoneName == p.ZoneName && value.ZoneGeneration == p.ZoneGeneration && value.AdmissionAttemptId == p.AdmissionAttemptId && value.AdmissionPurpose == p.AdmissionPurpose && value.TransferId == p.TransferId;
        private static bool IsStrictlySubsequent(ZoneGatherPermitRequest2Packet oldRequest, ZoneGatherPermitRequest2Packet candidate) => candidate.CommandEpoch > oldRequest.CommandEpoch || candidate.CommandEpoch == oldRequest.CommandEpoch && candidate.Sequence > oldRequest.Sequence;
        private static bool Same(ZoneGatherPermitRequest2Packet a, ZoneGatherPermitRequest2Packet b) => a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.PermitId == b.PermitId && a.CommandEpoch == b.CommandEpoch && a.Sequence == b.Sequence && a.Operation == b.Operation && a.CommandInputHash == b.CommandInputHash && a.FrozenRequestByteCount == b.FrozenRequestByteCount && a.NodeId == b.NodeId && a.TransferGeneration == b.TransferGeneration;
        private static bool Same(ZoneGatherPermitRequest2Packet a, ZoneGatherPermitRelease2Packet b) => a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.PermitId == b.PermitId && a.CommandEpoch == b.CommandEpoch && a.Sequence == b.Sequence && a.Operation == b.Operation && a.CommandInputHash == b.CommandInputHash && a.FrozenRequestByteCount == b.FrozenRequestByteCount;
        private static bool Same(ZoneGatherPermitRequest2Packet a, ZoneGatherPermitGrant2Packet b) => b != null && a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.PermitId == b.PermitId && a.CommandEpoch == b.CommandEpoch && a.Sequence == b.Sequence && a.Operation == b.Operation && a.CommandInputHash == b.CommandInputHash && a.FrozenRequestByteCount == b.FrozenRequestByteCount;
        private static bool Same(ZoneGatherPermitRequest2Packet a, ZoneGatherPermitReleaseReceipt2Packet b) => b != null && a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId && a.PermitId == b.PermitId && a.CommandEpoch == b.CommandEpoch && a.Sequence == b.Sequence && a.Operation == b.Operation && a.CommandInputHash == b.CommandInputHash && a.FrozenRequestByteCount == b.FrozenRequestByteCount;
        private static bool Same(ZoneGatherPermitRelease2Packet a,ZoneGatherPermitRelease2Packet b)=>a!=null&&b!=null&&
            a.ProtocolVersion==b.ProtocolVersion&&a.SessionId==b.SessionId&&a.UserId==b.UserId&&a.AuthSessionId==b.AuthSessionId&&a.SessionEpoch==b.SessionEpoch&&
            a.ConsumerEpoch==b.ConsumerEpoch&&a.ConsumerClaimId==b.ConsumerClaimId&&a.GatewayInstanceId==b.GatewayInstanceId&&a.RoutingOwnerFencingToken==b.RoutingOwnerFencingToken&&
            a.PlacementId==b.PlacementId&&a.ZoneId==b.ZoneId&&a.ZoneName==b.ZoneName&&a.ZoneGeneration==b.ZoneGeneration&&a.AdmissionAttemptId==b.AdmissionAttemptId&&
            a.AdmissionPurpose==b.AdmissionPurpose&&a.TransferId==b.TransferId&&a.PermitId==b.PermitId&&a.CommandEpoch==b.CommandEpoch&&a.Sequence==b.Sequence&&
            a.Operation==b.Operation&&a.CommandInputHash==b.CommandInputHash&&a.FrozenRequestByteCount==b.FrozenRequestByteCount;
        private static bool Same(ZoneGatherPermitRequest2Packet a,ZoneGatherPermitRecoveryClaim2 b)=>Same(a,(ZoneGatherPermitRecoveryOffer2)b);
        private static bool Same(ZoneGatherPermitRequest2Packet a,ZoneGatherPermitRecoveryOffer2 b)=>a.ProtocolVersion==b.ProtocolVersion&&a.SessionId==b.SessionId&&a.UserId==b.UserId&&a.AuthSessionId==b.AuthSessionId&&a.SessionEpoch==b.SessionEpoch&&a.ConsumerEpoch==b.ConsumerEpoch&&a.ConsumerClaimId==b.ConsumerClaimId&&a.GatewayInstanceId==b.GatewayInstanceId&&a.RoutingOwnerFencingToken==b.RoutingOwnerFencingToken&&a.PlacementId==b.PlacementId&&a.ZoneId==b.ZoneId&&a.ZoneName==b.ZoneName&&a.ZoneGeneration==b.ZoneGeneration&&a.AdmissionAttemptId==b.AdmissionAttemptId&&a.AdmissionPurpose==b.AdmissionPurpose&&a.TransferId==b.TransferId&&a.PermitId==b.PermitId&&a.CommandEpoch==b.CommandEpoch&&a.Sequence==b.Sequence&&a.Operation==b.Operation&&a.CommandInputHash==b.CommandInputHash&&a.FrozenRequestByteCount==b.FrozenRequestByteCount;
        private static bool Same(ZoneGatherPermitRecoveryClaim2 a,ZoneGatherPermitRecoveryClaim2 b)=>Same((ZoneGatherPermitRecoveryOffer2)a,b)&&a.CurrentConsumerEpoch==b.CurrentConsumerEpoch&&a.CurrentConsumerClaimId==b.CurrentConsumerClaimId&&a.CurrentGatewayInstanceId==b.CurrentGatewayInstanceId&&a.CurrentRoutingOwnerFencingToken==b.CurrentRoutingOwnerFencingToken;
        private static bool SameRecoveryConsumer(ZoneGatherPermitRecoveryClaim2 a,ZoneGatherPermitRecoveryClaim2 b)=>a.CurrentConsumerEpoch==b.CurrentConsumerEpoch&&a.CurrentConsumerClaimId==b.CurrentConsumerClaimId&&a.CurrentGatewayInstanceId==b.CurrentGatewayInstanceId&&a.CurrentRoutingOwnerFencingToken==b.CurrentRoutingOwnerFencingToken;
        private static bool Same(ZoneGatherPermitRecoveryOffer2 a,ZoneGatherPermitRecoveryOffer2 b)=>SameCore(a,b)&&a.LeaseHolderId==b.LeaseHolderId&&a.LeaseRequestId==b.LeaseRequestId&&a.LeaseMode==b.LeaseMode&&a.LeaseRuntimeGeneration==b.LeaseRuntimeGeneration&&a.LeaseFencingToken==b.LeaseFencingToken&&a.LeaseExpiresUnixMilliseconds==b.LeaseExpiresUnixMilliseconds;
        private static bool SameProof(ZoneGatherPermitRecoveryOffer2 a,ZoneGatherPermitRecoveryClaim2 b)=>a!=null&&b!=null&&a.LeaseHolderId==b.LeaseHolderId&&a.LeaseRequestId==b.LeaseRequestId&&a.LeaseMode==b.LeaseMode&&a.LeaseRuntimeGeneration==b.LeaseRuntimeGeneration&&a.LeaseFencingToken==b.LeaseFencingToken&&a.LeaseExpiresUnixMilliseconds==b.LeaseExpiresUnixMilliseconds;
        private static bool IsStrictlyNewerProof(ZoneGatherPermitRecoveryOffer2 oldValue,ZoneGatherPermitRecoveryOffer2 candidate)=>oldValue!=null&&candidate!=null&&SameCore(oldValue,candidate)&&candidate.LeaseRuntimeGeneration==oldValue.LeaseRuntimeGeneration&&candidate.LeaseFencingToken>=oldValue.LeaseFencingToken&&candidate.LeaseExpiresUnixMilliseconds>oldValue.LeaseExpiresUnixMilliseconds;
        private static DateTime ProofExpiry(ZoneGatherPermitRecoveryOffer2 value)=>DateTimeOffset.FromUnixTimeMilliseconds(value.LeaseExpiresUnixMilliseconds).UtcDateTime;
        private static bool SameCore(ZoneGatherPermitRecoveryOffer2 a,ZoneGatherPermitRecoveryOffer2 b)=>a.ProtocolVersion==b.ProtocolVersion&&a.SessionId==b.SessionId&&a.UserId==b.UserId&&a.AuthSessionId==b.AuthSessionId&&a.SessionEpoch==b.SessionEpoch&&a.ConsumerEpoch==b.ConsumerEpoch&&a.ConsumerClaimId==b.ConsumerClaimId&&a.GatewayInstanceId==b.GatewayInstanceId&&a.RoutingOwnerFencingToken==b.RoutingOwnerFencingToken&&a.PlacementId==b.PlacementId&&a.ZoneId==b.ZoneId&&a.ZoneName==b.ZoneName&&a.ZoneGeneration==b.ZoneGeneration&&a.AdmissionAttemptId==b.AdmissionAttemptId&&a.AdmissionPurpose==b.AdmissionPurpose&&a.TransferId==b.TransferId&&a.PermitId==b.PermitId&&a.CommandEpoch==b.CommandEpoch&&a.Sequence==b.Sequence&&a.Operation==b.Operation&&a.CommandInputHash==b.CommandInputHash&&a.FrozenRequestByteCount==b.FrozenRequestByteCount;
        private static bool Same(ZoneGatherPermitRequest2Packet a, ZoneSourceRetire2Packet b) => a.ProtocolVersion == b.ProtocolVersion && a.SessionId == b.SessionId && a.UserId == b.UserId && a.AuthSessionId == b.AuthSessionId && a.SessionEpoch == b.SessionEpoch && a.ConsumerEpoch == b.ConsumerEpoch && a.ConsumerClaimId == b.ConsumerClaimId && a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken && a.PlacementId == b.PlacementId && a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration && a.AdmissionAttemptId == b.AdmissionAttemptId && a.AdmissionPurpose == b.AdmissionPurpose && a.TransferId == b.TransferId;
        private static bool Same(ZoneOutboxLifecycleSnapshot value, ZoneGatherPermitRelease2Packet p) => value != null && value.ProtocolVersion == p.ProtocolVersion && value.SessionId == p.SessionId && value.UserId == p.UserId && value.AuthSessionId == p.AuthSessionId && value.SessionEpoch == p.SessionEpoch && value.ConsumerEpoch == p.ConsumerEpoch && value.ConsumerClaimId == p.ConsumerClaimId && value.GatewayInstanceId == p.GatewayInstanceId && value.RoutingOwnerFencingToken == p.RoutingOwnerFencingToken && value.PlacementId == p.PlacementId && value.ZoneId == p.ZoneId && value.ZoneName == p.ZoneName && value.ZoneGeneration == p.ZoneGeneration && value.AdmissionAttemptId == p.AdmissionAttemptId && value.AdmissionPurpose == p.AdmissionPurpose && value.TransferId == p.TransferId;
        private static ZoneGatherPermitRequest2Packet Copy(ZoneGatherPermitRequest2Packet p) => new ZoneGatherPermitRequest2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount, NodeId=p.NodeId, TransferGeneration=p.TransferGeneration };
        private static ZoneGatherPermitRelease2Packet Copy(ZoneGatherPermitRelease2Packet p)=>new ZoneGatherPermitRelease2Packet{ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,PermitId=p.PermitId,CommandEpoch=p.CommandEpoch,Sequence=p.Sequence,Operation=p.Operation,CommandInputHash=p.CommandInputHash,FrozenRequestByteCount=p.FrozenRequestByteCount};
        private static ZoneGatherPermitRecoveryOffer2 Copy(ZoneGatherPermitRecoveryOffer2 p)=>new ZoneGatherPermitRecoveryOffer2{ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,PermitId=p.PermitId,CommandEpoch=p.CommandEpoch,Sequence=p.Sequence,Operation=p.Operation,CommandInputHash=p.CommandInputHash,FrozenRequestByteCount=p.FrozenRequestByteCount,LeaseHolderId=p.LeaseHolderId,LeaseRequestId=p.LeaseRequestId,LeaseMode=p.LeaseMode,LeaseRuntimeGeneration=p.LeaseRuntimeGeneration,LeaseFencingToken=p.LeaseFencingToken,LeaseExpiresUnixMilliseconds=p.LeaseExpiresUnixMilliseconds};
        private static bool SameLifecycle(ZoneOutboxLifecycleSnapshot left, ZoneOutboxLifecycleSnapshot right) => left != null && right != null &&
            left.SessionId == right.SessionId && left.UserId == right.UserId && left.AuthSessionId == right.AuthSessionId && left.SessionEpoch == right.SessionEpoch &&
            left.ConsumerEpoch == right.ConsumerEpoch && left.ConsumerClaimId == right.ConsumerClaimId && left.GatewayInstanceId == right.GatewayInstanceId &&
            left.RoutingOwnerFencingToken == right.RoutingOwnerFencingToken && left.PlacementId == right.PlacementId && left.ZoneId == right.ZoneId &&
            left.ZoneName == right.ZoneName && left.ZoneGeneration == right.ZoneGeneration && left.AdmissionAttemptId == right.AdmissionAttemptId &&
            left.AdmissionPurpose == right.AdmissionPurpose && left.TransferId == right.TransferId;
        private static bool SameProof(ZoneOutboxIdentity identity, ZoneOutboxLeaseProof proof, DateTime now) => proof != null && proof.Mode == ZoneOutboxOwnershipMode.Active &&
            proof.FencingToken > 0 && proof.ExpiresUtc > now && proof.Identity.ZoneId == identity.ZoneId && proof.Identity.RuntimeGeneration == identity.RuntimeGeneration &&
            proof.Identity.UserId == identity.UserId && proof.Identity.SessionEpoch == identity.SessionEpoch && proof.Identity.PlacementId == identity.PlacementId;
        private static ZoneGatherPermitRecoveryOffer2 Offer(ZoneGatherPermitRequest2Packet p, ZoneOutboxLeaseProof proof) => new ZoneGatherPermitRecoveryOffer2
        {
            ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch,
            ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId,
            ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose,
            TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash,
            FrozenRequestByteCount=p.FrozenRequestByteCount, LeaseHolderId=proof.HolderId, LeaseRequestId=proof.RequestId, LeaseMode="Active", LeaseRuntimeGeneration=proof.Identity.RuntimeGeneration,
            LeaseFencingToken=proof.FencingToken, LeaseExpiresUnixMilliseconds=new DateTimeOffset(proof.ExpiresUtc).ToUnixTimeMilliseconds(),
        };
        private static ZoneOutboxIdentity Identity(ZoneOutboxLifecycleSnapshot value) => new ZoneOutboxIdentity(value.ZoneId, value.ZoneGeneration, value.UserId, value.SessionEpoch, value.PlacementId);
        private static ZoneOutboxLeaseProof Proof(ZoneGatherPermitRecoveryOffer2 p)=>new ZoneOutboxLeaseProof(
            new ZoneOutboxIdentity(p.ZoneId,p.LeaseRuntimeGeneration,p.UserId,p.SessionEpoch,p.PlacementId),
            p.LeaseMode=="Active"?ZoneOutboxOwnershipMode.Active:ZoneOutboxOwnershipMode.Recovery,p.LeaseFencingToken,p.LeaseHolderId,p.LeaseRequestId,
            DateTimeOffset.FromUnixTimeMilliseconds(p.LeaseExpiresUnixMilliseconds).UtcDateTime);
        private static ZoneGatherPermitRecoveryClaim2 Copy(ZoneGatherPermitRecoveryClaim2 p)=>new ZoneGatherPermitRecoveryClaim2{ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,PermitId=p.PermitId,CommandEpoch=p.CommandEpoch,Sequence=p.Sequence,Operation=p.Operation,CommandInputHash=p.CommandInputHash,FrozenRequestByteCount=p.FrozenRequestByteCount,LeaseHolderId=p.LeaseHolderId,LeaseRequestId=p.LeaseRequestId,LeaseMode=p.LeaseMode,LeaseRuntimeGeneration=p.LeaseRuntimeGeneration,LeaseFencingToken=p.LeaseFencingToken,LeaseExpiresUnixMilliseconds=p.LeaseExpiresUnixMilliseconds,CurrentConsumerEpoch=p.CurrentConsumerEpoch,CurrentConsumerClaimId=p.CurrentConsumerClaimId,CurrentGatewayInstanceId=p.CurrentGatewayInstanceId,CurrentRoutingOwnerFencingToken=p.CurrentRoutingOwnerFencingToken};
        private static ZoneGatherPermitGrant2Packet Grant(ZoneGatherPermitRequest2Packet p) => new ZoneGatherPermitGrant2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount };
        private static ZoneGatherPermitReleaseReceipt2Packet Receipt(ZoneGatherPermitRequest2Packet p) => new ZoneGatherPermitReleaseReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount };
    }
}
