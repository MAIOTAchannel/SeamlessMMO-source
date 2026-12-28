using System.Collections.Concurrent;
using Seamless.Progression;
using Seamless.ZoneTransfer;

namespace GatewayServer;

internal enum GatewayTransferPlacementPhase
{
    PrepareInFlight, PrepareRetry, Prepared, DrainBegun, DrainReady, SwitchInFlight, SwitchRetry,
    Switched, Activated, ReadyToRetire, CancelInFlight, CancelRetry, RecoveryRequired, Aborted
}

internal sealed record GatewayTransferPlacementCompletion(string TransferId, string Operation, string Outcome);

/// <summary>Owns the dedicated Prepared destination and the one immutable Switch request.</summary>
internal sealed class GatewayTransferPlacementCoordinator : IDisposable
{
    private sealed class Entry
    {
        internal required ZoneTransferOrchestrationIdentity Identity;
        internal required RemoteProgressConsumer Consumer;
        internal required ZonePlacementRequest Prepare;
        internal GatewayTransferPlacementPhase Phase;
        internal bool DestinationReady;
        internal bool HandoffAcknowledged;
        internal bool VisitDurable;
        internal bool DestinationActivated;
        internal long FinalEventSequence = -1;
        internal ZonePlacementSwitchRequest? Switch;
        internal string SwitchInputHash = string.Empty;
        internal string ActivationReceiptId = string.Empty;
        internal int Generation;
        internal bool CompletionQueued;
        internal Guid VisitProofToken;
        internal bool HandoffBound;
    }

    private readonly IRemoteZonePlacementTransport _transport;
    private readonly int _maximumPerZone;
    private readonly int _maximumEntries;
    private readonly byte[] _key;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<GatewayTransferPlacementCompletion> _completions = new();
    private readonly object _gate = new();
    private int _disposed;

    internal GatewayTransferPlacementCoordinator(IRemoteZonePlacementTransport transport, byte[] key, int maximumPerZone, int maximumZones=1)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (key is null || key.Length != 32) throw new ArgumentException("A 32-byte handoff key is required.", nameof(key));
        if (maximumPerZone is < 1 or > 32768 || maximumZones is < 1 or > 32768) throw new ArgumentOutOfRangeException(nameof(maximumPerZone));
        _key = (byte[])key.Clone(); _maximumPerZone=maximumPerZone;_maximumEntries=checked(maximumPerZone*maximumZones);
    }

    internal int Count { get { lock (_gate) return _entries.Count; } }

    internal bool TryBegin(ZoneTransferOrchestrationIdentity identity, RemoteProgressConsumer consumer, CancellationToken cancellationToken)
    {
        if (!ZoneTransferOrchestrationCanonical.IsValidIdentity(identity)) return false;
        return TryBeginCore(identity,consumer,true,cancellationToken);
    }

    internal bool TryBeginPreparation(ZoneTransferAdmissionTuple source,ZoneTransferAdmissionTuple destination,string transferId,string handoffId,RemoteProgressConsumer consumer,CancellationToken cancellationToken)
    {
        var placeholder=new ZoneTransferOrchestrationIdentity(handoffId,transferId,new string('0',64),source,destination);
        if(!ZoneTransferOrchestrationCanonical.IsValidIdentity(placeholder))return false;
        return TryBeginCore(placeholder,consumer,false,cancellationToken);
    }

    private bool TryBeginCore(ZoneTransferOrchestrationIdentity identity,RemoteProgressConsumer consumer,bool handoffBound,CancellationToken cancellationToken)
    {
        if (!SameConsumer(identity.Source, consumer) || !SameConsumer(identity.Destination, consumer)) return false;
        Entry entry;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (_entries.TryGetValue(identity.TransferId, out entry!)) return entry.Identity.Equals(identity) && entry.HandoffBound==handoffBound && SameConsumer(entry.Consumer, consumer);
            if (_entries.Count >= _maximumEntries || _entries.Values.Count(x=>x.Identity.Destination.ZoneId==identity.Destination.ZoneId)>=_maximumPerZone) return false;
            entry = new Entry { Identity=identity.Copy(), Consumer=consumer, Prepare=Placement(identity.Destination), Phase=GatewayTransferPlacementPhase.PrepareInFlight, Generation=1,HandoffBound=handoffBound };
            _entries.Add(identity.TransferId, entry);
        }
        _ = RunPrepareAsync(entry, entry.Generation, cancellationToken); return true;
    }

    internal bool TryBindHandoff(ZoneTransferSkillHandoffPayload payload)
    {
        if(payload==null||!payload.IsValid(out _))return false;lock(_gate)
        {
            if(!TryEntry(payload.TransferId,out Entry e)||e.HandoffBound||e.Identity.HandoffId!=payload.HandoffId||!e.Identity.Source.Equals(payload.Source)||!e.Identity.Destination.Equals(payload.Destination)||e.Phase is not (GatewayTransferPlacementPhase.PrepareInFlight or GatewayTransferPlacementPhase.Prepared))return false;
            e.Identity=new ZoneTransferOrchestrationIdentity(payload.HandoffId,payload.TransferId,payload.PayloadHash(),payload.Source,payload.Destination);e.HandoffBound=true;return true;
        }
    }

    internal bool TryRetry(string transferId, RemoteProgressConsumer consumer, CancellationToken cancellationToken)
    {
        Entry entry; string operation; int generation;
        lock (_gate)
        {
            if (!_entries.TryGetValue(transferId, out entry!) || !SameConsumer(entry.Consumer, consumer) || entry.CompletionQueued) return false;
            if (entry.Phase == GatewayTransferPlacementPhase.PrepareRetry) { entry.Phase=GatewayTransferPlacementPhase.PrepareInFlight; operation="Prepare"; }
            else if (entry.Phase == GatewayTransferPlacementPhase.SwitchRetry && entry.Switch != null) { entry.Phase=GatewayTransferPlacementPhase.SwitchInFlight; operation="Switch"; }
            else if (entry.Phase == GatewayTransferPlacementPhase.CancelRetry) { entry.Phase=GatewayTransferPlacementPhase.CancelInFlight; operation="Cancel"; }
            else return false;
            generation=++entry.Generation;
        }
        if(operation=="Prepare") _=RunPrepareAsync(entry,generation,cancellationToken); else if(operation=="Switch") _=RunSwitchAsync(entry,generation,cancellationToken); else _=RunCancelAsync(entry,generation,cancellationToken); return true;
    }

    internal bool TryMarkDestinationReady(string transferId, ZoneTransferAdmissionTuple destination)
    {
        lock (_gate)
        {
            if (!TryEntry(transferId,out Entry e) || !e.HandoffBound || !e.Identity.Destination.Equals(destination) || e.Phase is not (GatewayTransferPlacementPhase.Prepared or GatewayTransferPlacementPhase.DrainBegun)) return false;
            e.DestinationReady=true; return true;
        }
    }

    internal bool TryMarkHandoffAcknowledged(string transferId, string handoffId, string payloadHash)
    {
        lock (_gate)
        {
            if(!TryEntry(transferId,out Entry e)||e.Identity.HandoffId!=handoffId||e.Identity.HandoffPayloadHash!=payloadHash||e.Phase is not (GatewayTransferPlacementPhase.Prepared or GatewayTransferPlacementPhase.DrainBegun))return false;
            e.HandoffAcknowledged=true;return true;
        }
    }

    internal bool TryCreateDrainBegin(string transferId,string retirementId,string handoffPayloadBase64,string handoffMac,
        out ZoneTransferDrainBegin2Packet packet)
    {
        packet=null!; lock(_gate)
        {
            if(!TryEntry(transferId,out Entry e)||!e.DestinationReady||!e.HandoffAcknowledged||e.Phase!=GatewayTransferPlacementPhase.Prepared)return false;
            var candidate=new ZoneTransferDrainBegin2Packet{RetirementId=retirementId,HandoffPayloadBase64=handoffPayloadBase64,HandoffMac=handoffMac};
            ZoneTransferOrchestrationCanonical.Populate(candidate,e.Identity);
            try{candidate.Mac=ZoneTransferOrchestrationCanonical.Sign(candidate,_key);}
            catch(InvalidOperationException){return false;}
            packet=candidate;e.Phase=GatewayTransferPlacementPhase.DrainBegun;return true;
        }
    }

    internal bool TryAcceptDrainReady(ZoneTransferDrainReady2Packet packet)
    {
        if(!ZoneTransferOrchestrationCanonical.Verify(packet,_key)||!ZoneTransferOrchestrationCanonical.TryReadIdentity(packet,out ZoneTransferOrchestrationIdentity identity))return false;
        lock(_gate)
        {
            if(!TryEntry(identity.TransferId,out Entry e)||!e.Identity.Equals(identity)||e.Phase!=GatewayTransferPlacementPhase.DrainBegun)return false;
            e.FinalEventSequence=packet.FinalEventSequence;e.Phase=GatewayTransferPlacementPhase.DrainReady;return true;
        }
    }

    internal bool TryBeginSwitch(string transferId, RemoteProgressConsumer currentConsumer, CancellationToken cancellationToken, out string switchInputHash)
    {
        switchInputHash=string.Empty;Entry entry;int generation;
        lock(_gate)
        {
            if(!TryEntry(transferId,out entry!)||entry.Phase!=GatewayTransferPlacementPhase.DrainReady||!SameConsumer(entry.Consumer,currentConsumer))return false;
            entry.Switch=new ZonePlacementSwitchRequest{Source=Placement(entry.Identity.Source),Destination=Placement(entry.Identity.Destination),SourceFinalSequence=entry.FinalEventSequence,TransferId=entry.Identity.TransferId,HandoffId=entry.Identity.HandoffId,HandoffPayloadHash=entry.Identity.HandoffPayloadHash};
            entry.Switch=ZonePlacementSwitchCanonical.Copy(entry.Switch);entry.SwitchInputHash=ZonePlacementSwitchCanonical.ComputeSha256(entry.Switch);
            switchInputHash=entry.SwitchInputHash;entry.Phase=GatewayTransferPlacementPhase.SwitchInFlight;generation=++entry.Generation;
        }
        _=RunSwitchAsync(entry,generation,cancellationToken);return true;
    }

    internal bool TryCreateCommit(string transferId,out ZoneTransferCommit2Packet packet)
    {
        packet=null!;lock(_gate)
        {
            if(!TryEntry(transferId,out Entry e)||e.Phase is not (GatewayTransferPlacementPhase.Switched or GatewayTransferPlacementPhase.Activated or GatewayTransferPlacementPhase.ReadyToRetire))return false;
            packet=new ZoneTransferCommit2Packet{FinalEventSequence=e.FinalEventSequence,SwitchInputHash=e.SwitchInputHash};ZoneTransferOrchestrationCanonical.Populate(packet,e.Identity);packet.Mac=ZoneTransferOrchestrationCanonical.Sign(packet,_key);return true;
        }
    }

    internal bool TryAcceptActivated(ZoneTransferActivated2Packet packet)
    {
        if(!ZoneTransferOrchestrationCanonical.Verify(packet,_key)||!ZoneTransferOrchestrationCanonical.TryReadIdentity(packet,out ZoneTransferOrchestrationIdentity identity))return false;
        lock(_gate)
        {
            if(!TryEntry(identity.TransferId,out Entry e)||!e.Identity.Equals(identity)||e.FinalEventSequence!=packet.FinalEventSequence||e.SwitchInputHash!=packet.SwitchInputHash||e.Phase is not (GatewayTransferPlacementPhase.Switched or GatewayTransferPlacementPhase.Activated or GatewayTransferPlacementPhase.ReadyToRetire))return false;
            if(e.DestinationActivated&&e.ActivationReceiptId!=packet.ActivationReceiptId)return false;
            e.DestinationActivated=true;e.ActivationReceiptId=packet.ActivationReceiptId;e.Phase=e.VisitDurable?GatewayTransferPlacementPhase.ReadyToRetire:GatewayTransferPlacementPhase.Activated;return true;
        }
    }

    internal bool TryMintVisitDurableProof(string transferId,GatewayZoneEventRuntime.ValidatedEventCompletion completion,
        out TransferVisitDurableProof proof)
    {
        proof=null!;if(completion==null||!completion.IsCurrent||!ZoneTransferOrchestrationCanonical.LowerSha256(completion.SavedBytesSha256))return false;ProgressServerEventEnvelope envelope=completion.Envelope;
        lock(_gate)
        {
            if(!TryEntry(transferId,out Entry e)||e.Phase is not (GatewayTransferPlacementPhase.Switched or GatewayTransferPlacementPhase.Activated)||e.VisitDurable||!Same(completion.Destination,e.Identity.Destination)||
                envelope.ProtocolVersion!=2||envelope.EventKind!="ZoneVisited"||envelope.EventId!=transferId||envelope.TransferId!=transferId||
                envelope.UserId!=e.Identity.Destination.UserId||envelope.SessionEpoch!=e.Identity.Destination.SessionEpoch||envelope.PlacementId!=e.Identity.Destination.PlacementId||envelope.ZoneId!=e.Identity.Destination.ZoneId)return false;
            e.VisitProofToken=Guid.NewGuid();proof=TransferVisitDurableProof.Mint(this,e.VisitProofToken,e.Identity,completion);return true;
        }
    }

    internal bool TryAcceptVisitDurable(TransferVisitDurableProof proof)
    {if(proof==null)return false;lock(_gate){if(!TryEntry(proof.TransferId,out Entry e)||e.Phase is not (GatewayTransferPlacementPhase.Switched or GatewayTransferPlacementPhase.Activated)||e.VisitDurable||!proof.TryConsume(this,e.VisitProofToken,e.Identity))return false;e.VisitDurable=true;if(e.DestinationActivated)e.Phase=GatewayTransferPlacementPhase.ReadyToRetire;return true;}}

    internal bool TryGetReadyToRetire(string transferId,out ZoneTransferOrchestrationIdentity identity,out long finalEventSequence)
    {identity=null!;finalEventSequence=-1;lock(_gate){if(!TryEntry(transferId,out Entry e)||e.Phase!=GatewayTransferPlacementPhase.ReadyToRetire)return false;identity=e.Identity.Copy();finalEventSequence=e.FinalEventSequence;return true;}}

    internal bool TryAbortBeforeDrain(string transferId,RemoteProgressConsumer consumer,CancellationToken cancellationToken=default)
    {Entry e;int generation;lock(_gate){if(!TryEntry(transferId,out e!)||!SameConsumer(e.Consumer,consumer)||e.CompletionQueued||e.Phase is not (GatewayTransferPlacementPhase.Prepared or GatewayTransferPlacementPhase.PrepareRetry))return false;e.Phase=GatewayTransferPlacementPhase.CancelInFlight;generation=++e.Generation;}_=RunCancelAsync(e,generation,cancellationToken);return true;}
    internal bool TryMarkRecoveryRequired(string transferId){lock(_gate){if(!TryEntry(transferId,out Entry e)||e.Phase==GatewayTransferPlacementPhase.Aborted)return false;e.Phase=GatewayTransferPlacementPhase.RecoveryRequired;return true;}}
    internal bool TryCompleteRetirement(string transferId){lock(_gate){if(!TryEntry(transferId,out Entry e)||e.Phase!=GatewayTransferPlacementPhase.ReadyToRetire)return false;return _entries.Remove(transferId);}}
    internal bool TryGetPhase(string transferId,out GatewayTransferPlacementPhase phase){lock(_gate){if(!TryEntry(transferId,out Entry e)){phase=default;return false;}phase=e.Phase;return true;}}
    internal bool TryDequeue(out GatewayTransferPlacementCompletion completion)
    {if(!_completions.TryDequeue(out completion!))return false;lock(_gate){if(_entries.TryGetValue(completion.TransferId,out Entry? e)&&e.CompletionQueued){e.CompletionQueued=false;if(e.Phase==GatewayTransferPlacementPhase.Aborted)_entries.Remove(completion.TransferId);}}return true;}

    private async Task RunPrepareAsync(Entry entry,int generation,CancellationToken ct){string outcome="Unavailable";try{ZonePlacementResponse r=await _transport.PrepareAsync(entry.Prepare,ct).ConfigureAwait(false);if(ValidResponse(r,entry.Prepare.PlacementId))outcome=r.Outcome;}catch(OperationCanceledException){outcome="Canceled";}catch{ }lock(_gate){if(!Current(entry,generation,GatewayTransferPlacementPhase.PrepareInFlight))return;entry.Phase=outcome=="Ok"?GatewayTransferPlacementPhase.Prepared:outcome is "Busy" or "Unavailable" or "Canceled"?GatewayTransferPlacementPhase.PrepareRetry:GatewayTransferPlacementPhase.Aborted;entry.CompletionQueued=true;}_completions.Enqueue(new GatewayTransferPlacementCompletion(entry.Identity.TransferId,"Prepare",outcome));}
    private async Task RunSwitchAsync(Entry entry,int generation,CancellationToken ct){string outcome="Unavailable";try{ZonePlacementResponse r=await _transport.SwitchAsync(ZonePlacementSwitchCanonical.Copy(entry.Switch!),ct).ConfigureAwait(false);if(ValidResponse(r,entry.Identity.Destination.PlacementId))outcome=r.Outcome;}catch(OperationCanceledException){outcome="Canceled";}catch{ }lock(_gate){if(!Current(entry,generation,GatewayTransferPlacementPhase.SwitchInFlight))return;entry.Phase=outcome=="Ok"?GatewayTransferPlacementPhase.Switched:outcome is "Busy" or "Unavailable" or "Canceled"?GatewayTransferPlacementPhase.SwitchRetry:GatewayTransferPlacementPhase.RecoveryRequired;entry.CompletionQueued=true;}_completions.Enqueue(new GatewayTransferPlacementCompletion(entry.Identity.TransferId,"Switch",outcome));}
    private async Task RunCancelAsync(Entry entry,int generation,CancellationToken ct){string outcome="Unavailable";var r=new PreparedPlacementCancelRequest{ProtocolVersion=entry.Prepare.ProtocolVersion,UserId=entry.Prepare.UserId,SessionEpoch=entry.Prepare.SessionEpoch,AuthSessionId=entry.Prepare.AuthSessionId,ConsumerEpoch=entry.Prepare.ConsumerEpoch,ConsumerClaimId=entry.Prepare.ConsumerClaimId,GatewayInstanceId=entry.Prepare.GatewayInstanceId,RoutingOwnerFencingToken=entry.Prepare.RoutingOwnerFencingToken,PlacementId=entry.Prepare.PlacementId,ZoneId=entry.Prepare.ZoneId};try{ZonePlacementResponse x=await _transport.CancelPreparedAsync(r,ct).ConfigureAwait(false);if(ValidResponse(x,r.PlacementId))outcome=x.Outcome;}catch(OperationCanceledException){outcome="Canceled";}catch{}lock(_gate){if(!Current(entry,generation,GatewayTransferPlacementPhase.CancelInFlight))return;entry.Phase=outcome=="Ok"?GatewayTransferPlacementPhase.Aborted:outcome is "Busy" or "Unavailable" or "Canceled"?GatewayTransferPlacementPhase.CancelRetry:GatewayTransferPlacementPhase.RecoveryRequired;entry.CompletionQueued=true;}_completions.Enqueue(new GatewayTransferPlacementCompletion(entry.Identity.TransferId,"Cancel",outcome));}
    private bool TryEntry(string id,out Entry e)=>_entries.TryGetValue(id??string.Empty,out e!);
    private bool Current(Entry e,int g,GatewayTransferPlacementPhase p)=>Volatile.Read(ref _disposed)==0&&_entries.TryGetValue(e.Identity.TransferId,out Entry? x)&&ReferenceEquals(e,x)&&e.Generation==g&&e.Phase==p;
    private static ZonePlacementRequest Placement(ZoneTransferAdmissionTuple t)=>new(){ProtocolVersion=t.ProtocolVersion,UserId=t.UserId,SessionEpoch=t.SessionEpoch,AuthSessionId=t.AuthSessionId,ConsumerEpoch=t.ConsumerEpoch,ConsumerClaimId=t.ConsumerClaimId,GatewayInstanceId=t.GatewayInstanceId,RoutingOwnerFencingToken=t.RoutingOwnerFencingToken,PlacementId=t.PlacementId,ZoneId=t.ZoneId,ZoneName=t.ZoneName};
    private static bool SameConsumer(ZoneTransferAdmissionTuple t,RemoteProgressConsumer c)=>t.UserId==c.UserId&&t.AuthSessionId==c.AuthSessionId&&t.SessionEpoch==c.SessionEpoch&&t.ConsumerEpoch==c.ConsumerEpoch&&t.ConsumerClaimId==c.ConsumerClaimId&&t.GatewayInstanceId==c.GatewayInstanceId&&t.RoutingOwnerFencingToken==c.RoutingOwnerFencingToken;
    private static bool SameConsumer(RemoteProgressConsumer a,RemoteProgressConsumer b)=>a==b;
    private static bool ValidResponse(ZonePlacementResponse? r,string placement)=>r!=null&&r.PlacementId==placement&&r.Outcome is "Ok" or "Busy" or "Unavailable" or "InvalidInput" or "PlayerNotRegistered" or "SessionExpired" or "ConsumerSuperseded" or "ZoneIdentityMismatch" or "IdempotencyConflict" or "InvalidPlacement" or "ActivePlacementExists" or "FinalSequenceTooLow";
    private static bool Same(GatewayZoneEventRuntime.ActiveAdmissionSnapshot s,ZoneTransferAdmissionTuple t)=>s.SessionId==t.SessionId&&s.UserId==t.UserId&&s.AuthSessionId==t.AuthSessionId&&s.SessionEpoch==t.SessionEpoch&&s.ConsumerEpoch==t.ConsumerEpoch&&s.ConsumerClaimId==t.ConsumerClaimId&&s.GatewayInstanceId==t.GatewayInstanceId&&s.RoutingOwnerFencingToken==t.RoutingOwnerFencingToken&&s.PlacementId==t.PlacementId&&s.ZoneId==t.ZoneId&&s.ZoneName==t.ZoneName&&s.ZoneGeneration==t.ZoneGeneration&&s.AdmissionAttemptId==t.AdmissionAttemptId&&s.AdmissionPurpose==t.AdmissionPurpose&&s.TransferId==t.TransferId;
    public void Dispose(){if(Interlocked.Exchange(ref _disposed,1)!=0)return;lock(_gate)_entries.Clear();}
}

/// <summary>Opaque one-shot proof minted only by validated production event ingress.</summary>
internal sealed class TransferVisitDurableProof
{
    private GatewayTransferPlacementCoordinator? _owner;private readonly Guid _token;private GatewayZoneEventRuntime.ValidatedEventCompletion? _completion;
    private TransferVisitDurableProof(GatewayTransferPlacementCoordinator owner,Guid token,ZoneTransferOrchestrationIdentity identity,GatewayZoneEventRuntime.ValidatedEventCompletion completion){_owner=owner;_token=token;Identity=identity.Copy();_completion=completion;SavedBytesHash=completion.SavedBytesSha256;}
    internal static TransferVisitDurableProof Mint(GatewayTransferPlacementCoordinator owner,Guid token,ZoneTransferOrchestrationIdentity identity,GatewayZoneEventRuntime.ValidatedEventCompletion completion)=>new(owner,token,identity,completion);
    internal ZoneTransferOrchestrationIdentity Identity{get;}internal string TransferId=>Identity.TransferId;internal string SavedBytesHash{get;}
    internal bool IsCurrent=>Volatile.Read(ref _owner)!=null&&Volatile.Read(ref _completion)?.IsCurrent==true;
    internal bool TryConsume(GatewayTransferPlacementCoordinator owner,Guid token,ZoneTransferOrchestrationIdentity identity)
    {
        if(!IsCurrent||token!=_token||!Identity.Equals(identity)||!ReferenceEquals(Interlocked.CompareExchange(ref _owner,null,owner),owner))return false;
        Interlocked.Exchange(ref _completion,null)?.Dispose();return true;
    }
}
