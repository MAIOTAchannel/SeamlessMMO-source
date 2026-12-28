using GatewayServer.Tests;
using System.Reflection;
using System.Text.Json;

if (args is ["--event-deadline"]) { await EventDeadline.Run(); return; }

// Use the original test fixture and LiteNetLib writer for both sides of the exchange.
var fixture = typeof(GatewayLifecycleRecoveryBootstrapCoordinatorTests);
const BindingFlags methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
Type Nested(string name) => fixture.GetNestedType(name, BindingFlags.NonPublic)!;
object Property(object target, string name) => target.GetType().GetProperty(name, methods)!.GetValue(target)!;
object Call(object target, string method, params object?[] arguments)
{
    var type = target as Type ?? target.GetType();
    var member = type.GetMethods(methods).Single(m => m.Name == method && m.GetParameters().Length == arguments.Length);
    return member.Invoke(target is Type ? null : target, arguments)!;
}
object Construct(Type type, params object[] args) => Activator.CreateInstance(type,methods,null,args,null)!;
string Packet(object packet)
{
    var writer = Call(typeof(LifecycleRecoveryWirePacketTests),"Serialize",packet);
    return Convert.ToBase64String((byte[])Call(writer,"CopyData"));
}
var results = new List<object>();
foreach (var scenario in new[]{"checkpoint","takeover","located-known","located-current-owner","located-new-owner"})
{
    var context = Call(Nested("Context"),"Create",0,1L);
    var source = Construct(Nested("FakeAuthoritySource"),context);
    var progress = Construct(Nested("FakeProgress"));
    using var coordinator = (IDisposable)Call(fixture,"Coordinator",context,source,progress,2,2,null);
    var current = Property(context,"Owner");
    bool locate = scenario is "located-current-owner" or "located-new-owner";
    var oldOwner = scenario is "checkpoint" or "located-current-owner" ? current : Construct(current.GetType(),"gateway-old",7L);
    var recovery = Property(context,"Recovery");
    var old = Call(context,"Claim",recovery,oldOwner,3L,4L);
    var record = scenario == "checkpoint" ? Property(context,"Checkpoint") : recovery;
    var claim = Call(context,"Claim",record,current,scenario switch { "checkpoint" => 3L, "takeover" => 4L, "located-current-owner" => 7L, "located-new-owner" => 9L, _ => 6L },
        scenario switch { "located-known" => 8L, "located-current-owner" => 11L, "located-new-owner" => 13L, _ => 5L });
    string action = scenario == "checkpoint" ? "Checkpoint" : "Takeover";
    var queue = Property(progress,action);
    var responseType = queue.GetType().GetGenericArguments()[0].GetGenericArguments()[0];
    var response = Activator.CreateInstance(responseType)!;
    responseType.GetProperty("Outcome")!.SetValue(response,"Ok");
    responseType.GetProperty("Claim")!.SetValue(response,claim);
    var completed = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(responseType).Invoke(null,[response]);
    Call(queue,"Enqueue",completed);
    object? lookupResponse = null;
    if (locate)
    {
        lookupResponse = Call(context,"Lookup","ClaimExists");
        var lookupTask = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(lookupResponse.GetType()).Invoke(null,[lookupResponse]);
        Call(Property(progress,"Lookup"),"Enqueue",lookupTask);
    }
    var request = locate ? Call(context,"Offer",null,oldOwner,null,null) : scenario == "checkpoint" ? Call(context,"CheckpointRequest",old) : Call(context,"ClaimOffer",old,null,null,null);
    var accept = locate ? "TryAcceptRecoveryOffer" : scenario == "checkpoint" ? "TryAcceptCheckpointRequest" : "TryAcceptClaimRecoveryOffer";
    if (!(bool)Call(coordinator,accept,Property(context,"Peer"),request)) throw new InvalidDataException(accept);
    Call(coordinator,"Tick");
    if (locate) Call(coordinator,"Tick");
    var outbound = new object?[1];
    if (!(bool)Call(coordinator,"TryDequeueControl",outbound)) throw new InvalidDataException("Missing control for "+scenario);
    var ack = Property(outbound[0]!,"Packet");
    var requests = (System.Collections.IList)Property(progress,action+"Requests");
    var lookups = (System.Collections.IList)Property(progress,"LookupRequests");
    results.Add(new {scenario,lookupRequest=locate ? lookups[0] : null,lookupResponse,action,request=Packet(request),httpRequest=requests[0],response,ack=Packet(ack),ackType=ack.GetType().Name});
}
foreach (var scenario in new[]{"confirmed","intent-close","recovered-gather","recovered-event"})
{
    bool completed=scenario=="confirmed", gather=scenario=="recovered-gather", recoveredEvent=scenario=="recovered-event";
    object? secondRequest=null;
    var context = Call(Nested("Context"),"Create",0,1L);
    var source = Construct(Nested("FakeAuthoritySource"),context);
    var progress = Construct(Nested("FakeProgress"));
    var ready = Property(context,completed ? "ReceiptReady" : gather ? "ActiveWithPermit" : recoveredEvent ? "Checkpoint" : "DrainReady");
    var record = Property(context,completed ? "Confirmed" : gather ? "DrainIntentWithPermit" : recoveredEvent ? "DrainingWithPending" : "LifecycleIntent");
    var owner = Property(context,"Owner");
    var previous = Call(context,"Claim",ready,owner,gather || recoveredEvent ? 1L : 2L,completed ? 8L : gather || recoveredEvent ? 2L : 6L);
    var claim = Call(context,"Claim",record,owner,gather || recoveredEvent ? 1L : 2L,completed ? 9L : gather || recoveredEvent ? 3L : 7L);
    var steps = new List<(string Action,object Reply)>();
    void Queue(string action,params (string Key,object Value)[] fields) {
        var queue = Property(progress,action);
        var type = queue.GetType().GetGenericArguments()[0].GetGenericArguments()[0];
        var reply = Activator.CreateInstance(type)!;
        foreach (var field in fields) type.GetProperty(field.Key)!.SetValue(reply,field.Value);
        Call(queue,"Enqueue",typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type).Invoke(null,[reply]));
        steps.Add((action,reply));
    }
    Queue("Checkpoint",("Outcome","Ok"),("Claim",claim));
    if (completed) Queue("Complete",("Outcome","Completed"),("Completion",Call(context,"Completion",record)));
    else if (gather) {
        var lease=Call(context,"GatherLease",claim,record);
        (string,object)[] identity=new[]{"PermitId","CommandEpoch","Sequence","CommandInputHash"}.Select(key=>(key,Property(lease,key))).ToArray();
        void Issue() => Queue("GatherLease",[("Outcome","LeaseIssued"),..identity,("Lease",lease)]);
        Issue(); Queue("GatherQuery",("Outcome","InvalidLease"));
        Issue(); Queue("GatherQuery",[("Outcome","Recorded"),..identity,("RecordedOutcome","Cooldown")]);
    } else if (recoveredEvent) {
        var eventId=(string)Call(fixture,"Id",60);
        var saved=(byte[])Call(context,"SavedEvent",eventId,1L);
        var lease=Call(context,"EventLease",claim,record,eventId,1L,saved);
        var sha=(string)Call(fixture,"Hash",saved);
        void Issue() => Queue("EventLease",("Outcome","LeaseIssued"),("EventId",eventId),("SavedBytesSha256",sha),("Lease",lease));
        Issue();Queue("EventSubmit",("Outcome","InvalidLease"),("EventId",eventId),("SavedBytesSha256",""));
        Issue();Queue("EventSubmit",("Outcome","Ok"),("Recorded",true),("EventId",eventId),("SavedBytesSha256",sha));
        secondRequest=Call(context,"EventOffer",claim,record,eventId,1L,saved);
    } else {
        Queue("Inspect",("Outcome","Ok"),("Classification","PendingClose"),("SourceState","Active"));
        Queue("Advance",("Outcome","Ok"),("Classification","RecordedClose"),("SourceState","Closed"),("SourceFinalSequence",0L));
    }
    using var coordinator = (IDisposable)Call(fixture,"Coordinator",context,source,progress,2,2,null);
    var request = Call(context,"CheckpointRequest",previous,record,ready);
    if (!(bool)Call(coordinator,"TryAcceptCheckpointRequest",Property(context,"Peer"),request)) throw new InvalidDataException(scenario);
    for (int i=0;i<(gather ? 6 : 3);++i) Call(coordinator,"Tick");
    object NextControl() {
        var output = new object?[1];
        if (!(bool)Call(coordinator,"TryDequeueControl",output)) throw new InvalidDataException("Missing "+scenario+" control");
        var packet = Property(output[0]!,"Packet");
        Call(output[0]!,"Complete",true);
        return packet;
    }
    object FirstRequest(string action,int index=0) => ((System.Collections.IList)Property(progress,action+"Requests"))[index]!;
    var ack = NextControl();
    if(secondRequest!=null) {
        var accepted=Call(coordinator,"AcceptRecoveredEventOffer",Property(context,"Peer"),secondRequest);
        if(accepted.ToString()!="Accepted") throw new InvalidDataException(accepted.ToString());
        for(int i=0;i<6;++i) Call(coordinator,"Tick");
    }
    var next = NextControl();
    results.Add(new {scenario,lookupRequest=(object?)null,lookupResponse=(object?)null,action="Checkpoint",
        request=Packet(request),httpRequest=FirstRequest("Checkpoint"),response=steps[0].Reply,
        ack=Packet(ack),ackType=ack.GetType().Name,secondAck=Packet(next),secondRequest=secondRequest==null ? null : Packet(secondRequest),
        follow=steps.Skip(1).Select((s,i)=>new {action=s.Action,request=FirstRequest(s.Action,steps.Take(i+1).Count(other=>other.Action==s.Action)),response=s.Reply}).ToArray()});
}
File.WriteAllText(args.Single(),JsonSerializer.Serialize(results,new JsonSerializerOptions {WriteIndented=true})+Environment.NewLine);
