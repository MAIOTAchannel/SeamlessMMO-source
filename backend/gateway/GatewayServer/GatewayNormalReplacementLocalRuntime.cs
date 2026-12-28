namespace GatewayServer;

/// <summary>
/// Exact-once local retirement transaction. Completed steps are never repeated after a later cleanup exception;
/// the returned capability keeps the placement and optional Gather proof live until successor projection finishes.
/// </summary>
internal sealed class GatewayNormalReplacementLocalRuntime : IGatewayNormalReplacementLocalRuntime, IDisposable
{
    private readonly GatewayGatherPermitCoordinator _gather;
    private readonly RemoteZonePlacementAdmissionBridge _placements;
    private readonly GatewayZoneEventRuntime _events;
    private readonly Action<object> _detachExactSession;
    private readonly int _maximumTransactions;
    private readonly object _gate = new();
    private readonly Dictionary<string, Transaction> _transactions = new(StringComparer.Ordinal);
    private int _disposed;

    private sealed class Transaction
    {
        internal required Guid Token;
        internal required GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source;
        internal required object SourceSessionReference;
        internal required RemoteZonePlacementAttempt CloseAttempt;
        internal required ZoneSourceRetireReceipt2Packet Receipt;
        internal GatewayGatherPermitCoordinator.RetiredCandidateProof? GatherProof;
        internal RemoteZonePlacementAdmissionBridge.RetiredProof? PlacementProof;
        internal bool GatherMoved;
        internal bool EventRetired;
        internal bool PlacementRetired;
        internal bool SessionDetached;
        internal bool GatherCompleted;
        internal bool DrainReleased;
        internal bool ConsumerRetired;
    }

    internal sealed class RetiredSourceProof : IDisposable
    {
        private GatewayNormalReplacementLocalRuntime? _owner;
        private readonly Guid _token;
        private readonly string _retirementId;
        private RetiredSourceProof(GatewayNormalReplacementLocalRuntime owner, Guid token, string retirementId,
            GatewayGatherPermitCoordinator.RetiredCandidateProof? gatherProof)
        { _owner=owner; _token=token; _retirementId=retirementId; GatherCandidate=gatherProof; }
        internal static RetiredSourceProof Issue(GatewayNormalReplacementLocalRuntime owner, Guid token, string retirementId,
            GatewayGatherPermitCoordinator.RetiredCandidateProof? gatherProof)
        {
            if (!owner.IsCurrent(retirementId,token))
                throw new InvalidOperationException("Source retirement proof token is not current.");
            return new RetiredSourceProof(owner,token,retirementId,gatherProof);
        }
        internal GatewayGatherPermitCoordinator.RetiredCandidateProof? GatherCandidate { get; }
        internal bool IsCurrent => Volatile.Read(ref _owner)?.IsCurrent(_retirementId, _token) == true;
        internal bool Matches(GatewayNormalReplacementLocalRuntime owner,string retirementId,Guid token) =>
            ReferenceEquals(Volatile.Read(ref _owner),owner) && _retirementId==retirementId && _token==token;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_retirementId, _token);
    }

    internal GatewayNormalReplacementLocalRuntime(GatewayGatherPermitCoordinator gather,
        RemoteZonePlacementAdmissionBridge placements, GatewayZoneEventRuntime events, Action<object> detachExactSession,
        int maximumTransactions)
    {
        _gather=gather ?? throw new ArgumentNullException(nameof(gather));
        _placements=placements ?? throw new ArgumentNullException(nameof(placements));
        _events=events ?? throw new ArgumentNullException(nameof(events));
        _detachExactSession=detachExactSession ?? throw new ArgumentNullException(nameof(detachExactSession));
        if(maximumTransactions<=0) throw new ArgumentOutOfRangeException(nameof(maximumTransactions));
        _maximumTransactions=maximumTransactions;
    }

    public bool TryRetireSource(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source, object sourceSessionReference,
        RemoteZonePlacementAttempt closeAttempt, ZoneSourceRetireReceipt2Packet receipt,
        GatewayGatherPermitCoordinator.ReplacementDrainLease drain, out object? retiredGatherCandidateProof)
    {
        retiredGatherCandidateProof=null;
        if(Volatile.Read(ref _disposed)!=0 || sourceSessionReference is null || closeAttempt is null || drain is null ||
            !ZoneSourceRetirePacketValidation.IsValid(receipt)) return false;
        lock(_gate)
        {
            if(!_transactions.TryGetValue(receipt.RetirementId,out Transaction? transaction))
            {
                if(_transactions.Count>=_maximumTransactions) return false;
                transaction=new Transaction { Token=Guid.NewGuid(), Source=source, SourceSessionReference=sourceSessionReference,
                    CloseAttempt=closeAttempt, Receipt=Copy(receipt) };
                _transactions.Add(receipt.RetirementId,transaction);
            }
            else if(!Same(transaction,source,sourceSessionReference,closeAttempt,receipt)) return false;

            if(!transaction.GatherMoved)
            {
                if(!_gather.TryRetireCandidate(drain,out GatewayGatherPermitCoordinator.RetiredCandidateProof? gatherProof)) return false;
                transaction.GatherProof=gatherProof; transaction.GatherMoved=true;
            }
            if(!transaction.PlacementRetired)
            {
                if(!_placements.TryRetireNormalClose(closeAttempt,receipt.FinalEventSequence,receipt.ReceiptId,
                        out RemoteZonePlacementAdmissionBridge.RetiredProof? placementProof)) return false;
                transaction.PlacementProof=placementProof; transaction.PlacementRetired=true;
            }
            if(!transaction.SessionDetached)
            {
                try { _detachExactSession(sourceSessionReference); }
                catch { return false; }
                transaction.SessionDetached=true;
            }
            // Keep the active C2 owner binding until every fallible downstream cleanup has converged.
            // Coordinator receipt retries are authenticated through that binding; retiring it earlier would
            // strand an exact transaction after placement failure or a throwing session detach.
            if(!transaction.EventRetired)
            {
                if(!_events.TryRetireActive(source.CopyCommit())) return false;
                transaction.EventRetired=true;
            }
            retiredGatherCandidateProof=RetiredSourceProof.Issue(this,transaction.Token,receipt.RetirementId,transaction.GatherProof);
            return true;
        }
    }

    public bool IsConfirmedRetirementCurrent(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
        ZoneSourceRetireReceipt2Packet receipt, object retiredSourceProof)
    {
        if (retiredSourceProof is not RetiredSourceProof proof || !proof.IsCurrent) return false;
        lock (_gate)
            return Volatile.Read(ref _disposed)==0 && _transactions.TryGetValue(receipt.RetirementId,out Transaction? transaction) &&
                proof.Matches(this,receipt.RetirementId,transaction.Token) && transaction.SessionDetached && transaction.EventRetired && transaction.PlacementRetired &&
                transaction.PlacementProof?.IsCurrent==true && transaction.Source.CopyCommit().EqualsTuple(source.CopyCommit()) &&
                ReferenceEquals(transaction.Source.ZonePeer,source.ZonePeer) && SameReceipt(transaction.Receipt,receipt);
    }

    private bool IsCurrent(string retirementId,Guid token)
    { lock(_gate) return Volatile.Read(ref _disposed)==0 && _transactions.TryGetValue(retirementId,out Transaction? t) && t.Token==token && t.SessionDetached; }

    public bool TryCompleteDisconnect(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
        ZoneSourceRetireReceipt2Packet receipt, object retiredSourceProof, GatewayGatherPermitCoordinator.ReplacementDrainLease drain)
    {
        if (!IsConfirmedRetirementCurrent(source, receipt, retiredSourceProof) ||
            drain.Source != new RemoteProgressConsumer(source.UserId, source.AuthSessionId, source.SessionEpoch,
                source.ConsumerEpoch, source.ConsumerClaimId, source.GatewayInstanceId, source.RoutingOwnerFencingToken)) return false;
        lock (_gate)
        {
            Transaction transaction = _transactions[receipt.RetirementId];
            if (!transaction.GatherCompleted)
            {
                if (!_gather.TryCompleteDisconnectedCandidate(drain, transaction.GatherProof)) return false;
                transaction.GatherCompleted = true;
            }
            if (!transaction.DrainReleased) { drain.Dispose(); transaction.DrainReleased = true; }
            if (!transaction.ConsumerRetired)
            {
                if (!_gather.TryRetireDisconnectedConsumer(drain.Source)) return false;
                transaction.ConsumerRetired = true;
            }
            return true;
        }
    }

    private void Release(string retirementId,Guid token)
    {
        RemoteZonePlacementAdmissionBridge.RetiredProof? placementProof=null;
        lock(_gate)
        {
            if(!_transactions.TryGetValue(retirementId,out Transaction? transaction) || transaction.Token!=token) return;
            _transactions.Remove(retirementId); placementProof=transaction.PlacementProof;
        }
        placementProof?.Dispose();
    }

    private static bool Same(Transaction transaction,GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,object sourceSessionReference,
        RemoteZonePlacementAttempt closeAttempt,ZoneSourceRetireReceipt2Packet receipt) =>
        transaction.Source.CopyCommit().EqualsTuple(source.CopyCommit()) && ReferenceEquals(transaction.Source.ZonePeer,source.ZonePeer) &&
        ReferenceEquals(transaction.SourceSessionReference,sourceSessionReference) && transaction.CloseAttempt==closeAttempt && SameReceipt(transaction.Receipt,receipt);

    private static bool SameReceipt(ZoneSourceRetireReceipt2Packet left,ZoneSourceRetireReceipt2Packet right) =>
        left.SessionId==right.SessionId && left.UserId==right.UserId && left.AuthSessionId==right.AuthSessionId && left.SessionEpoch==right.SessionEpoch &&
        left.ConsumerEpoch==right.ConsumerEpoch && left.ConsumerClaimId==right.ConsumerClaimId && left.GatewayInstanceId==right.GatewayInstanceId &&
        left.RoutingOwnerFencingToken==right.RoutingOwnerFencingToken && left.PlacementId==right.PlacementId && left.ZoneId==right.ZoneId &&
        left.ZoneName==right.ZoneName && left.ZoneGeneration==right.ZoneGeneration && left.AdmissionAttemptId==right.AdmissionAttemptId &&
        left.AdmissionPurpose==right.AdmissionPurpose && left.TransferId==right.TransferId && left.RetirementId==right.RetirementId &&
        left.RetirementReason==right.RetirementReason && left.FinalEventSequence==right.FinalEventSequence && left.ReceiptId==right.ReceiptId;

    private static ZoneSourceRetireReceipt2Packet Copy(ZoneSourceRetireReceipt2Packet p)=>new()
    {
        SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,
        ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,
        PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,
        AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,
        FinalEventSequence=p.FinalEventSequence,ReceiptId=p.ReceiptId,
    };

    public void Dispose()
    {
        if(Interlocked.Exchange(ref _disposed,1)!=0) return;
        List<RemoteZonePlacementAdmissionBridge.RetiredProof> proofs;
        lock(_gate){proofs=_transactions.Values.Select(x=>x.PlacementProof).Where(x=>x is not null).Cast<RemoteZonePlacementAdmissionBridge.RetiredProof>().ToList();_transactions.Clear();}
        foreach(RemoteZonePlacementAdmissionBridge.RetiredProof proof in proofs) proof.Dispose();
    }
}
