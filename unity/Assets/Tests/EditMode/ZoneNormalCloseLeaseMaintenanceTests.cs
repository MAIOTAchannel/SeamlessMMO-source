using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;

    [TestFixture]
#if !UNITY_5_3_OR_NEWER
    [NonParallelizable]
#endif
public sealed class ZoneNormalCloseLeaseMaintenanceTests
{
    private static object Field(object o,string n) => o.GetType().GetField(n,BindingFlags.Instance|BindingFlags.NonPublic).GetValue(o);
    private static void Set(object o,string n,object v) => o.GetType().GetField(n,BindingFlags.Instance|BindingFlags.NonPublic).SetValue(o,v);
    private static object Call(object o,string n,params object[] a) => o.GetType().GetMethod(n,BindingFlags.Instance|BindingFlags.NonPublic,null,Array.ConvertAll(a,x=>x.GetType()),null).Invoke(o,a);
    private static IDictionary Caps(ZonePlacementOutboxRuntime runtime) => (IDictionary)Field(runtime,"_normalCloseLeases");
    private static void Drain(ZoneOutboxRuntimeHost host,Func<bool> done)
    { var timer=Stopwatch.StartNew();while(!done()&&timer.Elapsed<TimeSpan.FromSeconds(3)){host.DrainCompletions();Thread.Sleep(2);}Assert.That(done(),Is.True); }

    [TestCase("malformed")][TestCase("tuple")][TestCase("retirement")][TestCase("trusted")]
    public void UnverifiedBeginCannotRegisterLeaseMaintenance(string variant)
    {
        var f=new ZoneNormalCloseCoordinatorTests();f.SetUp();
        try
        {
            var runtime=(ZonePlacementOutboxRuntime)Field(f,"_runtime");var close=(ZoneNormalCloseCoordinator)Field(f,"_close");
            var packet=(ZoneNormalCloseBegin2Packet)Call(f,"Begin");var trusted=(ZoneOutboxTrustedConnectionContext)Field(f,"_trusted");
            if(variant=="malformed")packet.ProtocolVersion=0;if(variant=="tuple")packet.ConsumerEpoch++;
            if(variant=="retirement")packet.RetirementId="not-canonical";
            if(variant=="trusted")trusted=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>false);
            Assert.That(close.TryBegin(packet,trusted,out _),Is.False);Assert.That(Caps(runtime).Count,Is.Zero);
        }
        finally { f.TearDown(); }
    }

    [Test]
    public void ValidatedCapacityDeferredBeginOwnsExactlyOneMaintenanceCapability()
    {
        var f=new ZoneNormalCloseCoordinatorTests();f.SetUp();
        var runtime=(ZonePlacementOutboxRuntime)Field(f,"_runtime");int held=(int)Field(runtime,"_heldControlJobs");
        try
        {
            Set(runtime,"_heldControlJobs",(int)Field(runtime,"_maxControlJobs"));
            var close=(ZoneNormalCloseCoordinator)Field(f,"_close");var begin=(ZoneNormalCloseBegin2Packet)Call(f,"Begin");var trusted=(ZoneOutboxTrustedConnectionContext)Field(f,"_trusted");
            Assert.That(close.TryBegin(begin,trusted,out _),Is.True);Assert.That(Caps(runtime).Count,Is.EqualTo(1));
            Assert.That(close.TryBegin(begin,trusted,out _),Is.True);Assert.That(Caps(runtime).Count,Is.EqualTo(1));
            var join=(ClientJoin2Packet)Field(f,"_join");Assert.That(runtime.GetState(join.PlacementId),Is.EqualTo(ZonePlacementOutboxState.Active));
            close.Dispose();Assert.That(Caps(runtime).Count,Is.Zero);
        }
        finally { Set(runtime,"_heldControlJobs",held);f.TearDown(); }
    }

    [TestCase("peer")][TestCase("cancel")][TestCase("lease")][TestCase("shutdown")]
    public void QueuedSingleFlightMaintenanceCannotReviveAfterInvalidation(string variant)
    {
        var f=new ZoneNormalCloseCoordinatorTests();f.SetUp();
        var runtime=(ZonePlacementOutboxRuntime)Field(f,"_runtime");var host=(ZoneOutboxRuntimeHost)Field(f,"_host");var worker=(ZoneProgressPersistenceWorker)Call(f,"Worker");
        using var blocked=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        long ticks=Stopwatch.GetTimestamp();Set(runtime,"_monotonicTicks",new Func<long>(()=>ticks));
        try
        {
            var ready=(ZoneNormalCloseReady2Packet)Call(f,"BeginReady");var cap=Caps(runtime)[ready.PlacementId];
            var c2=(ZoneLifecycleFullC2)Field(cap,"OriginalC2");
            Assert.That(worker.TryEnqueue("lease-test-block",()=>{blocked.Set();release.Wait();}),Is.True);Assert.That(blocked.Wait(1000),Is.True);
            ticks+=6L*Stopwatch.Frequency;
            runtime.DrainCompletions();Assert.That((bool)Field(cap,"Busy"),Is.True);
            int outstanding=runtime.OutstandingTicketCount;
            for(int n=0;n<20;n++)runtime.DrainCompletions();Assert.That(runtime.OutstandingTicketCount,Is.EqualTo(outstanding),"one in-flight maintenance only");
            if(variant=="peer") { Set(cap,"Trusted",new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>false));runtime.DrainCompletions(); }
            if(variant=="cancel") runtime.CancelNormalCloseLease(c2,ready.RetirementId);
            if(variant=="lease")Set(Field(f,"_provider"),"Current",false);
            if(variant=="shutdown")runtime.RequestShutdown();
            release.Set();Drain(host,()=>!(bool)Field(cap,"Busy"));
            Assert.That(Field(cap,"LastProof"),Is.Null,"invalidated work must never apply a proof");
            Assert.That((int)Field(f,"_close").GetType().GetProperty("CountForTests",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(Field(f,"_close")),Is.EqualTo(1));
            Assert.That(host.TryClaimSourceRetired(out _),Is.False);
        }
        finally { release.Set();Set(Field(f,"_provider"),"Current",true);f.TearDown(); }
    }

    [Test]
    public void LegalLifecycleProgressDoesNotLoseSingleLeaseResponsibilityAndTerminalDisposeCancelsIt()
    {
        var f=new ZoneNormalCloseCoordinatorTests();f.SetUp();
        try
        {
            var runtime=(ZonePlacementOutboxRuntime)Field(f,"_runtime");
            f.LifecycleRetirementFlushesRecordedAcceptedReceiptReadyAndConfirmedBeforeEachEffect();
            Assert.That(Caps(runtime).Count,Is.Zero);
        }
        finally { f.TearDown(); }
    }
}
