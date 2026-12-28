using Seamless.LifecycleRecovery;
using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Seamless.ZoneProgress;

if(args.Length==2 && args[0]=="retirement-events"){
    var f=new ZoneSourceRetirementCoordinatorTests();
    f.SetUp();
    try{
        f.SealedExactRequestPhysicallyRetiresOnceAndKeepsStableReceiptUntilExactConfirm();
        var lines=Enum.GetValues<ZoneSourceRetirementEvent>().Where(x=>x!=ZoneSourceRetirementEvent.Count)
            .Select(x=>$"{x} {ZoneSourceRetirementDiagnostics.Read(x)}");
        System.IO.File.WriteAllLines(args[1],lines);
    }finally{f.TearDown();}
    return 0;
}
if(args.Length==2 && args[0]=="write-active-combat"){
    var fixture=new ZoneLifecycleRecoveryTransportCoordinatorTests();
    fixture.SetUp();
    try {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=fixture.GetType();
        const string guid="01234567-89ab-4cde-8123-0123456789ab";
        var c2=new ZoneLifecycleFullC2(2,"session","user",guid,3,4,guid,"gateway",5,guid,
            "11111111111141118111111111111111","trial",1,guid,"Initial","");
        var limits=new ZoneOutboxLimits(2,32768,TimeSpan.FromTicks(100),65536);
        type.GetField("_c2",flags).SetValue(fixture,c2);
        type.GetField("_limits",flags).SetValue(fixture,limits);
        type.GetMethod("WriteActiveAuthority",flags).Invoke(fixture,new object[]{false,true});
        var root=(string)type.GetField("_directory",flags).GetValue(fixture);
        var id=new ZoneOutboxIdentity(c2.ZoneId,c2.ZoneGeneration,c2.UserId,c2.SessionEpoch,c2.PlacementId);
        var provider=(IZoneOutboxOwnershipLeaseProvider)Activator.CreateInstance(type.GetNestedType("Provider",BindingFlags.NonPublic),true);
        var path=new ZoneOutboxStorageLocator(root).GetPath(id);
        using(var journal=ZoneDurableOutbox.OpenExisting(path,id,limits,provider.Acquire(id,ZoneOutboxOwnershipMode.Recovery))) {
            var pending=journal.ReadOldestPending();
            if(pending?.Event.EnemyId!="cold-enemy" || pending.Event.EventSequence!=1)throw new Exception("unexpected combat fixture");
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(args[1],"expected.zpev"),pending.TransportBytes);
        }
        var storage=System.IO.Directory.CreateDirectory(System.IO.Path.Combine(args[1],"storage")).FullName;
        foreach(var file in System.IO.Directory.EnumerateFiles(root))
            System.IO.File.Copy(file,System.IO.Path.Combine(storage,System.IO.Path.GetFileName(file)));
        Console.WriteLine("C# saved Active with one EnemyKilled");
    } finally {fixture.TearDown();}
    return 0;
}
if(args.Length==2 && (args[0]=="resume-native" || args[0]=="resume-native-switch")){
    var fixture=new ZoneLifecycleRecoveryTransportCoordinatorTests();
    const BindingFlags flags=BindingFlags.Static|BindingFlags.Instance|BindingFlags.NonPublic;
    var type=fixture.GetType();
    object Call(string name,params object[] inputs)=>type.GetMethod(name,flags).Invoke(fixture,inputs);
    var phases = new[]{"Active","DrainIntent","Draining","DrainReady","LifecycleIntent","LifecycleRecorded","RetirementAccepted","ReceiptReady","Confirmed"};
    foreach(string phase in args[0]=="resume-native-switch" ? new[]{"LifecycleIntent"} : phases){
        string root=System.IO.Path.Combine(args[1],phase);
        var file=System.IO.Directory.GetFiles(root,"*.lifecycle").Single();
        if(ZoneLifecycleAuthoritySidecar.ProbeExisting(root,file,out var probe)!=ZoneLifecycleAuthorityLoad.Valid ||
           probe.Current.Phase.ToString()!=phase)throw new Exception("invalid source checkpoint");
        var c2=probe.Current.OriginalC2;
        type.GetField("_c2",flags).SetValue(fixture,c2);
        var provider=Activator.CreateInstance(type.GetNestedType("Provider",BindingFlags.NonPublic),true);
        provider.GetType().GetField("Token",flags).SetValue(provider,9L);
        var runtime=(ZonePlacementOutboxRuntime)Call("Runtime",provider);
        using var transport=new ZoneLifecycleRecoveryTransportCoordinator(runtime,new ZoneLifecycleRecoveryTransportOptions(
            new ZoneOutboxStorageLocator(root),new ZoneOutboxLimits(2,32768,TimeSpan.FromTicks(100),65536),2,58260));
        try{
            transport.UpdateRegistration(c2.ZoneId,c2.ZoneName,c2.ZoneGeneration);
            var peer=new object();transport.BindPeer(peer);
            void Wait(Func<bool> condition){
                var timeout=DateTime.UtcNow.AddSeconds(5);
                do{runtime.DrainCompletions();transport.DrainMainLoop();if(condition())return;System.Threading.Thread.Sleep(1);}while(DateTime.UtcNow<timeout);
                throw new TimeoutException(phase+" "+transport.RetainedDiagnosticSummary);
            }
            LifecycleRecoveryWireBody Next(){
                LifecycleRecoveryWireBody packet=null;
                Wait(()=>transport.TryDequeueOutbound(out _,out packet));
                return packet;
            }
            void Accepted(ZoneLifecycleRecoveryTransportIngress x){
                if(x!=ZoneLifecycleRecoveryTransportIngress.Accepted)throw new Exception(phase+" refused: "+x);
            }
            var hello=(ZoneLifecycleRecoveryBootstrapHello2Packet)Next();
            Accepted(transport.OnOwnerBindingReply(peer,(ZoneLifecycleRecoveryOwnerBindingReply2Packet)Call("OwnerReply",hello,LifecycleRecoveryOwnerBindingKind.InitialHello,1L)));
            var offer=(ZoneLifecycleRecoveryOffer2Packet)Next();
            if(phase=="Active"){
                if(probe.Current.Outbox.LastIssuedSequence!=0 || hello.OutboxLastIssuedSequence!=0 ||
                    hello.OutboxLastAcknowledgedSequence!=0 || offer.OutboxLastIssuedSequence!=0 ||
                    offer.CurrentAuthorityGeneration!=probe.Current.Generation+1)
                    throw new Exception($"Active authority={probe.Current.Outbox.LastIssuedSequence} hello={hello.OutboxLastIssuedSequence}/{hello.OutboxLastAcknowledgedSequence} offer={offer.OutboxLastIssuedSequence} generation={probe.Current.Generation}->{offer.CurrentAuthorityGeneration}");
                Console.WriteLine("C# resumed native Active: Hello and Offer reported checkpoint 0 while journal contained event 1");
            }
            if (args[0]=="resume-native-switch") {
                var retirement=probe.Current.Correlations.RetirementId;
                if (probe.Current.OperationIntent!=ZoneLifecycleOperationIntent.Switch ||
                    offer.OutboxFinalSequence!=1 || offer.CurrentAuthorityGeneration!=probe.Current.Generation+1)
                    throw new Exception("Switch checkpoint differs");
                var authority=(ZoneLifecycleAuthorityHandle)Call("RecoveredAuthority",runtime);
                var claim=(ZoneLifecycleRecoveryCreateClaimAck2Packet)Call("CreateAck",offer);
                Accepted(transport.OnClaimAck(peer,claim,LifecycleRecoveryWirePacketKind.CreateClaimAck));
                Wait(()=>transport.Quiescent && !authority.RecoveryCheckpointPending);
                ZoneLifecycleRecoveryTransportIngress Command(object owner,LifecycleRecoveryClaimAckBody ack,string classification,string id) {
                    var command=(ZoneLifecycleRecoveryLifecycleResultAck2Packet)type.GetMethod("Command",flags)
                        .MakeGenericMethod(typeof(ZoneLifecycleRecoveryLifecycleResultAck2Packet))
                        .Invoke(null,new object[]{ack,classification,id,"Closed",1L});
                    return transport.OnLifecycleCommand(owner,command,LifecycleRecoveryWirePacketKind.LifecycleResultAck);
                }
                if(Command(new object(),claim,"RecordedSwitchHistorical",retirement)!=ZoneLifecycleRecoveryTransportIngress.Ignored ||
                    Command(peer,claim,"RecordedClose",retirement)!=ZoneLifecycleRecoveryTransportIngress.Invalid)
                    throw new Exception("wrong Switch command accepted");
                Accepted(Command(peer,claim,"RecordedSwitchHistorical",retirement));
                foreach(var expected in new[]{"LifecycleRecorded","RetirementAccepted","ReceiptReady","Confirmed"}){
                    var cp=(ZoneLifecycleRecoveryCheckpointRequest2Packet)Next();
                    if(authority.Current.Phase.ToString()!=expected)throw new Exception("expected "+expected);
                    var ack=(ZoneLifecycleRecoveryCheckpointAck2Packet)Call("CheckpointAck",cp);
                    Accepted(transport.OnClaimAck(peer,ack,LifecycleRecoveryWirePacketKind.CheckpointAck));
                    if (expected=="Confirmed") {
                        Wait(()=>transport.Quiescent && !authority.RecoveryCheckpointPending);
                        if (authority.Current.Receipt.Reason!="Switch" || authority.Current.Outbox.FinalSequence!=1 ||
                            !System.IO.File.Exists(file)) throw new Exception("invalid persisted Switch receipt");
                        if(Command(peer,ack,"Completed",Guid.NewGuid().ToString("D"))!=ZoneLifecycleRecoveryTransportIngress.Invalid)
                            throw new Exception("foreign retirement accepted");
                        Accepted(Command(peer,ack,"Completed",retirement));
                        Wait(()=>transport.ObligationCount==0);
                        if(System.IO.Directory.EnumerateFiles(root).Any())throw new Exception("Switch files retained");
                    }
                }
                Console.WriteLine("C# recovered native Switch at sequence 1 and removed files after exact Completed");
                continue;
            }
            if(phase!="Active" && (offer.CurrentAuthorityGeneration!=probe.Current.Generation || offer.RecoveryId!=probe.Current.Correlations.RecoveryId))
                throw new Exception("recovery identity or generation changed");
            if(phase=="Confirmed"){
                var completed=(ZoneLifecycleRecoveryOwnerBindingReply2Packet)Call("OwnerReply",offer,LifecycleRecoveryOwnerBindingKind.RecoveryCompleted,2L);
                completed.RecoveryId=offer.RecoveryId;
                Accepted(transport.OnOwnerBindingReply(peer,completed));
            }else{
                string retirement=phase=="Active"?c2.PlacementId:probe.Current.Correlations.RetirementId;
                var authority=(ZoneLifecycleAuthorityHandle)Call("RecoveredAuthority",runtime);
                var created=(ZoneLifecycleRecoveryCreateClaimAck2Packet)Call("CreateAck",offer);
                Accepted(transport.OnClaimAck(peer,created,LifecycleRecoveryWirePacketKind.CreateClaimAck));
                LifecycleRecoveryClaimAckBody last=created;
                void Settle() {
                    var deadline=DateTime.UtcNow.AddSeconds(5);
                    while(DateTime.UtcNow<deadline) {
                        runtime.DrainCompletions();
                        if(transport.Quiescent && !authority.RecoveryCheckpointPending)return;
                        System.Threading.Thread.Sleep(1);
                    }
                    throw new TimeoutException("claim did not settle: "+phase);
                }
                Settle();
                T Command<T>(string classification,string correlation,string source,long finalSequence) where T:LifecycleRecoveryLifecycleCommandBody,new() =>
                    (T)type.GetMethod("Command",flags).MakeGenericMethod(typeof(T))
                         .Invoke(null,new object[]{last,classification,correlation,source,finalSequence});
                for(int i=Array.IndexOf(phases,phase);i<phases.Length;i++){
                    var current=phases[i];
                    if(authority.Current.Phase.ToString()!=current)throw new Exception("unexpected recovery phase "+current);
                    if(phase=="Active" && i>0){
                        var dest=System.IO.Directory.CreateDirectory(System.IO.Path.Combine(args[1],"csharp-stages",current)).FullName;
                        // Checkpoint is durable and no worker is writing. Copy the scratch files as an external
                        // crash-image reader, without taking another managed FileShare.None handle.
                        var copier=new System.Diagnostics.ProcessStartInfo("/bin/cp"){UseShellExecute=false};
                        copier.ArgumentList.Add("--");
                        foreach(var sourceFile in System.IO.Directory.EnumerateFiles(root))copier.ArgumentList.Add(sourceFile);
                        copier.ArgumentList.Add(dest);
                        using var copy=System.Diagnostics.Process.Start(copier);
                        copy.WaitForExit();
                        if(copy.ExitCode!=0)throw new Exception("failed copying checkpoint "+current);
                    }
                    if(current=="Active"){
                        Accepted(transport.OnLifecycleCommand(peer,Command<ZoneLifecycleRecoveryCloseBegin2Packet>("Active",retirement,"Active",-1),
                            LifecycleRecoveryWirePacketKind.RecoveryCloseBegin));
                    }else if(current=="Draining"){
                        var ev=(ZoneLifecycleRecoveredEventOffer2Packet)Next();
                        if(!ev.SavedEventBytes.SequenceEqual(System.IO.File.ReadAllBytes(System.IO.Path.Combine(args[1],"pending.zpev"))))
                            throw new Exception("replayed event bytes changed");
                        var ack=(ZoneLifecycleRecoveredEventAck2Packet)Call("EventAck",ev,"Ok");
                        ack.EventKind="ZoneVisited";
                        if(transport.OnRecoveredEventAck(new object(),ack)!=ZoneLifecycleRecoveryTransportIngress.Ignored)
                            throw new Exception("foreign event ACK accepted");
                        Accepted(transport.OnRecoveredEventAck(peer,ack));
                    }else if(current=="LifecycleIntent" || current=="Confirmed"){
                        var classification=current=="Confirmed"?"Completed":"RecordedClose";
                        var wrong=Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(classification,Guid.NewGuid().ToString("D"),"Closed",1);
                        if(current=="Confirmed" && transport.OnLifecycleCommand(peer,wrong,LifecycleRecoveryWirePacketKind.LifecycleResultAck)!=ZoneLifecycleRecoveryTransportIngress.Invalid)
                            throw new Exception("foreign retirement accepted");
                        Accepted(transport.OnLifecycleCommand(peer,Command<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(classification,retirement,"Closed",1),
                            LifecycleRecoveryWirePacketKind.LifecycleResultAck));
                    }
                    if(current=="Confirmed")break;
                    var cp=(ZoneLifecycleRecoveryCheckpointRequest2Packet)Next();
                    if(authority.Current.Phase.ToString()!=phases[i+1])throw new Exception("skipped recovery checkpoint");
                    if(i+1>=3 && (cp.OutboxFinalSequence!=1 || cp.OutboxLastAcknowledgedSequence!=1))throw new Exception("journal seal differs");
                    var checkpoint=(ZoneLifecycleRecoveryCheckpointAck2Packet)Call("CheckpointAck",cp);
                    Accepted(transport.OnClaimAck(peer,checkpoint,LifecycleRecoveryWirePacketKind.CheckpointAck));
                    last=checkpoint;
                    Settle();
                }
            }
            Wait(()=>transport.ObligationCount==0);
            if(System.IO.Directory.EnumerateFiles(root).Any())throw new Exception("files remain after exact Completed");
            Console.WriteLine("C# resumed native "+phase+" generation "+probe.Current.Generation+" and deleted after exact Completed");
        }finally{transport.Dispose();Call("Shutdown",runtime);}
    }
    return 0;
}

if (args.Length==1 && args[0]=="gather-order")
{
    var fixture=new ZoneGatherPermitRegistryTests();
    fixture.SetUp();
    try
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        T Field<T>(string name)=>(T)fixture.GetType().GetField(name,flags).GetValue(fixture);
        var runtime=Field<ZonePlacementOutboxRuntime>("_runtime");
        var gather=Field<ZoneOutboxRuntimeHost>("_host").GatherPermits;
        var authority=Field<ZoneLifecycleAuthorityHandle>("_authority");
        var trusted=Field<ZoneOutboxTrustedConnectionContext>("_trusted");
        var request=(ZoneGatherPermitRequest2Packet)fixture.GetType().GetMethod("Request",flags).Invoke(fixture,new object[]{1L});
        void Wait(Func<bool> done)
        {
            if (!System.Threading.SpinWait.SpinUntil(done,TimeSpan.FromSeconds(5))) throw new TimeoutException();
        }
        void Check(bool condition) { if(!condition)throw new InvalidOperationException("Unexpected Gather ordering"); }
        Check(gather.TryRequest(request,trusted,out _));
        Wait(()=>authority.Current.PermitPhase==ZoneLifecyclePermitPhase.GrantIntent);
        Wait(()=>runtime.DrainCompletions()>0);
        gather.DrainMainLoop();
        Wait(()=>authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Granted);
        void CheckPending()
        {
            Check(gather.PendingOutboundCountForDrain==0 && !gather.TryDequeueOutbound(out _));
            Check(gather.TryRequest(request,trusted,out var grant) && grant==null);
        }
        CheckPending();
        Console.WriteLine("durable Granted: no outbound or duplicate grant");
        Wait(()=>runtime.DrainCompletions()>0);
        CheckPending();
        Console.WriteLine("runtime completion: no outbound or duplicate grant");
        gather.DrainMainLoop();
        Check(gather.PendingOutboundCountForDrain==1 && gather.TryDequeueOutbound(out var packet) &&
              packet is ZoneGatherPermitGrant2Packet g && g.PermitId==request.PermitId);
        Console.WriteLine("registry drain: one exact grant");
    }
    finally { fixture.TearDown(); }
    return 0;
}

var fixtures = Assembly.GetExecutingAssembly().GetTypes().Where(t => t.Name.StartsWith("Zone") && t.Name.EndsWith("Tests"))
    .Where(t => args.Length == 0 || args.Any(a => a == t.Name || a.StartsWith(t.Name + ".", StringComparison.Ordinal))).OrderBy(t => t.Name);
int passed = 0, failed = 0, unityOnly = 0;
foreach (var fixture in fixtures)
{
    int before = passed;
    var methods = fixture.GetMethods(BindingFlags.Public | BindingFlags.Instance);
    foreach (var test in methods)
    {
        if (args.Length > 0 && !args.Contains(fixture.Name) && !args.Contains(fixture.Name + "." + test.Name)) continue;
        if (fixture == typeof(ZoneOutboxRuntimeHostLifecycleTests) &&
            test.Name == nameof(ZoneOutboxRuntimeHostLifecycleTests.ActiveSessionLookupRejectsAmbiguityAndNeverLeaksMutableAuthority))
        {
            Console.WriteLine($"{fixture.Name}.{test.Name}: Unity EditMode only (EntityHealth component reflection)");
            unityOnly++;
            continue;
        }
        if (fixture == typeof(ZoneTransferDrainCoordinatorTests) &&
            test.Name == nameof(ZoneTransferDrainCoordinatorTests.TrustedReauthenticationCannotClaimRetainedReadyAndCooldownDeadlinesNeverShorten))
        {
            Console.WriteLine($"{fixture.Name}.{test.Name}: Unity EditMode only");
            unityOnly++;
            continue;
        }
        var cases = test.GetCustomAttributes<TestCaseAttribute>().Select(c => c.Arguments).ToList();
        if (test.IsDefined(typeof(TestAttribute))) cases.Add(Array.Empty<object>());
        foreach (var arguments in cases)
        {
            var instance = Activator.CreateInstance(fixture);
            try
            {
                try
                {
                    foreach (var setup in methods.Where(m => m.IsDefined(typeof(SetUpAttribute)))) setup.Invoke(instance, null);
                    test.Invoke(instance, arguments);
                }
                finally
                {
                    foreach (var teardown in methods.Where(m => m.IsDefined(typeof(TearDownAttribute)))) teardown.Invoke(instance, null);
                }
                passed++;
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"{fixture.Name}.{test.Name}({string.Join(",", arguments)}): {error.GetBaseException()}");
            }
        }
    }
    Console.WriteLine($"{fixture.Name}: {passed - before} passed");
}
Console.WriteLine($"Original C# fixtures: {passed} passed, {failed} failed, {unityOnly} Unity EditMode only");
return failed == 0 && passed != 0 ? 0 : 1;

// Unity's NUnit package omits this scheduling attribute. This runner executes every fixture serially.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class NonParallelizableAttribute : Attribute { }

// These methods belong to the Unity component. The single test calling them runs in EditMode.
internal static class GatewayConnector
{
    internal static bool TryBuildTransferredCooldownDeadlines(
        System.Collections.Generic.IReadOnlyList<Seamless.ZoneTransfer.ZoneTransferSkillCooldown> cooldowns,
        long now, out System.Collections.Generic.Dictionary<string,long> deadlines)
        => throw new PlatformNotSupportedException("Run the cooldown test in Unity EditMode");
    internal static bool IsTransferredSkillCooldownElapsed(
        System.Collections.Generic.Dictionary<string,System.Collections.Generic.Dictionary<string,long>> sessions,
        string sessionId, string skillId, long now)
        => throw new PlatformNotSupportedException("Run the cooldown test in Unity EditMode");
}
// Compile-only names used by the excluded EditMode-only reflection test.
internal sealed class EntityHealthDamageAdmission { }
internal sealed class EntityHealth { }
