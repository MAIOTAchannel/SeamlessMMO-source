using Seamless.Progression;

namespace GatewayServer;

internal interface IGatewayGatherPermitRecoveryTransport
{
    Task<bool> ValidateLeaseAsync(ZoneOutboxLeaseProof proof, CancellationToken cancellationToken);
    Task<NormalProgressRecordedQueryResponse> ReplayRecoveredGatherAsync(NormalProgressRecoveredGatherQueryRequest request, CancellationToken cancellationToken);
}

internal sealed class GatewayGatherPermitRecoveryTransport(NormalProgressClient progress, ZoneOutboxLeaseValidationClient leases)
    : IGatewayGatherPermitRecoveryTransport
{
    public Task<bool> ValidateLeaseAsync(ZoneOutboxLeaseProof proof, CancellationToken cancellationToken) => leases.ValidateAsync(proof, cancellationToken);
    public Task<NormalProgressRecordedQueryResponse> ReplayRecoveredGatherAsync(NormalProgressRecoveredGatherQueryRequest request, CancellationToken cancellationToken) =>
        progress.ReplayRecoveredGatherAsync(request, cancellationToken);
}

internal sealed record GatewayGatherPermitRecoveryOptions(int MaximumPerZone, int MaximumZones)
{
    internal int MaximumEntries => checked(MaximumPerZone * MaximumZones);
    internal void Validate()
    {
        if (MaximumPerZone is < 1 or > 32768 || MaximumZones is < 1 or > 32768) throw new ArgumentOutOfRangeException(nameof(MaximumPerZone));
        _ = MaximumEntries;
    }
}

internal enum GatewayGatherPermitRecoveryPhase
{
    WaitingForPair, ValidatingOffer, Claiming, Querying, ValidatingRelease, AwaitingReleaseReceipt,
    ProjectionPending, ProjectionInFlight, CompletedRecorded, CompletedNotRecorded, RecoveryRequired,
}

/// <summary>
/// Bounded process-loss recovery state. It never creates an ordinary admission, placement or presence entry.
/// Mutable packets are copied at ingress and every asynchronous result is token-bound to its source and target.
/// </summary>
internal sealed class GatewayGatherPermitRecoveryCoordinator : IDisposable
{
    internal readonly record struct ConnectionHint(string ZoneManagerId, string ZoneName);
    private static readonly TimeSpan RetryBase = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetryMaximum = TimeSpan.FromSeconds(2);
    private const int MaximumRetryExponent = 5;
    private readonly IGatewayGatherPermitRecoveryTransport _transport;
    private readonly GatewayGatherPermitRecoveryOptions _options;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _controlRoundRobinCursor;
    private int _projectionRoundRobinCursor;
    private int _disposed;

    internal sealed class Entry
    {
        internal required string Key;
        internal required string ZoneId;
        internal required string UserId;
        internal required string PlacementId;
        internal Target? Target;
        internal Source? Source;
        internal bool TargetCurrent;
        internal bool SourceCurrent;
        internal long TargetVersion;
        internal long SourceVersion;
        internal GatewayGatherPermitRecoveryPhase Phase = GatewayGatherPermitRecoveryPhase.WaitingForPair;
        internal PendingLeaseValidation? LeaseValidation;
        internal PendingQuery? Query;
        internal bool QueryDefinitive;
        internal NormalProgressResponse? RecordedResponse;
        internal string QueryOutcome = string.Empty;
        internal bool ReleaseReceiptAccepted;
        internal bool ReleaseWasQueued;
        internal long ClaimEnqueuedSourceVersion;
        internal Guid? ControlToken;
        internal DateTimeOffset NextControlUtc = DateTimeOffset.MinValue;
        internal int RetryExponent;
        internal Guid? ProjectionToken;
    }

    internal sealed record Target(GatewaySession Session, RemoteProgressConsumer Consumer, RecoveryPlacementHint Hint);
    internal sealed record Source(ZoneConnection Authority, ZoneGatherPermitRecoveryOffer2 Offer);
    internal sealed record PendingLeaseValidation(Task<bool> Task, long TargetVersion, long SourceVersion, bool ForRelease);
    internal sealed record PendingQuery(Task<NormalProgressRecordedQueryResponse> Task, long TargetVersion, long SourceVersion);

    internal sealed class ControlLease
    {
        private GatewayGatherPermitRecoveryCoordinator? _owner;
        private readonly string _key;
        private readonly Guid _token;
        private readonly long _targetVersion;
        private readonly long _sourceVersion;
        internal ControlLease(GatewayGatherPermitRecoveryCoordinator owner, string key, Guid token, long targetVersion, long sourceVersion,
            ZoneConnection authority, ZoneGatherPermitRecoveryOffer2 offer, GatewaySession session, RemoteProgressConsumer consumer, object packet, bool release)
        { _owner=owner; _key=key; _token=token; _targetVersion=targetVersion; _sourceVersion=sourceVersion; Authority=authority; Offer=Copy(offer); Session=session; Consumer=consumer; Packet=packet; IsRelease=release; }
        internal ZoneConnection Authority { get; }
        internal ZoneGatherPermitRecoveryOffer2 Offer { get; }
        internal GatewaySession Session { get; }
        internal RemoteProgressConsumer Consumer { get; }
        internal object Packet { get; }
        internal bool IsRelease { get; }
        internal void Complete(bool queued) => Interlocked.Exchange(ref _owner, null)?.CompleteControl(_key, _token, _targetVersion, _sourceVersion, IsRelease, queued);
    }

    internal sealed class ProjectionLease : IRemoteUnindexedRecoveryRefreshContext
    {
        private GatewayGatherPermitRecoveryCoordinator? _owner;
        private readonly string _key;
        private readonly Guid _token;
        private readonly long _targetVersion;
        private readonly long _sourceVersion;
        private readonly NormalProgressResponse _response;
        private readonly ZoneGatherPermitRecoveryOffer2 _offer;
        internal ProjectionLease(GatewayGatherPermitRecoveryCoordinator owner, string key, Guid token, long targetVersion,
            long sourceVersion, GatewaySession session, RemoteProgressConsumer consumer, NormalProgressResponse response,
            ZoneGatherPermitRecoveryOffer2 offer)
        { _owner=owner; _key=key; _token=token; _targetVersion=targetVersion; _sourceVersion=sourceVersion; Session=session; Consumer=consumer; _response=Copy(response); _offer=Copy(offer); }
        internal GatewaySession Session { get; }
        internal RemoteProgressConsumer Consumer { get; }
        internal NormalProgressResponse Response => Copy(_response);
        internal NormalProgressCommand Command => new() { CommandEpoch=_offer.CommandEpoch, Sequence=_offer.Sequence, Operation="Gather" };
        internal bool IsCurrent => Volatile.Read(ref _owner)?.IsCurrent(this) == true;
        internal bool Complete() => Interlocked.Exchange(ref _owner, null)?.CompleteProjection(_key,_token,_targetVersion,_sourceVersion,Session,Consumer) == true;
        internal bool Abort() => Interlocked.Exchange(ref _owner, null)?.AbortProjection(_key,_token,_targetVersion,_sourceVersion,Session,Consumer) == true;
        internal bool Matches(GatewayGatherPermitRecoveryCoordinator owner, Entry entry) => ReferenceEquals(Volatile.Read(ref _owner), owner) &&
            entry.Key==_key && entry.ProjectionToken==_token && entry.TargetVersion==_targetVersion && entry.SourceVersion==_sourceVersion;
        bool IRemoteRefreshContext.IsCurrent=>IsCurrent;
        bool IRemoteRefreshContext.FailTargetWhenCompletionFails=>false;
        void IRemoteRefreshContext.OnTargetLost()=>Abort();
        bool IRemoteRefreshContext.TryCompleteAfterProjection(GatewaySession session)=>ReferenceEquals(Session,session)&&Complete();
        bool IRemoteUnindexedRecoveryRefreshContext.MatchesRecoveryTarget(GatewaySession session,RemoteProgressConsumer consumer)=>
            ReferenceEquals(Session,session)&&Consumer==consumer&&IsCurrent;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.AbortProjection(_key,_token,_targetVersion,_sourceVersion,Session,Consumer);
    }

    internal GatewayGatherPermitRecoveryCoordinator(IGatewayGatherPermitRecoveryTransport transport,
        GatewayGatherPermitRecoveryOptions options, Func<DateTimeOffset>? utcNow = null)
    { _transport=transport??throw new ArgumentNullException(nameof(transport)); _options=options??throw new ArgumentNullException(nameof(options)); _options.Validate(); _utcNow=utcNow??(()=>DateTimeOffset.UtcNow); }

    internal int Count => _entries.Count;
    internal GatewaySession[] TargetSessions=>_entries.Values.Select(entry=>entry.Target?.Session).OfType<GatewaySession>().Distinct().ToArray();
    internal ConnectionHint[] TargetConnectionHints=>_entries.Values.Where(entry=>entry.Target is not null)
        .Select(entry=>new ConnectionHint(entry.ZoneId,entry.Target!.Hint.ZoneName)).Distinct().ToArray();
    internal bool IsCurrentTarget(GatewaySession session,RemoteProgressConsumer consumer)=>_entries.Values.Any(entry=>
        entry.Target is Target target&&ReferenceEquals(target.Session,session)&&target.Consumer==consumer&&
        entry.Phase is not (GatewayGatherPermitRecoveryPhase.RecoveryRequired or GatewayGatherPermitRecoveryPhase.CompletedNotRecorded));

    internal bool TryRegisterTarget(GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint)
    {
        if (Volatile.Read(ref _disposed)!=0 || !ValidTarget(session,consumer,hint)) return false;
        string key=Key(hint.ZoneId,consumer.UserId,hint.PlacementId);
        if(!TryGetOrCreate(key,hint.ZoneId,consumer.UserId,hint.PlacementId,out Entry? entry)) return false;
        if(entry!.Source is Source source && !SameRecoverySession(consumer,hint,source.Offer)) return false;
        if(entry!.Target is Target same && SameTarget(same,session,consumer,hint)) return true;
        if(entry!.Target is Target old && (old.Consumer.AuthSessionId!=consumer.AuthSessionId || old.Consumer.SessionEpoch!=consumer.SessionEpoch || old.Consumer.ConsumerEpoch>=consumer.ConsumerEpoch)) return false;
        entry.Target=new Target(session,consumer,Copy(hint)); entry.TargetCurrent=false; entry.TargetVersion=checked(entry.TargetVersion+1); entry.ProjectionToken=null;
        entry.LeaseValidation=null; entry.Query=null; entry.ControlToken=null;
        if(entry.ReleaseReceiptAccepted)
            entry.Phase=entry.QueryOutcome=="Recorded"?GatewayGatherPermitRecoveryPhase.ProjectionPending:GatewayGatherPermitRecoveryPhase.CompletedNotRecorded;
        else if(entry.Phase is not (GatewayGatherPermitRecoveryPhase.CompletedRecorded or GatewayGatherPermitRecoveryPhase.CompletedNotRecorded))
        {
            entry.Query=null; entry.QueryDefinitive=false; entry.RecordedResponse=null; entry.QueryOutcome=string.Empty; entry.ClaimEnqueuedSourceVersion=0;
            entry.Phase=entry.Source is null?GatewayGatherPermitRecoveryPhase.WaitingForPair:GatewayGatherPermitRecoveryPhase.ValidatingOffer;
            StartLeaseValidation(entry,false);
        }
        else if(entry.Phase==GatewayGatherPermitRecoveryPhase.CompletedRecorded) entry.Phase=GatewayGatherPermitRecoveryPhase.ProjectionPending;
        return true;
    }

    internal void RemoveTarget(GatewaySession session)
    {
        foreach(Entry entry in _entries.Values.Where(value=>ReferenceEquals(value.Target?.Session,session)).ToArray())
        {
            entry.Target=null; entry.TargetCurrent=false; entry.TargetVersion=checked(entry.TargetVersion+1); entry.Query=null; entry.ProjectionToken=null;
            if(entry.ReleaseReceiptAccepted)
                entry.Phase=entry.QueryOutcome=="Recorded"?GatewayGatherPermitRecoveryPhase.ProjectionPending:GatewayGatherPermitRecoveryPhase.CompletedNotRecorded;
            else if(entry.Phase is not (GatewayGatherPermitRecoveryPhase.CompletedRecorded or GatewayGatherPermitRecoveryPhase.CompletedNotRecorded))
            { entry.QueryDefinitive=false; entry.RecordedResponse=null; entry.QueryOutcome=string.Empty; entry.ClaimEnqueuedSourceVersion=0; entry.Phase=GatewayGatherPermitRecoveryPhase.WaitingForPair; }
            Trim(entry);
        }
    }

    internal bool TryAcceptOffer(ZoneGatherPermitRecoveryOffer2 offer, ZoneConnection authority)
    {
        if(Volatile.Read(ref _disposed)!=0 || authority is null || !ZoneGatherPermitRecoveryPacketValidation.IsValid(offer)) return false;
        ZoneGatherPermitRecoveryOffer2 frozen=Copy(offer); string key=Key(frozen.ZoneId,frozen.UserId,frozen.PlacementId);
        if(!TryGetOrCreate(key,frozen.ZoneId,frozen.UserId,frozen.PlacementId,out Entry? entry)) return false;
        if(entry!.Target is Target target && !SameRecoverySession(target.Consumer,target.Hint,frozen)) return false;
        if(entry!.Source is Source existing)
        {
            if(!SameSource(existing.Offer,frozen))return false;
            if(SameOffer(existing.Offer,frozen))
            {
                if(ReferenceEquals(existing.Authority,authority))return true;
            }
            else if(!IsStrictlyNewerProof(existing.Offer,frozen))return false;
        }
        PendingQuery? sameCommandQuery=entry.Query;
        entry.Source=new Source(authority,frozen); entry.SourceCurrent=false; entry.SourceVersion=checked(entry.SourceVersion+1); entry.ControlToken=null; entry.LeaseValidation=null;
        // A proof refresh changes only the transport lease.  The read-only DB request contains the
        // immutable source command and current target, so retain its one bounded task and bind its
        // completion to the new proof version instead of spawning one query per proof lifetime.
        entry.Query=sameCommandQuery is null?null:new PendingQuery(sameCommandQuery.Task,entry.TargetVersion,entry.SourceVersion);
        entry.ClaimEnqueuedSourceVersion=0; entry.ProjectionToken=null; entry.RetryExponent=0; entry.NextControlUtc=_utcNow();
        if(entry.Phase is not (GatewayGatherPermitRecoveryPhase.CompletedRecorded or GatewayGatherPermitRecoveryPhase.CompletedNotRecorded))
        {
            entry.Phase=entry.Target is null?GatewayGatherPermitRecoveryPhase.WaitingForPair:GatewayGatherPermitRecoveryPhase.ValidatingOffer;
            // A new proof means the Zone no longer has the previous transport Claim.  Validate the
            // offer and replay Claim even when the read result is already definitive; Release proof
            // validation follows the newly queued Claim.
            StartLeaseValidation(entry,false);
        }
        return true;
    }

    /// <summary>
    /// Rebinds an already-started recovery after an exact Zone registration reconnect.  A Claim is
    /// replayed before Release because the Zone deliberately drops the old transport binding on
    /// disconnect.  The definitive read result remains frozen and is never repeated.
    /// </summary>
    internal void NotifyAuthority(ZoneConnection authority)
    {
        if (Volatile.Read(ref _disposed) != 0 || authority is null) return;
        foreach (Entry entry in _entries.Values)
        {
            if (!entry.ReleaseWasQueued || entry.ReleaseReceiptAccepted || entry.Source is not Source source ||
                source.Offer.ZoneId != authority.ZoneManagerId || source.Offer.ZoneName != authority.ZoneName ||
                source.Offer.ZoneGeneration != authority.ZoneGeneration || ReferenceEquals(source.Authority, authority))
                continue;
            entry.Source = new Source(authority, source.Offer);
            entry.SourceCurrent = false;
            entry.SourceVersion = checked(entry.SourceVersion + 1);
            entry.ClaimEnqueuedSourceVersion = 0;
            entry.ControlToken = null;
            entry.LeaseValidation = null;
            entry.Phase = GatewayGatherPermitRecoveryPhase.Claiming;
            entry.RetryExponent = 0;
            entry.NextControlUtc = _utcNow();
        }
    }

    internal void Tick(Func<GatewaySession,RemoteProgressConsumer,bool> targetIsCurrent,
        Func<ZoneConnection,ZoneGatherPermitRecoveryOffer2,bool> sourceIsCurrent)
    {
        if(Volatile.Read(ref _disposed)!=0) return;
        foreach(Entry entry in _entries.Values.ToArray())
        {
            // A failed current-owner lookup is not proof that the target was superseded.  Keep the
            // bounded obligation inert so a transient Redis/lease outage can recover.  Explicit
            // disconnect and replacement paths call RemoveTarget with their concrete session.
            entry.TargetCurrent=entry.Target is Target target&&SafeCurrent(()=>targetIsCurrent(target.Session,target.Consumer));
            if(!entry.TargetCurrent)continue;
            entry.SourceCurrent=entry.Source is Source source&&SafeCurrent(()=>sourceIsCurrent(source.Authority,source.Offer));
            if(!entry.SourceCurrent)continue;
            if(entry.LeaseValidation is PendingLeaseValidation pendingValidation && pendingValidation.Task.IsCompleted)
            {
                bool valid; try{valid=pendingValidation.Task.GetAwaiter().GetResult();}catch{valid=false;} entry.LeaseValidation=null;
                if(entry.TargetVersion!=pendingValidation.TargetVersion||entry.SourceVersion!=pendingValidation.SourceVersion) continue;
                if(entry.Target is null||entry.Source is null) continue;
                if(!valid){entry.Phase=pendingValidation.ForRelease?GatewayGatherPermitRecoveryPhase.ValidatingRelease:GatewayGatherPermitRecoveryPhase.ValidatingOffer;entry.NextControlUtc=Schedule(entry);continue;}
                entry.Phase=pendingValidation.ForRelease?GatewayGatherPermitRecoveryPhase.AwaitingReleaseReceipt:GatewayGatherPermitRecoveryPhase.Claiming;
                entry.NextControlUtc=_utcNow(); entry.RetryExponent=0;
            }
            if(entry.Query is PendingQuery pendingQuery && pendingQuery.Task.IsCompleted)
            {
                NormalProgressRecordedQueryResponse result; try{result=pendingQuery.Task.GetAwaiter().GetResult();}catch{result=new(){Outcome="Unavailable"};} entry.Query=null;
                if(entry.TargetVersion!=pendingQuery.TargetVersion||entry.SourceVersion!=pendingQuery.SourceVersion) continue;
                if(entry.Target is null||entry.Source is null) continue;
                if(ValidDefinitiveResult(entry.Source.Offer,result))
                {
                    entry.QueryDefinitive=true;
                    entry.QueryOutcome=result.Outcome;
                    entry.RecordedResponse=result.RecordedResponse is null?null:Copy(result.RecordedResponse);
                    entry.RetryExponent=0;
                    if(entry.ClaimEnqueuedSourceVersion==entry.SourceVersion)
                    {
                        entry.Phase=GatewayGatherPermitRecoveryPhase.ValidatingRelease;
                        // The release proof is a new operation.  A queued Claim must not
                        // consume the first 100 ms retry step of proof validation.
                        StartLeaseValidation(entry,true);
                    }
                    else if(entry.LeaseValidation is null && entry.Phase != GatewayGatherPermitRecoveryPhase.ValidatingOffer)
                    {
                        // A transport-proof refresh arrived while the one read-only query was in
                        // flight.  Its result is reusable, but the Zone must first bind the same
                        // recovery consumer to the refreshed proof.
                        entry.Phase=GatewayGatherPermitRecoveryPhase.Claiming;
                        entry.NextControlUtc=_utcNow();
                    }
                }
                else if(result.Outcome is "Busy" or "Unavailable")
                {
                    entry.ClaimEnqueuedSourceVersion=0;
                    if(entry.Phase!=GatewayGatherPermitRecoveryPhase.ValidatingOffer)
                    {
                        entry.Phase=GatewayGatherPermitRecoveryPhase.Claiming;
                        entry.NextControlUtc=Schedule(entry);
                    }
                }
                else
                { entry.Phase=GatewayGatherPermitRecoveryPhase.RecoveryRequired; entry.ClaimEnqueuedSourceVersion=0; entry.ControlToken=null; }
            }
            if(entry.Phase==GatewayGatherPermitRecoveryPhase.Claiming && entry.ClaimEnqueuedSourceVersion==entry.SourceVersion && entry.Query is null) StartQuery(entry);
            else if(entry.Phase is GatewayGatherPermitRecoveryPhase.ValidatingOffer or GatewayGatherPermitRecoveryPhase.ValidatingRelease && entry.LeaseValidation is null && entry.Target is not null && entry.Source is not null && entry.NextControlUtc<=_utcNow())
                StartLeaseValidation(entry,entry.Phase==GatewayGatherPermitRecoveryPhase.ValidatingRelease);
        }
    }

    internal bool TryClaimDueControl(DateTimeOffset now,out ControlLease? control)
    {
        control=null; if(Volatile.Read(ref _disposed)!=0)return false;
        Entry[] entries=_entries.Values.ToArray();
        int start=StartIndex(_controlRoundRobinCursor,entries.Length);
        for(int offset=0;offset<entries.Length;offset++)
        {
            Entry entry=entries[(start+offset)%entries.Length];
            if(entry.ControlToken is not null||!entry.TargetCurrent||!entry.SourceCurrent||entry.Target is not Target target||entry.Source is not Source source||entry.NextControlUtc>now)continue;
            bool release=entry.Phase==GatewayGatherPermitRecoveryPhase.AwaitingReleaseReceipt&&entry.QueryDefinitive&&entry.ClaimEnqueuedSourceVersion==entry.SourceVersion;
            if(!release&&entry.Phase is not (GatewayGatherPermitRecoveryPhase.Claiming or GatewayGatherPermitRecoveryPhase.Querying))continue;
            object packet=release?Release(source.Offer):Claim(source.Offer,target.Consumer); Guid token=Guid.NewGuid(); entry.ControlToken=token;
            _controlRoundRobinCursor=(start+offset+1)%entries.Length;
            control=new ControlLease(this,entry.Key,token,entry.TargetVersion,entry.SourceVersion,source.Authority,source.Offer,target.Session,target.Consumer,packet,release); return true;
        }
        return false;
    }

    private void CompleteControl(string key,Guid token,long targetVersion,long sourceVersion,bool release,bool queued)
    {
        if(!_entries.TryGetValue(key,out Entry? entry)||entry.ControlToken!=token||entry.TargetVersion!=targetVersion||entry.SourceVersion!=sourceVersion)return;
        entry.ControlToken=null;
        if(queued&&entry.Phase is GatewayGatherPermitRecoveryPhase.Claiming or GatewayGatherPermitRecoveryPhase.Querying or GatewayGatherPermitRecoveryPhase.ValidatingRelease or GatewayGatherPermitRecoveryPhase.AwaitingReleaseReceipt)
        {
            if(release) entry.ReleaseWasQueued=true;
            if(entry.ClaimEnqueuedSourceVersion!=sourceVersion)
            {
                entry.ClaimEnqueuedSourceVersion=sourceVersion;
                if(!entry.QueryDefinitive&&entry.Query is null) StartQuery(entry);
                else if(!release&&entry.QueryDefinitive)
                {
                    entry.RetryExponent=0;
                    StartLeaseValidation(entry,true);
                }
            }
        }
        entry.NextControlUtc=Schedule(entry);
    }

    internal bool TryAcceptReleaseReceipt(ZoneGatherPermitReleaseReceipt2Packet receipt,ZoneConnection authority)
    {
        if(receipt is null||authority is null)return false; string key=Key(receipt.ZoneId,receipt.UserId,receipt.PlacementId);
        if(!_entries.TryGetValue(key,out Entry? entry)||entry.Source is not Source source||entry.Target is null||
            entry.Phase is not (GatewayGatherPermitRecoveryPhase.Claiming or GatewayGatherPermitRecoveryPhase.ValidatingRelease or GatewayGatherPermitRecoveryPhase.AwaitingReleaseReceipt)||
            !entry.QueryDefinitive||entry.ClaimEnqueuedSourceVersion!=entry.SourceVersion||
            !ReferenceEquals(source.Authority,authority)||!Matches(source.Offer,receipt))return false;
        entry.ControlToken=null; entry.ReleaseReceiptAccepted=true;
        entry.Phase=entry.QueryOutcome=="Recorded"?GatewayGatherPermitRecoveryPhase.ProjectionPending:GatewayGatherPermitRecoveryPhase.CompletedNotRecorded; return true;
    }

    internal bool TryClaimProjection(out ProjectionLease? projection)
    {
        projection=null;
        Entry[] entries=_entries.Values.ToArray();
        int start=StartIndex(_projectionRoundRobinCursor,entries.Length);
        for(int offset=0;offset<entries.Length;offset++)
        {
            Entry entry=entries[(start+offset)%entries.Length];
            if(entry.Phase!=GatewayGatherPermitRecoveryPhase.ProjectionPending||entry.ProjectionToken is not null||!entry.TargetCurrent||!entry.SourceCurrent||entry.Target is not Target target||entry.Source is not Source source||entry.RecordedResponse is not NormalProgressResponse response)continue;
            Guid token=Guid.NewGuid();entry.ProjectionToken=token;entry.Phase=GatewayGatherPermitRecoveryPhase.ProjectionInFlight;
            _projectionRoundRobinCursor=(start+offset+1)%entries.Length;
            projection=new ProjectionLease(this,entry.Key,token,entry.TargetVersion,entry.SourceVersion,target.Session,target.Consumer,response,source.Offer);return true;
        }
        return false;
    }

    internal bool IsCurrent(ProjectionLease projection)=>projection is not null&&_entries.Values.FirstOrDefault(value=>value.Phase==GatewayGatherPermitRecoveryPhase.ProjectionInFlight&&projection.Matches(this,value)) is Entry entry&&entry.TargetCurrent&&entry.SourceCurrent&&ReferenceEquals(entry.Target?.Session,projection.Session)&&entry.Target.Consumer==projection.Consumer;
    private bool CompleteProjection(string key,Guid token,long targetVersion,long sourceVersion,GatewaySession session,RemoteProgressConsumer consumer)
    {if(!TryGetProjectionEntry(key,token,targetVersion,sourceVersion,session,consumer,out Entry? entry))return false;entry!.ProjectionToken=null;entry.Phase=GatewayGatherPermitRecoveryPhase.CompletedRecorded;return true;}
    private bool AbortProjection(string key,Guid token,long targetVersion,long sourceVersion,GatewaySession session,RemoteProgressConsumer consumer)
    {if(!TryGetProjectionEntry(key,token,targetVersion,sourceVersion,session,consumer,out Entry? entry))return false;entry!.ProjectionToken=null;entry.Phase=GatewayGatherPermitRecoveryPhase.ProjectionPending;return true;}
    private bool TryGetProjectionEntry(string key,Guid token,long targetVersion,long sourceVersion,GatewaySession session,RemoteProgressConsumer consumer,out Entry? entry)
    {return _entries.TryGetValue(key,out entry)&&entry.Phase==GatewayGatherPermitRecoveryPhase.ProjectionInFlight&&entry.ProjectionToken==token&&entry.TargetVersion==targetVersion&&entry.SourceVersion==sourceVersion&&ReferenceEquals(entry.Target?.Session,session)&&entry.Target.Consumer==consumer;}

    private void StartLeaseValidation(Entry entry,bool forRelease)
    {
        if(entry.Target is null||entry.Source is not Source source||entry.LeaseValidation is not null)return;
        entry.Phase=forRelease?GatewayGatherPermitRecoveryPhase.ValidatingRelease:GatewayGatherPermitRecoveryPhase.ValidatingOffer;
        entry.LeaseValidation=new PendingLeaseValidation(_transport.ValidateLeaseAsync(Proof(source.Offer),CancellationToken.None),entry.TargetVersion,entry.SourceVersion,forRelease);
    }
    private void StartQuery(Entry entry)
    {
        if(entry.Target is not Target target||entry.Source is not Source source||entry.Query is not null||entry.QueryDefinitive)return;
        entry.Phase=GatewayGatherPermitRecoveryPhase.Querying;entry.Query=new PendingQuery(_transport.ReplayRecoveredGatherAsync(Query(target.Consumer,source.Offer),CancellationToken.None),entry.TargetVersion,entry.SourceVersion);
    }
    private DateTimeOffset Schedule(Entry entry){int exponent=Math.Min(entry.RetryExponent,MaximumRetryExponent);double ms=Math.Min(RetryBase.TotalMilliseconds*(1L<<exponent),RetryMaximum.TotalMilliseconds);entry.RetryExponent=Math.Min(exponent+1,MaximumRetryExponent);return _utcNow().AddMilliseconds(ms);}
    private static int StartIndex(int cursor,int count)=>count==0?0:cursor%count;
    private bool TryGetOrCreate(string key,string zone,string user,string placement,out Entry? entry)
    {
        if(_entries.TryGetValue(key,out entry))return true;int zoneCount=_entries.Values.Count(value=>value.ZoneId==zone);int distinctZones=_entries.Values.Select(value=>value.ZoneId).Distinct(StringComparer.Ordinal).Count();
        if(_entries.Count>=_options.MaximumEntries||zoneCount>=_options.MaximumPerZone||zoneCount==0&&distinctZones>=_options.MaximumZones){entry=null;return false;}
        entry=new Entry{Key=key,ZoneId=zone,UserId=user,PlacementId=placement};_entries.Add(key,entry);return true;
    }
    private void Trim(Entry entry){if(entry.Target is null&&entry.Source is null)_entries.Remove(entry.Key);}
    private static bool ValidTarget(GatewaySession session,RemoteProgressConsumer consumer,RecoveryPlacementHint hint)=>session is not null&&session.UserId==consumer.UserId&&session.SessionId==consumer.AuthSessionId&&session.RemoteProgressConsumer==consumer&&session.OwnershipFencingToken==consumer.RoutingOwnerFencingToken&&consumer.SessionEpoch>0&&consumer.ConsumerEpoch>0&&hint is not null&&hint.State=="Active"&&hint.SessionEpoch==consumer.SessionEpoch&&CanonicalD(hint.PlacementId)&&ValidText(hint.ZoneId,128)&&ValidText(hint.ZoneName,128);
    private static bool ValidDefinitiveResult(ZoneGatherPermitRecoveryOffer2 offer,NormalProgressRecordedQueryResponse response)
    {
        if(response is null)return false;
        if(response.Outcome=="NotRecorded")return response.RecordedResponse is null;
        if(response.Outcome!="Recorded"||response.RecordedResponse is not NormalProgressResponse recorded)return false;
        var envelope=new NormalProgressCommandEnvelope
        {
            ProtocolVersion=2,UserId=offer.UserId,SessionEpoch=offer.SessionEpoch,AuthSessionId=offer.AuthSessionId,
            ConsumerEpoch=offer.ConsumerEpoch,ConsumerClaimId=offer.ConsumerClaimId,GatewayInstanceId=offer.GatewayInstanceId,
            RoutingOwnerFencingToken=offer.RoutingOwnerFencingToken,
            Command=new NormalProgressCommand{CommandEpoch=offer.CommandEpoch,Sequence=offer.Sequence,Operation="Gather"},
        };
        return NormalProgressClient.ValidCommandResponse(recorded,envelope);
    }
    private static bool SafeCurrent(Func<bool> check){try{return check();}catch{return false;}}
    private static string Key(string zone,string user,string placement)=>zone+"\n"+user+"\n"+placement;
    private static bool CanonicalD(string? value)=>Guid.TryParseExact(value,"D",out Guid id)&&id!=Guid.Empty&&id.ToString("D")==value;
    private static bool ValidText(string? value,int maximumBytes){if(string.IsNullOrWhiteSpace(value))return false;try{return new System.Text.UTF8Encoding(false,true).GetByteCount(value)<=maximumBytes;}catch(System.Text.EncoderFallbackException){return false;}}
    private static ZoneOutboxLeaseProof Proof(ZoneGatherPermitRecoveryOffer2 offer)=>new(offer.LeaseHolderId,offer.LeaseRequestId,offer.ZoneId,offer.LeaseRuntimeGeneration,offer.UserId,offer.SessionEpoch,offer.PlacementId,offer.LeaseMode,offer.LeaseFencingToken,offer.LeaseExpiresUnixMilliseconds);
    private static NormalProgressRecoveredGatherQueryRequest Query(RemoteProgressConsumer current,ZoneGatherPermitRecoveryOffer2 source)=>new(){ProtocolVersion=2,UserId=source.UserId,CurrentSessionEpoch=current.SessionEpoch,CurrentAuthSessionId=current.AuthSessionId,CurrentConsumerEpoch=current.ConsumerEpoch,CurrentConsumerClaimId=current.ConsumerClaimId,CurrentGatewayInstanceId=current.GatewayInstanceId,CurrentRoutingOwnerFencingToken=current.RoutingOwnerFencingToken,OriginalSessionEpoch=source.SessionEpoch,OriginalAuthSessionId=source.AuthSessionId,OriginalConsumerEpoch=source.ConsumerEpoch,OriginalConsumerClaimId=source.ConsumerClaimId,OriginalGatewayInstanceId=source.GatewayInstanceId,OriginalRoutingOwnerFencingToken=source.RoutingOwnerFencingToken,PlacementId=source.PlacementId,ZoneId=source.ZoneId,ZoneName=source.ZoneName,PlacementSessionEpoch=source.SessionEpoch,CommandEpoch=source.CommandEpoch,Sequence=source.Sequence,Operation="Gather",CommandInputHash=source.CommandInputHash};
    private static ZoneGatherPermitRecoveryClaim2 Claim(ZoneGatherPermitRecoveryOffer2 s,RemoteProgressConsumer c)=>new(){ProtocolVersion=s.ProtocolVersion,SessionId=s.SessionId,UserId=s.UserId,AuthSessionId=s.AuthSessionId,SessionEpoch=s.SessionEpoch,ConsumerEpoch=s.ConsumerEpoch,ConsumerClaimId=s.ConsumerClaimId,GatewayInstanceId=s.GatewayInstanceId,RoutingOwnerFencingToken=s.RoutingOwnerFencingToken,PlacementId=s.PlacementId,ZoneId=s.ZoneId,ZoneName=s.ZoneName,ZoneGeneration=s.ZoneGeneration,AdmissionAttemptId=s.AdmissionAttemptId,AdmissionPurpose=s.AdmissionPurpose,TransferId=s.TransferId,PermitId=s.PermitId,CommandEpoch=s.CommandEpoch,Sequence=s.Sequence,Operation=s.Operation,CommandInputHash=s.CommandInputHash,FrozenRequestByteCount=s.FrozenRequestByteCount,LeaseHolderId=s.LeaseHolderId,LeaseRequestId=s.LeaseRequestId,LeaseMode=s.LeaseMode,LeaseRuntimeGeneration=s.LeaseRuntimeGeneration,LeaseFencingToken=s.LeaseFencingToken,LeaseExpiresUnixMilliseconds=s.LeaseExpiresUnixMilliseconds,CurrentConsumerEpoch=c.ConsumerEpoch,CurrentConsumerClaimId=c.ConsumerClaimId,CurrentGatewayInstanceId=c.GatewayInstanceId,CurrentRoutingOwnerFencingToken=c.RoutingOwnerFencingToken};
    private static ZoneGatherPermitRelease2Packet Release(ZoneGatherPermitRecoveryOffer2 s)=>new(){ProtocolVersion=s.ProtocolVersion,SessionId=s.SessionId,UserId=s.UserId,AuthSessionId=s.AuthSessionId,SessionEpoch=s.SessionEpoch,ConsumerEpoch=s.ConsumerEpoch,ConsumerClaimId=s.ConsumerClaimId,GatewayInstanceId=s.GatewayInstanceId,RoutingOwnerFencingToken=s.RoutingOwnerFencingToken,PlacementId=s.PlacementId,ZoneId=s.ZoneId,ZoneName=s.ZoneName,ZoneGeneration=s.ZoneGeneration,AdmissionAttemptId=s.AdmissionAttemptId,AdmissionPurpose=s.AdmissionPurpose,TransferId=s.TransferId,PermitId=s.PermitId,CommandEpoch=s.CommandEpoch,Sequence=s.Sequence,Operation=s.Operation,CommandInputHash=s.CommandInputHash,FrozenRequestByteCount=s.FrozenRequestByteCount};
    private static bool SameTarget(Target existing,GatewaySession session,RemoteProgressConsumer consumer,RecoveryPlacementHint hint)=>
        ReferenceEquals(existing.Session,session)&&existing.Consumer==consumer&&existing.Hint.State==hint.State&&existing.Hint.PlacementId==hint.PlacementId&&existing.Hint.ZoneId==hint.ZoneId&&existing.Hint.ZoneName==hint.ZoneName&&existing.Hint.SessionEpoch==hint.SessionEpoch;
    private static bool SameRecoverySession(RemoteProgressConsumer consumer,RecoveryPlacementHint hint,ZoneGatherPermitRecoveryOffer2 source)=>
        consumer.UserId==source.UserId&&consumer.AuthSessionId==source.AuthSessionId&&consumer.SessionEpoch==source.SessionEpoch&&
        consumer.ConsumerEpoch>source.ConsumerEpoch&&hint.SessionEpoch==source.SessionEpoch&&hint.PlacementId==source.PlacementId&&
        hint.ZoneId==source.ZoneId&&hint.ZoneName==source.ZoneName;
    private static bool SameSource(ZoneGatherPermitRecoveryOffer2 l,ZoneGatherPermitRecoveryOffer2 r)=>SameCore(l.ProtocolVersion,l.SessionId,l.UserId,l.AuthSessionId,l.SessionEpoch,l.ConsumerEpoch,l.ConsumerClaimId,l.GatewayInstanceId,l.RoutingOwnerFencingToken,l.PlacementId,l.ZoneId,l.ZoneName,l.ZoneGeneration,l.AdmissionAttemptId,l.AdmissionPurpose,l.TransferId,l.PermitId,l.CommandEpoch,l.Sequence,l.Operation,l.CommandInputHash,l.FrozenRequestByteCount,r.ProtocolVersion,r.SessionId,r.UserId,r.AuthSessionId,r.SessionEpoch,r.ConsumerEpoch,r.ConsumerClaimId,r.GatewayInstanceId,r.RoutingOwnerFencingToken,r.PlacementId,r.ZoneId,r.ZoneName,r.ZoneGeneration,r.AdmissionAttemptId,r.AdmissionPurpose,r.TransferId,r.PermitId,r.CommandEpoch,r.Sequence,r.Operation,r.CommandInputHash,r.FrozenRequestByteCount);
    private static bool SameOffer(ZoneGatherPermitRecoveryOffer2 l,ZoneGatherPermitRecoveryOffer2 r)=>SameSource(l,r)&&
        l.LeaseHolderId==r.LeaseHolderId&&l.LeaseRequestId==r.LeaseRequestId&&l.LeaseMode==r.LeaseMode&&l.LeaseRuntimeGeneration==r.LeaseRuntimeGeneration&&l.LeaseFencingToken==r.LeaseFencingToken&&l.LeaseExpiresUnixMilliseconds==r.LeaseExpiresUnixMilliseconds;
    private static bool IsStrictlyNewerProof(ZoneGatherPermitRecoveryOffer2 oldValue,ZoneGatherPermitRecoveryOffer2 candidate)=>SameSource(oldValue,candidate)&&
        candidate.LeaseRuntimeGeneration==oldValue.LeaseRuntimeGeneration&&candidate.LeaseFencingToken>=oldValue.LeaseFencingToken&&candidate.LeaseExpiresUnixMilliseconds>oldValue.LeaseExpiresUnixMilliseconds;
    private static bool Matches(ZoneGatherPermitRecoveryOffer2 l,ZoneGatherPermitReleaseReceipt2Packet r)=>SameCore(l.ProtocolVersion,l.SessionId,l.UserId,l.AuthSessionId,l.SessionEpoch,l.ConsumerEpoch,l.ConsumerClaimId,l.GatewayInstanceId,l.RoutingOwnerFencingToken,l.PlacementId,l.ZoneId,l.ZoneName,l.ZoneGeneration,l.AdmissionAttemptId,l.AdmissionPurpose,l.TransferId,l.PermitId,l.CommandEpoch,l.Sequence,l.Operation,l.CommandInputHash,l.FrozenRequestByteCount,r.ProtocolVersion,r.SessionId,r.UserId,r.AuthSessionId,r.SessionEpoch,r.ConsumerEpoch,r.ConsumerClaimId,r.GatewayInstanceId,r.RoutingOwnerFencingToken,r.PlacementId,r.ZoneId,r.ZoneName,r.ZoneGeneration,r.AdmissionAttemptId,r.AdmissionPurpose,r.TransferId,r.PermitId,r.CommandEpoch,r.Sequence,r.Operation,r.CommandInputHash,r.FrozenRequestByteCount);
    private static bool SameCore(int lp,string ls,string lu,string la,long lse,long lce,string lc,string lg,long lt,string lpl,string lz,string lzn,long lzg,string lat,string lap,string ltr,string lpe,long le,long lseq,string lo,string lh,int lb,int rp,string rs,string ru,string ra,long rse,long rce,string rc,string rg,long rt,string rpl,string rz,string rzn,long rzg,string rat,string rap,string rtr,string rpe,long re,long rseq,string ro,string rh,int rb)=>lp==rp&&ls==rs&&lu==ru&&la==ra&&lse==rse&&lce==rce&&lc==rc&&lg==rg&&lt==rt&&lpl==rpl&&lz==rz&&lzn==rzn&&lzg==rzg&&lat==rat&&lap==rap&&ltr==rtr&&lpe==rpe&&le==re&&lseq==rseq&&lo==ro&&lh==rh&&lb==rb;
    private static RecoveryPlacementHint Copy(RecoveryPlacementHint h)=>new(){State=h.State,PlacementId=h.PlacementId,ZoneId=h.ZoneId,ZoneName=h.ZoneName,SessionEpoch=h.SessionEpoch};
    private static ZoneGatherPermitRecoveryOffer2 Copy(ZoneGatherPermitRecoveryOffer2 s)=>new(){ProtocolVersion=s.ProtocolVersion,SessionId=s.SessionId,UserId=s.UserId,AuthSessionId=s.AuthSessionId,SessionEpoch=s.SessionEpoch,ConsumerEpoch=s.ConsumerEpoch,ConsumerClaimId=s.ConsumerClaimId,GatewayInstanceId=s.GatewayInstanceId,RoutingOwnerFencingToken=s.RoutingOwnerFencingToken,PlacementId=s.PlacementId,ZoneId=s.ZoneId,ZoneName=s.ZoneName,ZoneGeneration=s.ZoneGeneration,AdmissionAttemptId=s.AdmissionAttemptId,AdmissionPurpose=s.AdmissionPurpose,TransferId=s.TransferId,PermitId=s.PermitId,CommandEpoch=s.CommandEpoch,Sequence=s.Sequence,Operation=s.Operation,CommandInputHash=s.CommandInputHash,FrozenRequestByteCount=s.FrozenRequestByteCount,LeaseHolderId=s.LeaseHolderId,LeaseRequestId=s.LeaseRequestId,LeaseMode=s.LeaseMode,LeaseRuntimeGeneration=s.LeaseRuntimeGeneration,LeaseFencingToken=s.LeaseFencingToken,LeaseExpiresUnixMilliseconds=s.LeaseExpiresUnixMilliseconds};
    private static NormalProgressResponse Copy(NormalProgressResponse source)=>System.Text.Json.JsonSerializer.Deserialize<NormalProgressResponse>(System.Text.Json.JsonSerializer.Serialize(source))!;
    public void Dispose(){if(Interlocked.Exchange(ref _disposed,1)!=0)return;_entries.Clear();}
}
