using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using LiteNetLib.Utils;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;

[TestFixture]
public sealed class ZoneTransferDrainCoordinatorTests
{
    private string _directory;
    private ZonePlacementOutboxRuntime _runtime;
    private ZoneOutboxRuntimeHost _host;
    private ZoneOutboxLifecycleRegistry _lifecycle;
    private ZoneLifecycleAuthorityHandle _authority;
    private Provider _provider;
    private ToggleLifecycleFault _lifecycleFault;
    private ZoneTransferDrainCoordinator _drain;
    private ZoneOutboxTrustedConnectionContext _trusted;
    private ClientJoin2Packet _source;
    private readonly byte[] _key = Key();

    [SetUp]
    public void SetUp()
    {
        _directory=Path.Combine(Path.GetTempPath(),"transfer-drain-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(_directory);
        _provider=new Provider();_lifecycleFault=new ToggleLifecycleFault(_provider);_provider.LifecycleFaults=_lifecycleFault;
        _runtime=new ZonePlacementOutboxRuntime(_provider,4,4,16384);_lifecycle=new ZoneOutboxLifecycleRegistry(4);_host=new ZoneOutboxRuntimeHost(_runtime,_lifecycle);
        _host.AttachGatherPermits(new ZoneGatherPermitRegistry(_host,4));
        _host.AttachSourceRetirement(new ZoneSourceRetirementCoordinator(_host,4));
        _trusted=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);_drain=new ZoneTransferDrainCoordinator(_host,_key,2);_source=Join();
        _authority=AddActive(_source);
    }

    [TearDown]
    public void TearDown()
    {
        _host?.Dispose();for(int i=0;i<300&&!_host.ShutdownCompleted;i++){_host.DrainCompletions();Thread.Sleep(2);}if(Directory.Exists(_directory))Directory.Delete(_directory,true);
    }

    [Test]
    public void AppliedPacketRoundTripsThroughUnityProductionSerializer()
    {
        ZoneTransferRetirementApplied2Packet original=new ZoneTransferRetirementApplied2Packet{FinalEventSequence=7,RetirementId=Id(90),SourceRetireReceiptId=Id(91),AppliedId=Id(92)};
        ZoneTransferOrchestrationCanonical.Populate(original,new ZoneTransferOrchestrationIdentity(Id(70),Id(71),new string('a',64),Tuple(_source),Destination(_source,71)));original.Mac=ZoneTransferOrchestrationCanonical.Sign(original,_key);
        ZoneTransferRetirementApplied2Packet received=null;var processor=new NetPacketProcessor();processor.SubscribeReusable<ZoneTransferRetirementApplied2Packet>(packet=>received=packet);
        var writer=new NetDataWriter();processor.Write(writer,original);processor.ReadAllPackets(new NetDataReader(writer.Data,0,writer.Length));
        Assert.That(received,Is.Not.Null);Assert.That(ZoneTransferOrchestrationCanonical.Verify(received,_key),Is.True);Assert.That(received.AppliedId,Is.EqualTo(original.AppliedId));
    }

    [Test]
    public void DrainBeginEvidenceRoundTripsThroughUnityProductionSerializer()
    {
        ZoneTransferDrainBegin2Packet original=Begin(),received=null;var processor=new NetPacketProcessor();processor.SubscribeReusable<ZoneTransferDrainBegin2Packet>(packet=>received=packet);
        var writer=new NetDataWriter();processor.Write(writer,original);processor.ReadAllPackets(new NetDataReader(writer.Data,0,writer.Length));
        Assert.That(received,Is.Not.Null);Assert.That(ZoneTransferOrchestrationCanonical.TryReadDrainBeginEvidence(received,_key,out ZoneTransferOrchestrationIdentity identity,out ZoneTransferSkillHandoffPayload payload),Is.True);
        Assert.That(identity.TransferId,Is.EqualTo(original.TransferId));Assert.That(payload.PayloadHash(),Is.EqualTo(original.HandoffPayloadHash));Assert.That(received.RetirementId,Is.EqualTo(original.RetirementId));
    }

    [Test]
    public void BeginFencesProductionAndReadyRemainsOwnerBoundUntilExactRetirement()
    {
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,_trusted),Is.True);Assert.That(_drain.TryBegin(Copy(begin),_trusted),Is.True);
        WaitUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);
        Assert.That(_runtime.TryReserveEvent(_source.PlacementId,ZoneEventDraft.EnemyKilled("after-fence"),DateTime.UtcNow,out _),Is.False);
        ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        Assert.That(ready.FinalEventSequence,Is.EqualTo(0));Assert.That(ZoneTransferOrchestrationCanonical.Verify(ready,_key),Is.True);Assert.That(_drain.TryAuthorizeControl(ready,_trusted),Is.True);
        ZoneSourceRetire2Packet wrong=Retire(ready);wrong.FinalEventSequence++;Assert.That(_drain.AllowsSwitchRetirement(wrong),Is.False);Assert.That(_drain.Count,Is.EqualTo(1));
        Assert.That(_drain.AllowsSwitchRetirement(Retire(ready)),Is.True);Assert.That(_drain.Complete(ready.TransferId),Is.True);Assert.That(_drain.Count,Is.Zero);
    }

    [Test]
    public void BeginRejectsMissingInvalidOversizedAndConflictingHandoffEvidenceWithoutFencing()
    {
        ZoneTransferDrainBegin2Packet valid=Begin();
        var identityOnly=new ZoneTransferDrainBegin2Packet();ZoneTransferOrchestrationCanonical.CopyIdentity(valid,identityOnly);
        Assert.That(_drain.TryBegin(identityOnly,_trusted),Is.False);
        ZoneTransferDrainBegin2Packet invalidInner=Copy(valid);invalidInner.HandoffMac=new string('0',64);
        Assert.That(_drain.TryBegin(invalidInner,_trusted),Is.False);
        ZoneTransferDrainBegin2Packet oversized=Copy(valid);oversized.HandoffPayloadBase64=new string('A',ZoneTransferSkillHandoffPayload.MaximumEncodedLength+1);
        Assert.That(_drain.TryBegin(oversized,_trusted),Is.False);
        Assert.That(_drain.Count,Is.Zero);
        Assert.That(_runtime.TryReserveEvent(_source.PlacementId,ZoneEventDraft.EnemyKilled("still-open"),DateTime.UtcNow,out ZonePlacementOutboxReservationTicket ticket),Is.True);
        Assert.That(_runtime.TryCancelReservation(ticket),Is.True);

        Assert.That(_drain.TryBegin(valid,_trusted),Is.True);
        ZoneTransferDrainBegin2Packet conflict=Copy(valid);conflict.RetirementId=Id(99);conflict.Mac=ZoneTransferOrchestrationCanonical.Sign(conflict,_key);
        Assert.That(_drain.TryBegin(conflict,_trusted),Is.False);Assert.That(_drain.Count,Is.EqualTo(1));
        valid.RetirementId=Id(98);valid.HandoffPayloadBase64="mutated";valid.HandoffMac=new string('0',64);
        Assert.That(_drain.TryBegin(CopyWithEvidence(Begin()),_trusted),Is.True,"caller mutation cannot alter retained Begin evidence");
    }

    [Test]
    public void TransferFlushesEveryLifecyclePhaseBeforeItsDependentEffectAndReady()
    {
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,_trusted),Is.True);
        WaitUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);
        Assert.That(TryGetStatus(begin),Is.False,"runtime fence waits for the durable DrainIntent completion");
        Assert.That(_authority.Current.OperationIntent,Is.EqualTo(ZoneLifecycleOperationIntent.Switch));
        Assert.That(_authority.Current.Correlations.RetirementId,Is.EqualTo(begin.RetirementId));
        Assert.That(_authority.Current.Correlations.TransferId,Is.EqualTo(begin.TransferId));
        Assert.That(_authority.Current.Handoff.Source,Is.EqualTo(C2(_source)));
        Assert.That(_authority.Current.OriginalC2.TransferId,Is.EqualTo(_source.TransferId));

        _host.DrainCompletions();
        Assert.That(_authority.Current.Phase,Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainIntent));
        _host.DrainCompletions();WaitUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.Draining);
        Assert.That(_runtime.GetState(_source.PlacementId),Is.EqualTo(ZonePlacementOutboxState.Active),"Seal waits for the durable Draining completion");
        _host.DrainCompletions();WaitUntil(()=>_runtime.GetState(_source.PlacementId)==ZonePlacementOutboxState.CloseEligible);
        Assert.That(_authority.Current.Phase,Is.EqualTo(ZoneLifecycleAuthorityPhase.Draining));
        _host.DrainCompletions();WaitUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainReady);
        Assert.That(_drain.TryDequeue(out _),Is.False);
        _host.DrainCompletions();WaitUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.LifecycleIntent);
        Assert.That(_drain.TryDequeue(out _),Is.False,"Ready waits for the LifecycleIntent completion and current-owner recheck");
        _host.DrainCompletions();Assert.That(_drain.TryDequeue(out object value),Is.True);
        Assert.That(value,Is.TypeOf<ZoneTransferDrainReady2Packet>());
    }

    [Test]
    public void SwitchRetirementPersistsReceiptAndConfirmationBeforeStableTransferApplied()
    {
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,_trusted),Is.True);
        ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        ZoneSourceRetire2Packet request=Retire(ready);
        Assert.That(_host.SourceRetirement.TryRequest(request,_trusted,out ZoneSourceRetireReceipt2Packet early),Is.True);
        Assert.That(early,Is.Null);
        ZoneSourceRetireLocalLeaveClaim first=null;DrainUntil(()=>first!=null||_host.TryClaimSourceRetired(out first));
        Assert.That(first.RequiresLocalLeave,Is.True);
        Assert.That(_authority.Current.Phase,Is.EqualTo(ZoneLifecycleAuthorityPhase.RetirementAccepted));
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(first,out early),Is.False);
        ZoneSourceRetireLocalLeaveClaim second=null;
        DrainUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.ReceiptReady&&
            (second!=null||_host.TryClaimSourceRetired(out second)));
        Assert.That(second.RequiresLocalLeave,Is.False);
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(second,out ZoneSourceRetireReceipt2Packet receipt),Is.True);
        ZoneSourceRetireConfirm2Packet confirm=Confirm(request,receipt.ReceiptId);
        Assert.That(_host.SourceRetirement.TryConfirm(confirm,_trusted),Is.False);
        DrainUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.Confirmed);
        _host.DrainCompletions();
        Assert.That(_host.SourceRetirement.TryConfirm(confirm,_trusted),Is.True);
        var foreign=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_host.SourceRetirement.TryRequest(Retire(ready),foreign,out _,out _),Is.False,
            "a live foreign peer cannot adopt the confirmed replay cache");
        Assert.That(_host.SourceRetirement.TryRequest(Retire(ready),_trusted,out ZoneSourceRetireReceipt2Packet replay,out bool confirmedReplay),Is.True);
        Assert.That(confirmedReplay,Is.True);Assert.That(replay.ReceiptId,Is.EqualTo(receipt.ReceiptId));
        Assert.That(_drain.TryApplyRetirement(confirm,_trusted,out ZoneTransferRetirementApplied2Packet applied),Is.True);
        Assert.That(applied.RetirementId,Is.EqualTo(begin.RetirementId));
        Assert.That(applied.SourceRetireReceiptId,Is.EqualTo(receipt.ReceiptId));
        Assert.That(request.TransferId,Is.EqualTo(_source.TransferId),"source full C2 keeps the admission transfer id separate from the current orchestration id");
        Assert.That(applied.TransferId,Is.EqualTo(begin.TransferId));
    }

    [Test]
    public void AcceptedDrainIntentRejectsAbortAndNeverRollsBackToActive()
    {
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,_trusted),Is.True);
        ZoneTransferDrainAbort2Packet abort=new ZoneTransferDrainAbort2Packet();ZoneTransferOrchestrationCanonical.CopyIdentity(begin,abort);abort.Mac=ZoneTransferOrchestrationCanonical.Sign(abort,_key);
        Assert.That(_drain.TryAbort(abort,_trusted,out _),Is.False,"PersistPending is already an irreversible durable obligation");
        WaitUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);
        ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        Assert.That(_authority.Current.Phase,Is.EqualTo(ZoneLifecycleAuthorityPhase.LifecycleIntent));
        Assert.That(_authority.Current.OperationIntent,Is.EqualTo(ZoneLifecycleOperationIntent.Switch));
    }

    [Test]
    public void UnknownDrainIntentFlushKeepsTheBoundedObligationWithoutFenceReadyOrRollback()
    {
        _lifecycleFault.Armed=true;ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,_trusted),Is.True);
        DrainUntil(()=>_runtime.GetState(_source.PlacementId)==ZonePlacementOutboxState.Closed);
        ZoneTransferDrainAbort2Packet abort=new ZoneTransferDrainAbort2Packet();ZoneTransferOrchestrationCanonical.CopyIdentity(begin,abort);abort.Mac=ZoneTransferOrchestrationCanonical.Sign(abort,_key);
        Assert.That(_drain.TryAbort(abort,_trusted,out _),Is.False);
        Assert.That(_drain.TryDequeue(out _),Is.False);Assert.That(_drain.Count,Is.EqualTo(1));
    }

    [Test]
    public void PeerLossAfterDrainIntentCannotFenceOrReadyUntilExactBeginRebinds()
    {
        bool oldCurrent=true;var oldTrusted=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>oldCurrent);
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,oldTrusted),Is.True);
        WaitUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);oldCurrent=false;_host.DrainCompletions();
        Assert.That(TryGetStatus(begin),Is.False);
        Assert.That(_drain.TryDequeue(out _),Is.False);
        var current=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        ZoneTransferDrainBegin2Packet wrong=Copy(begin);wrong.RetirementId=Id(999);wrong.Mac=ZoneTransferOrchestrationCanonical.Sign(wrong,_key);
        Assert.That(_drain.TryBegin(wrong,current),Is.False);
        Assert.That(_drain.TryBegin(Copy(begin),current),Is.True);
        ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));Assert.That(ready.TransferId,Is.EqualTo(begin.TransferId));
    }

    [Test]
    public void CapacityTwoRemainsChargedThroughReadyUntilExactCompletion()
    {
        ClientJoin2Packet second=Join(21),third=Join(41);AddActive(second);AddActive(third);
        ZoneTransferDrainBegin2Packet first=Begin(_source,71),other=Begin(second,171),blocked=Begin(third,271);
        Assert.That(_drain.TryBegin(first,_trusted),Is.True);Assert.That(_drain.TryBegin(other,_trusted),Is.True);
        Assert.That(_drain.TryBegin(blocked,_trusted),Is.False);
        ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        Assert.That(_drain.Count,Is.EqualTo(2));Assert.That(_drain.TryBegin(blocked,_trusted),Is.False);
        Assert.That(_drain.Complete(ready.TransferId),Is.True);Assert.That(_drain.TryBegin(blocked,_trusted),Is.True);
    }

    [Test]
    public void ExistingPermitMustReachReleasedAndNoNewPermitCanEnterAfterDrainIntent()
    {
        ZoneGatherPermitRequest2Packet permit=Gather();
        Assert.That(_host.GatherPermits.TryRequest(permit,_trusted,out _),Is.True);
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Granted);
        ZoneGatherPermitGrant2Packet replay=null;
        DrainUntil(()=>_host.GatherPermits.TryRequest(permit,_trusted,out replay)&&replay!=null);
        Assert.That(replay.PermitId,Is.EqualTo(permit.PermitId));
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,_trusted),Is.True);
        ZoneGatherPermitRequest2Packet later=Gather();later.PermitId=Id(199);later.Sequence=2;
        DrainUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Granted));
        Assert.That(_host.GatherPermits.TryRequest(later,_trusted,out _),Is.False);
        Assert.That(_drain.TryDequeue(out _),Is.False);
        DrainUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.Draining);
        ZoneGatherPermitRelease2Packet release=Release(permit);
        DrainUntil(()=>_host.GatherPermits.TryRelease(release,_trusted,out _));
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.ReleaseIntent);
        Assert.That(_drain.TryDequeue(out _),Is.False,"a released runtime ticket cannot bypass the durable Released permit phase");
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Released);
        ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Released));
    }

    [Test]
    public void GrantIntentDefersTransferDrainUntilTheExactPermitBecomesGranted()
    {
        ZoneGatherPermitRequest2Packet permit=Gather();ZoneLifecycleGatherPermit durablePermit=Permit(permit);
        PersistPermitPhase(ZoneLifecyclePermitPhase.GrantIntent,durablePermit);
        ZoneTransferDrainBegin2Packet begin=Begin();
        Assert.That(_drain.TryBegin(begin,_trusted),Is.True);
        for(int i=0;i<4;i++)_host.DrainCompletions();
        Assert.That(_authority.Current.Phase,Is.EqualTo(ZoneLifecycleAuthorityPhase.Active));
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.GrantIntent));
        Assert.That(_drain.TryDequeue(out _),Is.False,
            "an accepted GrantIntent must finish before transfer DrainIntent may be persisted");

        PersistPermitPhase(ZoneLifecyclePermitPhase.Granted,durablePermit);
        DrainUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Granted));
        Assert.That(_drain.Count,Is.EqualTo(1),"the same deferred transfer obligation resumes without replacement");
    }

    [Test]
    public void AbortAckIsStableRetainedAcrossTransportBackpressureAndOnlyExactAcceptanceReleasesSlot()
    {
        ZoneProgressPersistenceWorker worker=Worker();using var blocking=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        Assert.That(worker.TryEnqueue("transfer-abort-capacity",()=>{blocking.Set();release.Wait();}),Is.True);Assert.That(blocking.Wait(2000),Is.True);
        for(int i=0;i<4;i++)Assert.That(_runtime.TryReadOldestPending(_source.PlacementId),Is.True);
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,_trusted),Is.True);
        ZoneTransferDrainAbort2Packet abort=new ZoneTransferDrainAbort2Packet();ZoneTransferOrchestrationCanonical.CopyIdentity(begin,abort);abort.Mac=ZoneTransferOrchestrationCanonical.Sign(abort,_key);
        Assert.That(_drain.TryAbort(abort,_trusted,out ZoneTransferDrainAbortAck2Packet first),Is.True);Assert.That(_drain.TryAbort(abort,_trusted,out ZoneTransferDrainAbortAck2Packet duplicate),Is.True);
        Assert.That(duplicate.AbortReceiptId,Is.EqualTo(first.AbortReceiptId));Assert.That(_drain.Count,Is.EqualTo(1),"dequeue/send failure must retain the A slot");
        Assert.That(_drain.TryDequeue(out object queued),Is.True);Assert.That(queued,Is.TypeOf<ZoneTransferDrainAbortAck2Packet>());Assert.That(_drain.Count,Is.EqualTo(1));
        var foreign=new ZoneTransferDrainAbortAck2Packet{Outcome=first.Outcome,AbortReceiptId=Id(999)};ZoneTransferOrchestrationCanonical.CopyIdentity(first,foreign);foreign.Mac=ZoneTransferOrchestrationCanonical.Sign(foreign,_key);
        Assert.That(_drain.CompleteAbortAck(foreign),Is.False);Assert.That(_drain.CompleteAbortAck(first),Is.True);Assert.That(_drain.Count,Is.Zero);
        Assert.That(_runtime.TryReserveEvent(_source.PlacementId,ZoneEventDraft.EnemyKilled("after-abort"),DateTime.UtcNow,out ZonePlacementOutboxReservationTicket ticket),Is.True);Assert.That(_runtime.TryCancelReservation(ticket),Is.True);
        release.Set();DrainUntil(()=>_runtime.OutstandingTicketCount==0);
    }

    [Test]
    public void TrustedReauthenticationCannotClaimRetainedReadyAndCooldownDeadlinesNeverShorten()
    {
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,_trusted),Is.True);ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        var rebound=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);Assert.That(_drain.TryAuthorizeControl(ready,rebound),Is.False);Assert.That(_drain.TryAuthorizeControl(ready,_trusted),Is.True);
        var values=new[]{new ZoneTransferSkillCooldown("skill-a",500),new ZoneTransferSkillCooldown("skill-b",0)};
        Assert.That(GatewayConnector.TryBuildTransferredCooldownDeadlines(values,1000,out Dictionary<string,long> deadlines),Is.True);Assert.That(deadlines["skill-a"],Is.EqualTo(1500));
        var sessions=new Dictionary<string,Dictionary<string,long>>(StringComparer.Ordinal){{"session",deadlines}};
        Assert.That(GatewayConnector.IsTransferredSkillCooldownElapsed(sessions,"session","skill-a",1499),Is.False);Assert.That(GatewayConnector.IsTransferredSkillCooldownElapsed(sessions,"session","skill-a",1500),Is.True);
        Assert.That(GatewayConnector.IsTransferredSkillCooldownElapsed(sessions,"session","skill-b",1000),Is.True);Assert.That(sessions.ContainsKey("session"),Is.False);
    }

    [Test]
    public void ConsecutiveTransferKeepsPreviousAdmissionTransferIdSeparateFromCurrentOrchestrationId()
    {
        ClientJoin2Packet source=Join(20,"Transfer",Id(160));AddActive(source);
        ZoneTransferDrainBegin2Packet begin=Begin(source,170);Assert.That(_drain.TryBegin(begin,_trusted),Is.True);ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        ZoneSourceRetire2Packet retire=Retire(ready);Assert.That(retire.TransferId,Is.EqualTo(Id(160)));Assert.That(_drain.TryResolveSwitchRetirement(retire,out string current),Is.True);Assert.That(current,Is.EqualTo(Id(170)));
        retire.TransferId=Id(170);Assert.That(_drain.TryResolveSwitchRetirement(retire,out _),Is.False,"the current orchestration id cannot replace the frozen source C2 field");
    }

    [Test]
    public void ConsecutiveTransferAfterDurableVisitKeepsDrainIntentSnapshotAndReadiesAtSequenceOne()
    {
        ClientJoin2Packet source=Join(20,"Transfer",Id(160));ZoneLifecycleAuthorityHandle authority=AddActive(source);
        var completions=new List<ZonePlacementOutboxCompletion>();
        Assert.That(_runtime.TrySubmitEvent(source.PlacementId,ZoneEventDraft.ZoneVisited(source.TransferId),DateTime.UtcNow,c=>completions.Add(c)),Is.True);
        DrainUntil(()=>completions.Exists(c=>c.Kind==ZonePlacementOutboxCompletionKind.DurableEnqueued));
        ZoneProgressEvent visit=completions.Find(c=>c.Kind==ZonePlacementOutboxCompletionKind.DurableEnqueued).Event;
        Assert.That(visit.EventSequence,Is.EqualTo(1));
        Assert.That(_runtime.TryAcknowledgeTerminal(source.PlacementId,ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(visit,true,"NoChange",visit.EventId),c=>completions.Add(c)),Is.True);
        DrainUntil(()=>completions.Exists(c=>c.Kind==ZonePlacementOutboxCompletionKind.TerminalAcknowledged));

        ZoneTransferDrainBegin2Packet begin=Begin(source,170);Assert.That(_drain.TryBegin(begin,_trusted),Is.True);
        WaitUntil(()=>authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);
        Assert.That(authority.Current.Outbox.LastIssuedSequence,Is.EqualTo(0),"the outgoing-switch edge preserves the last durable Active snapshot");
        DrainUntil(()=>authority.Current.Phase==ZoneLifecycleAuthorityPhase.Draining);
        Assert.That(authority.Current.Outbox.LastIssuedSequence,Is.EqualTo(1),"Draining records the live acknowledged outbox after new effects are fenced");
        ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        Assert.That(ready.FinalEventSequence,Is.EqualTo(1));
    }

    [Test]
    public void NormalCloseAfterTransferAndDurableVisitReadiesTheExactTransferAdmission()
    {
        ClientJoin2Packet source=Join(20,"Transfer",Id(160));AddActive(source);
        var completions=new List<ZonePlacementOutboxCompletion>();
        Assert.That(_runtime.TrySubmitEvent(source.PlacementId,ZoneEventDraft.ZoneVisited(source.TransferId),DateTime.UtcNow,c=>completions.Add(c)),Is.True);
        DrainUntil(()=>completions.Exists(c=>c.Kind==ZonePlacementOutboxCompletionKind.DurableEnqueued));
        ZoneProgressEvent visit=completions.Find(c=>c.Kind==ZonePlacementOutboxCompletionKind.DurableEnqueued).Event;
        Assert.That(_runtime.TryAcknowledgeTerminal(source.PlacementId,ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(visit,true,"NoChange",visit.EventId),c=>completions.Add(c)),Is.True);
        DrainUntil(()=>completions.Exists(c=>c.Kind==ZonePlacementOutboxCompletionKind.TerminalAcknowledged));
        var close=new ZoneNormalCloseCoordinator(_host,2);_host.AttachNormalClose(close);
        var begin=new ZoneNormalCloseBegin2Packet
        {
            ProtocolVersion=source.ProtocolVersion,SessionId=source.SessionId,UserId=source.UserId,AuthSessionId=source.AuthSessionId,
            SessionEpoch=source.SessionEpoch,ConsumerEpoch=source.ConsumerEpoch,ConsumerClaimId=source.ConsumerClaimId,
            GatewayInstanceId=source.GatewayInstanceId,RoutingOwnerFencingToken=source.RoutingOwnerFencingToken,
            PlacementId=source.PlacementId,ZoneId=source.ZoneId,ZoneName=source.ZoneName,ZoneGeneration=source.ZoneGeneration,
            AdmissionAttemptId=source.AdmissionAttemptId,AdmissionPurpose=source.AdmissionPurpose,TransferId=source.TransferId,RetirementId=Id(180)
        };
        Assert.That(close.TryBegin(begin,_trusted,out _),Is.True);
        ZoneNormalCloseReady2Packet ready=null;
        DrainUntil(()=>ready!=null||_host.TryDequeueNormalCloseReady(out ready));
        Assert.That(ready.FinalEventSequence,Is.EqualTo(1));
        Assert.That(ready.AdmissionPurpose,Is.EqualTo("Transfer"));
        Assert.That(ready.TransferId,Is.EqualTo(source.TransferId));
    }

    [Test]
    public void RetirementAppliedIsStableRebindableAndOnlyExactSignedReceiptReleasesTheSlot()
    {
        bool oldCurrent=true;var oldTrusted=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>oldCurrent);
        ZoneTransferDrainBegin2Packet begin=Begin();Assert.That(_drain.TryBegin(begin,oldTrusted),Is.True);ZoneTransferDrainReady2Packet ready=null;DrainUntil(()=>TryTake(out ready));
        ZoneSourceRetireConfirm2Packet confirm=Confirm(Retire(ready),Id(91));
        Assert.That(_drain.TryApplyRetirement(confirm,oldTrusted,out ZoneTransferRetirementApplied2Packet first),Is.True);
        Assert.That(_drain.TryApplyRetirement(confirm,oldTrusted,out ZoneTransferRetirementApplied2Packet duplicate),Is.True);
        Assert.That(duplicate.AppliedId,Is.EqualTo(first.AppliedId));Assert.That(ZoneTransferOrchestrationCanonical.Verify(first,_key),Is.True);Assert.That(_drain.Count,Is.EqualTo(1));
        oldCurrent=false;
        var rebound=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_drain.TryApplyRetirement(confirm,rebound,out ZoneTransferRetirementApplied2Packet reboundApplied),Is.True);
        Assert.That(reboundApplied.AppliedId,Is.EqualTo(first.AppliedId));Assert.That(_drain.TryAuthorizeControl(first,_trusted),Is.False);Assert.That(_drain.TryAuthorizeControl(reboundApplied,rebound),Is.True);
        ZoneSourceRetireConfirm2Packet wrong=Confirm(Retire(ready),Id(92));Assert.That(_drain.TryApplyRetirement(wrong,rebound,out _),Is.False);
        var receipt=new ZoneTransferRetirementAppliedReceipt2Packet{FinalEventSequence=first.FinalEventSequence,RetirementId=first.RetirementId,SourceRetireReceiptId=first.SourceRetireReceiptId,AppliedId=first.AppliedId};
        ZoneTransferOrchestrationCanonical.CopyIdentity(first,receipt);receipt.Mac=ZoneTransferOrchestrationCanonical.Sign(receipt,_key);
        Assert.That(_drain.CompleteAppliedReceipt(receipt,_trusted),Is.False);Assert.That(_drain.Count,Is.EqualTo(1));
        Assert.That(_drain.CompleteAppliedReceipt(receipt,rebound),Is.True);Assert.That(_drain.Count,Is.Zero);
        Assert.That(_drain.CompleteAppliedReceipt(receipt,rebound),Is.False);
    }

    private bool TryTake(out ZoneTransferDrainReady2Packet ready){ready=null;if(!_drain.TryDequeue(out object packet))return false;ready=packet as ZoneTransferDrainReady2Packet;return ready!=null;}
    private bool TryGetStatus(ZoneTransferDrainBegin2Packet begin){Assert.That(ZoneTransferSkillHandoffPayload.TryDecodeBase64(begin.HandoffPayloadBase64,out ZoneTransferSkillHandoffPayload payload),Is.True);return _runtime.TryGetTransferDrainStatus(C2(_source),begin.RetirementId,new ZoneLifecycleSignedHandoff(payload.CanonicalBytes(),begin.HandoffMac),out _,out _,out _);}
    private void DrainUntil(Func<bool> done){DateTime end=DateTime.UtcNow.AddSeconds(5);bool completed=done();while(!completed&&DateTime.UtcNow<end){_host.DrainCompletions();Thread.Sleep(2);completed=done();}Assert.That(completed,Is.True);}
    private static void WaitUntil(Func<bool> done){DateTime end=DateTime.UtcNow.AddSeconds(5);while(!done()&&DateTime.UtcNow<end)Thread.Sleep(2);Assert.That(done(),Is.True);}
    private ZoneProgressPersistenceWorker Worker()=>(ZoneProgressPersistenceWorker)typeof(ZonePlacementOutboxRuntime).GetField("_worker",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(_runtime);
    private ZoneLifecycleAuthorityHandle AddActive(ClientJoin2Packet join)
    {
        ZoneOutboxIdentity identity=Identity(join);Assert.That(_lifecycle.TryAdoptActive(join,identity,new ZoneOutboxLifecycleSenderState(),_trusted,out _),Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        ZoneLifecycleFullC2 c2=C2(join);ZoneLifecycleAuthorityHandle authority=null;
        ZoneLifecycleSignedHandoff incoming=null;
        if(join.AdmissionPurpose=="Transfer")
        {
            var previous=new ZoneTransferAdmissionTuple(join.ProtocolVersion,join.SessionId,join.UserId,join.AuthSessionId,join.SessionEpoch,join.ConsumerEpoch,join.ConsumerClaimId,join.GatewayInstanceId,join.RoutingOwnerFencingToken,Id(701),Id(702),"previous",join.ZoneGeneration-1,Id(703),"Initial","");
            var payload=new ZoneTransferSkillHandoffPayload(Id(704),join.TransferId,previous,Tuple(join),Array.Empty<ZoneTransferSkillCooldown>());
            incoming=new ZoneLifecycleSignedHandoff(payload.CanonicalBytes(),ZoneTransferHandoffSecret.Sign(payload,_key));
        }
        var request=new ZoneLifecycleAuthorizedOpenRequest(c2,_directory,4,ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(4),incoming==null?ZoneLifecycleAuthorityRole.Main:ZoneLifecycleAuthorityRole.TransferPrepared,incoming);
        Assert.That(_runtime.TryOpenAuthorized(request,new ZoneOutboxLimits(4,4096,TimeSpan.FromMinutes(1),16384),new ZoneOutboxStorageLocator(_directory).GetPath(identity),c=>authority=c.Kind==ZonePlacementOutboxCompletionKind.OpenSucceeded?c.Authority:null),Is.True);
        DrainUntil(()=>authority!=null);
        var open=new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(),ZoneLifecycleOutboxSealState.Open,0,0,-1);
        Persist(authority,new ZoneLifecycleAuthorityRecord(authority.Current.Generation+1,ZoneLifecycleAuthorityRole.Main,ZoneLifecycleAuthorityPhase.CommitIntent,authority.Current.PermitPhase,authority.Current.OperationIntent,authority.Current.RecoveryAction,authority.Current.OriginalC2,authority.Current.OriginalLease,incoming==null?open:authority.Current.Outbox,authority.Current.Correlations,authority.Current.Receipt,authority.Current.LatestPermit,authority.Current.Handoff));
        Persist(authority,new ZoneLifecycleAuthorityRecord(authority.Current.Generation+1,ZoneLifecycleAuthorityRole.Main,ZoneLifecycleAuthorityPhase.Active,authority.Current.PermitPhase,authority.Current.OperationIntent,authority.Current.RecoveryAction,authority.Current.OriginalC2,authority.Current.OriginalLease,incoming==null?open:authority.Current.Outbox,incoming==null?authority.Current.Correlations:new ZoneLifecycleCorrelations(),authority.Current.Receipt,authority.Current.LatestPermit,incoming==null?authority.Current.Handoff:null));
        if(incoming!=null)Persist(authority,new ZoneLifecycleAuthorityRecord(authority.Current.Generation+1,authority.Current.Role,authority.Current.Phase,authority.Current.PermitPhase,authority.Current.OperationIntent,authority.Current.RecoveryAction,authority.Current.OriginalC2,authority.Current.OriginalLease,open,authority.Current.Correlations,authority.Current.Receipt,authority.Current.LatestPermit,authority.Current.Handoff));
        return authority;
    }
    private void Persist(ZoneLifecycleAuthorityHandle authority,ZoneLifecycleAuthorityRecord next)
    {ZonePlacementOutboxCompletion completion=null;Assert.That(_runtime.TryPersistLifecycleAuthority(next.OriginalC2.PlacementId,next,c=>completion=c),Is.True);DrainUntil(()=>completion!=null);Assert.That(completion.Kind,Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted));Assert.That(completion.Authority,Is.SameAs(authority));}
    private void PersistPermitPhase(ZoneLifecyclePermitPhase phase,ZoneLifecycleGatherPermit permit)
    {ZoneLifecycleAuthorityRecord current=_authority.Current;Persist(_authority,new ZoneLifecycleAuthorityRecord(current.Generation+1,current.Role,current.Phase,phase,current.OperationIntent,current.RecoveryAction,current.OriginalC2,current.OriginalLease,current.Outbox,current.Correlations,current.Receipt,permit,current.Handoff));}
    private static ZoneLifecycleGatherPermit Permit(ZoneGatherPermitRequest2Packet p)=>new ZoneLifecycleGatherPermit(C2(p),p.PermitId,p.CommandEpoch,p.Sequence,p.Operation,p.CommandInputHash,p.FrozenRequestByteCount);
    private ZoneTransferDrainBegin2Packet Begin()=>Begin(_source,71);
    private ZoneGatherPermitRequest2Packet Gather()=>new ZoneGatherPermitRequest2Packet{SessionId=_source.SessionId,UserId=_source.UserId,AuthSessionId=_source.AuthSessionId,SessionEpoch=_source.SessionEpoch,ConsumerEpoch=_source.ConsumerEpoch,ConsumerClaimId=_source.ConsumerClaimId,GatewayInstanceId=_source.GatewayInstanceId,RoutingOwnerFencingToken=_source.RoutingOwnerFencingToken,PlacementId=_source.PlacementId,ZoneId=_source.ZoneId,ZoneName=_source.ZoneName,ZoneGeneration=_source.ZoneGeneration,AdmissionAttemptId=_source.AdmissionAttemptId,AdmissionPurpose=_source.AdmissionPurpose,TransferId=_source.TransferId,PermitId=Id(17),CommandEpoch=1,Sequence=1,Operation="Gather",CommandInputHash=new string('A',64),FrozenRequestByteCount=1};
    private static ZoneGatherPermitRelease2Packet Release(ZoneGatherPermitRequest2Packet p)=>new ZoneGatherPermitRelease2Packet{ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,PermitId=p.PermitId,CommandEpoch=p.CommandEpoch,Sequence=p.Sequence,Operation=p.Operation,CommandInputHash=p.CommandInputHash,FrozenRequestByteCount=p.FrozenRequestByteCount};
    private ZoneTransferDrainBegin2Packet Begin(ClientJoin2Packet source,int transferSeed){string handoffId=Id(transferSeed-1),transferId=Id(transferSeed);ZoneTransferAdmissionTuple sourceTuple=Tuple(source),destination=Destination(source,transferSeed);var payload=new ZoneTransferSkillHandoffPayload(handoffId,transferId,sourceTuple,destination,Array.Empty<ZoneTransferSkillCooldown>());ZoneTransferOrchestrationIdentity identity=new ZoneTransferOrchestrationIdentity(handoffId,transferId,payload.PayloadHash(),sourceTuple,destination);var packet=new ZoneTransferDrainBegin2Packet{RetirementId=Id(90),HandoffPayloadBase64=payload.EncodeBase64(),HandoffMac=ZoneTransferHandoffSecret.Sign(payload,_key)};ZoneTransferOrchestrationCanonical.Populate(packet,identity);packet.Mac=ZoneTransferOrchestrationCanonical.Sign(packet,_key);return packet;}
    private static ZoneTransferAdmissionTuple Destination(ClientJoin2Packet source,int transferSeed)=>new ZoneTransferAdmissionTuple(2,source.SessionId,source.UserId,source.AuthSessionId,source.SessionEpoch,source.ConsumerEpoch,source.ConsumerClaimId,source.GatewayInstanceId,source.RoutingOwnerFencingToken,Id(transferSeed+9),Id(transferSeed+10),"destination",6,Id(transferSeed+11),"Transfer",Id(transferSeed));
    private static ZoneTransferAdmissionTuple Tuple(ClientJoin2Packet p)=>new ZoneTransferAdmissionTuple(p.ProtocolVersion,p.SessionId,p.UserId,p.AuthSessionId,p.SessionEpoch,p.ConsumerEpoch,p.ConsumerClaimId,p.GatewayInstanceId,p.RoutingOwnerFencingToken,p.PlacementId,p.ZoneId,p.ZoneName,p.ZoneGeneration,p.AdmissionAttemptId,p.AdmissionPurpose,p.TransferId);
    private static ZoneTransferDrainBegin2Packet Copy(ZoneTransferDrainBegin2Packet p)=>CopyWithEvidence(p);
    private static ZoneTransferDrainBegin2Packet CopyWithEvidence(ZoneTransferDrainBegin2Packet p){var x=new ZoneTransferDrainBegin2Packet{RetirementId=p.RetirementId,HandoffPayloadBase64=p.HandoffPayloadBase64,HandoffMac=p.HandoffMac};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x;}
    private static ZoneSourceRetire2Packet Retire(ZoneTransferDrainReady2Packet p)=>new ZoneSourceRetire2Packet{ProtocolVersion=p.SourceProtocolVersion,SessionId=p.SourceSessionId,UserId=p.SourceUserId,AuthSessionId=p.SourceAuthSessionId,SessionEpoch=p.SourceSessionEpoch,ConsumerEpoch=p.SourceConsumerEpoch,ConsumerClaimId=p.SourceConsumerClaimId,GatewayInstanceId=p.SourceGatewayInstanceId,RoutingOwnerFencingToken=p.SourceRoutingOwnerFencingToken,PlacementId=p.SourcePlacementId,ZoneId=p.SourceZoneId,ZoneName=p.SourceZoneName,ZoneGeneration=p.SourceZoneGeneration,AdmissionAttemptId=p.SourceAdmissionAttemptId,AdmissionPurpose=p.SourceAdmissionPurpose,TransferId=p.SourceTransferId,RetirementId=Id(90),RetirementReason="Switch",FinalEventSequence=p.FinalEventSequence};
    private static ZoneSourceRetireConfirm2Packet Confirm(ZoneSourceRetire2Packet p,string receiptId)=>new ZoneSourceRetireConfirm2Packet{ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,FinalEventSequence=p.FinalEventSequence,ReceiptId=receiptId};
    private static ZoneOutboxIdentity Identity(ClientJoin2Packet p)=>new ZoneOutboxIdentity(p.ZoneId,p.ZoneGeneration,p.UserId,p.SessionEpoch,p.PlacementId);
    private static ZoneLifecycleFullC2 C2(ClientJoin2Packet p)=>new ZoneLifecycleFullC2(p.ProtocolVersion,p.SessionId,p.UserId,p.AuthSessionId,p.SessionEpoch,p.ConsumerEpoch,p.ConsumerClaimId,p.GatewayInstanceId,p.RoutingOwnerFencingToken,p.PlacementId,p.ZoneId,p.ZoneName,p.ZoneGeneration,p.AdmissionAttemptId,p.AdmissionPurpose,p.TransferId);
    private static ZoneLifecycleFullC2 C2(ZoneGatherPermitRequest2Packet p)=>new ZoneLifecycleFullC2(p.ProtocolVersion,p.SessionId,p.UserId,p.AuthSessionId,p.SessionEpoch,p.ConsumerEpoch,p.ConsumerClaimId,p.GatewayInstanceId,p.RoutingOwnerFencingToken,p.PlacementId,p.ZoneId,p.ZoneName,p.ZoneGeneration,p.AdmissionAttemptId,p.AdmissionPurpose,p.TransferId);
    private static ClientJoin2Packet Join(int seed=1,string purpose="Initial",string transferId="")=>new ClientJoin2Packet{ProtocolVersion=2,SessionId="session"+seed,UserId="user"+seed,AuthSessionId=Id(seed),SessionEpoch=2,ConsumerEpoch=3,ConsumerClaimId=Id(seed+1),GatewayInstanceId="gateway",RoutingOwnerFencingToken=4,PlacementId=Id(seed+2),ZoneId=Id(seed+3),ZoneName="source",ZoneGeneration=5,AdmissionAttemptId=Id(seed+4),AdmissionPurpose=purpose,TransferId=transferId};
    private static byte[] Key(){byte[] key=new byte[32];for(int i=0;i<key.Length;i++)key[i]=(byte)(i+1);return key;}
    private static string Id(int value)=>"00000000-0000-0000-0000-"+value.ToString("D12");
    private sealed class Provider:IZoneOutboxOwnershipLeaseProvider,IZoneLifecycleAuthorityRuntimeWriteFaultProvider
    {
        internal bool Current=true;internal IZoneLifecycleAuthorityWriteFaultInjector LifecycleFaults;
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity,ZoneOutboxOwnershipMode mode)=>new Lease(identity,mode,this);
        public IZoneLifecycleAuthorityWriteFaultInjector GetLifecycleWriteFaultInjector(ZoneOutboxIdentity identity,ZonePlacementOpenMode mode)=>LifecycleFaults;
    }
    private sealed class Lease:IZoneOutboxOwnershipLease
    {
        private readonly Provider _provider;internal Lease(ZoneOutboxIdentity identity,ZoneOutboxOwnershipMode mode,Provider provider){Identity=identity;Mode=mode;_provider=provider;}
        public ZoneOutboxIdentity Identity{get;}public ZoneOutboxOwnershipMode Mode{get;}public long FencingToken=>1;public bool IsCurrent=>_provider.Current;public void Dispose(){}
    }
    private sealed class ToggleLifecycleFault:IZoneLifecycleAuthorityWriteFaultInjector
    {
        private readonly Provider _provider;internal ToggleLifecycleFault(Provider provider){_provider=provider;}internal bool Armed,LoseLease;
        public void AfterFlush(int boundary){if(Armed){Armed=false;throw new IOException("injected lifecycle flush failure");}if(LoseLease){LoseLease=false;_provider.Current=false;}}
    }
}
