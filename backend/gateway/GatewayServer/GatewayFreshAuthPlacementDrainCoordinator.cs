using System.Diagnostics;

namespace GatewayServer;

/// <summary>
/// Drains one durable, active C2 before a different authenticated session is allowed to register.
/// The new session is deliberately not handed to Progress until the old consumer's CloseNormal has
/// completed and the exact C2 has been retired locally.
/// </summary>
internal sealed class GatewayFreshAuthPlacementDrainCoordinator : IDisposable
{
    internal sealed record Incoming(RemoteProgressAuthMetadata Auth, int InitialZoneId, string InitialZoneName, object Peer);
    internal sealed class IncomingLease : IDisposable
    {
        private GatewayFreshAuthPlacementDrainCoordinator? _owner;
        private readonly Guid _token;
        internal IncomingLease(GatewayFreshAuthPlacementDrainCoordinator owner, State state)
        { _owner=owner; _token=state.Token; UserId=state.Source.UserId; Value=state.Incoming; }
        internal string UserId { get; }
        internal Incoming Value { get; }
        internal bool Complete(bool started)
        {
            GatewayFreshAuthPlacementDrainCoordinator? owner=Volatile.Read(ref _owner);
            if(owner?.Complete(UserId,_token,started,null)!=true) return false;
            Interlocked.CompareExchange(ref _owner,null,owner); return true;
        }
        internal bool MarkQueued(object sessionReference) => Volatile.Read(ref _owner)?.MarkQueued(UserId,_token,sessionReference)==true;
        internal bool CompleteRegistered(object sessionReference)
        {
            GatewayFreshAuthPlacementDrainCoordinator? owner=Volatile.Read(ref _owner);
            if(owner?.Complete(UserId,_token,true,sessionReference)!=true) return false;
            Interlocked.CompareExchange(ref _owner,null,owner); return true;
        }
        public void Dispose() => Interlocked.Exchange(ref _owner,null)?.Complete(UserId,_token,false,null);
    }

    internal enum Phase { AwaitingCloseReady, ClosingPlacement, AwaitingSourceReceipt, Retired, Registering, Registered, RecoveryRequired }
    internal sealed class State
    {
        internal required Guid Token;
        internal required GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source;
        internal required GatewayNormalReplacementZoneAuthority Authority;
        internal required Incoming Incoming;
        internal required string RetirementId;
        internal Phase Current;
        internal RemoteZonePlacementAttempt? CloseAttempt;
        internal ZoneSourceRetireReceipt2Packet? Receipt;
        internal RemoteZonePlacementAdmissionBridge.RetiredProof? PlacementProof;
        internal bool EventRetired;
        internal bool ConfirmPending;
        internal bool LeaseClaimed;
        internal object? QueuedSessionReference;
        internal bool Applied;
        internal long FinalSequence=-1;
        internal long Next;
        internal int Retry;
    }

    private readonly RemoteZonePlacementAdmissionBridge _placements;
    private readonly GatewayZoneEventRuntime _events;
    private readonly IGatewayNormalReplacementControlSink _control;
    private readonly int _maximum;
    private readonly Func<long> _clock;
    private readonly object _gate=new();
    private readonly Dictionary<string,State> _byUser=new(StringComparer.Ordinal);
    private int _disposed;

    internal GatewayFreshAuthPlacementDrainCoordinator(RemoteZonePlacementAdmissionBridge placements, GatewayZoneEventRuntime events,
        IGatewayNormalReplacementControlSink control, int maximum, Func<long>? clock=null)
    {
        _placements=placements ?? throw new ArgumentNullException(nameof(placements));
        _events=events ?? throw new ArgumentNullException(nameof(events));
        _control=control ?? throw new ArgumentNullException(nameof(control));
        if(maximum<=0) throw new ArgumentOutOfRangeException(nameof(maximum));
        _maximum=maximum; _clock=clock ?? Stopwatch.GetTimestamp;
    }

    internal bool HasActive(string userId) { lock(_gate) return _byUser.ContainsKey(userId); }
    internal bool HasRetirement(string retirementId) { lock(_gate) return _byUser.Values.Any(value=>value.RetirementId==retirementId); }

    /// <summary>Reserves before any asynchronous Progress work. Only distinct auth sessions and normal Active C2s qualify.</summary>
    internal bool TryBegin(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source, GatewayNormalReplacementZoneAuthority authority, Incoming incoming)
    {
        if(Volatile.Read(ref _disposed)!=0 || !Valid(source,authority,incoming) || source.AuthSessionId==incoming.Auth.AuthSessionId ||
            source.AdmissionPurpose!="Initial" || !string.IsNullOrEmpty(source.TransferId)) return false;
        lock(_gate)
        {
            if(_byUser.ContainsKey(source.UserId) || _byUser.Count>=_maximum) return false;
            _byUser.Add(source.UserId,new State { Token=Guid.NewGuid(),Source=source,Authority=authority,Incoming=incoming,
                RetirementId=Guid.NewGuid().ToString("D"),Current=Phase.AwaitingCloseReady,Next=_clock() });
            return true;
        }
    }

    internal bool TryReauthenticate(Incoming incoming)
    {
        lock(_gate)
        {
            if(!_byUser.TryGetValue(incoming.Auth.UserId,out State? state) || state.Current!=Phase.Retired || state.LeaseClaimed ||
                state.Incoming.Auth.AuthSessionId!=incoming.Auth.AuthSessionId || state.Incoming.InitialZoneId!=incoming.InitialZoneId ||
                state.Incoming.InitialZoneName!=incoming.InitialZoneName) return false;
            state.Incoming=incoming; return true;
        }
    }

    internal void NotifyAuthority(GatewayNormalReplacementZoneAuthority authority)
    {
        lock(_gate) foreach(State state in _byUser.Values.Where(value=>value.Authority.ZoneManagerId==authority.ZoneManagerId && value.Authority.ZoneName==authority.ZoneName).ToArray())
        {
            if(authority.ZoneGeneration!=state.Authority.ZoneGeneration) state.Current=Phase.RecoveryRequired;
            else if(!ReferenceEquals(authority.Peer,state.Authority.Peer)) { state.Authority=authority; state.Next=_clock(); state.Retry=0; }
        }
    }

    internal void Tick()
    {
        List<State> states; lock(_gate) states=_byUser.Values.ToList();
        foreach(State state in states) lock(_gate)
        {
            if(!_byUser.TryGetValue(state.Source.UserId,out State? current) || !ReferenceEquals(current,state) || state.Current==Phase.RecoveryRequired) continue;
            long now=_clock();
            if(state.Current==Phase.AwaitingCloseReady && now>=state.Next)
            {
                if(!_control.IsSourceOwnerBound(state.Source,state.Authority)) continue;
                _control.TrySendCloseBegin(new GatewayNormalCloseBegin(state.Source,state.RetirementId),state.Authority);
                state.Next=Schedule(state);
            }
            else if(state.Current==Phase.ClosingPlacement && state.CloseAttempt is not null && now>=state.Next)
            {
                if(_placements.TryBegin(state.CloseAttempt,CancellationToken.None)) { state.Next=long.MaxValue; state.Retry=0; }
                else state.Next=Schedule(state);
            }
            else if(state.Current==Phase.AwaitingSourceReceipt && now>=state.Next)
            {
                if(!_control.IsSourceOwnerBound(state.Source,state.Authority)) continue;
                _control.TrySendSourceRetire(SourceRetire(state),state.Authority); state.Next=Schedule(state);
            }
            else if(state.ConfirmPending && state.Receipt is not null && now>=state.Next)
            {
                if(_control.TrySendSourceRetireConfirm(Confirm(state.Receipt),state.Authority)) { state.ConfirmPending=false; state.Retry=0; }
                else state.Next=Schedule(state);
            }
        }
    }

    internal bool OnCloseReady(GatewayNormalCloseReady ready, GatewayNormalReplacementZoneAuthority authority)
    {
        lock(_gate)
        {
            if(!Current(ready.Source.UserId,ready.RetirementId,out State state) || state.Current!=Phase.AwaitingCloseReady || ready.FinalEventSequence<0 ||
                !SameSource(state.Source,ready.Source) || !SameAuthority(state.Authority,authority) || !_control.IsSourceOwnerBound(state.Source,state.Authority)) return false;
            RemoteProgressConsumer oldConsumer=Consumer(state.Source);
            if(!_placements.TryBeginNormalClose(oldConsumer,state.Source.ZoneId,state.Source.ZoneGeneration,state.Source.ZoneName,ready.FinalEventSequence,out RemoteZonePlacementAttempt? attempt) || attempt is null) return false;
            state.CloseAttempt=attempt; state.FinalSequence=ready.FinalEventSequence; state.Current=Phase.ClosingPlacement; state.Retry=0;
            if(_placements.TryBegin(attempt,CancellationToken.None)) state.Next=long.MaxValue; else state.Next=Schedule(state);
            return true;
        }
    }

    internal bool TryHandlePlacementCompletion(RemoteZonePlacementCompletion completion)
    {
        if(completion?.Attempt.Operation!=RemoteZonePlacementOperation.CloseNormal) return false;
        lock(_gate)
        {
            if(!_byUser.TryGetValue(completion.Attempt.Consumer.UserId,out State? state) || state.Current!=Phase.ClosingPlacement || state.CloseAttempt!=completion.Attempt) return false;
            _placements.ReleaseCompletion(completion);
            if(completion.Outcome=="Ok") { state.Current=Phase.AwaitingSourceReceipt; state.Next=_clock(); state.Retry=0; return true; }
            if(completion.Outcome is "Busy" or "Unavailable" or "Canceled")
            {
                if(!_placements.TryCreateAttempt(Consumer(state.Source),state.Source.ZoneId,state.Source.ZoneGeneration,state.Source.ZoneName,false,out RemoteZonePlacementAttempt? retry) || retry is null)
                { state.Current=Phase.RecoveryRequired; return true; }
                state.CloseAttempt=retry; state.Retry=0;
                if(_placements.TryBegin(retry,CancellationToken.None)) state.Next=long.MaxValue; else state.Next=Schedule(state);
                return true;
            }
            state.Current=Phase.RecoveryRequired; return true;
        }
    }

    internal bool OnSourceRetireReceipt(ZoneSourceRetireReceipt2Packet receipt, GatewayNormalReplacementZoneAuthority authority)
    {
        if(!ZoneSourceRetirePacketValidation.IsValid(receipt)) return false;
        lock(_gate)
        {
            if(!Current(receipt.UserId,receipt.RetirementId,out State state) || !SameAuthority(state.Authority,authority) || state.CloseAttempt is null ||
                state.Current is not (Phase.AwaitingSourceReceipt or Phase.Retired or Phase.Registering) || !Matches(SourceRetire(state),receipt)) return false;
            if(state.Receipt is not null && !SameReceipt(state.Receipt,receipt)) return false;
            state.Receipt ??= Copy(receipt);
            if(state.PlacementProof is null)
            {
                if(!_placements.TryRetireNormalClose(state.CloseAttempt,receipt.FinalEventSequence,receipt.ReceiptId,out RemoteZonePlacementAdmissionBridge.RetiredProof? proof) || proof is null) return false;
                state.PlacementProof=proof;
            }
            if(!state.EventRetired)
            {
                if(!_events.TryRetireActive(state.Source.CopyCommit())) return false;
                state.EventRetired=true;
            }
            state.Current=Phase.Retired; state.ConfirmPending=true; state.Next=_clock(); state.Retry=0;
            return true;
        }
    }

    internal bool TryClaimIncoming(string userId,out IncomingLease? lease)
    {
        lease=null; lock(_gate)
        {
            if(!_byUser.TryGetValue(userId,out State? state) || state.Current!=Phase.Retired || state.ConfirmPending || state.LeaseClaimed || !state.EventRetired || state.PlacementProof?.IsCurrent!=true) return false;
            state.LeaseClaimed=true; state.Current=Phase.Registering; lease=new IncomingLease(this,state); return true;
        }
    }

    internal bool TryClaimAnyIncoming(out IncomingLease? lease)
    {
        lease=null;
        lock(_gate)
        {
            State? state=_byUser.Values.FirstOrDefault(value=>value.Current==Phase.Retired && !value.ConfirmPending && !value.LeaseClaimed && value.EventRetired && value.PlacementProof?.IsCurrent==true);
            if(state is null) return false;
            state.LeaseClaimed=true; state.Current=Phase.Registering; lease=new IncomingLease(this,state); return true;
        }
    }

    internal bool OnNormalRetirementApplied(ZoneNormalRetirementApplied2Packet applied,GatewayNormalReplacementZoneAuthority authority)
    {
        if(!ZoneSourceRetirePacketValidation.IsValid(applied)) return false;
        IDisposable? proof=null;
        lock(_gate)
        {
            if(!Current(applied.UserId,applied.RetirementId,out State state) || !SameAuthority(state.Authority,authority) || state.Receipt is null ||
                !Matches(state.Receipt,applied)) return false;
            state.Applied=true; state.ConfirmPending=false;
            if(state.Current==Phase.Registered && !state.LeaseClaimed)
            { _byUser.Remove(state.Source.UserId); proof=state.PlacementProof; }
        }
        proof?.Dispose(); return true;
    }

    private bool MarkQueued(string userId,Guid token,object sessionReference)
    {
        if(sessionReference is null) return false;
        lock(_gate)
        {
            if(!_byUser.TryGetValue(userId,out State? state) || state.Token!=token || state.Current!=Phase.Registering || !state.LeaseClaimed) return false;
            state.QueuedSessionReference=sessionReference; return true;
        }
    }

    private bool Complete(string userId,Guid token,bool started,object? registeredSessionReference)
    {
        IDisposable? proof=null;
        lock(_gate)
        {
            if(!_byUser.TryGetValue(userId,out State? state) || state.Token!=token || state.Current!=Phase.Registering) return false;
            state.LeaseClaimed=false;
            // Client transport loss cannot undo an already durable old-source retirement. Keep the frozen
            // new-auth identity re-authenticatable, but never let a different auth bypass this entry.
            if(!started) { state.QueuedSessionReference=null; state.Current=Phase.Retired; return false; }
            // Keep the bounded retired proof until the Zone has applied its confirmation. The pending entry
            // also prevents a second fresh AuthSession from bypassing this handoff.
            if(registeredSessionReference is null || !ReferenceEquals(state.QueuedSessionReference,registeredSessionReference)) return false;
            state.QueuedSessionReference=null; state.Current=Phase.Registered;
            if(state.Applied) { _byUser.Remove(userId); proof=state.PlacementProof; }
        }
        proof?.Dispose();
        return true;
    }

    private bool Current(string user,string retirement,out State state) => _byUser.TryGetValue(user,out state!) && state.RetirementId==retirement;
    private long Schedule(State state) { int e=Math.Min(state.Retry,5); long d=Math.Min((Stopwatch.Frequency/10L)<<e,Stopwatch.Frequency*2L); state.Retry=Math.Min(e+1,5); long n=_clock(); return n>long.MaxValue-d?long.MaxValue:n+d; }
    private static bool Valid(GatewayZoneEventRuntime.ActiveAdmissionSnapshot s,GatewayNormalReplacementZoneAuthority a,Incoming i) =>
        ZoneEventTransportPacketValidation.IsValid(s.CopyCommit()) && a is not null && a.ZoneManagerId==s.ZoneId && a.ZoneName==s.ZoneName && a.ZoneGeneration==s.ZoneGeneration && ReferenceEquals(a.Peer,s.ZonePeer) &&
        i is not null && i.Auth.UserId==s.UserId && i.Peer is not null && Guid.TryParseExact(i.Auth.AuthSessionId,"D",out _);
    private static bool SameSource(GatewayZoneEventRuntime.ActiveAdmissionSnapshot a,GatewayZoneEventRuntime.ActiveAdmissionSnapshot b) => a.CopyCommit().EqualsTuple(b.CopyCommit());
    private static bool SameAuthority(GatewayNormalReplacementZoneAuthority a,GatewayNormalReplacementZoneAuthority b) => a.ZoneManagerId==b.ZoneManagerId && a.ZoneName==b.ZoneName && a.ZoneGeneration==b.ZoneGeneration && ReferenceEquals(a.Peer,b.Peer);
    private static RemoteProgressConsumer Consumer(GatewayZoneEventRuntime.ActiveAdmissionSnapshot s) => new(s.UserId,s.AuthSessionId,s.SessionEpoch,s.ConsumerEpoch,s.ConsumerClaimId,s.GatewayInstanceId,s.RoutingOwnerFencingToken);
    private static ZoneSourceRetire2Packet SourceRetire(State s) => new() { SessionId=s.Source.SessionId,UserId=s.Source.UserId,AuthSessionId=s.Source.AuthSessionId,SessionEpoch=s.Source.SessionEpoch,ConsumerEpoch=s.Source.ConsumerEpoch,ConsumerClaimId=s.Source.ConsumerClaimId,GatewayInstanceId=s.Source.GatewayInstanceId,RoutingOwnerFencingToken=s.Source.RoutingOwnerFencingToken,PlacementId=s.Source.PlacementId,ZoneId=s.Source.ZoneId,ZoneName=s.Source.ZoneName,ZoneGeneration=s.Source.ZoneGeneration,AdmissionAttemptId=s.Source.AdmissionAttemptId,AdmissionPurpose=s.Source.AdmissionPurpose,TransferId=s.Source.TransferId,RetirementId=s.RetirementId,RetirementReason="Close",FinalEventSequence=s.FinalSequence };
    private static ZoneSourceRetireConfirm2Packet Confirm(ZoneSourceRetireReceipt2Packet r) => new() { SessionId=r.SessionId,UserId=r.UserId,AuthSessionId=r.AuthSessionId,SessionEpoch=r.SessionEpoch,ConsumerEpoch=r.ConsumerEpoch,ConsumerClaimId=r.ConsumerClaimId,GatewayInstanceId=r.GatewayInstanceId,RoutingOwnerFencingToken=r.RoutingOwnerFencingToken,PlacementId=r.PlacementId,ZoneId=r.ZoneId,ZoneName=r.ZoneName,ZoneGeneration=r.ZoneGeneration,AdmissionAttemptId=r.AdmissionAttemptId,AdmissionPurpose=r.AdmissionPurpose,TransferId=r.TransferId,RetirementId=r.RetirementId,RetirementReason=r.RetirementReason,FinalEventSequence=r.FinalEventSequence,ReceiptId=r.ReceiptId };
    private static bool Matches(ZoneSourceRetire2Packet q,ZoneSourceRetireReceipt2Packet r) => q.SessionId==r.SessionId && q.UserId==r.UserId && q.AuthSessionId==r.AuthSessionId && q.SessionEpoch==r.SessionEpoch && q.ConsumerEpoch==r.ConsumerEpoch && q.ConsumerClaimId==r.ConsumerClaimId && q.GatewayInstanceId==r.GatewayInstanceId && q.RoutingOwnerFencingToken==r.RoutingOwnerFencingToken && q.PlacementId==r.PlacementId && q.ZoneId==r.ZoneId && q.ZoneName==r.ZoneName && q.ZoneGeneration==r.ZoneGeneration && q.AdmissionAttemptId==r.AdmissionAttemptId && q.AdmissionPurpose==r.AdmissionPurpose && q.TransferId==r.TransferId && q.RetirementId==r.RetirementId && q.RetirementReason==r.RetirementReason && q.FinalEventSequence==r.FinalEventSequence;
    private static bool Matches(ZoneSourceRetireReceipt2Packet r,ZoneNormalRetirementApplied2Packet a) => r.ProtocolVersion==a.ProtocolVersion && r.SessionId==a.SessionId && r.UserId==a.UserId && r.AuthSessionId==a.AuthSessionId && r.SessionEpoch==a.SessionEpoch && r.ConsumerEpoch==a.ConsumerEpoch && r.ConsumerClaimId==a.ConsumerClaimId && r.GatewayInstanceId==a.GatewayInstanceId && r.RoutingOwnerFencingToken==a.RoutingOwnerFencingToken && r.PlacementId==a.PlacementId && r.ZoneId==a.ZoneId && r.ZoneName==a.ZoneName && r.ZoneGeneration==a.ZoneGeneration && r.AdmissionAttemptId==a.AdmissionAttemptId && r.AdmissionPurpose==a.AdmissionPurpose && r.TransferId==a.TransferId && r.RetirementId==a.RetirementId && r.RetirementReason==a.RetirementReason && r.FinalEventSequence==a.FinalEventSequence && r.ReceiptId==a.SourceRetireReceiptId;
    private static bool SameReceipt(ZoneSourceRetireReceipt2Packet a,ZoneSourceRetireReceipt2Packet b) => a.ReceiptId==b.ReceiptId && Matches(new ZoneSourceRetire2Packet { SessionId=a.SessionId,UserId=a.UserId,AuthSessionId=a.AuthSessionId,SessionEpoch=a.SessionEpoch,ConsumerEpoch=a.ConsumerEpoch,ConsumerClaimId=a.ConsumerClaimId,GatewayInstanceId=a.GatewayInstanceId,RoutingOwnerFencingToken=a.RoutingOwnerFencingToken,PlacementId=a.PlacementId,ZoneId=a.ZoneId,ZoneName=a.ZoneName,ZoneGeneration=a.ZoneGeneration,AdmissionAttemptId=a.AdmissionAttemptId,AdmissionPurpose=a.AdmissionPurpose,TransferId=a.TransferId,RetirementId=a.RetirementId,RetirementReason=a.RetirementReason,FinalEventSequence=a.FinalEventSequence },b);
    private static ZoneSourceRetireReceipt2Packet Copy(ZoneSourceRetireReceipt2Packet r) => new() { SessionId=r.SessionId,UserId=r.UserId,AuthSessionId=r.AuthSessionId,SessionEpoch=r.SessionEpoch,ConsumerEpoch=r.ConsumerEpoch,ConsumerClaimId=r.ConsumerClaimId,GatewayInstanceId=r.GatewayInstanceId,RoutingOwnerFencingToken=r.RoutingOwnerFencingToken,PlacementId=r.PlacementId,ZoneId=r.ZoneId,ZoneName=r.ZoneName,ZoneGeneration=r.ZoneGeneration,AdmissionAttemptId=r.AdmissionAttemptId,AdmissionPurpose=r.AdmissionPurpose,TransferId=r.TransferId,RetirementId=r.RetirementId,RetirementReason=r.RetirementReason,FinalEventSequence=r.FinalEventSequence,ReceiptId=r.ReceiptId };
    public void Dispose() { if(Interlocked.Exchange(ref _disposed,1)!=0)return; List<IDisposable> proofs; lock(_gate){proofs=_byUser.Values.Select(x=>x.PlacementProof).OfType<IDisposable>().ToList();_byUser.Clear();} foreach(IDisposable proof in proofs)proof.Dispose(); }
}
