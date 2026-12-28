using Seamless.LifecycleRecovery;
using Seamless.ZoneTransfer;
using LiteNetLib.Utils;
using System;
using System.IO;
using System.Threading;
using Seamless.ZoneProgress;

var root=args[0];
const string guid="01234567-89ab-4cde-8123-0123456789ab";
const string zone="11111111111141118111111111111111";
if(args.Length>1 && args[1]=="recovery-hello"){
    var proc=new NetPacketProcessor();
    ZoneLifecycleRecoveryBootstrapHello2Packet hello=null;
    proc.SubscribeReusable<ZoneLifecycleRecoveryBootstrapHello2Packet>(packet=>hello=packet);
    var bytes=File.ReadAllBytes(Path.Combine(root,"hello.bin"));
    proc.ReadAllPackets(new NetDataReader(bytes));
    if(hello==null || !LifecycleRecoveryWireRequestDigest.TryCompute(hello,LifecycleRecoveryWirePacketKind.BootstrapHello,
        ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes,out var digest) ||
        File.ReadAllText(Path.Combine(root,"digest")).Trim()!=digest ||
        !ZoneLifecycleAuthorityCodec.TryDecode(Convert.FromBase64String(hello.CurrentAuthorityBase64),out var record) ||
        record.Phase!=ZoneLifecycleAuthorityPhase.ReadyAuthorized || record.Outbox.FinalSequence!=hello.OutboxFinalSequence ||
        record.OriginalC2.ZoneId!=hello.ZoneId || record.OriginalC2.ZoneGeneration!=hello.ZoneGeneration)
        throw new Exception("BootstrapHello evidence differs");
    Console.WriteLine("C# decoded the native BootstrapHello and matched its request digest and checkpoint");
    return;
}
if(args.Length>1 && args[1]=="retire-proof"){
    var files=Directory.GetFiles(root,"*.lifecycle");
    if(files.Length!=1 || ZoneLifecycleAuthoritySidecar.ProbeExisting(root,files[0],out var probe)!=ZoneLifecycleAuthorityLoad.Valid ||
       !ZoneLifecycleAuthorityCodec.TryDecode(probe.Checkpoint.PreviousBytes,out var previous) ||
       previous.Phase!=ZoneLifecycleAuthorityPhase.ReceiptReady || probe.Current.Phase!=ZoneLifecycleAuthorityPhase.Confirmed ||
       probe.Current.Receipt.ReceiptId!=previous.Receipt.ReceiptId || previous.Receipt.ReceiptId!=File.ReadAllText(Path.Combine(root,"receipt")).Trim())
        throw new Exception("retirement checkpoint and external receipt differ");
    foreach(var record in new[]{previous,probe.Current}){
        var r=record.Receipt;
        var normalized=new ZoneLifecycleRetirementReceipt(r.OperationId,r.Reason,r.FinalSequence,guid);
        var canonical=new ZoneLifecycleAuthorityRecord(record.Generation,record.Role,record.Phase,record.PermitPhase,record.OperationIntent,
            record.RecoveryAction,record.OriginalC2,record.OriginalLease,record.Outbox,record.Correlations,normalized,record.LatestPermit,record.Handoff);
        Console.WriteLine(Convert.ToHexString(ZoneLifecycleAuthorityCodec.Encode(canonical)));
    }
    return;
}
static T CopyFields<T>(object source) where T:new(){
    var target=new T();
    foreach(var property in source.GetType().GetProperties())
        typeof(T).GetProperty(property.Name)?.SetValue(target,property.GetValue(source));
    return target;
}
var join=new ClientJoin2Packet { ProtocolVersion=2,SessionId="session",UserId="user",AuthSessionId=guid,ConsumerClaimId=guid,
    PlacementId=guid,AdmissionAttemptId=guid,SessionEpoch=3,ConsumerEpoch=4,GatewayInstanceId="gateway",RoutingOwnerFencingToken=5,
    ZoneId=zone,ZoneName="trial",ZoneGeneration=1,AdmissionPurpose="Initial",TransferId="" };
var committed=new ZoneAdmissionCommitted2Packet();
foreach(var property in typeof(ZoneAdmissionCommitted2Packet).GetProperties())
    property.SetValue(committed,typeof(ClientJoin2Packet).GetProperty(property.Name).GetValue(join));
var runtime=new ZonePlacementOutboxRuntime(new Provider(),2,2,32768);
var host=new ZoneOutboxRuntimeHost(runtime,new ZoneOutboxLifecycleRegistry(2));
var coord=new ZoneOutboxAdmissionCoordinator(host,new ZoneOutboxStorageLocator(root),
    new ZoneOutboxLimits(2,32768,TimeSpan.FromTicks(100),65536),2,()=>new DateTime(100,DateTimeKind.Utc));
void Drain(Func<bool> done) {
    var limit=DateTime.UtcNow.AddSeconds(15);
    while(DateTime.UtcNow<limit){host.DrainCompletions();if(done())return;Thread.Sleep(1);}
    throw new TimeoutException();
}
if(!coord.TryBeginInitialJoin(join,zone,1)) throw new Exception("begin");
ZoneInitialAdmissionResult2Packet ready=null;
Drain(()=>coord.TryDequeueResult(out ready));
Console.WriteLine(ready.Outcome);
var peer=new ZoneOutboxTrustedConnectionContext(new object(),(_,_)=>true);
if(!coord.TryMarkReadyPublished(ready)||!coord.TryCommitActive(committed,peer,out _))throw new Exception("commit");
ZoneAdmissionActivationReady activation=null;
Drain(()=>coord.TryDequeueActivation(out activation));
if(!coord.TryCompleteGameplayActivation(join,out var receipt))throw new Exception("activation");
Console.WriteLine(receipt.AdmissionAttemptId);
Console.WriteLine(coord.TryCommitActive(committed,peer,out var replay)&&replay.AdmissionAttemptId==receipt.AdmissionAttemptId ? "duplicate":"no duplicate");
if(args.Length>1 && (args[1]=="close" || args[1]=="retire")){
    var close=new ZoneNormalCloseCoordinator(host,2);
    host.AttachNormalClose(close);
    var begin=new ZoneNormalCloseBegin2Packet {RetirementId="00000000-0000-4000-8000-000000000022"};
    foreach(var property in typeof(ZoneAdmissionCommitted2Packet).GetProperties())
        typeof(ZoneNormalCloseBegin2Packet).GetProperty(property.Name).SetValue(begin,property.GetValue(committed));
    if(!close.TryBegin(begin,peer,out var early)||early!=null)throw new Exception("close begin");
    ZoneNormalCloseReady2Packet readyClose=null;
    Drain(()=>close.TryDequeueNewReady(out readyClose));
    if(readyClose.FinalEventSequence!=0 || !close.TryBegin(begin,peer,out var dup)||dup==null)throw new Exception("close replay");
    Console.WriteLine($"CloseReady {readyClose.RetirementId} {readyClose.FinalEventSequence}");
    if(args[1]=="retire"){
        var gather=new ZoneGatherPermitRegistry(host,2);host.AttachGatherPermits(gather);
        var source=new ZoneSourceRetirementCoordinator(host,2);host.AttachSourceRetirement(source);
        var retiring=CopyFields<ZoneSourceRetire2Packet>(readyClose);retiring.RetirementReason="Close";
        if(!source.TryRequest(retiring,peer,out var earlyReceipt)||earlyReceipt!=null||!close.NotifySourceRetirementAccepted(retiring))throw new Exception("request");
        ZoneSourceRetireLocalLeaveClaim claim=null;
        Drain(()=>host.TryClaimSourceRetired(out claim));
        if(!claim.RequiresLocalLeave || !source.TryAbortLocalRetirement(claim) || !host.TryClaimSourceRetired(out claim) ||
           source.TryCompleteLocalRetirement(claim,out earlyReceipt) || earlyReceipt!=null)throw new Exception("local leave");
        Drain(()=>host.TryClaimSourceRetired(out claim));
        if(claim.RequiresLocalLeave || !source.TryCompleteLocalRetirement(claim,out var delivered) ||
           !source.TryRequest(retiring,peer,out earlyReceipt) || earlyReceipt.ReceiptId!=delivered.ReceiptId)throw new Exception("receipt replay");
        var confirm=CopyFields<ZoneSourceRetireConfirm2Packet>(delivered);
        if(source.TryApplyNormalRetirement(confirm,peer,out _))throw new Exception("early applied");
        ZoneNormalRetirementApplied2Packet applied=null;
        Drain(()=>source.TryApplyNormalRetirement(confirm,peer,out applied));
        if(applied.SourceRetireReceiptId!=delivered.ReceiptId || !source.TryAuthorizeNormalRetirementApplied(applied,peer) ||
           !source.CompleteNormalRetirementAppliedReceipt(CopyFields<ZoneNormalRetirementAppliedReceipt2Packet>(applied),peer) ||
           source.ObligationCountForTests!=0)throw new Exception("applied receipt");
        File.WriteAllText(Path.Combine(root,"receipt"),delivered.ReceiptId);
    }
}
if(args.Length>1 && args[1]=="gather"){
    var gather=new ZoneGatherPermitRegistry(host,2); host.AttachGatherPermits(gather);
    var request=new ZoneGatherPermitRequest2Packet {PermitId="00000000-0000-4000-8000-000000000033",CommandEpoch=1,Sequence=1,
        Operation="Gather",CommandInputHash=new string('A',64),FrozenRequestByteCount=32768,NodeId="node",TransferGeneration=1};
    foreach(var property in typeof(ZoneAdmissionCommitted2Packet).GetProperties())
        typeof(ZoneGatherPermitRequest2Packet).GetProperty(property.Name).SetValue(request,property.GetValue(committed));
    var release=new ZoneGatherPermitRelease2Packet();
    foreach(var property in release.GetType().GetProperties())property.SetValue(release,request.GetType().GetProperty(property.Name).GetValue(request));
    if(!gather.TryRequest(request,peer,out var early)||early!=null)throw new Exception("gather begin");
    Drain(()=>gather.PendingOutboundCountForDrain!=0);
    if(!gather.TryDequeueOutbound(out var grant,out var finish)||grant is not ZoneGatherPermitGrant2Packet)throw new Exception("no grant");
    finish(false);
    if(gather.PendingOutboundCountForDrain!=1||!gather.TryDequeueOutbound(out _,out finish))throw new Exception("no resend");
    finish(true);
    if(!gather.TryRequest(request,peer,out var replayGrant)||replayGrant==null)throw new Exception("no duplicate");
    if(!gather.TryRelease(release,peer,out var receipt2)||receipt2!=null)throw new Exception("release");
    Drain(()=>gather.PendingOutboundCountForDrain!=0);
    if(!gather.TryDequeueOutbound(out var reply,out finish)||reply is not ZoneGatherPermitReleaseReceipt2Packet)throw new Exception("no receipt");
    finish(true);
    if(gather.ActiveCountForTests!=0 || !gather.TryRelease(release,peer,out receipt2) || receipt2==null ||
       gather.TryRequest(request,peer,out _))throw new Exception("release replay");
    Console.WriteLine("Gather grant, failed send, resend, release, duplicate receipt");
}
if(args.Length>1 && (args[1]=="switch" || args[1]=="switch-visit")){
    string Id(int n)=>"00000000-0000-0000-0000-"+n.ToString("D12");
    var key=System.Text.Encoding.ASCII.GetBytes(new string('k',32));
    var source=new ZoneTransferAdmissionTuple(2,join.SessionId,join.UserId,join.AuthSessionId,join.SessionEpoch,
        join.ConsumerEpoch,join.ConsumerClaimId,join.GatewayInstanceId,join.RoutingOwnerFencingToken,join.PlacementId,join.ZoneId,
        join.ZoneName,join.ZoneGeneration,join.AdmissionAttemptId,join.AdmissionPurpose,join.TransferId);
    var dest=new ZoneTransferAdmissionTuple(2,join.SessionId,join.UserId,join.AuthSessionId,join.SessionEpoch,
        join.ConsumerEpoch,join.ConsumerClaimId,join.GatewayInstanceId,join.RoutingOwnerFencingToken,Id(80),Id(81),"destination",6,Id(82),"Transfer",Id(71));
    var payload=new ZoneTransferSkillHandoffPayload(Id(70),Id(71),source,dest,Array.Empty<ZoneTransferSkillCooldown>());
    var identity=new ZoneTransferOrchestrationIdentity(Id(70),Id(71),payload.PayloadHash(),source,dest);
    var begin=new ZoneTransferDrainBegin2Packet{RetirementId=Id(90),HandoffPayloadBase64=payload.EncodeBase64(),HandoffMac=ZoneTransferHandoffSecret.Sign(payload,key)};
    ZoneTransferOrchestrationCanonical.Populate(begin,identity);
    begin.Mac=ZoneTransferOrchestrationCanonical.Sign(begin,key);
    bool visited=args[1]=="switch-visit";
    if(visited){
        ZoneProgressEvent ev=null;
        if(!runtime.TrySubmitEvent(join.PlacementId,ZoneEventDraft.ZoneVisited(Id(71)),new DateTime(100,DateTimeKind.Utc),c=>ev=c.Event))throw new Exception("event refused");
        Drain(()=>ev!=null);
        bool acked=false;
        if(!runtime.TryAcknowledgeTerminal(join.PlacementId,ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(ev,true,"NoChange",ev.EventId),
            c=>acked=c.Kind==ZonePlacementOutboxCompletionKind.TerminalAcknowledged))throw new Exception("ack refused");
        Drain(()=>acked);
        if(ev.EventId!=Id(71))throw new Exception("visit ID changed");
    }
    var drain=new ZoneTransferDrainCoordinator(host,key,2);
    if(!drain.TryBegin(begin,peer))throw new Exception("source rejected");
    object packet=null;
    Drain(()=>drain.TryDequeue(out packet));
    if(packet is not ZoneTransferDrainReady2Packet accepted || accepted.FinalEventSequence!=(visited?1:0) || !drain.TryAuthorizeControl(accepted,peer))
        throw new Exception("wrong ready");
    var processor=new NetPacketProcessor();
    processor.SubscribeReusable<ZoneTransferDrainReady2Packet>(_=>{});
    var writer=new NetDataWriter();
    processor.Write(writer,accepted);
    File.WriteAllBytes(Path.Combine(root,"ready.bin"),writer.CopyData());
}
runtime.RequestShutdown();Drain(()=>runtime.ShutdownReady);runtime.CompleteShutdown();

sealed class Provider:IZoneOutboxOwnershipLeaseProvider {
    public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode)=>new Lease(identity,mode);
}
sealed class Lease(ZoneOutboxIdentity identity,ZoneOutboxOwnershipMode mode):IZoneOutboxOwnershipLease {
    public ZoneOutboxIdentity Identity=>identity;
    public ZoneOutboxOwnershipMode Mode=>mode;
    public long FencingToken=>7;
    public bool IsCurrent=>true;
    public void Dispose(){}
}
