using Seamless.LifecycleRecovery;
using Seamless.Progression;
using Seamless.ZoneProgress;

namespace GatewayServer;

internal interface IGatewayLifecycleRecoveryProgressTransport
{
    Task<LifecycleRecoveryCurrentConsumerLookupResponse> LookupCurrentConsumerAsync(
        LifecycleRecoveryCurrentConsumerLookupRequest request, CancellationToken cancellationToken);
    Task<LifecycleRecoveryResponse> CreateClaimAsync(LifecycleRecoveryCreateClaimRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryResponse> TakeoverAsync(LifecycleRecoveryTakeoverRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryResponse> CheckpointAsync(LifecycleRecoveryCheckpointRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryResponse> QueryCompletionAsync(LifecycleRecoveryCompletionQueryRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryResponse> CompleteAsync(LifecycleRecoveryCompleteRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryEventResponse> IssueRecoveredEventLeaseAsync(LifecycleRecoveryEventLeaseIssueRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryEventResponse> SubmitRecoveredEventAsync(LifecycleRecoveryEventSubmitRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryGatherResponse> IssueRecoveredGatherLeaseAsync(LifecycleRecoveryGatherLeaseIssueRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryGatherResponse> QueryRecoveredGatherAsync(NormalProgressLifecycleRecoveredGatherQuery request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryLifecycleResponse> InspectAsync(LifecycleRecoveryInspectRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryLifecycleResponse> AdvanceCloseAsync(LifecycleRecoveryAdvanceCloseRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryLifecycleResponse> AdvanceSwitchAsync(LifecycleRecoveryAdvanceSwitchRequest request,
        CancellationToken cancellationToken);
    Task<LifecycleRecoveryLifecycleResponse> PreparedCancelAsync(LifecycleRecoveryPreparedCancelRequest request,
        CancellationToken cancellationToken);
}

internal interface IGatewayLifecycleRecoveryLeaseValidator
{
    Task<bool> ValidateAsync(GatewayLifecycleRecoveryLease lease, CancellationToken cancellationToken);
}

internal sealed class GatewayLifecycleRecoveryLeaseValidator(ZoneOutboxLeaseValidationClient client)
    : IGatewayLifecycleRecoveryLeaseValidator
{
    public Task<bool> ValidateAsync(GatewayLifecycleRecoveryLease lease, CancellationToken cancellationToken) =>
        client.ValidateAsync(new ZoneOutboxLeaseProof(lease.HolderId, lease.RequestId, lease.ZoneId,
            lease.RuntimeGeneration, lease.UserId, lease.SessionEpoch, lease.PlacementId, lease.Mode,
            lease.FencingToken, lease.ExpiresUnixMilliseconds), cancellationToken);
}

internal sealed class GatewayLifecycleRecoveryProgressTransport(LifecycleRecoveryProgressClient client)
    : IGatewayLifecycleRecoveryProgressTransport
{
    public Task<LifecycleRecoveryCurrentConsumerLookupResponse> LookupCurrentConsumerAsync(
        LifecycleRecoveryCurrentConsumerLookupRequest request, CancellationToken cancellationToken) =>
        client.LookupCurrentConsumerAsync(request, cancellationToken);
    public Task<LifecycleRecoveryResponse> CreateClaimAsync(LifecycleRecoveryCreateClaimRequest request,
        CancellationToken cancellationToken) => client.CreateClaimAsync(request, cancellationToken);
    public Task<LifecycleRecoveryResponse> TakeoverAsync(LifecycleRecoveryTakeoverRequest request,
        CancellationToken cancellationToken) => client.TakeoverAsync(request, cancellationToken);
    public Task<LifecycleRecoveryResponse> CheckpointAsync(LifecycleRecoveryCheckpointRequest request,
        CancellationToken cancellationToken) => client.CheckpointAsync(request, cancellationToken);
    public Task<LifecycleRecoveryResponse> QueryCompletionAsync(LifecycleRecoveryCompletionQueryRequest request,
        CancellationToken cancellationToken) => client.QueryCompletionAsync(request, cancellationToken);
    public Task<LifecycleRecoveryResponse> CompleteAsync(LifecycleRecoveryCompleteRequest request,
        CancellationToken cancellationToken) => client.CompleteAsync(request, cancellationToken);
    public Task<LifecycleRecoveryEventResponse> IssueRecoveredEventLeaseAsync(LifecycleRecoveryEventLeaseIssueRequest request,
        CancellationToken cancellationToken) => client.IssueRecoveredEventLeaseAsync(request, cancellationToken);
    public Task<LifecycleRecoveryEventResponse> SubmitRecoveredEventAsync(LifecycleRecoveryEventSubmitRequest request,
        CancellationToken cancellationToken) => client.SubmitRecoveredEventAsync(request, cancellationToken);
    public Task<LifecycleRecoveryGatherResponse> IssueRecoveredGatherLeaseAsync(LifecycleRecoveryGatherLeaseIssueRequest request,
        CancellationToken cancellationToken) => client.IssueRecoveredGatherLeaseAsync(request, cancellationToken);
    public Task<LifecycleRecoveryGatherResponse> QueryRecoveredGatherAsync(NormalProgressLifecycleRecoveredGatherQuery request,
        CancellationToken cancellationToken) => client.QueryRecoveredGatherAsync(request, cancellationToken);
    public Task<LifecycleRecoveryLifecycleResponse> InspectAsync(LifecycleRecoveryInspectRequest request,
        CancellationToken cancellationToken) => client.InspectAsync(request, cancellationToken);
    public Task<LifecycleRecoveryLifecycleResponse> AdvanceCloseAsync(LifecycleRecoveryAdvanceCloseRequest request,
        CancellationToken cancellationToken) => client.AdvanceCloseAsync(request, cancellationToken);
    public Task<LifecycleRecoveryLifecycleResponse> AdvanceSwitchAsync(LifecycleRecoveryAdvanceSwitchRequest request,
        CancellationToken cancellationToken) => client.AdvanceSwitchAsync(request, cancellationToken);
    public Task<LifecycleRecoveryLifecycleResponse> PreparedCancelAsync(LifecycleRecoveryPreparedCancelRequest request,
        CancellationToken cancellationToken) => client.PreparedCancelAsync(request, cancellationToken);
}

internal sealed record GatewayLifecycleRecoveryBootstrapOptions(int MaximumPerZone, int MaximumZones)
{
    internal int MaximumEntries => checked(MaximumPerZone * MaximumZones);
    internal void Validate()
    {
        if (MaximumPerZone is < 1 or > 32768 || MaximumZones is < 1 or > 32768)
            throw new ArgumentOutOfRangeException(nameof(MaximumPerZone));
        _ = MaximumEntries;
    }
}

internal enum GatewayLifecycleRecoveryBootstrapPhase
{
    OwnerReplyPending, AwaitingRecoveryOffer, Offer, LookupForProgress, ProgressInFlight,
    SuccessAckPending, CompletionObserved, RecoveryRequired,
}

internal enum GatewayLifecycleRecoveryIngressOutcome
{
    Accepted,
    Duplicate,
    RetryCurrentAuthority,
    RejectedInvalid,
}

/// <summary>Bounded Gateway-only recovery orchestration. Live packet dispatch is a later slice.</summary>
internal sealed class GatewayLifecycleRecoveryBootstrapCoordinator : IDisposable
{
    private static readonly TimeSpan RetryBase = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetryMaximum = TimeSpan.FromSeconds(2);
    private const int MaximumRetryExponent = 5;
    private readonly GatewayLifecycleRecoveryVerifiedAuthorityFactory _factory;
    private readonly IGatewayLifecycleRecoveryProgressTransport _progress;
    private readonly IGatewayLifecycleRecoveryLeaseValidator _leases;
    private readonly GatewayLifecycleRecoveryBootstrapOptions _options;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _controlCursor;
    private int _disposed;
    private readonly CancellationTokenSource _shutdown = new();

    internal enum ProgressKind
    {
        Lookup, Create, LocatedClaim, KnownClaimCurrent, CheckpointTakeoverCurrent,
        CheckpointTakeoverPrevious, Checkpoint, Completion, Complete,
        Inspect, AdvanceClose, AdvanceSwitch, PreparedCancel,
        RecoveredEventLease, RecoveredEventSubmit, RecoveredGatherLease, RecoveredGatherQuery,
    }

    internal sealed class Entry
    {
        internal required string AttemptId;
        internal required string ZoneId;
        internal required object Peer;
        internal required GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority Verified;
        internal GatewayLifecycleRecoveryBootstrapPhase Phase;
        internal string RequestSha256 = string.Empty;
        internal LifecycleRecoveryWirePacketKind RequestKind;
        internal object? FrozenRequest;
        internal LifecycleRecoveryWireBody? PendingControl;
        internal DateTimeOffset NextControlUtc;
        internal int ControlRetryExponent;
        internal DateTimeOffset NextProgressUtc;
        internal int ProgressRetryExponent;
        internal PendingProgress? Progress;
        internal PendingLeaseValidation? LeaseValidation;
        internal RetryableProgress? RetryableProgress;
        internal LifecycleRecoveryClaimLease? Claim;
        internal LifecycleRecoveryCompletionReceipt? Completion;
        internal long OwnerBindingRevision;
        internal ProgressKind? LastSuccessKind;
        internal Guid? ControlToken;
        internal bool AwaitingProofRefresh;
        internal LifecycleRecoveryConsumerTuple? AuthorizedConsumer;
        internal DateTimeOffset NextLeaseValidationUtc;
        internal int LeaseValidationRetryExponent;
        /// <summary>Gateway-initiated command for the acknowledged record; it follows the pending acknowledgement on the ordered channel.</summary>
        internal LifecycleRecoveryLifecycleCommandBody? PendingCommand;
        internal Guid? CommandToken;
        internal DateTimeOffset NextCommandUtc;
        internal int CommandRetryExponent;
        internal bool ControlQueuedOnce;
        /// <summary>The one stable RetirementId this Gateway allocated for a recovery Close begin; a Zone echo resumes it.</summary>
        internal string? RetirementId;
    }

    internal sealed record PendingProgress(ProgressKind Kind, Task Task,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority Verified,
        object Request, string RequestSha256);

    internal enum LeaseValidationStage { BeforeProgress, AfterProgress }

    internal sealed record PendingLeaseValidation(LeaseValidationStage Stage, Task<bool> Task,
        RetryableProgress Operation, PendingProgress? CompletedProgress);

    internal sealed record RetryableProgress(ProgressKind Kind,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority Verified,
        object Request, string RequestSha256);

    internal sealed class OutboundControlLease
    {
        private GatewayLifecycleRecoveryBootstrapCoordinator? _owner;
        private readonly string _attemptId;
        private readonly Guid _token;
        private readonly bool _command;
        internal OutboundControlLease(GatewayLifecycleRecoveryBootstrapCoordinator owner, Entry entry, Guid token, bool command=false)
        { _owner=owner;_attemptId=entry.AttemptId;_token=token;Peer=entry.Peer;_command=command;
            (Kind,Packet)=CopyControl(command?entry.PendingCommand!:entry.PendingControl!); }
        /// <summary>The current transport peer of the entry when the lease was taken; the host resends only to it.</summary>
        internal object Peer { get; }
        internal LifecycleRecoveryWirePacketKind Kind { get; }
        internal LifecycleRecoveryWireBody Packet { get; }
        internal bool IsCurrent=>Volatile.Read(ref _owner)?.IsCurrentControl(_attemptId,_token,_command)==true;
        internal void Complete(bool queued) => Interlocked.Exchange(ref _owner,null)?.CompleteControl(_attemptId,_token,queued,_command);
    }

    internal sealed class CompletionObservation
    {
        private readonly LifecycleRecoveryCompletionReceipt _receipt;
        internal CompletionObservation(string attemptId,LifecycleRecoveryCompletionReceipt receipt)
        {AttemptId=attemptId;_receipt=CopyCompletion(receipt);}
        internal string AttemptId { get; }
        internal LifecycleRecoveryCompletionReceipt Receipt=>CopyCompletion(_receipt);
    }

    internal sealed record Snapshot(string AttemptId, string ZoneId,
        GatewayLifecycleRecoveryBootstrapPhase Phase, long ProofRevision, long OwnerBindingRevision,
        string RequestSha256, bool HasClaim, bool HasCompletion);

    internal GatewayLifecycleRecoveryBootstrapCoordinator(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory factory,
        IGatewayLifecycleRecoveryProgressTransport progress,
        IGatewayLifecycleRecoveryLeaseValidator leases,
        GatewayLifecycleRecoveryBootstrapOptions options, Func<DateTimeOffset>? utcNow = null)
    {
        _factory=factory??throw new ArgumentNullException(nameof(factory));
        _progress=progress??throw new ArgumentNullException(nameof(progress));
        _leases=leases??throw new ArgumentNullException(nameof(leases));
        _options=options??throw new ArgumentNullException(nameof(options));_options.Validate();
        _utcNow=utcNow??(()=>DateTimeOffset.UtcNow);
    }

    internal int Count => _entries.Count;
    // While a successful result still awaits delivery, a follow-up Inspect/Advance runs behind it; the reported
    // phase stays SuccessAckPending so operators see the retained result rather than the secondary call's state.
    internal Snapshot[] Snapshots => _entries.Values.Select(e=>new Snapshot(e.AttemptId,e.ZoneId,
        e.PendingControl is not null&&e.LastSuccessKind is not null&&!IsTerminal(e)?GatewayLifecycleRecoveryBootstrapPhase.SuccessAckPending:e.Phase,
        e.Verified.ProofRevision,e.OwnerBindingRevision,e.RequestSha256,e.Claim is not null,e.Completion is not null)).ToArray();

    internal bool TryCaptureCompletion(string attemptId,out CompletionObservation? observation)
    {
        observation=null;
        if(Volatile.Read(ref _disposed)!=0||string.IsNullOrEmpty(attemptId)||
           !_entries.TryGetValue(attemptId,out Entry? entry)||entry.Completion is null||!entry.Verified.IsCurrent)
            return false;
        observation=new CompletionObservation(entry.AttemptId,entry.Completion);return true;
    }

    internal bool TryAcceptBootstrapHello(object peer, ZoneLifecycleRecoveryBootstrapHello2Packet packet) =>
        Accepted(AcceptBootstrapHello(peer,packet));

    internal GatewayLifecycleRecoveryIngressOutcome AcceptBootstrapHello(object peer,
        ZoneLifecycleRecoveryBootstrapHello2Packet packet)
    {
        if (Volatile.Read(ref _disposed)!=0 || peer is null || packet is null ||
            !LifecycleRecoveryWireShape.TryValidate(packet,LifecycleRecoveryWirePacketKind.BootstrapHello,
                ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes) ||
            !LifecycleRecoveryWireRequestDigest.TryCompute(packet,LifecycleRecoveryWirePacketKind.BootstrapHello,
                ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes,out string requestHash))
        { DiagnosticForTests?.Invoke("hello-shape-invalid"); return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid; }
        if(!_entries.ContainsKey(packet.BootstrapAttemptId)&&!Capacity(packet.ZoneId))
            return GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority;
        if(_entries.TryGetValue(packet.BootstrapAttemptId,out Entry? existing))
        {
            if(IsTerminal(existing)||existing.RequestKind!=LifecycleRecoveryWirePacketKind.BootstrapHello)
                return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
            if(existing.RequestSha256==requestHash)
            {
                if(existing.Verified.IsCurrent)
                    return ReferenceEquals(peer,existing.Verified.Registration.Peer)
                        ? GatewayLifecycleRecoveryIngressOutcome.Duplicate
                        : GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority;
                GatewayLifecycleRecoveryAuthorityVerification status=_factory.VerifyHello(peer,packet,out var rebound);
                if(status!=GatewayLifecycleRecoveryAuthorityVerification.Verified)return Map(status);
                if(!SamePrepared(existing.Verified,rebound!)||
                   !RegistrationCanReplace(existing.Verified.Registration,rebound!.Registration))
                    return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
                existing.Peer=peer;existing.Verified=rebound!;existing.PendingControl=OwnerReply(rebound!,requestHash,
                    LifecycleRecoveryOwnerBindingKind.InitialHello,null);existing.ControlToken=null;existing.NextControlUtc=_utcNow();
                return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
            }
            GatewayLifecycleRecoveryAuthorityVerification refreshStatus=_factory.VerifyHello(peer,packet,out var refreshed);
            if(refreshStatus!=GatewayLifecycleRecoveryAuthorityVerification.Verified)return Map(refreshStatus);
            if(!CanRefreshHelloProof(existing.Verified,refreshed!))return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
            existing.Peer=peer;existing.Verified=refreshed!;existing.RequestSha256=requestHash;
            existing.FrozenRequest=Copy(packet);existing.PendingControl=OwnerReply(refreshed!,requestHash,
                LifecycleRecoveryOwnerBindingKind.InitialHello,null);existing.ControlToken=null;existing.NextControlUtc=_utcNow();
            return GatewayLifecycleRecoveryIngressOutcome.Accepted;
        }
        GatewayLifecycleRecoveryAuthorityVerification verification=_factory.VerifyHello(peer,packet,out var verified);
        if(verification!=GatewayLifecycleRecoveryAuthorityVerification.Verified){DiagnosticForTests?.Invoke("hello-verify:"+verification);return Map(verification);}
        ZoneLifecycleRecoveryOwnerBindingReply2Packet reply=OwnerReply(verified!,requestHash,
            LifecycleRecoveryOwnerBindingKind.InitialHello,null);
        _entries.Add(packet.BootstrapAttemptId,new Entry{AttemptId=packet.BootstrapAttemptId,ZoneId=packet.ZoneId,
            Peer=peer,Verified=verified!,Phase=GatewayLifecycleRecoveryBootstrapPhase.OwnerReplyPending,
            RequestKind=LifecycleRecoveryWirePacketKind.BootstrapHello,RequestSha256=requestHash,
            FrozenRequest=Copy(packet),PendingControl=reply,NextControlUtc=_utcNow(),OwnerBindingRevision=reply.OwnerBindingRevision});
        return GatewayLifecycleRecoveryIngressOutcome.Accepted;
    }

    internal bool TryAcceptRecoveryOffer(object peer, ZoneLifecycleRecoveryOffer2Packet packet) =>
        Accepted(AcceptRecoveryOffer(peer,packet));

    internal GatewayLifecycleRecoveryIngressOutcome AcceptRecoveryOffer(object peer,
        ZoneLifecycleRecoveryOffer2Packet packet)
    {
        GatewayLifecycleRecoveryIngressOutcome preflight=Ingress(packet,LifecycleRecoveryWirePacketKind.RecoveryOffer,out string hash);
        if(preflight!=GatewayLifecycleRecoveryIngressOutcome.Accepted){DiagnosticForTests?.Invoke("offer-preflight:"+preflight);return preflight;}
        GatewayLifecycleRecoveryAuthorityVerification verification=_factory.VerifyRecoveryOffer(peer,packet,out var verified);
        if(verification!=GatewayLifecycleRecoveryAuthorityVerification.Verified){DiagnosticForTests?.Invoke("offer-verify:"+verification);return Map(verification);}
        if(!_entries.TryGetValue(packet.BootstrapAttemptId,out Entry? entry))
        {
            entry=new Entry{AttemptId=packet.BootstrapAttemptId,ZoneId=packet.ZoneId,Peer=peer,Verified=verified!,
                Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer,RequestKind=LifecycleRecoveryWirePacketKind.RecoveryOffer,
                RequestSha256=hash,FrozenRequest=Copy(packet),OwnerBindingRevision=verified!.OwnerBindingRevision};_entries.Add(entry.AttemptId,entry);
        }
        else
        {
            if(IsTerminal(entry))return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
            if(entry.RequestKind==LifecycleRecoveryWirePacketKind.RecoveryOffer&&entry.RequestSha256==hash)
            {
                if(entry.Verified.IsCurrent)
                {
                    if(!ReferenceEquals(peer,entry.Verified.Registration.Peer))return GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority;
                    RestartRetainedIfReady(entry);return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
                }
                if(CanRebindRetained(entry.Verified,verified!))
                {
                    RebindRetained(entry,peer,verified!);
                    RestartRetainedIfReady(entry);return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
                }
                if(!SameFrozenRequest(entry.Verified,verified!))return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
                Refresh(entry,peer,verified!,hash,Copy(packet));
                if(entry.Progress is null&&entry.LastSuccessKind is null&&!entry.AwaitingProofRefresh)StartLookup(entry);
                return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
            }
            if(entry.RequestKind==LifecycleRecoveryWirePacketKind.RecoveryOffer&&CanRefreshProof(entry.Verified,verified!))
            {
                Refresh(entry,peer,verified!,hash,Copy(packet));
                if(entry.Progress is null&&entry.LastSuccessKind is null&&!entry.AwaitingProofRefresh)StartLookup(entry);
                return GatewayLifecycleRecoveryIngressOutcome.Accepted;
            }
            if(entry.Phase is GatewayLifecycleRecoveryBootstrapPhase.OwnerReplyPending or
                GatewayLifecycleRecoveryBootstrapPhase.AwaitingRecoveryOffer)
            {
                if(SameContinuation(entry,verified!)||SameResumedContinuation(entry,verified!))
                {
                    ResetForRequest(entry,peer,verified!,LifecycleRecoveryWirePacketKind.RecoveryOffer,
                        hash,Copy(packet));StartLookup(entry);return GatewayLifecycleRecoveryIngressOutcome.Accepted;
                }
                if(CanAcceptBoundPreClaimOffer(entry,verified!))
                {
                    ResetForRequest(entry,peer,verified!,LifecycleRecoveryWirePacketKind.RecoveryOffer,
                        hash,Copy(packet));
                    if(verified!.OwnerChanged)
                    {
                        entry.AuthorizedConsumer=null;StartLookup(entry);
                    }
                    else if(entry.AuthorizedConsumer is not null)
                        StartCreate(entry,verified,entry.AuthorizedConsumer);
                    return GatewayLifecycleRecoveryIngressOutcome.Accepted;
                }
            }
            DiagnosticForTests?.Invoke("offer-continuation:"+entry.Phase+":"+ContinuationDiagnostic(entry,verified!));
            return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
        }
        StartLookup(entry);return GatewayLifecycleRecoveryIngressOutcome.Accepted;
    }

    /// <summary>Test-only reason channel for rejected ingress; production never subscribes.</summary>
    internal static Action<string>? DiagnosticForTests;
    private static string ContinuationDiagnostic(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        $"attempt={SameAttempt(entry,next)},rev={next.OwnerBindingRevision==entry.OwnerBindingRevision},owner={entry.Verified.Owner==next.Owner},"+
        $"noRecoveryId={entry.Verified.CurrentRecord.Correlations.RecoveryId.Length==0},frozenOwner={next.FrozenOwner==entry.Verified.Owner},"+
        $"frozenReg={FrozenRegistrationMatches(next.FrozenBinding,entry.Verified.Registration)},recoveryId={next.RecoveryId==next.CurrentRecord.Correlations.RecoveryId&&next.RecoveryId.Length!=0},"+
        $"previous={next.PreviousBytes is not null&&entry.Verified.CurrentBytes.AsSpan().SequenceEqual(next.PreviousBytes)},"+
        $"descendant={next.PreviousBytes is not null&&ZoneLifecycleAuthorityValidator.IsLegalDescendant(entry.Verified.CurrentRecord,next.CurrentRecord)},"+
        $"lease={SameLeaseExceptExpiry(entry.Verified.Lease,next.Lease)},expiry={entry.Verified.Lease.ExpiresUnixMilliseconds==next.Lease.ExpiresUnixMilliseconds}"+
        $"({entry.Verified.Lease.ExpiresUnixMilliseconds}/{next.Lease.ExpiresUnixMilliseconds}),current={entry.Verified.IsCurrent}";

    internal bool TryAcceptClaimRecoveryOffer(object peer, ZoneLifecycleClaimRecoveryOffer2Packet packet) =>
        Accepted(AcceptClaimRecoveryOffer(peer,packet));

    internal GatewayLifecycleRecoveryIngressOutcome AcceptClaimRecoveryOffer(object peer,
        ZoneLifecycleClaimRecoveryOffer2Packet packet)
    {
        GatewayLifecycleRecoveryIngressOutcome preflight=Ingress(packet,LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer,out string hash);
        if(preflight!=GatewayLifecycleRecoveryIngressOutcome.Accepted)return preflight;
        GatewayLifecycleRecoveryAuthorityVerification verification=_factory.VerifyClaimRecoveryOffer(peer,packet,out var verified);
        if(verification!=GatewayLifecycleRecoveryAuthorityVerification.Verified)return Map(verification);
        Entry? entry;
        if(!_entries.TryGetValue(packet.BootstrapAttemptId,out entry))
        {
            entry=new Entry{AttemptId=packet.BootstrapAttemptId,ZoneId=packet.ZoneId,Peer=peer,Verified=verified!,
                Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer,OwnerBindingRevision=verified!.OwnerBindingRevision,
                RequestKind=LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer,RequestSha256=hash,
                FrozenRequest=Copy(packet),Claim=CopyClaim(verified.Claim)};_entries.Add(entry.AttemptId,entry);
        }
        else if(IsTerminal(entry))
        {
            // A completed entry whose Zone reconnected before it received the Completed result: the Zone re-offers
            // its retained claim from the new connection. The same routing owner rebinds that connection without
            // touching Progress (the claim is already gone from the database) and re-sends the completion result.
            if(entry.Phase==GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved&&entry.Completion is not null&&entry.Claim is not null&&
               SameAttempt(entry,verified!)&&SameClaim(entry.Claim,verified!.Claim)&&!verified.OwnerChanged&&
               verified.FrozenOwner.GatewayInstanceId==entry.Claim.GatewayInstanceId&&verified.FrozenOwner.FencingToken==entry.Claim.RoutingOwnerFencingToken)
            {
                if(entry.RequestKind==LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer&&entry.RequestSha256==hash&&entry.Verified.IsCurrent&&
                   ReferenceEquals(peer,entry.Verified.Registration.Peer))return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
                Refresh(entry,peer,verified,hash,Copy(packet));
                entry.RequestKind=LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer;
                ZoneLifecycleRecoveryOwnerBindingReply2Packet rebind=OwnerReply(verified,hash,LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind,null);
                entry.PendingControl=rebind;entry.OwnerBindingRevision=rebind.OwnerBindingRevision;
                entry.NextControlUtc=_utcNow();entry.ControlRetryExponent=0;entry.ControlQueuedOnce=false;entry.LastSuccessKind=ProgressKind.KnownClaimCurrent;
                ObserveCompletion(entry,verified,entry.Completion);
                return GatewayLifecycleRecoveryIngressOutcome.Accepted;
            }
            return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
        }
        else if(entry.RequestKind==LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer&&entry.RequestSha256==hash)
        {
            if(entry.Verified.IsCurrent)
            {
                if(!ReferenceEquals(peer,entry.Verified.Registration.Peer))return GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority;
                RestartRetainedIfReady(entry);return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
            }
            if(CanRebindRetainedClaim(entry.Verified,verified!))
            {
                RebindRetained(entry,peer,verified!);
                RestartRetainedIfReady(entry);return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
            }
            if(!SameFrozenClaimRequest(entry.Verified,verified!))return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
            Refresh(entry,peer,verified!,hash,Copy(packet));
            if(entry.Progress is null&&entry.LastSuccessKind is null&&!entry.AwaitingProofRefresh)
                StartTakeover(entry,verified!,verified!.CurrentBytes,ProgressKind.KnownClaimCurrent);
            return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
        }
        else if(entry.RequestKind==LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer&&
            entry.Verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority oldClaim&&
            CanRefreshProof(oldClaim,verified!)&&SameClaim(oldClaim.Claim,verified!.Claim))
        {
            Refresh(entry,peer,verified!,hash,Copy(packet));
            if(entry.LastSuccessKind is null)entry.Claim=CopyClaim(verified!.Claim);
            if(entry.Progress is null&&entry.LastSuccessKind is null&&!entry.AwaitingProofRefresh)
                StartTakeover(entry,verified!,verified!.CurrentBytes,ProgressKind.KnownClaimCurrent);
            return GatewayLifecycleRecoveryIngressOutcome.Accepted;
        }
        else if(!CanAcceptClaimContinuation(entry,verified!))return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
        ResetForRequest(entry,peer,verified!,LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer,hash,Copy(packet));
        entry.Claim=CopyClaim(verified!.Claim);
        StartTakeover(entry,verified,verified.CurrentBytes,ProgressKind.KnownClaimCurrent);
        return GatewayLifecycleRecoveryIngressOutcome.Accepted;
    }

    internal bool TryAcceptCheckpointRequest(object peer, ZoneLifecycleRecoveryCheckpointRequest2Packet packet) =>
        Accepted(AcceptCheckpointRequest(peer,packet));

    internal bool TryAcceptRecoveredEventOffer(object peer, ZoneLifecycleRecoveredEventOffer2Packet packet) =>
        Accepted(AcceptRecoveredEventOffer(peer,packet));

    /// <summary>
    /// A recovered event offer continues an existing claimed entry: it carries the exact current claim and the
    /// current checkpointed record, so it never creates an entry or changes the claim. The Gateway leases the
    /// exact saved bytes from Progress and submits them; the terminal outcome is acknowledged on the ordered
    /// channel like a claim result, and the Zone acknowledges its outbox only from that packet.
    /// </summary>
    internal GatewayLifecycleRecoveryIngressOutcome AcceptRecoveredEventOffer(object peer,
        ZoneLifecycleRecoveredEventOffer2Packet packet)
    {
        GatewayLifecycleRecoveryIngressOutcome preflight=Ingress(packet,LifecycleRecoveryWirePacketKind.RecoveredEventOffer,out string hash);
        if(preflight!=GatewayLifecycleRecoveryIngressOutcome.Accepted)return preflight;
        GatewayLifecycleRecoveryAuthorityVerification verification=_factory.VerifyRecoveredEventOffer(peer,packet,out var verified);
        if(verification!=GatewayLifecycleRecoveryAuthorityVerification.Verified)return Map(verification);
        if(!_entries.TryGetValue(packet.BootstrapAttemptId,out Entry? entry)||IsTerminal(entry)||entry.Claim is null)
            return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
        if(entry.RequestKind==LifecycleRecoveryWirePacketKind.RecoveredEventOffer&&entry.RequestSha256==hash)
        {
            if(!entry.Verified.IsCurrent||!ReferenceEquals(peer,entry.Verified.Registration.Peer))return GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority;
            RestartRetainedIfReady(entry);return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
        }
        if(!CanAcceptClaimContinuation(entry,verified!)||verified!.CurrentRecord.Phase!=ZoneLifecycleAuthorityPhase.Draining||
           !EventInsideRecordWindow(verified.CurrentRecord,packet.EventSequence)||
           !ZoneProgressEventSavedBytesCodec.TryDecode(packet.SavedEventBytes,out ProgressServerEventEnvelope envelope)||
           envelope.EventId!=packet.EventId||envelope.EventSequence!=packet.EventSequence||
           envelope.UserId!=verified.CurrentRecord.OriginalC2.UserId||envelope.SessionEpoch!=verified.CurrentRecord.OriginalC2.SessionEpoch||
           envelope.PlacementId!=verified.CurrentRecord.OriginalC2.PlacementId||envelope.ZoneId!=verified.CurrentRecord.OriginalC2.ZoneId)
            return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
        ResetForRequest(entry,peer,verified,LifecycleRecoveryWirePacketKind.RecoveredEventOffer,hash,Copy(packet));
        StartRecoveredEventLease(entry,verified);
        return GatewayLifecycleRecoveryIngressOutcome.Accepted;
    }

    private static bool EventInsideRecordWindow(ZoneLifecycleAuthorityRecord record,long sequence)=>
        record.Outbox.SealState!=ZoneLifecycleOutboxSealState.NeverOpened&&
        sequence>record.Outbox.LastAcknowledgedSequence&&sequence<=record.Outbox.LastIssuedSequence;

    private void StartRecoveredEventLease(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)
    {
        if(entry.FrozenRequest is not ZoneLifecycleRecoveredEventOffer2Packet offer)
        {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        LifecycleRecoveryEventLeaseIssueRequest request=new(){ProtocolVersion=2,ExpectedClaim=CopyClaim(entry.Claim!),
            CurrentAuthorityRecord=verified.CurrentBytes,CurrentRecoveryAuthority=verified.CurrentAuthority(),
            CurrentTransport=Transport(verified),SavedEventBytes=offer.SavedEventBytes.ToArray()};
        Start(entry,ProgressKind.RecoveredEventLease,verified,request,entry.RequestSha256);
    }

    private void StartRecoveredEventSubmit(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        LifecycleRecoveryEventLeaseIssueRequest issued,RecoveredZoneEventIngressLease lease)
    {
        LifecycleRecoveryEventSubmitRequest request=new(){ProtocolVersion=2,ExpectedClaim=CopyClaim(issued.ExpectedClaim),
            CurrentAuthorityRecord=issued.CurrentAuthorityRecord,CurrentRecoveryAuthority=CopyAuthority(issued.CurrentRecoveryAuthority),
            CurrentTransport=CopyTransport(issued.CurrentTransport),Lease=CopyEventLease(lease),SavedEventBytes=issued.SavedEventBytes};
        Start(entry,ProgressKind.RecoveredEventSubmit,verified,request,entry.RequestSha256);
    }

    /// <summary>The Gateway's own statement of the transport it verified for this request: peer, registration and recovery lease.</summary>
    private static LifecycleRecoveryTransportEvidence Transport(GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority v)=>new()
    {
        GatewayInstanceId=v.Owner.GatewayInstanceId,RoutingOwnerFencingToken=v.Owner.FencingToken,
        ZoneRegistrationReference=v.Registration.RegistrationReference,ZoneConnectionAttempt=v.Registration.ConnectionAttempt,
        ZoneId=v.Registration.ZoneId,ZoneName=v.Registration.ZoneName,ZoneGeneration=v.Registration.ZoneGeneration,
        GatewayHostGeneration=v.Registration.GatewayHostGeneration,
        RecoveryLeaseHolderId=v.Lease.HolderId,RecoveryLeaseRequestId=v.Lease.RequestId,RecoveryLeaseZoneId=v.Lease.ZoneId,
        RecoveryLeaseRuntimeGeneration=v.Lease.RuntimeGeneration,RecoveryLeaseUserId=v.Lease.UserId,RecoveryLeaseSessionEpoch=v.Lease.SessionEpoch,
        RecoveryLeasePlacementId=v.Lease.PlacementId,RecoveryLeaseMode=v.Lease.Mode,RecoveryLeaseFencingToken=v.Lease.FencingToken,
        RecoveryLeaseExpiresUnixMilliseconds=v.Lease.ExpiresUnixMilliseconds,
        CurrentPeerValidated=true,CurrentZoneRegistrationValidated=true,CurrentRecoveryLeaseValidated=true,
    };
    private static LifecycleRecoveryTransportEvidence CopyTransport(LifecycleRecoveryTransportEvidence t)=>new()
    {
        GatewayInstanceId=t.GatewayInstanceId,RoutingOwnerFencingToken=t.RoutingOwnerFencingToken,
        ZoneRegistrationReference=t.ZoneRegistrationReference,ZoneConnectionAttempt=t.ZoneConnectionAttempt,
        ZoneId=t.ZoneId,ZoneName=t.ZoneName,ZoneGeneration=t.ZoneGeneration,GatewayHostGeneration=t.GatewayHostGeneration,
        RecoveryLeaseHolderId=t.RecoveryLeaseHolderId,RecoveryLeaseRequestId=t.RecoveryLeaseRequestId,RecoveryLeaseZoneId=t.RecoveryLeaseZoneId,
        RecoveryLeaseRuntimeGeneration=t.RecoveryLeaseRuntimeGeneration,RecoveryLeaseUserId=t.RecoveryLeaseUserId,RecoveryLeaseSessionEpoch=t.RecoveryLeaseSessionEpoch,
        RecoveryLeasePlacementId=t.RecoveryLeasePlacementId,RecoveryLeaseMode=t.RecoveryLeaseMode,RecoveryLeaseFencingToken=t.RecoveryLeaseFencingToken,
        RecoveryLeaseExpiresUnixMilliseconds=t.RecoveryLeaseExpiresUnixMilliseconds,
        CurrentPeerValidated=t.CurrentPeerValidated,CurrentZoneRegistrationValidated=t.CurrentZoneRegistrationValidated,CurrentRecoveryLeaseValidated=t.CurrentRecoveryLeaseValidated,
    };
    private static RecoveredZoneEventIngressLease CopyEventLease(RecoveredZoneEventIngressLease l)=>new()
    {
        UserId=l.UserId,RecoveryId=l.RecoveryId,OriginalAuthoritySha256=l.OriginalAuthoritySha256,ClaimVersion=l.ClaimVersion,
        SidecarGeneration=l.SidecarGeneration,SidecarSha256=l.SidecarSha256,OriginalPlacementId=l.OriginalPlacementId,
        OriginalZoneId=l.OriginalZoneId,OriginalZoneName=l.OriginalZoneName,OriginalZoneGeneration=l.OriginalZoneGeneration,
        OriginalSessionEpoch=l.OriginalSessionEpoch,MinimumEventSequence=l.MinimumEventSequence,MaximumEventSequence=l.MaximumEventSequence,
        EventId=l.EventId,EventSequence=l.EventSequence,EventKind=l.EventKind,TransferId=l.TransferId,SavedBytesSha256=l.SavedBytesSha256,
        CurrentTransport=CopyTransport(l.CurrentTransport),Authority=l.Authority,
    };

    internal GatewayLifecycleRecoveryIngressOutcome AcceptCheckpointRequest(object peer,
        ZoneLifecycleRecoveryCheckpointRequest2Packet packet)
    {
        GatewayLifecycleRecoveryIngressOutcome preflight=Ingress(packet,LifecycleRecoveryWirePacketKind.CheckpointRequest,out string hash);
        if(preflight!=GatewayLifecycleRecoveryIngressOutcome.Accepted)return preflight;
        GatewayLifecycleRecoveryAuthorityVerification verification=_factory.VerifyCheckpointRequest(peer,packet,out var verified);
        if(verification!=GatewayLifecycleRecoveryAuthorityVerification.Verified)return Map(verification);
        Entry? entry;
        if(!_entries.TryGetValue(packet.BootstrapAttemptId,out entry))
        {
            entry=new Entry{AttemptId=packet.BootstrapAttemptId,ZoneId=packet.ZoneId,Peer=peer,Verified=verified!,
                Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer,OwnerBindingRevision=verified!.OwnerBindingRevision,
                RequestKind=LifecycleRecoveryWirePacketKind.CheckpointRequest,RequestSha256=hash,
                FrozenRequest=Copy(packet),Claim=CopyClaim(verified.Claim)};_entries.Add(entry.AttemptId,entry);
        }
        else if(IsTerminal(entry))
            // The Zone may resend the Confirmed checkpoint while its acknowledgement and the completion are in flight.
            return entry.RequestKind==LifecycleRecoveryWirePacketKind.CheckpointRequest&&entry.RequestSha256==hash&&entry.Verified.IsCurrent&&
                ReferenceEquals(peer,entry.Verified.Registration.Peer)?GatewayLifecycleRecoveryIngressOutcome.Duplicate:GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
        else if(entry.RequestKind==LifecycleRecoveryWirePacketKind.CheckpointRequest&&entry.RequestSha256==hash)
        {
            if(entry.Verified.IsCurrent)
            {
                if(!ReferenceEquals(peer,entry.Verified.Registration.Peer))return GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority;
                RestartRetainedIfReady(entry);return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
            }
            if(CanRebindRetainedClaim(entry.Verified,verified!))
            {
                RebindRetained(entry,peer,verified!);
                RestartRetainedIfReady(entry);return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
            }
            if(!SameFrozenClaimRequest(entry.Verified,verified!))return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
            Refresh(entry,peer,verified!,hash,Copy(packet));
            if(entry.Progress is null&&entry.LastSuccessKind is null)
            {
                if(IsSameOwner(verified!.Claim,verified.Owner))StartCheckpoint(entry,verified);
                else StartTakeover(entry,verified,verified.CurrentBytes,ProgressKind.CheckpointTakeoverCurrent);
            }
            return GatewayLifecycleRecoveryIngressOutcome.Duplicate;
        }
        else if(entry.RequestKind==LifecycleRecoveryWirePacketKind.CheckpointRequest&&
            entry.Verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority oldClaim&&
            CanRefreshProof(oldClaim,verified!)&&SameClaim(oldClaim.Claim,verified!.Claim))
        {
            Refresh(entry,peer,verified!,hash,Copy(packet));
            if(entry.LastSuccessKind is null)entry.Claim=CopyClaim(verified!.Claim);
            if(entry.Progress is null&&entry.LastSuccessKind is null)
            {
                if(verified!.Owner.GatewayInstanceId==verified.Claim.GatewayInstanceId&&verified.Owner.FencingToken==verified.Claim.RoutingOwnerFencingToken)StartCheckpoint(entry,verified);
                else StartTakeover(entry,verified,verified.CurrentBytes,ProgressKind.CheckpointTakeoverCurrent);
            }
            return GatewayLifecycleRecoveryIngressOutcome.Accepted;
        }
        else if(!CanAcceptClaimContinuation(entry,verified!))return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
        ResetForRequest(entry,peer,verified!,LifecycleRecoveryWirePacketKind.CheckpointRequest,hash,Copy(packet));
        entry.Claim=CopyClaim(verified!.Claim);
        if(verified.Owner.GatewayInstanceId==verified.Claim.GatewayInstanceId&&
           verified.Owner.FencingToken==verified.Claim.RoutingOwnerFencingToken)StartCheckpoint(entry,verified);
        else StartTakeover(entry,verified,verified.CurrentBytes,ProgressKind.CheckpointTakeoverCurrent);
        return GatewayLifecycleRecoveryIngressOutcome.Accepted;
    }

    internal void Tick()
    {
        if(Volatile.Read(ref _disposed)!=0)return;
        foreach(Entry entry in _entries.Values.ToArray())
        {
            AdvanceLeaseAndProgress(entry);
            if(entry.Progress is null&&entry.LeaseValidation is null&&
               entry.Phase==GatewayLifecycleRecoveryBootstrapPhase.Offer&&entry.NextProgressUtc<=_utcNow())
                RestartProgress(entry);
        }
    }

    internal bool TryDequeueControl(out OutboundControlLease? lease)
    {
        lease=null;if(Volatile.Read(ref _disposed)!=0||_entries.Count==0)return false;
        Entry[] entries=_entries.Values.OrderBy(e=>e.AttemptId,StringComparer.Ordinal).ToArray();
        int start=_controlCursor%entries.Length;
        for(int i=0;i<entries.Length;i++)
        {
            Entry entry=entries[(start+i)%entries.Length];
            if(entry.PendingControl is null||entry.ControlToken.HasValue||entry.NextControlUtc>_utcNow()||!entry.Verified.IsCurrent)continue;
            Guid token=Guid.NewGuid();entry.ControlToken=token;_controlCursor=(start+i+1)%entries.Length;
            lease=new OutboundControlLease(this,entry,token);return true;
        }
        // A command follows its acknowledgement: it is offered only once the acknowledgement has been queued on
        // the same reliable ordered channel, so the Zone always applies the claim before the command.
        for(int i=0;i<entries.Length;i++)
        {
            Entry entry=entries[(start+i)%entries.Length];
            if(entry.PendingCommand is null||entry.CommandToken.HasValue||entry.NextCommandUtc>_utcNow()||!entry.Verified.IsCurrent||
               entry.PendingControl is not null&&!entry.ControlQueuedOnce)continue;
            Guid token=Guid.NewGuid();entry.CommandToken=token;
            lease=new OutboundControlLease(this,entry,token,command:true);return true;
        }
        return false;
    }

    private void CompleteControl(string attemptId,Guid token,bool queued,bool command=false)
    {
        if(!_entries.TryGetValue(attemptId,out Entry? entry))return;
        if(command)
        {
            if(entry.CommandToken!=token)return;
            entry.CommandToken=null;
            if(!entry.Verified.IsCurrent)return;
            // The completion result is the last thing this entry says: the Zone releases the placement on receipt
            // and never checkpoints again, so its resend is bounded instead of following the entry forever.
            if(entry.Phase==GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved&&entry.CommandRetryExponent>=MaximumRetryExponent)
            {entry.PendingCommand=null;return;}
            entry.NextCommandUtc=_utcNow()+RetryDelay(entry.CommandRetryExponent);
            entry.CommandRetryExponent=Math.Min(MaximumRetryExponent,entry.CommandRetryExponent+1);
            return;
        }
        if(entry.ControlToken!=token)return;
        entry.ControlToken=null;
        if(queued)entry.ControlQueuedOnce=true;
        if(!entry.Verified.IsCurrent)return;
        // A completion notice is the last thing a claimless completed entry says; the Zone releases on receipt.
        if(entry.Phase==GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved&&entry.Claim is null&&entry.ControlRetryExponent>=MaximumRetryExponent)
        {entry.PendingControl=null;return;}
        entry.NextControlUtc=_utcNow()+RetryDelay(entry.ControlRetryExponent);
        entry.ControlRetryExponent=Math.Min(MaximumRetryExponent,entry.ControlRetryExponent+1);
    }

    private bool IsCurrentControl(string attemptId,Guid token,bool command=false)=>
        Volatile.Read(ref _disposed)==0&&_entries.TryGetValue(attemptId,out Entry? entry)&&entry.Verified.IsCurrent&&
        (command?entry.CommandToken==token&&entry.PendingCommand is not null:entry.ControlToken==token&&entry.PendingControl is not null);

    private void StartLookup(Entry entry)
    {
        var verified=entry.Verified;
        LifecycleRecoveryCurrentConsumerLookupRequest request=new(){ProtocolVersion=2,
            UserId=verified.CurrentRecord.OriginalC2.UserId,RecoveryId=verified.RecoveryId,
            OriginalAuthorityKey=verified.OriginalAuthorityKey,AuthorityRecord=verified.CurrentBytes,
            CurrentRecoveryAuthority=verified.CurrentAuthority()};
        Start(entry,ProgressKind.Lookup,verified,request,entry.RequestSha256);
    }

    private void StartCreate(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        LifecycleRecoveryConsumerTuple consumer)
    {
        LifecycleRecoveryCreateClaimRequest request=new(){ProtocolVersion=2,UserId=verified.CurrentRecord.OriginalC2.UserId,
            OriginalAuthorityKey=verified.OriginalAuthorityKey,AuthorityRecord=verified.CurrentBytes,
            CurrentOrdinaryConsumerExpected=CopyConsumer(consumer),CurrentRecoveryAuthority=verified.CurrentAuthority()};
        Start(entry,ProgressKind.Create,verified,request,entry.RequestSha256);
    }

    private void StartLocatedClaim(Entry entry,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)
    {
        if(verified.OwnerChanged&&verified.OwnerBindingRevision==long.MaxValue)
        {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        LifecycleRecoveryTakeoverRequest request=new(){ProtocolVersion=2,
            UserId=verified.CurrentRecord.OriginalC2.UserId,RecoveryId=verified.RecoveryId,
            OriginalAuthorityKey=verified.OriginalAuthorityKey,
            OldAuthorityRecord=verified.CurrentBytes,NewAuthorityRecord=verified.CurrentBytes,
            NewRecoveryAuthority=verified.CurrentAuthority()};
        Start(entry,ProgressKind.LocatedClaim,verified,request,entry.RequestSha256);
    }

    private void StartTakeover(Entry entry,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        byte[] oldBytes, ProgressKind kind)
    {
        if (kind is not (ProgressKind.KnownClaimCurrent or ProgressKind.CheckpointTakeoverCurrent or
                ProgressKind.CheckpointTakeoverPrevious)) throw new ArgumentOutOfRangeException(nameof(kind));
        if(verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority claim&&
           IsStrictNewOwner(claim.Claim,verified.Owner)&&verified.OwnerBindingRevision==long.MaxValue)
        {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        LifecycleRecoveryTakeoverRequest request=new(){ProtocolVersion=2,UserId=verified.CurrentRecord.OriginalC2.UserId,
            RecoveryId=verified.RecoveryId,OriginalAuthorityKey=verified.OriginalAuthorityKey,
            OldAuthorityRecord=oldBytes.ToArray(),NewAuthorityRecord=verified.CurrentBytes,
            NewRecoveryAuthority=verified.CurrentAuthority()};
        Start(entry,kind,verified,request,entry.RequestSha256);
    }

    private void StartCheckpoint(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority verified)
    {
        LifecycleRecoveryCheckpointRequest request=new(){ProtocolVersion=2,ExpectedClaim=CopyClaim(verified.Claim),
            OldAuthorityRecord=verified.PreviousBytes!,NewAuthorityRecord=verified.CurrentBytes,
            CurrentRecoveryAuthority=verified.CurrentAuthority()};
        Start(entry,ProgressKind.Checkpoint,verified,request,entry.RequestSha256);
    }

    private void StartCompletion(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)
    {
        if(verified.CurrentRecord.Phase!=ZoneLifecycleAuthorityPhase.Confirmed){entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        LifecycleRecoveryCompletionQueryRequest request=new(){ProtocolVersion=2,UserId=verified.CurrentRecord.OriginalC2.UserId,
            RecoveryId=verified.RecoveryId,OriginalAuthorityKey=verified.OriginalAuthorityKey,
            OriginalAuthoritySha256=verified.OriginalAuthoritySha256,ConfirmedGeneration=verified.CurrentRecord.Generation,
            ConfirmedSha256=Sha(verified.CurrentBytes)};
        Start(entry,ProgressKind.Completion,verified,request,entry.RequestSha256);
    }

    /// <summary>
    /// A checkpointed Confirmed record with a RecoveryId is the Zone's statement that every recovered obligation
    /// it holds is resolved; the Gateway then records completion against the claim that checkpoint produced.
    /// </summary>
    private void StartComplete(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)
    {
        LifecycleRecoveryCompleteRequest request=new(){ProtocolVersion=2,ExpectedClaim=CopyClaim(entry.Claim!),
            ConfirmedAuthorityRecord=verified.CurrentBytes,CurrentRecoveryAuthority=verified.CurrentAuthority(),
            NoUnresolvedZoneObligationValidated=true};
        Start(entry,ProgressKind.Complete,verified,request,entry.RequestSha256);
    }

    private void Start(Entry entry,ProgressKind kind,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        object request,string requestSha256)
    {
        if(!ReferenceEquals(entry.Verified,verified)||entry.RequestSha256!=requestSha256||!verified.IsCurrent)
        {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        entry.AwaitingProofRefresh=false;
        object frozenRequest=CopyProgressRequest(request);
        var operation=new RetryableProgress(kind,verified,frozenRequest,requestSha256);
        entry.RetryableProgress=operation;
        BeginLeaseValidation(entry,LeaseValidationStage.BeforeProgress,operation,null);
        AdvanceLeaseAndProgress(entry);
    }

    private Task InvokeProgress(ProgressKind kind,object request)=>kind switch
    {
        ProgressKind.Lookup=>_progress.LookupCurrentConsumerAsync(
            (LifecycleRecoveryCurrentConsumerLookupRequest)request,_shutdown.Token),
        ProgressKind.Create=>_progress.CreateClaimAsync(
            (LifecycleRecoveryCreateClaimRequest)request,_shutdown.Token),
        ProgressKind.LocatedClaim or ProgressKind.KnownClaimCurrent or
            ProgressKind.CheckpointTakeoverCurrent or ProgressKind.CheckpointTakeoverPrevious=>_progress.TakeoverAsync(
            (LifecycleRecoveryTakeoverRequest)request,_shutdown.Token),
        ProgressKind.Checkpoint=>_progress.CheckpointAsync(
            (LifecycleRecoveryCheckpointRequest)request,_shutdown.Token),
        ProgressKind.Completion=>_progress.QueryCompletionAsync(
            (LifecycleRecoveryCompletionQueryRequest)request,_shutdown.Token),
        ProgressKind.Complete=>_progress.CompleteAsync(
            (LifecycleRecoveryCompleteRequest)request,_shutdown.Token),
        ProgressKind.RecoveredEventLease=>_progress.IssueRecoveredEventLeaseAsync(
            (LifecycleRecoveryEventLeaseIssueRequest)request,_shutdown.Token),
        ProgressKind.RecoveredEventSubmit=>_progress.SubmitRecoveredEventAsync(
            (LifecycleRecoveryEventSubmitRequest)request,_shutdown.Token),
        ProgressKind.RecoveredGatherLease=>_progress.IssueRecoveredGatherLeaseAsync(
            (LifecycleRecoveryGatherLeaseIssueRequest)request,_shutdown.Token),
        ProgressKind.RecoveredGatherQuery=>_progress.QueryRecoveredGatherAsync(
            (NormalProgressLifecycleRecoveredGatherQuery)request,_shutdown.Token),
        ProgressKind.Inspect=>_progress.InspectAsync((LifecycleRecoveryInspectRequest)request,_shutdown.Token),
        ProgressKind.AdvanceClose=>_progress.AdvanceCloseAsync((LifecycleRecoveryAdvanceCloseRequest)request,_shutdown.Token),
        ProgressKind.AdvanceSwitch=>_progress.AdvanceSwitchAsync((LifecycleRecoveryAdvanceSwitchRequest)request,_shutdown.Token),
        ProgressKind.PreparedCancel=>_progress.PreparedCancelAsync((LifecycleRecoveryPreparedCancelRequest)request,_shutdown.Token),
        _=>throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private void BeginLeaseValidation(Entry entry,LeaseValidationStage stage,RetryableProgress operation,
        PendingProgress? completedProgress)
    {
        if(!ReferenceEquals(entry.Verified,operation.Verified)||entry.RequestSha256!=operation.RequestSha256)
        {
            entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer;
            entry.NextProgressUtc=DateTimeOffset.MaxValue;
            return;
        }
        if(!operation.Verified.IsCurrent)
        {
            ScheduleLeaseValidationRetry(entry,stage,operation,completedProgress);
            return;
        }
        try
        {
            Task<bool> task=_leases.ValidateAsync(operation.Verified.Lease,_shutdown.Token);
            Observe(task);
            entry.LeaseValidation=new PendingLeaseValidation(stage,task,operation,completedProgress);
            entry.Phase=stage==LeaseValidationStage.BeforeProgress&&operation.Kind==ProgressKind.Lookup
                ? GatewayLifecycleRecoveryBootstrapPhase.LookupForProgress
                : GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight;
        }
        catch(Exception exception) when(exception is not OutOfMemoryException)
        {
            ScheduleLeaseValidationRetry(entry,stage,operation,completedProgress);
        }
    }

    private void AdvanceLeaseAndProgress(Entry entry)
    {
        if(entry.LeaseValidation is PendingLeaseValidation validation)
        {
            if(!validation.Task.IsCompleted)return;
            entry.LeaseValidation=null;
            bool valid;
            try { valid=validation.Task.GetAwaiter().GetResult(); }
            catch(Exception exception) when(exception is not OutOfMemoryException) { valid=false; }
            if(!ReferenceEquals(entry.Verified,validation.Operation.Verified)||
               entry.RequestSha256!=validation.Operation.RequestSha256)
            {
                entry.RetryableProgress=null;entry.Progress=null;
                entry.NextProgressUtc=DateTimeOffset.MaxValue;entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer;
                return;
            }
            if(!valid||!validation.Operation.Verified.IsCurrent)
            {
                ScheduleLeaseValidationRetry(entry,validation.Stage,validation.Operation,
                    validation.CompletedProgress);
                return;
            }
            entry.LeaseValidationRetryExponent=0;
            entry.NextLeaseValidationUtc=DateTimeOffset.MinValue;
            if(validation.Stage==LeaseValidationStage.BeforeProgress)
            {
                try
                {
                    Task task=InvokeProgress(validation.Operation.Kind,
                        CopyProgressRequest(validation.Operation.Request));
                    Observe(task);
                    entry.Progress=new PendingProgress(validation.Operation.Kind,task,
                        validation.Operation.Verified,validation.Operation.Request,
                        validation.Operation.RequestSha256);
                    entry.RetryableProgress=null;
                    entry.Phase=validation.Operation.Kind==ProgressKind.Lookup
                        ? GatewayLifecycleRecoveryBootstrapPhase.LookupForProgress
                        : GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight;
                }
                catch(Exception exception) when(exception is not OutOfMemoryException)
                {Retry(entry,validation.Operation);}
                return;
            }
            PendingProgress completed=validation.CompletedProgress!;
            if(!ReferenceEquals(entry.Progress,completed))return;
            CompleteProgress(entry,completed);
            return;
        }

        if(entry.Progress is PendingProgress pending&&pending.Task.IsCompleted&&
           entry.NextLeaseValidationUtc<=_utcNow())
        {
            var operation=new RetryableProgress(pending.Kind,pending.Verified,pending.Request,pending.RequestSha256);
            BeginLeaseValidation(entry,LeaseValidationStage.AfterProgress,operation,pending);
            if(entry.LeaseValidation?.Task.IsCompleted==true)AdvanceLeaseAndProgress(entry);
        }
    }

    private void ScheduleLeaseValidationRetry(Entry entry,LeaseValidationStage stage,
        RetryableProgress operation,PendingProgress? completedProgress)
    {
        entry.RetryableProgress=stage==LeaseValidationStage.BeforeProgress?operation:null;
        entry.NextLeaseValidationUtc=_utcNow()+RetryDelay(entry.LeaseValidationRetryExponent);
        if(stage==LeaseValidationStage.BeforeProgress)entry.NextProgressUtc=entry.NextLeaseValidationUtc;
        entry.LeaseValidationRetryExponent=Math.Min(MaximumRetryExponent,entry.LeaseValidationRetryExponent+1);
        entry.Phase=stage==LeaseValidationStage.BeforeProgress
            ? GatewayLifecycleRecoveryBootstrapPhase.Offer
            : GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight;
        if(stage==LeaseValidationStage.AfterProgress)entry.Progress=completedProgress;
    }

    private static void Observe(Task task)=>_=task.ContinueWith(static completed=>
    {
        _=completed.Exception;
    },CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    private void CompleteProgress(Entry entry,PendingProgress pending)
    {
        if(!ReferenceEquals(entry.Progress,pending))return;
        if(entry.RequestSha256!=pending.RequestSha256)
        {entry.Progress=null;entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer;return;}
        if(!pending.Verified.IsCurrent)
        {
            ScheduleLeaseValidationRetry(entry,LeaseValidationStage.AfterProgress,
                new RetryableProgress(pending.Kind,pending.Verified,pending.Request,pending.RequestSha256),pending);
            return;
        }
        entry.Progress=null;
        try
        {
            if(pending.Kind==ProgressKind.Lookup)
            {
                var response=((Task<LifecycleRecoveryCurrentConsumerLookupResponse>)pending.Task).GetAwaiter().GetResult();
                if(response.Outcome=="Ok"&&_factory.TryVerifyAuthorizedConsumer(pending.Verified,response,
                    out GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedConsumerAuthority? consumer))
                {
                    entry.ProgressRetryExponent=0;
                    if(pending.Verified.OwnerChanged)
                    {
                        if(pending.Verified.OwnerBindingRevision==long.MaxValue)
                        {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
                        entry.AuthorizedConsumer=consumer!.CopyConsumer();
                        ZoneLifecycleRecoveryOwnerBindingReply2Packet reply=OwnerReply(pending.Verified,
                            pending.RequestSha256,LifecycleRecoveryOwnerBindingKind.PreClaimRebind,
                            consumer!.CopyConsumer());
                        entry.PendingControl=reply;
                        entry.OwnerBindingRevision=reply.OwnerBindingRevision;
                        entry.NextControlUtc=_utcNow();entry.ControlRetryExponent=0;
                        entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.OwnerReplyPending;return;
                    }
                    entry.AuthorizedConsumer=null;
                    StartCreate(entry,pending.Verified,consumer!.CopyConsumer());return;
                }
                if(response.Outcome=="Ok")
                {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
                if(response.Outcome=="ClaimExists")
                {
                    entry.ProgressRetryExponent=0;entry.AuthorizedConsumer=null;
                    StartLocatedClaim(entry,pending.Verified);return;
                }
                if(response.Outcome=="RecoveryAlreadyCompleted")
                {entry.ProgressRetryExponent=0;StartCompletion(entry,pending.Verified);return;}
                FailOrRetry(entry,response.Outcome,pending);return;
            }
            if(pending.Kind is ProgressKind.Inspect or ProgressKind.AdvanceClose or ProgressKind.AdvanceSwitch or ProgressKind.PreparedCancel)
            {
                CompleteLifecycleProgress(entry,pending,((Task<LifecycleRecoveryLifecycleResponse>)pending.Task).GetAwaiter().GetResult());
                return;
            }
            if(pending.Kind is ProgressKind.RecoveredEventLease or ProgressKind.RecoveredEventSubmit)
            {
                CompleteRecoveredEventProgress(entry,pending,((Task<LifecycleRecoveryEventResponse>)pending.Task).GetAwaiter().GetResult());
                return;
            }
            if(pending.Kind is ProgressKind.RecoveredGatherLease or ProgressKind.RecoveredGatherQuery)
            {
                CompleteRecoveredGatherProgress(entry,pending,((Task<LifecycleRecoveryGatherResponse>)pending.Task).GetAwaiter().GetResult());
                return;
            }
            LifecycleRecoveryResponse result=((Task<LifecycleRecoveryResponse>)pending.Task).GetAwaiter().GetResult();
            if(pending.Kind is ProgressKind.Completion or ProgressKind.Complete)
            {
                if(result.Outcome=="Completed"&&result.Completion is not null&&
                    CompletionMatches(result.Completion,pending.Verified))
                {ObserveCompletion(entry,pending.Verified,result.Completion);return;}
                if(result.Outcome=="Completed")
                {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
                // A lost complete response or a completion recorded by a predecessor is resolved by the query.
                if(pending.Kind==ProgressKind.Complete&&result.Outcome is "RecoveryNotFound" or "CompletionConflict")
                {entry.ProgressRetryExponent=0;StartCompletion(entry,pending.Verified);return;}
                FailOrRetry(entry,result.Outcome,pending);return;
            }
            if (pending.Kind == ProgressKind.CheckpointTakeoverCurrent && result.Outcome == "StaleClaim" &&
                pending.Verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority stale)
            {
                entry.ProgressRetryExponent = 0;
                StartTakeover(entry, stale, stale.PreviousBytes!, ProgressKind.CheckpointTakeoverPrevious);
                return;
            }
            if(result.Outcome=="RecoveryNotFound"&&pending.Kind is ProgressKind.KnownClaimCurrent or ProgressKind.CheckpointTakeoverCurrent or ProgressKind.CheckpointTakeoverPrevious&&
               pending.Verified.CurrentRecord.Phase==ZoneLifecycleAuthorityPhase.Confirmed&&pending.Verified.CurrentRecord.Correlations.RecoveryId.Length!=0)
            {
                // The Zone re-offered its Confirmed claim after a reconnect while this Gateway was completing it: the
                // claim is gone from the database because it completed, so the completion is read back and re-sent.
                entry.ProgressRetryExponent=0;StartCompletion(entry,pending.Verified);return;
            }
            if(result.Outcome!="Ok"||result.Claim is null||!ValidClaimResult(pending,result.Claim))
            {
                if(result.Outcome=="Ok")entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;
                else FailOrRetry(entry,result.Outcome,pending);
                return;
            }
            entry.Claim=CopyClaim(result.Claim);entry.ProgressRetryExponent=0;
            entry.PendingControl=BuildSuccessControl(pending.Kind,pending.Verified,
                pending.RequestSha256,result.Claim);
            entry.LastSuccessKind=pending.Kind;
            entry.OwnerBindingRevision=entry.PendingControl switch
            {
                LifecycleRecoveryOwnerReplyBody ownerReply=>ownerReply.OwnerBindingRevision,
                LifecycleRecoveryClaimAckBody claimAck=>claimAck.OwnerBindingRevision,
                _=>entry.OwnerBindingRevision,
            };
            entry.ControlRetryExponent=0;entry.NextControlUtc=_utcNow();entry.ControlQueuedOnce=false;entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.SuccessAckPending;
            StartLifecycleFollowUp(entry,pending.Verified);
        }
        catch(Exception exception) when(exception is not OutOfMemoryException)
        {Retry(entry,new RetryableProgress(pending.Kind,pending.Verified,pending.Request,pending.RequestSha256));}
    }

    /// <summary>
    /// After a claim or checkpoint result the acknowledged record decides whether the database must be
    /// inspected: an Active placement with no intent may need a recovery Close begin, and a LifecycleIntent
    /// needs its recorded result. Both start with Inspect; nothing is sent to the Zone until Progress answers.
    /// </summary>
    private void StartLifecycleFollowUp(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)
    {
        if(entry.Claim is null||entry.PendingCommand is not null||entry.Progress is not null)return;
        ZoneLifecycleAuthorityRecord record=verified.CurrentRecord;
        if(record.Role!=ZoneLifecycleAuthorityRole.Main)return;
        // A Confirmed record with a RecoveryId is complete whether this claim checkpointed it or a restarted Zone
        // re-claimed it: both hold the exact claim the database expects.
        if(record.Phase==ZoneLifecycleAuthorityPhase.Confirmed&&record.Correlations.RecoveryId.Length!=0)
        {StartComplete(entry,verified);return;}
        // A recovered drain that still holds a Gather permit whose verdict the Zone never learned: the authorized
        // query establishes Recorded or NotRecorded while the original placement is still open, and the Zone
        // releases the permit from that verdict before it drains further.
        if(record.Phase is ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining&&
           record.PermitPhase is ZoneLifecyclePermitPhase.GrantIntent or ZoneLifecyclePermitPhase.Granted&&
           record.LatestPermit is not null&&record.Correlations.RecoveryId.Length!=0)
        {StartRecoveredGatherLease(entry,verified);return;}
        bool activeWithoutIntent=record.Phase==ZoneLifecycleAuthorityPhase.Active&&record.OperationIntent==ZoneLifecycleOperationIntent.None&&
            record.RecoveryAction is ZoneLifecycleRecoveryAction.None or ZoneLifecycleRecoveryAction.RecoveredActiveForDrain;
        bool intentRecorded=record.Phase==ZoneLifecycleAuthorityPhase.LifecycleIntent&&
            record.OperationIntent is ZoneLifecycleOperationIntent.Close or ZoneLifecycleOperationIntent.Switch or ZoneLifecycleOperationIntent.CancelPrepared;
        if(!activeWithoutIntent&&!intentRecorded)return;
        StartLifecycle(entry,verified,ProgressKind.Inspect);
    }

    private void StartLifecycle(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,ProgressKind kind)
    {
        LifecycleRecoveryLifecycleRequest request=kind switch
        {
            ProgressKind.Inspect=>new LifecycleRecoveryInspectRequest(),
            ProgressKind.AdvanceClose=>new LifecycleRecoveryAdvanceCloseRequest(),
            ProgressKind.AdvanceSwitch=>new LifecycleRecoveryAdvanceSwitchRequest(),
            ProgressKind.PreparedCancel=>new LifecycleRecoveryPreparedCancelRequest(),
            _=>throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        request.ProtocolVersion=2;request.ExpectedClaim=CopyClaim(entry.Claim!);
        request.CurrentAuthorityRecord=verified.CurrentBytes;request.CurrentRecoveryAuthority=verified.CurrentAuthority();
        Start(entry,kind,verified,request,entry.RequestSha256);
    }

    /// <summary>
    /// The lease step yields the exact event lease for the offered bytes, which the submit step spends; a lease
    /// Progress no longer recognizes (after its restart) is re-issued exactly, transient failures retry, and the
    /// terminal outcome, recorded or a known rejection, is acknowledged to the Zone as the offer's result.
    /// </summary>
    private void CompleteRecoveredEventProgress(Entry entry,PendingProgress pending,LifecycleRecoveryEventResponse response)
    {
        if(entry.FrozenRequest is not ZoneLifecycleRecoveredEventOffer2Packet offer)
        {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        if(pending.Kind==ProgressKind.RecoveredEventLease)
        {
            LifecycleRecoveryEventLeaseIssueRequest issued=(LifecycleRecoveryEventLeaseIssueRequest)pending.Request;
            if(response.Outcome=="LeaseIssued"&&response.Lease is not null&&response.EventId==offer.EventId&&
               response.Lease.EventSequence==offer.EventSequence)
            {entry.ProgressRetryExponent=0;StartRecoveredEventSubmit(entry,pending.Verified,issued,response.Lease);return;}
            if(response.Outcome is "Busy" or "Unavailable")FailOrRetry(entry,response.Outcome,pending);
            else entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;
            return;
        }
        LifecycleRecoveryEventSubmitRequest submitted=(LifecycleRecoveryEventSubmitRequest)pending.Request;
        if(response.Outcome=="InvalidLease")
        {
            // Progress restarted between lease and submit: re-issue the exact lease for the same frozen bytes.
            entry.ProgressRetryExponent=0;
            LifecycleRecoveryEventLeaseIssueRequest again=new(){ProtocolVersion=2,ExpectedClaim=CopyClaim(submitted.ExpectedClaim),
                CurrentAuthorityRecord=submitted.CurrentAuthorityRecord,CurrentRecoveryAuthority=CopyAuthority(submitted.CurrentRecoveryAuthority),
                CurrentTransport=CopyTransport(submitted.CurrentTransport),SavedEventBytes=submitted.SavedEventBytes};
            Start(entry,ProgressKind.RecoveredEventLease,pending.Verified,again,pending.RequestSha256);return;
        }
        if(response.Outcome is "Busy" or "Unavailable" or "OutboxBackpressure"){FailOrRetry(entry,response.Outcome=="OutboxBackpressure"?"Busy":response.Outcome,pending);return;}
        bool terminal=response.Recorded&&response.EventId==offer.EventId&&
            response.SavedBytesSha256==Sha(submitted.SavedEventBytes);
        if(!terminal){entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        ZoneProgressEventSavedBytesCodec.TryDecode(submitted.SavedEventBytes,out ProgressServerEventEnvelope envelope);
        ZoneLifecycleRecoveredEventAck2Packet ack=new();
        PopulateClaimAck(ack,pending.Verified,pending.RequestSha256,entry.Claim!,entry.OwnerBindingRevision);
        ack.RequestOwnerBindingRevision=entry.OwnerBindingRevision;
        ack.EventId=offer.EventId;ack.EventSequence=offer.EventSequence;ack.EventKind=envelope.EventKind;
        ack.SavedBytesSha256=response.SavedBytesSha256;ack.Recorded=true;ack.Outcome=response.Outcome;
        entry.ProgressRetryExponent=0;entry.PendingControl=ack;entry.LastSuccessKind=pending.Kind;
        entry.ControlRetryExponent=0;entry.NextControlUtc=_utcNow();entry.ControlQueuedOnce=false;
        entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.SuccessAckPending;
    }

    private void StartRecoveredGatherLease(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)
    {
        LifecycleRecoveryGatherLeaseIssueRequest request=new(){ProtocolVersion=2,ExpectedClaim=CopyClaim(entry.Claim!),
            CurrentAuthorityRecord=verified.CurrentBytes,CurrentRecoveryAuthority=verified.CurrentAuthority(),CurrentTransport=Transport(verified)};
        Start(entry,ProgressKind.RecoveredGatherLease,verified,request,entry.RequestSha256);
    }

    /// <summary>
    /// The lease step yields the exact permit lease; the query spends it and establishes the verdict. A lease
    /// Progress no longer recognizes is re-issued exactly, transient failures retry, Recorded and NotRecorded
    /// reach the Zone as one command naming the permit, and an idempotency conflict retains the entry.
    /// </summary>
    private void CompleteRecoveredGatherProgress(Entry entry,PendingProgress pending,LifecycleRecoveryGatherResponse response)
    {
        ZoneLifecycleAuthorityRecord record=pending.Verified.CurrentRecord;
        ZoneLifecycleGatherPermit? permit=record.LatestPermit;
        if(permit is null){entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        if(pending.Kind==ProgressKind.RecoveredGatherLease)
        {
            LifecycleRecoveryGatherLeaseIssueRequest issued=(LifecycleRecoveryGatherLeaseIssueRequest)pending.Request;
            if(response.Outcome=="LeaseIssued"&&response.Lease is not null&&response.Lease.PermitId==permit.PermitId)
            {
                entry.ProgressRetryExponent=0;
                NormalProgressLifecycleRecoveredGatherQuery query=new(){ProtocolVersion=2,ExpectedClaim=CopyClaim(issued.ExpectedClaim),
                    CurrentAuthorityRecord=issued.CurrentAuthorityRecord,CurrentRecoveryAuthority=CopyAuthority(issued.CurrentRecoveryAuthority),
                    CurrentTransport=CopyTransport(issued.CurrentTransport),Lease=CopyGatherLease(response.Lease)};
                Start(entry,ProgressKind.RecoveredGatherQuery,pending.Verified,query,pending.RequestSha256);return;
            }
            if(response.Outcome is "Busy" or "Unavailable")FailOrRetry(entry,response.Outcome,pending);
            else entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;
            return;
        }
        NormalProgressLifecycleRecoveredGatherQuery queried=(NormalProgressLifecycleRecoveredGatherQuery)pending.Request;
        if(response.Outcome=="InvalidLease")
        {
            entry.ProgressRetryExponent=0;
            LifecycleRecoveryGatherLeaseIssueRequest again=new(){ProtocolVersion=2,ExpectedClaim=CopyClaim(queried.ExpectedClaim),
                CurrentAuthorityRecord=queried.CurrentAuthorityRecord,CurrentRecoveryAuthority=CopyAuthority(queried.CurrentRecoveryAuthority),
                CurrentTransport=CopyTransport(queried.CurrentTransport)};
            Start(entry,ProgressKind.RecoveredGatherLease,pending.Verified,again,pending.RequestSha256);return;
        }
        if(response.Outcome is "Busy" or "Unavailable"){FailOrRetry(entry,response.Outcome,pending);return;}
        if(response.Outcome is not (LifecycleRecoveryWireShape.RecordedGatherVerdict or LifecycleRecoveryWireShape.NotRecordedGatherVerdict)||
           response.PermitId!=permit.PermitId||response.CommandEpoch!=permit.CommandEpoch||response.Sequence!=permit.Sequence||
           response.CommandInputHash!=permit.CommandInputHash)
        {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
        entry.ProgressRetryExponent=0;
        ZoneLifecycleRecoveredGatherResult2Packet command=LifecycleCommand<ZoneLifecycleRecoveredGatherResult2Packet>(entry,pending.Verified,
            LifecycleRecoveryWireShape.RecoveredGatherClassification,string.Empty,response.Outcome,-1);
        command.PermitId=permit.PermitId;command.CommandEpoch=permit.CommandEpoch;command.Sequence=permit.Sequence;
        command.CommandInputHash=permit.CommandInputHash;command.RecordedOutcome=response.Outcome==LifecycleRecoveryWireShape.RecordedGatherVerdict?response.RecordedOutcome:string.Empty;
        QueueCommand(entry,command);
    }

    private static RecoveredGatherLifecycleLease CopyGatherLease(RecoveredGatherLifecycleLease l)=>new()
    {
        UserId=l.UserId,RecoveryId=l.RecoveryId,OriginalAuthoritySha256=l.OriginalAuthoritySha256,ClaimVersion=l.ClaimVersion,
        SidecarGeneration=l.SidecarGeneration,SidecarSha256=l.SidecarSha256,PermitId=l.PermitId,CommandEpoch=l.CommandEpoch,
        Sequence=l.Sequence,CommandInputHash=l.CommandInputHash,FrozenRequestByteCount=l.FrozenRequestByteCount,
        CurrentTransport=CopyTransport(l.CurrentTransport),Authority=l.Authority,
    };

    private void CompleteLifecycleProgress(Entry entry,PendingProgress pending,LifecycleRecoveryLifecycleResponse response)
    {
        if(response.Outcome!="Ok")
        {
            if(response.Outcome is "Busy" or "Unavailable" or "InvalidLease")FailOrRetry(entry,response.Outcome,pending);
            else entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;
            return;
        }
        ZoneLifecycleAuthorityRecord record=pending.Verified.CurrentRecord;
        entry.ProgressRetryExponent=0;
        switch(response.Classification)
        {
            case LifecycleRecoveryWireShape.ActiveClassification when pending.Kind==ProgressKind.Inspect&&
                record.Phase==ZoneLifecycleAuthorityPhase.Active&&record.OperationIntent==ZoneLifecycleOperationIntent.None:
                entry.RetirementId??=record.Correlations.RetirementId.Length!=0?record.Correlations.RetirementId:Guid.NewGuid().ToString("D");
                QueueCommand(entry,LifecycleCommand<ZoneLifecycleRecoveryCloseBegin2Packet>(entry,pending.Verified,
                    LifecycleRecoveryWireShape.ActiveClassification,response,entry.RetirementId));
                break;
            case "PendingClose" when pending.Kind==ProgressKind.Inspect&&record.OperationIntent==ZoneLifecycleOperationIntent.Close:
                StartLifecycle(entry,pending.Verified,ProgressKind.AdvanceClose);break;
            case "PendingSwitch" when pending.Kind==ProgressKind.Inspect&&record.OperationIntent==ZoneLifecycleOperationIntent.Switch:
                StartLifecycle(entry,pending.Verified,ProgressKind.AdvanceSwitch);break;
            case "PendingPreparedCancel" when pending.Kind==ProgressKind.Inspect&&record.OperationIntent==ZoneLifecycleOperationIntent.CancelPrepared:
                StartLifecycle(entry,pending.Verified,ProgressKind.PreparedCancel);break;
            case LifecycleRecoveryWireShape.RecordedCloseClassification when record.OperationIntent==ZoneLifecycleOperationIntent.Close:
            case LifecycleRecoveryWireShape.RecordedSwitchClassification when record.OperationIntent==ZoneLifecycleOperationIntent.Switch:
            case LifecycleRecoveryWireShape.RecordedPreparedCancelClassification when record.OperationIntent==ZoneLifecycleOperationIntent.CancelPrepared:
                if(record.Phase!=ZoneLifecycleAuthorityPhase.LifecycleIntent){entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
                QueueCommand(entry,LifecycleCommand<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(entry,pending.Verified,
                    response.Classification,response,record.Correlations.RetirementId));
                break;
            default:
                // Active with an intent already recorded elsewhere, a missing result, a conflict or an unknown
                // classification keeps the retained entry for an operator; nothing reaches the Zone.
                entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;break;
        }
    }

    /// <summary>
    /// The recorded completion terminates the entry. A claimed Zone learns it through one bounded
    /// LifecycleResultAck carrying the Completed classification, sent behind the checkpoint acknowledgement,
    /// and releases the placement on receipt; an unclaimed observer only retains the receipt.
    /// </summary>
    private void ObserveCompletion(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        LifecycleRecoveryCompletionReceipt completion)
    {
        entry.Completion=CopyCompletion(completion);entry.ProgressRetryExponent=0;
        ZoneLifecycleAuthorityRecord record=verified.CurrentRecord;
        if(entry.Claim is not null&&record.Phase==ZoneLifecycleAuthorityPhase.Confirmed&&record.Correlations.RecoveryId.Length!=0)
        {
            // A re-offered claim that was never acknowledged on this connection is rebound first, so the Zone
            // accepts the result against the registration echo it now holds.
            if(entry.LastSuccessKind is null&&entry.PendingControl is null&&entry.RequestKind==LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer&&!verified.OwnerChanged)
            {
                ZoneLifecycleRecoveryOwnerBindingReply2Packet rebind=OwnerReply(verified,entry.RequestSha256,LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind,null);
                entry.PendingControl=rebind;entry.OwnerBindingRevision=rebind.OwnerBindingRevision;
                entry.NextControlUtc=_utcNow();entry.ControlRetryExponent=0;entry.ControlQueuedOnce=false;entry.LastSuccessKind=ProgressKind.KnownClaimCurrent;
            }
            QueueCommand(entry,LifecycleCommand<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(entry,verified,
                LifecycleRecoveryWireShape.CompletedClassification,record.Correlations.RetirementId,
                LifecycleRecoveryWireShape.CompletedClassification,record.Outbox.FinalSequence));
        }
        else if(entry.Claim is null&&entry.RequestKind==LifecycleRecoveryWirePacketKind.RecoveryOffer&&
                record.Phase==ZoneLifecycleAuthorityPhase.Confirmed&&record.Correlations.RecoveryId.Length!=0)
        {
            // Terminal cleanup: a restarted Zone offered a Confirmed record whose claim the database already
            // completed (the completion query matched this exact record). There is no claim to acknowledge; the
            // offer is answered with the completion so the Zone releases the placement.
            ZoneLifecycleRecoveryOwnerBindingReply2Packet notice=OwnerReply(verified,entry.RequestSha256,LifecycleRecoveryOwnerBindingKind.RecoveryCompleted,null);
            entry.PendingControl=notice;entry.OwnerBindingRevision=notice.OwnerBindingRevision;
            entry.NextControlUtc=_utcNow();entry.ControlRetryExponent=0;entry.ControlQueuedOnce=false;
        }
        entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved;
    }

    private void QueueCommand(Entry entry,LifecycleRecoveryLifecycleCommandBody command)
    {
        entry.PendingCommand=command;entry.CommandToken=null;entry.NextCommandUtc=_utcNow();entry.CommandRetryExponent=0;
        entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.SuccessAckPending;
    }

    private static T LifecycleCommand<T>(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        string classification,LifecycleRecoveryLifecycleResponse response,string retirementId) where T:LifecycleRecoveryLifecycleCommandBody,new()
        =>LifecycleCommand<T>(entry,verified,classification,retirementId,response.SourceState??string.Empty,response.SourceFinalSequence??-1);

    private static T LifecycleCommand<T>(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        string classification,string retirementId,string sourceState,long sourceFinalSequence) where T:LifecycleRecoveryLifecycleCommandBody,new()
    {
        T packet=new();
        PopulateClaimAck(packet,verified,entry.RequestSha256,entry.Claim!,entry.OwnerBindingRevision);
        packet.RequestOwnerBindingRevision=entry.OwnerBindingRevision;
        packet.Classification=classification;packet.RetirementId=retirementId??string.Empty;
        packet.SourceState=sourceState;packet.SourceFinalSequence=sourceFinalSequence;
        return packet;
    }

    private void FailOrRetry(Entry entry,string outcome,PendingProgress pending)
    {
        if(outcome is "Busy" or "Unavailable")
            Retry(entry,new RetryableProgress(pending.Kind,pending.Verified,pending.Request,pending.RequestSha256));
        else if(outcome=="InvalidLease")
        {
            if(pending.Verified.ProofRevision==long.MaxValue)
            {entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;return;}
            entry.RetryableProgress=null;entry.AwaitingProofRefresh=true;
            entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer;
        }
        else entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;
    }
    private void Retry(Entry entry,RetryableProgress retry)
    {entry.RetryableProgress=retry;entry.NextProgressUtc=_utcNow()+RetryDelay(entry.ProgressRetryExponent);entry.ProgressRetryExponent=Math.Min(MaximumRetryExponent,entry.ProgressRetryExponent+1);entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer;}

    private void RestartProgress(Entry entry)
    {
        if(entry.AwaitingProofRefresh)return;
        if(!entry.Verified.IsCurrent)
        {entry.NextProgressUtc=DateTimeOffset.MaxValue;entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer;return;}
        if(entry.RetryableProgress is RetryableProgress retry)
        {
            if(!ReferenceEquals(entry.Verified,retry.Verified)||entry.RequestSha256!=retry.RequestSha256)
            {entry.RetryableProgress=null;}
            else
            {Start(entry,retry.Kind,retry.Verified,retry.Request,retry.RequestSha256);return;}
        }
        switch(entry.FrozenRequest)
        {
            case ZoneLifecycleRecoveryOffer2Packet:StartLookup(entry);break;
            case ZoneLifecycleClaimRecoveryOffer2Packet:
                StartTakeover(entry,entry.Verified,entry.Verified.CurrentBytes,ProgressKind.KnownClaimCurrent);break;
            case ZoneLifecycleRecoveryCheckpointRequest2Packet when entry.Verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority claim:
                if(claim.Owner.GatewayInstanceId==claim.Claim.GatewayInstanceId&&claim.Owner.FencingToken==claim.Claim.RoutingOwnerFencingToken)StartCheckpoint(entry,claim);
                else StartTakeover(entry,claim,claim.CurrentBytes,ProgressKind.CheckpointTakeoverCurrent);break;
            case ZoneLifecycleRecoveredEventOffer2Packet:StartRecoveredEventLease(entry,entry.Verified);break;
            default:entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;break;
        }
    }

    private void Refresh(Entry entry,object peer,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        string requestHash,object frozenRequest)
    {
        bool proofAdvanced=verified.ProofRevision>entry.Verified.ProofRevision;
        entry.Peer=peer;entry.Verified=verified;entry.RequestSha256=requestHash;entry.FrozenRequest=frozenRequest;
        entry.ControlToken=null;entry.RetryableProgress=null;entry.Progress=null;entry.LeaseValidation=null;
        entry.NextLeaseValidationUtc=DateTimeOffset.MinValue;entry.LeaseValidationRetryExponent=0;
        if(proofAdvanced)entry.AwaitingProofRefresh=false;
        if(entry.LastSuccessKind is ProgressKind success&&entry.Claim is not null&&
           entry.Claim.GatewayInstanceId==verified.Owner.GatewayInstanceId&&
           entry.Claim.RoutingOwnerFencingToken==verified.Owner.FencingToken)
        {
            entry.PendingControl=BuildSuccessControl(success,verified,requestHash,entry.Claim);
            entry.ControlRetryExponent=0;entry.NextControlUtc=_utcNow();
            entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.SuccessAckPending;
        }
        else
        {
            entry.PendingControl=null;entry.LastSuccessKind=null;
            if(entry.FrozenRequest is ZoneLifecycleRecoveryOffer2Packet)entry.Claim=null;
            entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer;
        }
    }

    private void RebindRetained(Entry entry,object peer,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)
    {
        PendingProgress? priorProgress=entry.Progress;
        PendingProgress? reboundProgress=priorProgress is null?null:new PendingProgress(priorProgress.Kind,
            priorProgress.Task,verified,priorProgress.Request,priorProgress.RequestSha256);
        RetryableProgress? RebindOperation(RetryableProgress? operation)=>operation is null?null:
            new RetryableProgress(operation.Kind,verified,operation.Request,operation.RequestSha256);
        PendingLeaseValidation? priorValidation=entry.LeaseValidation;
        PendingLeaseValidation? reboundValidation=null;
        if(priorValidation is not null)
        {
            PendingProgress? completed=priorValidation.CompletedProgress is null?null:
                ReferenceEquals(priorValidation.CompletedProgress,priorProgress)?reboundProgress:
                new PendingProgress(priorValidation.CompletedProgress.Kind,priorValidation.CompletedProgress.Task,
                    verified,priorValidation.CompletedProgress.Request,priorValidation.CompletedProgress.RequestSha256);
            reboundValidation=new PendingLeaseValidation(priorValidation.Stage,priorValidation.Task,
                RebindOperation(priorValidation.Operation)!,completed);
        }

        entry.Peer=peer;entry.Verified=verified;entry.Progress=reboundProgress;
        entry.RetryableProgress=RebindOperation(entry.RetryableProgress);entry.LeaseValidation=reboundValidation;
        entry.ControlToken=null;
        if(entry.PendingControl is not null)
        {
            entry.PendingControl=RebuildControl(entry,verified);
            entry.NextControlUtc=_utcNow();entry.ControlRetryExponent=0;
        }
    }

    private static LifecycleRecoveryWireBody RebuildControl(Entry entry,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)
    {
        if(entry.LastSuccessKind is ProgressKind success&&entry.Claim is not null)
            return BuildSuccessControl(success,verified,entry.RequestSha256,entry.Claim);
        if(entry.PendingControl is ZoneLifecycleRecoveryOwnerBindingReply2Packet ownerReply)
        {
            LifecycleRecoveryOwnerBindingKind kind=(LifecycleRecoveryOwnerBindingKind)ownerReply.BindingKind;
            LifecycleRecoveryConsumerTuple? consumer=kind==LifecycleRecoveryOwnerBindingKind.PreClaimRebind
                ? entry.AuthorizedConsumer : null;
            return OwnerReply(verified,entry.RequestSha256,kind,consumer);
        }
        throw new InvalidOperationException("A retained lifecycle recovery control cannot be rebuilt.");
    }

    private void RestartRetainedIfReady(Entry entry)
    {
        if(entry.Progress is { Task.IsCompleted:true }&&entry.LeaseValidation is null&&entry.Verified.IsCurrent)
        {
            entry.NextLeaseValidationUtc=_utcNow();
            AdvanceLeaseAndProgress(entry);
            return;
        }
        if(entry.Phase==GatewayLifecycleRecoveryBootstrapPhase.Offer&&entry.Progress is null&&
           entry.LeaseValidation is null&&entry.RetryableProgress is null&&entry.LastSuccessKind is null&&
           !entry.AwaitingProofRefresh)
            RestartProgress(entry);
    }

    private static void ResetForRequest(Entry entry,object peer,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        LifecycleRecoveryWirePacketKind requestKind,string requestHash,object frozenRequest)
    {
        entry.Peer=peer;entry.Verified=verified;entry.RequestKind=requestKind;entry.RequestSha256=requestHash;
        entry.FrozenRequest=frozenRequest;entry.PendingControl=null;entry.ControlToken=null;entry.ControlQueuedOnce=false;
        entry.PendingCommand=null;entry.CommandToken=null;entry.CommandRetryExponent=0;
        entry.Progress=null;entry.LeaseValidation=null;entry.RetryableProgress=null;entry.LastSuccessKind=null;
        entry.NextLeaseValidationUtc=DateTimeOffset.MinValue;entry.LeaseValidationRetryExponent=0;
        entry.AwaitingProofRefresh=false;
        entry.Phase=GatewayLifecycleRecoveryBootstrapPhase.Offer;
    }

    private GatewayLifecycleRecoveryIngressOutcome Ingress(LifecycleRecoveryWireBody packet,
        LifecycleRecoveryWirePacketKind kind,out string hash)
    {
        hash=string.Empty;
        if(Volatile.Read(ref _disposed)!=0||packet is not LifecycleRecoveryPreparedEvidenceBody evidence||
           !LifecycleRecoveryWireShape.TryValidate(packet,kind,ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes)||
           !LifecycleRecoveryWireRequestDigest.TryCompute(packet,kind,
               ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes,out hash))
            return GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid;
        return _entries.ContainsKey(evidence.BootstrapAttemptId)||Capacity(evidence.ZoneId)
            ? GatewayLifecycleRecoveryIngressOutcome.Accepted
            : GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority;
    }
    private static bool Accepted(GatewayLifecycleRecoveryIngressOutcome outcome)=>
        outcome is GatewayLifecycleRecoveryIngressOutcome.Accepted or GatewayLifecycleRecoveryIngressOutcome.Duplicate;
    private static GatewayLifecycleRecoveryIngressOutcome Map(
        GatewayLifecycleRecoveryAuthorityVerification verification)=>verification switch
        {
            GatewayLifecycleRecoveryAuthorityVerification.Verified=>GatewayLifecycleRecoveryIngressOutcome.Accepted,
            GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority=>
                GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority,
            _=>GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid,
        };
    private bool Capacity(string zoneId)
    {int inZone=_entries.Values.Count(e=>e.ZoneId==zoneId);int zones=_entries.Values.Select(e=>e.ZoneId).Distinct(StringComparer.Ordinal).Count();return _entries.Count<_options.MaximumEntries&&inZone<_options.MaximumPerZone&&(inZone!=0||zones<_options.MaximumZones);}
    private static bool IsTerminal(Entry entry)=>entry.Phase is
        GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved or
        GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired;
    private static bool SameContinuation(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        SameAttempt(entry,next)&&next.OwnerBindingRevision==entry.OwnerBindingRevision&&
        entry.Verified.Owner==next.Owner&&entry.Verified.CurrentRecord.Correlations.RecoveryId.Length==0&&
        next.FrozenOwner==entry.Verified.Owner&&
        FrozenRegistrationMatches(next.FrozenBinding,entry.Verified.Registration)&&
        next.RecoveryId==next.CurrentRecord.Correlations.RecoveryId&&next.RecoveryId.Length!=0&&
        next.PreviousBytes is not null&&entry.Verified.CurrentBytes.AsSpan().SequenceEqual(next.PreviousBytes)&&
        ZoneLifecycleAuthorityValidator.IsLegalDescendant(entry.Verified.CurrentRecord,next.CurrentRecord)&&
        SameLeaseExceptExpiry(entry.Verified.Lease,next.Lease)&&
        entry.Verified.Lease.ExpiresUnixMilliseconds==next.Lease.ExpiresUnixMilliseconds;
    /// <summary>
    /// A restarted Zone resumes a placement whose sidecar already carries a RecoveryId: its Hello and its offer
    /// present the same current record, so the offer continues the owner binding without a new generation and
    /// the lookup then locates the existing claim.
    /// </summary>
    private static bool SameResumedContinuation(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        entry.RequestKind==LifecycleRecoveryWirePacketKind.BootstrapHello&&
        SameAttempt(entry,next)&&next.OwnerBindingRevision==entry.OwnerBindingRevision&&
        entry.Verified.Owner==next.Owner&&next.FrozenOwner==entry.Verified.Owner&&
        FrozenRegistrationMatches(next.FrozenBinding,entry.Verified.Registration)&&
        entry.Verified.CurrentRecord.Correlations.RecoveryId.Length!=0&&
        next.RecoveryId==entry.Verified.CurrentRecord.Correlations.RecoveryId&&
        entry.Verified.CurrentBytes.AsSpan().SequenceEqual(next.CurrentBytes)&&
        SameLeaseExceptExpiry(entry.Verified.Lease,next.Lease)&&
        next.Lease.ExpiresUnixMilliseconds>=entry.Verified.Lease.ExpiresUnixMilliseconds;
    private static bool SameAttempt(Entry entry,GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>entry.AttemptId==next.AttemptId&&entry.ZoneId==next.Registration.ZoneId&&entry.Verified.OriginalAuthorityKey==next.OriginalAuthorityKey&&entry.Verified.OriginalAuthoritySha256==next.OriginalAuthoritySha256;
    private static bool SamePrepared(GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority oldValue,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        oldValue.AttemptId==next.AttemptId&&oldValue.OriginalAuthorityKey==next.OriginalAuthorityKey&&
        oldValue.OriginalAuthoritySha256==next.OriginalAuthoritySha256&&
        oldValue.CurrentBytes.AsSpan().SequenceEqual(next.CurrentBytes)&&BytesEqual(oldValue.PreviousBytes,next.PreviousBytes)&&
        SameLeaseExceptExpiry(oldValue.Lease,next.Lease)&&oldValue.Lease.ExpiresUnixMilliseconds==next.Lease.ExpiresUnixMilliseconds;
    private static bool SameFrozenRequest(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority oldValue,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        SamePrepared(oldValue,next)&&oldValue.ProofRevision==next.ProofRevision&&
        oldValue.OwnerBindingRevision==next.OwnerBindingRevision&&oldValue.RecoveryId==next.RecoveryId&&
        oldValue.FrozenBinding==next.FrozenBinding&&RegistrationCanReplace(oldValue.Registration,next.Registration)&&
        SameOrStrictlyNewerOwner(oldValue.Owner,next.Owner);
    private static bool SameFrozenClaimRequest(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority oldValue,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority next)=>
        oldValue is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority oldClaim&&
        SameFrozenRequest(oldValue,next)&&SameClaim(oldClaim.Claim,next.Claim);
    private static bool CanAcceptBoundPreClaimOffer(Entry entry,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        entry.PendingControl is ZoneLifecycleRecoveryOwnerBindingReply2Packet reply&&
        reply.BindingKind==(int)LifecycleRecoveryOwnerBindingKind.PreClaimRebind&&
        entry.AuthorizedConsumer is not null&&entry.Verified.OwnerChanged&&SamePrepared(entry.Verified,next)&&
        next.OwnerBindingRevision==entry.OwnerBindingRevision&&next.RecoveryId==entry.Verified.RecoveryId&&
        next.FrozenOwner==entry.Verified.Owner&&SameOrStrictlyNewerOwner(entry.Verified.Owner,next.Owner)&&
        next.FrozenBinding.RegistrationReference==entry.Verified.Registration.RegistrationReference&&
        next.FrozenBinding.ConnectionAttempt==entry.Verified.Registration.ConnectionAttempt&&
        next.FrozenBinding.GatewayHostGeneration==entry.Verified.Registration.GatewayHostGeneration;
    private static bool CanRefreshProof(GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority oldValue,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        oldValue.ProofRevision!=long.MaxValue&&next.ProofRevision==oldValue.ProofRevision+1&&
        next.OwnerBindingRevision==oldValue.OwnerBindingRevision&&oldValue.RecoveryId==next.RecoveryId&&
        oldValue.FrozenBinding==next.FrozenBinding&&RegistrationCanReplace(oldValue.Registration,next.Registration)&&
        SameOrStrictlyNewerOwner(oldValue.Owner,next.Owner)&&
        oldValue.AttemptId==next.AttemptId&&oldValue.OriginalAuthorityKey==next.OriginalAuthorityKey&&
        oldValue.OriginalAuthoritySha256==next.OriginalAuthoritySha256&&
        oldValue.CurrentBytes.AsSpan().SequenceEqual(next.CurrentBytes)&&BytesEqual(oldValue.PreviousBytes,next.PreviousBytes)&&
        SameLeaseExceptExpiry(oldValue.Lease,next.Lease)&&next.Lease.ExpiresUnixMilliseconds>oldValue.Lease.ExpiresUnixMilliseconds;
    private static bool CanRefreshHelloProof(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority oldValue,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        oldValue.ProofRevision!=long.MaxValue&&next.ProofRevision==oldValue.ProofRevision+1&&
        oldValue.OwnerBindingRevision==0&&next.OwnerBindingRevision==0&&
        SameOrStrictlyNewerOwner(oldValue.Owner,next.Owner)&&
        oldValue.AttemptId==next.AttemptId&&oldValue.OriginalAuthorityKey==next.OriginalAuthorityKey&&
        oldValue.OriginalAuthoritySha256==next.OriginalAuthoritySha256&&
        oldValue.CurrentBytes.AsSpan().SequenceEqual(next.CurrentBytes)&&BytesEqual(oldValue.PreviousBytes,next.PreviousBytes)&&
        RegistrationCanReplace(oldValue.Registration,next.Registration)&&
        SameLeaseExceptExpiry(oldValue.Lease,next.Lease)&&next.Lease.ExpiresUnixMilliseconds>oldValue.Lease.ExpiresUnixMilliseconds;
    private static bool SameLeaseExceptExpiry(GatewayLifecycleRecoveryLease a,GatewayLifecycleRecoveryLease b)=>
        a.HolderId==b.HolderId&&a.RequestId==b.RequestId&&a.ZoneId==b.ZoneId&&a.RuntimeGeneration==b.RuntimeGeneration&&
        a.UserId==b.UserId&&a.SessionEpoch==b.SessionEpoch&&a.PlacementId==b.PlacementId&&a.Mode==b.Mode&&a.FencingToken==b.FencingToken;
    private static bool CanRebindRetained(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority oldValue,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority next)=>
        SamePrepared(oldValue,next)&&oldValue.ProofRevision==next.ProofRevision&&
        oldValue.OwnerBindingRevision==next.OwnerBindingRevision&&oldValue.RecoveryId==next.RecoveryId&&
        oldValue.FrozenBinding==next.FrozenBinding&&oldValue.Owner==next.Owner&&
        RegistrationCanReplace(oldValue.Registration,next.Registration);
    private static bool CanRebindRetainedClaim(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority oldValue,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority next)=>
        oldValue is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority oldClaim&&
        CanRebindRetained(oldValue,next)&&SameClaim(oldClaim.Claim,next.Claim);
    private static bool RegistrationCanReplace(GatewayLifecycleRecoveryZoneRegistration oldValue,
        GatewayLifecycleRecoveryZoneRegistration next)=>
        oldValue.NumericZoneId==next.NumericZoneId&&oldValue.ZoneId==next.ZoneId&&
        oldValue.ZoneName==next.ZoneName&&oldValue.ZoneGeneration>0&&
        next.ZoneGeneration>=oldValue.ZoneGeneration;
    private static bool SameOrStrictlyNewerOwner(GatewayLifecycleRecoveryRoutingOwner oldValue,
        GatewayLifecycleRecoveryRoutingOwner next)=>oldValue==next||next.FencingToken>oldValue.FencingToken;
    private static bool BytesEqual(byte[]? a,byte[]? b)=>a is null?b is null:b is not null&&a.AsSpan().SequenceEqual(b);
    private static bool SameClaim(LifecycleRecoveryClaimLease a,LifecycleRecoveryClaimLease b)=>
        a.UserId==b.UserId&&a.RecoveryId==b.RecoveryId&&a.OriginalAuthorityKey==b.OriginalAuthorityKey&&
        a.OriginalAuthoritySha256==b.OriginalAuthoritySha256&&a.GatewayInstanceId==b.GatewayInstanceId&&
        a.RoutingOwnerFencingToken==b.RoutingOwnerFencingToken&&a.RecoveryEpoch==b.RecoveryEpoch&&
        a.ClaimVersion==b.ClaimVersion&&a.SidecarGeneration==b.SidecarGeneration&&a.SidecarSha256==b.SidecarSha256&&
        a.MainPhase==b.MainPhase&&a.PermitPhase==b.PermitPhase&&a.RecoveryRole==b.RecoveryRole&&
        a.OperationIntent==b.OperationIntent&&a.RecoveryAction==b.RecoveryAction&&a.CorrelationId==b.CorrelationId&&
        a.Authority==b.Authority;
    private static bool CanAcceptClaimContinuation(Entry entry,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority next) =>
        SameAttempt(entry,next)&&entry.Claim is not null&&SameClaim(entry.Claim,next.Claim)&&
        next.OwnerBindingRevision==entry.OwnerBindingRevision&&
        next.FrozenOwner.GatewayInstanceId==entry.Claim.GatewayInstanceId&&
        next.FrozenOwner.FencingToken==entry.Claim.RoutingOwnerFencingToken&&
        FrozenRegistrationMatches(next.FrozenBinding,entry.Verified.Registration)&&
        (IsSameOwner(next.Claim,next.Owner)||IsStrictNewOwner(next.Claim,next.Owner));
    private static bool FrozenRegistrationMatches(GatewayLifecycleRecoveryFrozenBinding frozen,
        GatewayLifecycleRecoveryZoneRegistration registration)=>
        frozen.RegistrationReference==registration.RegistrationReference&&
        frozen.ConnectionAttempt==registration.ConnectionAttempt&&
        frozen.GatewayHostGeneration==registration.GatewayHostGeneration;
    private static bool IsSameOwner(LifecycleRecoveryClaimLease claim,GatewayLifecycleRecoveryRoutingOwner owner)=>
        claim.GatewayInstanceId==owner.GatewayInstanceId&&claim.RoutingOwnerFencingToken==owner.FencingToken;
    private static bool IsStrictNewOwner(LifecycleRecoveryClaimLease claim,GatewayLifecycleRecoveryRoutingOwner owner)=>
        owner.FencingToken>claim.RoutingOwnerFencingToken;
    private static bool ValidClaimResult(PendingProgress pending,LifecycleRecoveryClaimLease claim)
    {
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified=pending.Verified;
        if(!ClaimMatchesRecord(claim,verified.CurrentRecord,verified.CurrentBytes)||
           claim.GatewayInstanceId!=verified.Owner.GatewayInstanceId||
           claim.RoutingOwnerFencingToken!=verified.Owner.FencingToken)return false;
        return pending.Kind switch
        {
            ProgressKind.Create=>claim.RecoveryEpoch==1&&claim.ClaimVersion==1,
            ProgressKind.LocatedClaim=>claim.RecoveryEpoch>0&&claim.ClaimVersion>0,
            ProgressKind.Checkpoint when verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority old=>
                claim.RecoveryEpoch==old.Claim.RecoveryEpoch&&old.Claim.ClaimVersion<long.MaxValue&&
                claim.ClaimVersion==old.Claim.ClaimVersion+1,
            ProgressKind.KnownClaimCurrent when verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority old=>
                verified.OwnerChanged
                    ? claim.RecoveryEpoch>old.Claim.RecoveryEpoch&&claim.ClaimVersion>old.Claim.ClaimVersion
                    : SameClaim(old.Claim,claim),
            ProgressKind.CheckpointTakeoverCurrent or ProgressKind.CheckpointTakeoverPrevious
                when verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority old=>
                verified.OwnerChanged&&claim.RecoveryEpoch>old.Claim.RecoveryEpoch&&
                claim.ClaimVersion>old.Claim.ClaimVersion,
            _=>false,
        };
    }
    private static bool ClaimMatchesRecord(LifecycleRecoveryClaimLease claim,ZoneLifecycleAuthorityRecord record,byte[] bytes)=>
        claim.UserId==record.OriginalC2.UserId&&claim.RecoveryId==record.Correlations.RecoveryId&&
        claim.OriginalAuthorityKey==LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2)&&
        claim.OriginalAuthoritySha256==LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2)&&
        claim.SidecarGeneration==record.Generation&&claim.SidecarSha256==Sha(bytes)&&
        claim.MainPhase==record.Phase.ToString()&&claim.PermitPhase==record.PermitPhase.ToString()&&
        claim.RecoveryRole==record.Role.ToString()&&claim.OperationIntent==record.OperationIntent.ToString()&&
        claim.RecoveryAction==record.RecoveryAction.ToString()&&
        claim.CorrelationId==(record.Correlations.TransferId.Length!=0?record.Correlations.TransferId:record.Correlations.RetirementId);
    private static bool CompletionMatches(LifecycleRecoveryCompletionReceipt completion,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified)=>
        completion.UserId==verified.CurrentRecord.OriginalC2.UserId&&completion.RecoveryId==verified.RecoveryId&&
        completion.OriginalAuthorityKey==verified.OriginalAuthorityKey&&
        completion.OriginalAuthoritySha256==verified.OriginalAuthoritySha256&&
        completion.ConfirmedGeneration==verified.CurrentRecord.Generation&&
        completion.ConfirmedSha256==Sha(verified.CurrentBytes)&&completion.Outcome=="Completed";
    private static TimeSpan RetryDelay(int exponent){double ms=Math.Min(RetryMaximum.TotalMilliseconds,RetryBase.TotalMilliseconds*(1<<Math.Min(MaximumRetryExponent,exponent)));return TimeSpan.FromMilliseconds(ms);}

    private static LifecycleRecoveryWireBody BuildSuccessControl(ProgressKind kind,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        string requestHash,LifecycleRecoveryClaimLease claim)=>kind switch
    {
        ProgressKind.Create=>ClaimAck<ZoneLifecycleRecoveryCreateClaimAck2Packet>(verified,
            requestHash,claim,false),
        ProgressKind.LocatedClaim=>LocatedClaimAck(verified,requestHash,claim),
        ProgressKind.KnownClaimCurrent when IsSameOwnerResult(verified,claim)=>
            OwnerReply(verified,requestHash,LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind,null),
        ProgressKind.KnownClaimCurrent or ProgressKind.CheckpointTakeoverCurrent or
            ProgressKind.CheckpointTakeoverPrevious=>KnownTakeoverAck(verified,requestHash,claim),
        ProgressKind.Checkpoint=>ClaimAck<ZoneLifecycleRecoveryCheckpointAck2Packet>(verified,
            requestHash,claim,false),
        _=>throw new InvalidOperationException(),
    };

    private static ZoneLifecycleRecoveryOwnerBindingReply2Packet OwnerReply(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,string requestHash,
        LifecycleRecoveryOwnerBindingKind kind,LifecycleRecoveryConsumerTuple? consumer)
    {
        var packet=new ZoneLifecycleRecoveryOwnerBindingReply2Packet();verified.CopyEvidenceEchoTo(packet);
        packet.BindingKind=(int)kind;packet.RequestSha256=requestHash;
        packet.OwnerBindingRevision=kind==LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind
            ? verified.OwnerBindingRevision : checked(verified.OwnerBindingRevision+1);
        packet.RecoveryId=kind==LifecycleRecoveryOwnerBindingKind.InitialHello?string.Empty:verified.RecoveryId;
        packet.GatewayInstanceId=verified.Owner.GatewayInstanceId;packet.RoutingOwnerFencingToken=verified.Owner.FencingToken;
        packet.ZoneRegistrationReference=verified.Registration.RegistrationReference;packet.ZoneConnectionAttempt=verified.Registration.ConnectionAttempt;
        packet.GatewayHostGeneration=verified.Registration.GatewayHostGeneration;
        if(consumer is not null){packet.HasCurrentOrdinaryConsumer=true;packet.CurrentConsumerSessionEpoch=consumer.SessionEpoch;
            packet.CurrentConsumerAuthSessionId=consumer.AuthSessionId;packet.CurrentConsumerEpoch=consumer.ConsumerEpoch;
            packet.CurrentConsumerClaimId=consumer.ConsumerClaimId;packet.CurrentConsumerGatewayInstanceId=consumer.GatewayInstanceId;
            packet.CurrentConsumerRoutingOwnerFencingToken=consumer.RoutingOwnerFencingToken;}
        return packet;
    }

    private static bool IsSameOwnerResult(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        LifecycleRecoveryClaimLease result) =>
        verified is GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority known &&
        !verified.OwnerChanged && SameClaim(known.Claim, result);

    private static LifecycleRecoveryClaimAckBody KnownTakeoverAck(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        string requestHash, LifecycleRecoveryClaimLease claim)
    {
        if (verified is not GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority known ||
            !verified.OwnerChanged) throw new InvalidOperationException("A strict-new owner and known claim are required.");
        bool exact = known.Claim.RecoveryEpoch != long.MaxValue && known.Claim.ClaimVersion != long.MaxValue &&
            claim.RecoveryEpoch == known.Claim.RecoveryEpoch + 1 &&
            claim.ClaimVersion == known.Claim.ClaimVersion + 1;
        if (exact)
            return ClaimAck<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(verified,
                requestHash, claim, true);
        var packet = new ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet();
        PopulateClaimAck(packet, verified, requestHash, claim,
            checked(verified.OwnerBindingRevision + 1));
        packet.PreviousRecoveryEpoch = known.Claim.RecoveryEpoch;
        packet.PreviousClaimVersion = known.Claim.ClaimVersion;
        packet.PreviousSidecarGeneration = known.Claim.SidecarGeneration;
        packet.PreviousSidecarSha256 = known.Claim.SidecarSha256;
        return packet;
    }

    private static T ClaimAck<T>(GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        string requestHash,LifecycleRecoveryClaimLease claim,bool takeover) where T:LifecycleRecoveryClaimAckBody,new()
    {
        T packet=new();PopulateClaimAck(packet,verified,requestHash,claim,
            takeover?checked(verified.OwnerBindingRevision+1):verified.OwnerBindingRevision);
        if(typeof(T)!=typeof(ZoneLifecycleRecoveryCreateClaimAck2Packet))
        {
            if(verified is not GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedClaimAuthority old)
                throw new InvalidOperationException("A known previous claim is required for this acknowledgement.");
            packet.PreviousRecoveryEpoch=old.Claim.RecoveryEpoch;packet.PreviousClaimVersion=old.Claim.ClaimVersion;
            packet.PreviousSidecarGeneration=old.Claim.SidecarGeneration;
            packet.PreviousSidecarSha256=old.Claim.SidecarSha256;
        }
        return packet;
    }

    private static ZoneLifecycleRecoveryLocatedClaimAck2Packet LocatedClaimAck(
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        string requestHash,LifecycleRecoveryClaimLease claim)
    {
        bool rotates=verified.OwnerChanged;
        var packet=new ZoneLifecycleRecoveryLocatedClaimAck2Packet();
        PopulateClaimAck(packet,verified,requestHash,claim,
            rotates?checked(verified.OwnerBindingRevision+1):verified.OwnerBindingRevision);
        return packet;
    }

    private static void PopulateClaimAck(LifecycleRecoveryClaimAckBody packet,
        GatewayLifecycleRecoveryVerifiedAuthorityFactory.VerifiedBoundAuthority verified,
        string requestHash,LifecycleRecoveryClaimLease claim,long ownerBindingRevision)
    {
        var v=verified;packet.BootstrapAttemptId=v.AttemptId;packet.ProofRevision=v.ProofRevision;
        packet.RequestSha256=requestHash;packet.RequestOwnerBindingRevision=v.OwnerBindingRevision;
        packet.OwnerBindingRevision=ownerBindingRevision;
        packet.GatewayInstanceId=claim.GatewayInstanceId;packet.RoutingOwnerFencingToken=claim.RoutingOwnerFencingToken;
        packet.ZoneRegistrationReference=v.Registration.RegistrationReference;packet.ZoneConnectionAttempt=v.Registration.ConnectionAttempt;
        packet.GatewayHostGeneration=v.Registration.GatewayHostGeneration;
        packet.RecoveryLeaseHolderId=v.Lease.HolderId;packet.RecoveryLeaseRequestId=v.Lease.RequestId;
        packet.RecoveryLeaseZoneId=v.Lease.ZoneId;packet.RecoveryLeaseRuntimeGeneration=v.Lease.RuntimeGeneration;
        packet.RecoveryLeaseUserId=v.Lease.UserId;packet.RecoveryLeaseSessionEpoch=v.Lease.SessionEpoch;
        packet.RecoveryLeasePlacementId=v.Lease.PlacementId;packet.RecoveryLeaseMode=v.Lease.Mode;
        packet.RecoveryLeaseFencingToken=v.Lease.FencingToken;packet.RecoveryLeaseExpiresUnixMilliseconds=v.Lease.ExpiresUnixMilliseconds;
        packet.CurrentAuthorityGeneration=v.CurrentRecord.Generation;packet.CurrentAuthoritySha256=Sha(v.CurrentBytes);
        ApplyClaim(packet,claim);
    }

    private static void ApplyClaim(LifecycleRecoveryClaimAckBody packet,LifecycleRecoveryClaimLease c)
    {packet.ClaimUserId=c.UserId;packet.ClaimRecoveryId=c.RecoveryId;packet.ClaimOriginalAuthorityKey=c.OriginalAuthorityKey;
        packet.ClaimOriginalAuthoritySha256=c.OriginalAuthoritySha256;packet.ClaimGatewayInstanceId=c.GatewayInstanceId;
        packet.ClaimRoutingOwnerFencingToken=c.RoutingOwnerFencingToken;packet.ClaimRecoveryEpoch=c.RecoveryEpoch;
        packet.ClaimVersion=c.ClaimVersion;packet.ClaimSidecarGeneration=c.SidecarGeneration;packet.ClaimSidecarSha256=c.SidecarSha256;
        packet.ClaimMainPhase=c.MainPhase;packet.ClaimPermitPhase=c.PermitPhase;packet.ClaimRecoveryRole=c.RecoveryRole;
        packet.ClaimOperationIntent=c.OperationIntent;packet.ClaimRecoveryAction=c.RecoveryAction;
        packet.ClaimCorrelationId=c.CorrelationId;packet.ClaimAuthority=c.Authority;}
    private static (LifecycleRecoveryWirePacketKind Kind,LifecycleRecoveryWireBody Packet) CopyControl(
        LifecycleRecoveryWireBody packet)=>packet switch
    {ZoneLifecycleRecoveryCloseBegin2Packet p=>(LifecycleRecoveryWirePacketKind.RecoveryCloseBegin,CopyByProperties<ZoneLifecycleRecoveryCloseBegin2Packet>(p)),
     ZoneLifecycleRecoveryLifecycleResultAck2Packet p=>(LifecycleRecoveryWirePacketKind.LifecycleResultAck,CopyByProperties<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(p)),
     ZoneLifecycleRecoveredEventAck2Packet p=>(LifecycleRecoveryWirePacketKind.RecoveredEventAck,CopyByProperties<ZoneLifecycleRecoveredEventAck2Packet>(p)),
     ZoneLifecycleRecoveredGatherResult2Packet p=>(LifecycleRecoveryWirePacketKind.RecoveredGatherResult,CopyByProperties<ZoneLifecycleRecoveredGatherResult2Packet>(p)),
     ZoneLifecycleRecoveryOwnerBindingReply2Packet p=>(LifecycleRecoveryWirePacketKind.OwnerBindingReply,CopyByProperties<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(p)),
     ZoneLifecycleRecoveryCreateClaimAck2Packet p=>(LifecycleRecoveryWirePacketKind.CreateClaimAck,CopyByProperties<ZoneLifecycleRecoveryCreateClaimAck2Packet>(p)),
     ZoneLifecycleRecoveryLocatedClaimAck2Packet p=>(LifecycleRecoveryWirePacketKind.LocatedClaimAck,CopyByProperties<ZoneLifecycleRecoveryLocatedClaimAck2Packet>(p)),
     ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet p=>(LifecycleRecoveryWirePacketKind.LocatedKnownClaimAck,CopyByProperties<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>(p)),
     ZoneLifecycleRecoveryTakeoverClaimAck2Packet p=>(LifecycleRecoveryWirePacketKind.TakeoverClaimAck,CopyByProperties<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(p)),
     ZoneLifecycleRecoveryCheckpointAck2Packet p=>(LifecycleRecoveryWirePacketKind.CheckpointAck,CopyByProperties<ZoneLifecycleRecoveryCheckpointAck2Packet>(p)),
     _=>throw new InvalidOperationException(packet.GetType().Name)};
    private static ZoneLifecycleRecoveryBootstrapHello2Packet Copy(ZoneLifecycleRecoveryBootstrapHello2Packet p)=>CopyByProperties<ZoneLifecycleRecoveryBootstrapHello2Packet>(p);
    private static ZoneLifecycleRecoveryOffer2Packet Copy(ZoneLifecycleRecoveryOffer2Packet p)=>CopyByProperties<ZoneLifecycleRecoveryOffer2Packet>(p);
    private static ZoneLifecycleRecoveredEventOffer2Packet Copy(ZoneLifecycleRecoveredEventOffer2Packet p)=>CopyByProperties<ZoneLifecycleRecoveredEventOffer2Packet>(p);
    private static ZoneLifecycleClaimRecoveryOffer2Packet Copy(ZoneLifecycleClaimRecoveryOffer2Packet p)=>CopyByProperties<ZoneLifecycleClaimRecoveryOffer2Packet>(p);
    private static ZoneLifecycleRecoveryCheckpointRequest2Packet Copy(ZoneLifecycleRecoveryCheckpointRequest2Packet p)=>CopyByProperties<ZoneLifecycleRecoveryCheckpointRequest2Packet>(p);
    private static T CopyByProperties<T>(object source) where T:new(){T target=new();foreach(var property in source.GetType().GetProperties().Where(p=>p.CanRead&&p.CanWrite))property.SetValue(target,property.GetValue(source));return target;}
    private static object CopyProgressRequest(object request)=>request switch
    {
        LifecycleRecoveryCurrentConsumerLookupRequest r=>new LifecycleRecoveryCurrentConsumerLookupRequest
        {ProtocolVersion=r.ProtocolVersion,UserId=r.UserId,RecoveryId=r.RecoveryId,
            OriginalAuthorityKey=r.OriginalAuthorityKey,AuthorityRecord=r.AuthorityRecord.ToArray(),
            CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority)},
        LifecycleRecoveryCreateClaimRequest r=>new LifecycleRecoveryCreateClaimRequest
        {ProtocolVersion=r.ProtocolVersion,UserId=r.UserId,OriginalAuthorityKey=r.OriginalAuthorityKey,
            AuthorityRecord=r.AuthorityRecord.ToArray(),CurrentOrdinaryConsumerExpected=CopyConsumer(r.CurrentOrdinaryConsumerExpected),
            CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority)},
        LifecycleRecoveryTakeoverRequest r=>new LifecycleRecoveryTakeoverRequest
        {ProtocolVersion=r.ProtocolVersion,UserId=r.UserId,RecoveryId=r.RecoveryId,
            OriginalAuthorityKey=r.OriginalAuthorityKey,OldAuthorityRecord=r.OldAuthorityRecord.ToArray(),
            NewAuthorityRecord=r.NewAuthorityRecord.ToArray(),NewRecoveryAuthority=CopyAuthority(r.NewRecoveryAuthority)},
        LifecycleRecoveryCheckpointRequest r=>new LifecycleRecoveryCheckpointRequest
        {ProtocolVersion=r.ProtocolVersion,ExpectedClaim=CopyClaim(r.ExpectedClaim),
            OldAuthorityRecord=r.OldAuthorityRecord.ToArray(),NewAuthorityRecord=r.NewAuthorityRecord.ToArray(),
            CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority)},
        LifecycleRecoveryCompletionQueryRequest r=>new LifecycleRecoveryCompletionQueryRequest
        {ProtocolVersion=r.ProtocolVersion,UserId=r.UserId,RecoveryId=r.RecoveryId,
            OriginalAuthorityKey=r.OriginalAuthorityKey,OriginalAuthoritySha256=r.OriginalAuthoritySha256,
            ConfirmedGeneration=r.ConfirmedGeneration,ConfirmedSha256=r.ConfirmedSha256},
        LifecycleRecoveryCompleteRequest r=>new LifecycleRecoveryCompleteRequest
        {ProtocolVersion=r.ProtocolVersion,ExpectedClaim=CopyClaim(r.ExpectedClaim),
            ConfirmedAuthorityRecord=r.ConfirmedAuthorityRecord.ToArray(),CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority),
            NoUnresolvedZoneObligationValidated=r.NoUnresolvedZoneObligationValidated},
        LifecycleRecoveryEventLeaseIssueRequest r=>new LifecycleRecoveryEventLeaseIssueRequest
        {ProtocolVersion=r.ProtocolVersion,ExpectedClaim=CopyClaim(r.ExpectedClaim),CurrentAuthorityRecord=r.CurrentAuthorityRecord.ToArray(),
            CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority),CurrentTransport=CopyTransport(r.CurrentTransport),
            SavedEventBytes=r.SavedEventBytes.ToArray()},
        LifecycleRecoveryEventSubmitRequest r=>new LifecycleRecoveryEventSubmitRequest
        {ProtocolVersion=r.ProtocolVersion,ExpectedClaim=CopyClaim(r.ExpectedClaim),CurrentAuthorityRecord=r.CurrentAuthorityRecord.ToArray(),
            CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority),CurrentTransport=CopyTransport(r.CurrentTransport),
            Lease=CopyEventLease(r.Lease),SavedEventBytes=r.SavedEventBytes.ToArray()},
        LifecycleRecoveryGatherLeaseIssueRequest r=>new LifecycleRecoveryGatherLeaseIssueRequest
        {ProtocolVersion=r.ProtocolVersion,ExpectedClaim=CopyClaim(r.ExpectedClaim),CurrentAuthorityRecord=r.CurrentAuthorityRecord.ToArray(),
            CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority),CurrentTransport=CopyTransport(r.CurrentTransport)},
        NormalProgressLifecycleRecoveredGatherQuery r=>new NormalProgressLifecycleRecoveredGatherQuery
        {ProtocolVersion=r.ProtocolVersion,ExpectedClaim=CopyClaim(r.ExpectedClaim),CurrentAuthorityRecord=r.CurrentAuthorityRecord.ToArray(),
            CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority),CurrentTransport=CopyTransport(r.CurrentTransport),Lease=CopyGatherLease(r.Lease)},
        LifecycleRecoveryInspectRequest r=>CopyLifecycle(r,new LifecycleRecoveryInspectRequest()),
        LifecycleRecoveryAdvanceCloseRequest r=>CopyLifecycle(r,new LifecycleRecoveryAdvanceCloseRequest()),
        LifecycleRecoveryAdvanceSwitchRequest r=>CopyLifecycle(r,new LifecycleRecoveryAdvanceSwitchRequest()),
        LifecycleRecoveryPreparedCancelRequest r=>CopyLifecycle(r,new LifecycleRecoveryPreparedCancelRequest()),
        _=>throw new InvalidOperationException(request.GetType().Name),
    };
    private static T CopyLifecycle<T>(LifecycleRecoveryLifecycleRequest r,T copy) where T:LifecycleRecoveryLifecycleRequest
    {copy.ProtocolVersion=r.ProtocolVersion;copy.ExpectedClaim=CopyClaim(r.ExpectedClaim);copy.CurrentAuthorityRecord=r.CurrentAuthorityRecord.ToArray();
        copy.CurrentRecoveryAuthority=CopyAuthority(r.CurrentRecoveryAuthority);return copy;}
    private static LifecycleRecoveryCurrentAuthority CopyAuthority(LifecycleRecoveryCurrentAuthority value)=>new()
    {GatewayInstanceId=value.GatewayInstanceId,RoutingOwnerFencingToken=value.RoutingOwnerFencingToken,
        ZoneRegistrationValidated=value.ZoneRegistrationValidated,RecoveryLeaseValidated=value.RecoveryLeaseValidated,
        RedisOwnershipValidated=value.RedisOwnershipValidated};
    private static LifecycleRecoveryConsumerTuple CopyConsumer(LifecycleRecoveryConsumerTuple c)=>new(){SessionEpoch=c.SessionEpoch,AuthSessionId=c.AuthSessionId,ConsumerEpoch=c.ConsumerEpoch,ConsumerClaimId=c.ConsumerClaimId,GatewayInstanceId=c.GatewayInstanceId,RoutingOwnerFencingToken=c.RoutingOwnerFencingToken};
    private static LifecycleRecoveryClaimLease CopyClaim(LifecycleRecoveryClaimLease c)=>new(){UserId=c.UserId,RecoveryId=c.RecoveryId,OriginalAuthorityKey=c.OriginalAuthorityKey,OriginalAuthoritySha256=c.OriginalAuthoritySha256,GatewayInstanceId=c.GatewayInstanceId,RoutingOwnerFencingToken=c.RoutingOwnerFencingToken,RecoveryEpoch=c.RecoveryEpoch,ClaimVersion=c.ClaimVersion,SidecarGeneration=c.SidecarGeneration,SidecarSha256=c.SidecarSha256,MainPhase=c.MainPhase,PermitPhase=c.PermitPhase,RecoveryRole=c.RecoveryRole,OperationIntent=c.OperationIntent,RecoveryAction=c.RecoveryAction,CorrelationId=c.CorrelationId,Authority=c.Authority};
    private static LifecycleRecoveryCompletionReceipt CopyCompletion(LifecycleRecoveryCompletionReceipt c)=>new(){UserId=c.UserId,RecoveryId=c.RecoveryId,OriginalAuthorityKey=c.OriginalAuthorityKey,OriginalAuthoritySha256=c.OriginalAuthoritySha256,ConfirmedGeneration=c.ConfirmedGeneration,ConfirmedSha256=c.ConfirmedSha256,Outcome=c.Outcome};
    private static string Sha(byte[] bytes)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    public void Dispose()
    {
        if(Interlocked.Exchange(ref _disposed,1)!=0)return;
        _shutdown.Cancel();
        _entries.Clear();
        _shutdown.Dispose();
    }
}
