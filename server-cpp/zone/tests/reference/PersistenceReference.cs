using System;
using System.Linq;
using Seamless.ZoneProgress;
var identity = new ZoneOutboxIdentity("試験-zone", 1, "試験-user", 1, "11111111-1111-4111-8111-111111111111");
var path = new ZoneOutboxStorageLocator(args[0]).GetPath(identity);
var limits = new ZoneOutboxLimits(1, 32768, TimeSpan.FromHours(1), 65536);
var time = DateTime.UnixEpoch;
if (args.Length == 1) Console.WriteLine(path);
else if (args[1] == "create")
{
    using var journal = ZoneDurableOutbox.CreateNew(path, identity, limits, new ReferenceLease(identity));
    var draft = ZoneEventDraft.ZoneVisited("22222222-2222-4222-8222-222222222222");
    if (!journal.TryReserve(draft, time, out var reservation)) throw new Exception("first reservation failed");
    var value = journal.CommitReserved(reservation, time);
    if (journal.TryReserve(draft, time, out _)) throw new Exception("capacity limit bypassed");
    var ack = ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", value.EventId);
    journal.AcknowledgeTerminal(ack);
    try { journal.AcknowledgeTerminal(ack); throw new Exception("duplicate acknowledgement accepted"); }
    catch (InvalidOperationException) { }
    journal.Seal();
}
else if (args[1] is "before-fence" or "after-fence")
{
    using var client = new ZoneOutboxLeaseClient(args[2],
        Environment.GetEnvironmentVariable("ZONE_OUTBOX_LEASE_ACTIVE_SECRET"),
        Environment.GetEnvironmentVariable("ZONE_OUTBOX_LEASE_RECOVERY_SECRET"), TimeSpan.FromSeconds(2));
    var lease = client.Acquire(identity, ZoneOutboxOwnershipMode.Active);
        if (!((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(5),out var proof))
        throw new Exception("holder proof missing");
    System.IO.File.WriteAllText(System.IO.Path.Combine(args[0],"old-proof.json"),
        System.Text.Json.JsonSerializer.Serialize(new { proof.HolderId, proof.RequestId, proof.FencingToken,
            ExpiresUnixMilliseconds=new DateTimeOffset(proof.ExpiresUtc).ToUnixTimeMilliseconds() }));
    var hook = new FenceHook();
    using var journal = ZoneDurableOutbox.CreateNew(path, identity, limits, lease, faults: hook);
    if (!journal.TryReserve(ZoneEventDraft.ZoneVisited("22222222-2222-4222-8222-222222222222"), time, out var reservation))
        throw new Exception("cannot reserve");
    if (args[1] == "before-fence") FenceHook.Pause();
    else hook.Armed = true;
    try { journal.CommitReserved(reservation, time); }
    catch (ZoneOutboxPersistedButFencedException) when (args[1] == "after-fence")
    { Console.WriteLine("persisted but fenced"); return; }
    catch (InvalidOperationException) when (args[1] == "before-fence")
    { Console.WriteLine("fenced before append"); return; }
    throw new Exception("unexpected success after fencing");
}
else if (args[1] == "hold")
{
    using var client=new ZoneOutboxLeaseClient(args[2],Environment.GetEnvironmentVariable("ZONE_OUTBOX_LEASE_ACTIVE_SECRET"),
        Environment.GetEnvironmentVariable("ZONE_OUTBOX_LEASE_RECOVERY_SECRET"),TimeSpan.FromSeconds(2));
    using var lease=client.Acquire(identity,ZoneOutboxOwnershipMode.Active);
    if(!((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.Zero,out var proof)) throw new Exception();
    using var writer=ZoneDurableOutbox.CreateNew(path,identity,limits,lease);
    Console.WriteLine(new DateTimeOffset(proof.ExpiresUtc).ToUnixTimeMilliseconds());
    Console.ReadLine();
}
else if (args[1] == "guardian")
{
    var file=System.IO.Path.Combine(args[0],"guardian-kill-outbox.json");
    var box=GuardianKillOutbox.Load(file);
    if(!box.IsOperational) throw new Exception("guardian load failed");
    var e=box.Append("試験<蘭>","島+","producer","zone","u😺",2,1,0,DateTime.UnixEpoch);
    box.MarkAttempt(e.Sequence,DateTime.UnixEpoch);
}
else if (args[1]=="discover")
{
    var result=new ZoneLifecycleRecoveryDiscovery(args[0],new ZoneOutboxStorageLocator(args[0]),int.Parse(args[5]),long.Parse(args[6]))
        .Discover(args[2],args[3],long.Parse(args[4]));
    Console.WriteLine($"{(int)result.Status} {result.ChargedEntries} {result.ReadBytes}");
    foreach(var candidate in result.Candidates)
        Console.WriteLine($"candidate {(int)candidate.Kind} {candidate.OriginalAuthorityKey} {candidate.StorageIdentitySha256} {candidate.Current.Generation}");
    foreach(var diag in result.Diagnostics) Console.WriteLine($"issue {(int)diag.Kind} {diag.FileName}");
}
else if (args[1].StartsWith("side-"))
{
    string guid = "11111111-1111-4111-8111-111111111111";
    var c2 = new ZoneLifecycleFullC2(2,"session","試験-user",guid,1,1,guid,"gateway",1,guid,
        "11111111111141118111111111111111","zone",1,guid,"Initial","");
    var id = c2.PlacementIdentity();
    var lease = new SideLease(id);
    using var writer = new ZoneLifecycleAuthoritySidecar(args[0],id,1,ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1));
    ZoneLifecycleAuthorityRecord Record(int gen) => new(gen,ZoneLifecycleAuthorityRole.Main,
        (ZoneLifecycleAuthorityPhase)gen,ZoneLifecyclePermitPhase.None,ZoneLifecycleOperationIntent.None,
        ZoneLifecycleRecoveryAction.None,c2,new(id,lease.Mode,1),
        new(id,gen==1 ? ZoneLifecycleOutboxSealState.NeverOpened : ZoneLifecycleOutboxSealState.Open,0,0,-1),
        new(),null,null,null);
    if(args[1]=="side-create") { writer.CreateAuthorized(Record(1),lease); writer.Persist(Record(2),lease); }
    else if(args[1]=="side-next") { writer.OpenExisting(out _); writer.Persist(Record(3),lease); }
    else {
        var status=writer.OpenExisting(out var record);
        Console.WriteLine(status+" "+(record?.Generation ?? 0));
    }
}
else if (args[1] == "long")
{
    using var box=ZoneDurableOutbox.CreateNew(path,identity,limits,new ReferenceLease(identity),new FixedUuid());
    if(!box.TryReserve(ZoneEventDraft.EnemyKilled(new string('a',125)+"敵"),time,out var r)) throw new Exception();
    box.CommitReserved(r,time);
}
else if (args[1] is "finish" or "dump")
{
    using var box=ZoneDurableOutbox.OpenExisting(path,identity,limits,new ReferenceLease(identity));
    if(args[1]=="dump")
    {
        var ids=(System.Collections.Generic.HashSet<string>)typeof(ZoneDurableOutbox)
            .GetField("_issuedEventIds",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance).GetValue(box);
        foreach(var id in ids.OrderBy(x=>x,StringComparer.Ordinal)) Console.WriteLine("issued "+id);
    }
    while(box.ReadOldestPending() is { } p)
    {
        if(args[1]=="dump") Console.WriteLine("pending "+Convert.ToBase64String(p.TransportBytes));
        box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(p.Event,true,"Ok",p.Event.EventId));
    }
    if(args[1]=="finish") box.Seal();
}
else if (args[1] == "recover")
{
    using var journal = ZoneDurableOutbox.OpenExisting(path, identity, limits, new ReferenceLease(identity));
}
else if (args[1] == "inspect")
{
    using var file = System.IO.File.OpenRead(path);
    var state = ZoneDurableOutbox.InspectReadOnly(file, identity, limits,
        new ZoneOutboxInspectionBounds(65536, 1024, TimeSpan.FromSeconds(10)));
    Console.WriteLine($"{state.Status} frame={state.LastFrameSequence} event={state.LastIssuedEventSequence} pending={state.PendingCount} sealed={state.IsSealed} reserved={state.ReservedFutureBytes} offset={state.LastGoodOffset}");
}
else throw new ArgumentException("unknown operation");

sealed class SideLease(ZoneLifecyclePlacementIdentity id) : IZoneLifecycleAuthorityLease
{
    public ZoneLifecyclePlacementIdentity Identity => id;
    public long FencingToken => 1;
    public ZoneLifecycleLeaseMode Mode => ZoneLifecycleLeaseMode.Active;
    public bool IsCurrent => true;
}
sealed class FixedUuid : IZoneOutboxUuidSource
{
    public string NewCanonicalUuid() => "22222222-2222-4222-8222-222222222222";
}
sealed class FenceHook : IZoneOutboxWriteFaultInjector
{
    public bool Armed;
    internal static void Pause()
    {
        Console.WriteLine("ready");
        if (Console.ReadLine() != "resume") throw new Exception("missing resume");
    }
    public void BeforeWrite() { }
    public void BeforeFlush() { }
    public void AfterFlush() { if (Armed) Pause(); }
}

sealed class ReferenceLease(ZoneOutboxIdentity identity) : IZoneOutboxOwnershipLease
{
    public ZoneOutboxIdentity Identity => identity;
    public ZoneOutboxOwnershipMode Mode => ZoneOutboxOwnershipMode.Active;
    public long FencingToken => 1;
    public bool IsCurrent => true;
    public void Dispose() { }
}

namespace Seamless.ZoneProgress
{
    // Interface is declared in the placement runtime, outside the reference project.
    public interface IZoneOutboxOwnershipLeaseProvider
    {
        IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode);
    }
}
