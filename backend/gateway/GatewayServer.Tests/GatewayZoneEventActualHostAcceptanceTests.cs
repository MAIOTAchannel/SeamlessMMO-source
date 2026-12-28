extern alias gatewayapp;

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GatewayServer;
using Grpc.Core;
using LiteNetLib;
using LiteNetLib.Utils;
using Production = gatewayapp::GatewayServer;
using Seamless.Progression;
using StackExchange.Redis;

namespace GatewayServer.Tests;

/// <summary>Exercises the E2a worker through the executable host, a real ZoneManager lease endpoint, and UDP.</summary>
[Collection(RedisCollection.Name)]
public sealed class GatewayZoneEventActualHostAcceptanceTests(RedisContainerFixture fixture)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExecutableHost_DisconnectRetiresWithoutSuccessorAndBlocksRegisterUntilApplied(bool freshAuthentication, bool loseZoneBeforeDisconnect)
        => await RunDisconnectRetirement(freshAuthentication, loseZoneBeforeDisconnect, expireDeadline: false);

    /// <summary>
    /// 退役が始まって進んでいる間は、期限を過ぎても打ち切らない。打ち切りのログは出ず、
    /// 「長引いている」ログが、期限と同じ間隔で出る。止まっている段階（ここではゾーンの CloseReady 待ち）が分かる。
    /// </summary>
    [Fact]
    public async Task ExecutableHost_DisconnectRetirementPastDeadlineIsLoggedAsStillRunningAtTheDeadlineInterval()
        => await RunDisconnectRetirement(freshAuthentication: false, loseZoneBeforeDisconnect: false, expireDeadline: true);

    /// <summary>同時実行数の上限で待たされた件数のログは、件数が変わったときだけ出る。</summary>
    [Fact]
    public void NormalDisconnectCapacityWaitIsLoggedOnlyWhenTheCountChanges()
    {
        var lines = new List<string>();
        Action<string> previous = Production.GateWayServer.NormalDisconnectDiagnosticLog;
        MethodInfo log = typeof(Production.GateWayServer).GetMethod("LogNormalDisconnectCapacityWait", BindingFlags.Static | BindingFlags.NonPublic)!;
        FieldInfo logged = typeof(Production.GateWayServer).GetField("_loggedNormalDisconnectCapacityWaiting", BindingFlags.Static | BindingFlags.NonPublic)!;
        object before = logged.GetValue(null)!;
        Production.GateWayServer.NormalDisconnectDiagnosticLog = lines.Add;
        try
        {
            logged.SetValue(null, 0);
            foreach (int waiting in new[] { 0, 3, 3, 3, 1, 0, 0 }) log.Invoke(null, [waiting, 4]);
            Assert.Equal(3, lines.Count);
            Assert.StartsWith("[DBG-DISCONNECT] RetirementCapacityWait waiting=3 ", lines[0]);
            Assert.EndsWith(" limit=4", lines[0]);
            Assert.Contains(" waiting=1 ", lines[1]); Assert.Contains(" waiting=0 ", lines[2]);
            Assert.All(lines, line => Assert.Matches(@"\A\[DBG-DISCONNECT\] RetirementCapacityWait waiting=\d+ pending=\d+ retained=\d+ limit=\d+\z", line));
        }
        finally { logged.SetValue(null, before); Production.GateWayServer.NormalDisconnectDiagnosticLog = previous; }
    }

    /// <summary>
    /// 通常切断の退役が始まった後に期限（製品の既定は 30 秒）を過ぎても、退役は打ち切られず、終わるまで続く。
    /// その間、同じ利用者の入場は SessionRetiring（再試行できる拒否）で拒否される。止まっていた応答が届いて
    /// 退役が終わると、入場できる。
    /// 以前は、期限で退役を打ち切り、調整役に RecoveryRequired の状態が残って、Gateway を止めるまで
    /// 入場が RecoveryRequired で拒否され続けた（T24 の記録）。
    /// 試すのは 4 つの段階。Draining と AwaitingSourceRetireConfirmQueue は試していない。
    /// </summary>
    [Theory]
    [InlineData("AwaitingCloseReady")]
    [InlineData("ClosingPlacement")]
    [InlineData("AwaitingSourceReceipt")]
    [InlineData("AwaitingDisconnectApplied")]
    public async Task RetirementPastDeadlineAfterBeginKeepsRunningAndAdmitsTheUserOnceItCompletes(string phase)
        => await RunDisconnectRetirement(freshAuthentication: true, loseZoneBeforeDisconnect: false, expireDeadline: false, lockoutPhase: phase);

    /// <summary>
    /// 長引いた退役が後から終わる。Progress が close に応えないまま、期限の何倍もの時間が過ぎる。
    /// その間「長引いている」ログは期限の間隔でしか出ない。応答が返ると退役が終わり、入場できる。
    /// </summary>
    [Fact]
    public async Task RetirementHeldByProgressForManyDeadlinesCompletesWhenProgressAnswers()
        => await RunDisconnectRetirement(freshAuthentication: true, loseZoneBeforeDisconnect: false, expireDeadline: false, lockoutPhase: "LongRunning");

    /// <summary>
    /// Progress の close が Unavailable を返す間、同じ final sequence でやり直す。やり直しは、その場では始まらず、
    /// 100 ミリ秒から倍々の間隔を置く。Ok が返ると退役が終わり、入場できる。
    /// </summary>
    [Fact]
    public async Task RetirementRetriesAnUnavailableCloseWithBackoffUntilItSucceeds()
        => await RunDisconnectRetirement(freshAuthentication: true, loseZoneBeforeDisconnect: false, expireDeadline: false, lockoutPhase: "CloseRetries");

    /// <summary>
    /// 既知の締め出し（未修正、範囲外）。期限切れ以外の入口は残っている。
    /// 進んでいた退役が、期限を過ぎた後で、Progress の close の再試行できない結果によって止まる。
    /// 調整役の状態は RecoveryRequired になり、その時点で切断は打ち切られ（RetirementDeadlineExceeded phase=RecoveryRequired）、
    /// 入場の拒否は SessionRetiring から RecoveryRequired に変わる。この状態は Gateway を止めるまで残る。
    /// 直したときは、このテストの期待値を書き換える。
    /// </summary>
    [Fact]
    public async Task KnownLockout_NonRetryableCloseAfterTheDeadlineStillLeavesTheUserRejected()
        => await RunDisconnectRetirement(freshAuthentication: true, loseZoneBeforeDisconnect: false, expireDeadline: false, lockoutPhase: "RecoveryAfterDeadline");

    /// <summary>
    /// 比較のための場合。退役を始める前に期限が切れたときは、調整役に状態が残らない。
    /// 同じ利用者の次の入場が、置き換えとして古い置き換え元を退役させ、入場できる。
    ///
    /// これは、退役を始められる状態に戻っている場合に限る。実環境で 30 秒のあいだ退役を始められないのは、
    /// 調整役が開始を拒否し続けた場合（上限、採取の permit の drain）か、転送の義務が残っていた場合で、
    /// 同じ拒否は次の入場の置き換えの開始にも働く。このテストは、期限を 0 にして「妨げがないのに開始前に切れた」
    /// 状態を作っている。調整役に状態が残らなければ入場できる、ということだけを示す。
    /// </summary>
    [Fact]
    public async Task RetirementDeadlineBeforeBeginIsRecoveredByTheNextHelloOnceBeginIsPossible()
        => await RunDisconnectRetirement(freshAuthentication: true, loseZoneBeforeDisconnect: false, expireDeadline: false, lockoutPhase: "NotStarted");

    private static async Task ObserveRetirementPastDeadline(string mode, Production.GatewayRunHandle host, EventAndValidatorHandler wire, ZonePeer zone,
        AdmissionClient client, AdmissionClient retry, Func<string,string[]> logged)
    {
        if (mode=="NotStarted")
        {
            // 退役を始める前に期限が切れる。調整役に状態がないので、次の入場が置き換えとして進む。
            Production.GateWayServer.NormalDisconnectRetirementDeadline=TimeSpan.Zero;
            client.Disconnect();
            await PumpUntil(()=>logged("RetirementDeadlineExceeded").Length==1,host,client,zone);
            Assert.Matches(@" retirement=none elapsedMs=\d+ pending=1 retained=1 phase=NotStarted deadlineMs=0\z",logged("RetirementDeadlineExceeded")[0]);
            await PumpForAsync(host,[client],[zone],30);
            retry.Connect(host.ClientPort);
            await PumpUntil(()=>retry.Connected,host,[client,retry],zone); retry.SendHello();
            Assert.Equal((1,1,1),Production.GateWayServer.GetNormalDisconnectCountsForTests());
            await PumpUntil(()=>zone.NormalCloseBegins.Count>0,host,[client,retry],zone);
            Assert.Empty(retry.Rejected);
            zone.SendNormalCloseReady(zone.NormalCloseBegins[^1],false);
            await PumpUntil(()=>zone.SourceRetires.Count>0,host,[client,retry],zone);
            Assert.Single(wire.CloseRequests);
            zone.SendSourceRetireReceipt(zone.SourceRetires[^1],false);
            await PumpUntil(()=>retry.Accepted.Count==1,host,[client,retry],zone);
            Assert.Empty(retry.Rejected);
            Assert.Equal(2,Unique(zone.Commits).Length);
            Assert.Equal((0,0,0),Production.GateWayServer.GetNormalDisconnectCountsForTests());
            return;
        }
        string phase=mode switch { "LongRunning" or "CloseRetries"=>"ClosingPlacement", "RecoveryAfterDeadline"=>"AwaitingCloseReady", _=>mode };

        // (a) 切断し、退役を指定の段階まで進めて止める。
        if (mode=="CloseRetries") { for (int i=0;i<3;i++) wire.CloseOutcomes.Enqueue("Unavailable"); }
        else if (phase=="ClosingPlacement") wire.HoldCloseResponse=true; // Progress が close に応えない
        client.Disconnect();
        await PumpUntil(()=>zone.NormalCloseBegins.Count>0,host,client,zone);
        if (phase!="AwaitingCloseReady")
        {
            zone.SendNormalCloseReady(zone.NormalCloseBegins[0],false);
            if (phase=="ClosingPlacement") await PumpUntil(()=>wire.CloseRequests.Count>0,host,client,zone);
            else
            {
                await PumpUntil(()=>zone.SourceRetires.Count>0,host,client,zone);
                if (phase=="AwaitingDisconnectApplied")
                {
                    zone.SendSourceRetireReceipt(zone.SourceRetires[0],false);
                    await PumpUntil(()=>zone.SourceRetireConfirms.Count>0,host,client,zone);
                }
            }
        }

        if (mode=="CloseRetries")
        {
            // Unavailable が 3 回、4 回目が Ok。やり直しは同じ placement、同じ final sequence で送られる。
            await PumpUntil(()=>wire.CloseRequests.Count==4,host,client,zone);
            Assert.Single(wire.CloseRequests.Select(request=>(request.Placement.PlacementId,request.FinalSequence)).Distinct());
            // その場では始まらない。間隔は 100、200、400 ミリ秒（測定の誤差を見て、少し短い値と比べる）。
            IReadOnlyList<long> at=wire.CloseRequestTimestamps;
            double[] gaps=[.. Enumerable.Range(0,3).Select(i=>System.Diagnostics.Stopwatch.GetElapsedTime(at[i],at[i+1]).TotalMilliseconds)];
            Assert.True(gaps[0]>=95 && gaps[1]>=190 && gaps[2]>=380,string.Join(", ",gaps.Select(gap=>gap.ToString("0"))));
            await PumpUntil(()=>zone.SourceRetires.Count>0,host,client,zone);
            Assert.Equal(4,wire.CloseRequests.Count); // Ok の後は、やり直さない
            zone.SendSourceRetireReceipt(zone.SourceRetires[0],false);
            await PumpUntil(()=>zone.SourceRetireConfirms.Count>0,host,client,zone);
            zone.SendNormalRetirementApplied(zone.SourceRetireConfirms[0]);
            await PumpUntil(()=>Production.GateWayServer.GetNormalDisconnectCountsForTests()==(0,0,0),host,client,zone);
            Assert.Single(logged("RetirementCompleted")); Assert.Empty(logged("RetirementDeadlineExceeded"));
            retry.Connect(host.ClientPort);
            await PumpUntil(()=>retry.Connected,host,[client,retry],zone); retry.SendHello();
            await PumpUntil(()=>retry.Accepted.Count==1,host,[client,retry],zone);
            Assert.Empty(retry.Rejected);
            return;
        }

        // 期限を過ぎさせる。製品と同じ判定（切断からの経過時間 >= NormalDisconnectRetirementDeadline）を通す。
        // 30 秒待つ代わりに、期限の値を縮める。
        await PumpUntil(()=>logged("RetirementPhase").Any(line=>line.EndsWith(" phase="+phase,StringComparison.Ordinal)),host,client,zone);
        int deadlineMs=mode=="LongRunning"?200:1;
        Production.GateWayServer.NormalDisconnectRetirementDeadline=TimeSpan.FromMilliseconds(deadlineMs);
        long sinceDeadlineSet=System.Diagnostics.Stopwatch.GetTimestamp();

        // (b) 期限を過ぎた後に、同じ利用者が入場しようとする。再試行できる拒否になる。
        retry.Connect(host.ClientPort);
        await PumpUntil(()=>retry.Connected,host,[client,retry],zone);
        await PumpUntil(()=>System.Diagnostics.Stopwatch.GetElapsedTime(sinceDeadlineSet).TotalMilliseconds>deadlineMs+50,host,[client,retry],zone);
        retry.SendHello();
        await PumpUntil(()=>retry.Rejected.Count==1,host,[client,retry],zone);
        Assert.Equal("SessionRetiring",retry.Rejected[0].Reason);
        Assert.Empty(retry.Accepted);
        // 打ち切っていない。「長引いている」ログが、止まっている段階つきで出る。
        Assert.Empty(logged("RetirementDeadlineExceeded"));
        await PumpUntil(()=>logged("RetirementStillRunning").Length>=1,host,[client,retry],zone);
        Assert.EndsWith(" phase="+phase,logged("RetirementStillRunning")[0]);
        Assert.Equal(0,Production.GateWayServer.GetNormalDisconnectCountsForTests().RecoveryRequired);

        if (mode=="LongRunning")
        {
            // 期限の何倍もの時間、Progress が応えない。ログは期限の間隔でしか出ない。
            await PumpUntil(()=>logged("RetirementStillRunning").Length>=5,host,[client,retry],zone);
            await PumpForAsync(host,[client,retry],[zone],60);
            double elapsedMs=System.Diagnostics.Stopwatch.GetElapsedTime(sinceDeadlineSet).TotalMilliseconds;
            Assert.InRange(logged("RetirementStillRunning").Length,5,(int)(elapsedMs/deadlineMs)+2);
            Assert.All(logged("RetirementStillRunning"),line=>Assert.EndsWith(" phase=ClosingPlacement",line));
            Assert.Empty(logged("RetirementDeadlineExceeded"));
        }

        if (mode=="RecoveryAfterDeadline")
        {
            // 範囲外の入口。close が再試行できない結果を返すと、調整役は退役を止める。
            wire.CloseOutcomes.Enqueue("InvalidPlacement");
            zone.SendNormalCloseReady(zone.NormalCloseBegins[0],false);
            await PumpUntil(()=>logged("RetirementDeadlineExceeded").Length==1,host,[client,retry],zone);
            Assert.Matches(@" retirement=[0-9a-f-]{36} elapsedMs=\d+ pending=1 retained=1 phase=RecoveryRequired deadlineMs=1\z",logged("RetirementDeadlineExceeded")[0]);
            Assert.Single(wire.CloseRequests); // やり直さない
            Assert.Equal((1,1,1),Production.GateWayServer.GetNormalDisconnectCountsForTests());
            retry.SendHello();
            await PumpUntil(()=>retry.Rejected.Count==2,host,[client,retry],zone);
            Assert.Equal("RecoveryRequired",retry.Rejected[1].Reason);
            Assert.Empty(retry.Accepted); Assert.Empty(logged("RetirementCompleted"));
            return;
        }

        // (c) 止まっていた応答が届く。退役は続きから進んで終わり、入場できる。
        if (phase=="AwaitingCloseReady") zone.SendNormalCloseReady(zone.NormalCloseBegins[0],false);
        if (phase=="ClosingPlacement") wire.ReleaseCloseResponse();
        if (phase is "AwaitingCloseReady" or "ClosingPlacement") await PumpUntil(()=>zone.SourceRetires.Count>0,host,[client,retry],zone);
        if (phase!="AwaitingDisconnectApplied")
        {
            zone.SendSourceRetireReceipt(zone.SourceRetires[0],false);
            await PumpUntil(()=>zone.SourceRetireConfirms.Count>0,host,[client,retry],zone);
        }
        zone.SendNormalRetirementApplied(zone.SourceRetireConfirms[0]);
        await PumpUntil(()=>Production.GateWayServer.GetNormalDisconnectCountsForTests()==(0,0,0),host,[client,retry],zone);
        Assert.Single(logged("RetirementCompleted")); Assert.Empty(logged("RetirementDeadlineExceeded"));
        Assert.Single(wire.CloseRequests.Select(request=>(request.Placement.PlacementId,request.FinalSequence)).Distinct());
        retry.SendHello();
        await PumpUntil(()=>retry.Accepted.Count==1,host,[client,retry],zone);
        Assert.Single(retry.Rejected); // 受理の前に拒否されたのは、退役中の 1 回だけ
        Assert.Equal(2,Unique(zone.Commits).Length);
    }

    private async Task RunDisconnectRetirement(bool freshAuthentication, bool loseZoneBeforeDisconnect, bool expireDeadline, string? lockoutPhase = null)
    {
        await using var redis = new OwnedDisconnectRedisFixture();
        await redis.StartAsync();
        string user="disconnect-owner", auth=Guid.NewGuid().ToString("D"), managerId=Guid.NewGuid().ToString("D");
        string prefix="stage6-disconnect-"+Guid.NewGuid().ToString("N");
        await using var manager=await ZoneManagerHost.StartAsync(redis.ConnectionString,prefix);
        Production.GatewayRunHandle? host=null;
        using var wire=new EventAndValidatorHandler(manager.Origin,()=>host is null?(1,"catalog"):(host.CatalogVersion,host.CatalogFingerprint));
        using var zone=new ZonePeer(managerId,"Zone_Disconnect",71,1)
            { NormalCloseFinalSequence=19, AutoNormalCloseReady=false, AutoSourceRetireReceipt=false };
        Assert.True(zone.Start());
        using var topology=ConnectionMultiplexer.Connect(redis.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(),prefix,managerId,"Zone_Disconnect",71,zone.Port);
        using var client=new AdmissionClient(user,auth,observePackets:true);
        using var retry=new AdmissionClient(user,freshAuthentication?Guid.NewGuid().ToString("D"):auth,observePackets:true);
        Assert.True(client.Start()); Assert.True(retry.Start());
        TextWriter previousOut=Console.Out, previousError=Console.Error;
        Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null);
        // 退役の診断ログを集める。出るのはセッション ID、退役 ID、段階、経過時間、件数だけであることも確かめる。
        var retirementLog=new List<string>();
        Action<string> previousRetirementLog=Production.GateWayServer.NormalDisconnectDiagnosticLog;
        TimeSpan previousDeadline=Production.GateWayServer.NormalDisconnectRetirementDeadline;
        Production.GateWayServer.NormalDisconnectDiagnosticLog=line=>{ lock(retirementLog) retirementLog.Add(line); };
        string[] Logged(string name){ lock(retirementLog) return retirementLog.Where(line=>line.StartsWith("[DBG-DISCONNECT] "+name+" session="+auth+" ",StringComparison.Ordinal)).ToArray(); }
        void AssertRetirementLogHasNoIdentity()
        {
            lock(retirementLog)
            {
                Assert.NotEmpty(retirementLog);
                Assert.All(retirementLog,line=>
                {
                    Assert.StartsWith("[DBG-DISCONNECT] Retirement",line);
                    Assert.DoesNotContain(user,line,StringComparison.Ordinal);
                    Assert.DoesNotContain("secret",line,StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(ConnectionKey,line,StringComparison.Ordinal);
                    Assert.DoesNotContain('\n',line);
                });
            }
        }
        try
        {
            var security=Production.GatewaySecurityOptions.FromEnvironment(name=>name switch
            {
                "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-zone-event-auth-secret",
                "GATEWAY_SERVER_SECRET"=>ServerSecret,"GATEWAY_CONNECTION_KEY"=>ConnectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote",
                "PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/","PROGRESS_SERVICE_SECRET"=>"synthetic-disconnect-progress-secret",
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>ValidatorSecret,"ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE"=>"redis","GATEWAY_REDIS_CONNECTION_STRING"=>redis.ConnectionString,"GATEWAY_REDIS_PREFIX"=>prefix,_=>null,
            });
            host=Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-disconnect":null,"host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,redis.ConnectionString,prefix),DateTime.UtcNow,manager.Origin,
                Production.GatewayProgressStartupPath.Remote,0,0,2,wire,new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,
                new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=managerId,ZoneName="Zone_Disconnect",Ip="127.0.0.1",Port=zone.Port}),
                ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2));
            client.Connect(host.ClientPort);
            await PumpUntil(()=>client.Connected,host,client,zone); client.SendHello();
            await PumpUntil(()=>client.Accepted.Count==1 && Unique(zone.Commits).Length==1 && host.PendingZoneAdmissionCommitCount==0,host,client,zone);
            var source=zone.Commits[0];
            Assert.True(host.TryGetSession(auth,out var admittedSession));
            Type gatewayType=typeof(Production.GateWayServer);
            Type pendingType=gatewayType.GetNestedType("PendingJoin",BindingFlags.NonPublic)!;
            ConstructorInfo pendingConstructor=pendingType.GetConstructors(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance).Single();
            object pending=pendingConstructor.Invoke(pendingConstructor.GetParameters().Select(p=>p.Name switch
            {
                "Session"=>admittedSession,"IsInitialJoin"=>false,_=>p.DefaultValue
            }).ToArray());
            pending=gatewayType.GetMethod("CapturePendingJoinFence",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[pending])!;
            MethodInfo pendingCurrent=gatewayType.GetMethod("IsPendingJoinCurrent",BindingFlags.Static|BindingFlags.NonPublic)!;
            Assert.True((bool)pendingCurrent.Invoke(null,[pending])!);
            if (loseZoneBeforeDisconnect)
            {
                zone.DisconnectGateway();
                await PumpUntil(()=>admittedSession!.ZonePeer is null,host,client,zone);
                client.Disconnect();
                await PumpUntil(()=>Production.GateWayServer.GetNormalDisconnectCountsForTests().RecoveryRequired==1,host,client,zone);
                Assert.Equal((1,1,1),Production.GateWayServer.GetNormalDisconnectCountsForTests());
                // 切断の時点で現行のゾーンがないので、退役は始まらず、回復に回したことが 1 行で分かる。
                string recovery=Assert.Single(Logged("RetirementRecoveryRequired"));
                Assert.Contains(" retirement=none ",recovery); Assert.EndsWith(" cause=NoCurrentSourceAtDisconnect",recovery);
                Assert.Empty(Logged("RetirementBegin")); AssertRetirementLogHasNoIdentity();
                Assert.True(host.TryGetSession(auth,out var preserved)); Assert.Same(admittedSession,preserved);
                Assert.False((bool)pendingCurrent.Invoke(null,[pending])!);
                retry.Connect(host.ClientPort);
                await PumpUntil(()=>retry.Connected,host,[client,retry],zone); retry.SendHello();
                await PumpUntil(()=>retry.Rejected.Count>0,host,[client,retry],zone);
                // A disconnect that already needs recovery is handed to the existing recovery path instead of
                // rejecting as SessionRetiring indefinitely; it still neither closes nor registers anything.
                Assert.Equal("RecoveryRequired",retry.Rejected[^1].Reason);
                await PumpForAsync(host,[client,retry],[zone],50);
                Assert.Empty(wire.CloseRequests); Assert.Empty(zone.NormalCloseBegins);
                Assert.Equal(1,wire.RegisterCount); Assert.Single(Unique(zone.Commits));
                return;
            }
            if (lockoutPhase is not null)
            {
                await ObserveRetirementPastDeadline(lockoutPhase,host,wire,zone,client,retry,Logged);
                return;
            }
            client.Disconnect();
            await PumpUntil(()=>zone.NormalCloseBegins.Count>0,host,client,zone);
            // 退役の開始が 1 行出る。待ち行列の長さ（pending）と経過時間が付く。
            string begun=Assert.Single(Logged("RetirementBegin"));
            Assert.Matches(@" retirement=[0-9a-f-]{36} elapsedMs=\d+ pending=1 retained=1 result=Started retryExponent=\d+\z",begun);
            if (expireDeadline)
            {
                // ゾーンが CloseReady を返さないまま期限を過ぎる。期限は 200 ミリ秒にして、間隔を見られるようにする。
                Production.GateWayServer.NormalDisconnectRetirementDeadline=TimeSpan.FromMilliseconds(200);
                long sinceDeadlineSet=System.Diagnostics.Stopwatch.GetTimestamp();
                await PumpUntil(()=>Logged("RetirementStillRunning").Length>=3,host,client,zone);
                await PumpForAsync(host,[client],[zone],60);
                string[] running=Logged("RetirementStillRunning");
                Assert.Matches(@" retirement=[0-9a-f-]{36} elapsedMs=\d+ pending=1 retained=1 phase=AwaitingCloseReady\z",running[0]);
                Assert.All(running,line=>Assert.Contains(begun.Split(' ').Single(part=>part.StartsWith("retirement=",StringComparison.Ordinal)),line));
                // 毎周は出ない。期限と同じ間隔で 1 行ずつ。
                double elapsedMs=System.Diagnostics.Stopwatch.GetElapsedTime(sinceDeadlineSet).TotalMilliseconds;
                Assert.InRange(running.Length,3,(int)(elapsedMs/200)+2);
                // 打ち切っていない。
                Assert.Empty(Logged("RetirementDeadlineExceeded")); Assert.Empty(Logged("RetirementCompleted"));
                Assert.Equal((1,0,1),Production.GateWayServer.GetNormalDisconnectCountsForTests());
                AssertRetirementLogHasNoIdentity();
                return;
            }
            Assert.False((bool)pendingCurrent.Invoke(null,[pending])!);
            object destination=((System.Collections.IDictionary)gatewayType.GetField("ZonesByManagerId",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!)[managerId]!;
            int joinsBeforeLateCallback=zone.ClientJoins.Count;
            // Deliver the previously frozen asynchronous resolution after detach while the exact
            // directory reference is intentionally retained. It must not restart a handoff/join.
            gatewayType.GetMethod("CompleteResolvedZone",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[pending,destination]);
            await PumpForAsync(host,[client],[zone],20);
            Assert.Equal(joinsBeforeLateCallback,zone.ClientJoins.Count);
            Assert.Empty(zone.TransferHandoffs);
            Assert.True(host.TryGetSession(auth,out var afterLateCallback)); Assert.Same(admittedSession,afterLateCallback);
            Assert.False((bool)typeof(Production.GateWayServer).GetMethod("IsUserOnline",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[user])!);
            Assert.DoesNotContain(user,(IEnumerable<string>)typeof(Production.GateWayServer).GetMethod("EnumerateOnlineUserIds",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,null)!);
            zone.SendNormalCloseReady(zone.NormalCloseBegins[0],true);
            await PumpForAsync(host,[client],[zone],20);
            Assert.Empty(wire.CloseRequests);
            zone.SendNormalCloseReady(zone.NormalCloseBegins[0],false);
            await PumpUntil(()=>zone.SourceRetires.Count>0,host,client,zone);
            zone.SendSourceRetireReceipt(zone.SourceRetires[0],true);
            await PumpForAsync(host,[client],[zone],20);
            Assert.True(host.TryGetSession(auth,out _));
            Assert.Empty(zone.SourceRetireConfirms);
            zone.SendSourceRetireReceipt(zone.SourceRetires[0],false);
            await PumpUntil(()=>zone.SourceRetireConfirms.Count>0,host,client,zone);
            Assert.Single(wire.CloseRequests); Assert.Equal(19,wire.CloseRequests[0].FinalSequence);
            Assert.Equal(source.PlacementId,wire.CloseRequests[0].Placement.PlacementId);
            Assert.Equal(1,Production.GateWayServer.GetNormalDisconnectCountsForTests().Pending);
            Assert.False(host.TryGetSession(auth,out _)); // Local detach follows durable Close and exact source receipt.
            retry.Connect(host.ClientPort);
            await PumpUntil(()=>retry.Connected,host,[client,retry],zone); retry.SendHello();
            await PumpUntil(()=>retry.Rejected.Count>0,host,[client,retry],zone);
            Assert.Equal("SessionRetiring",retry.Rejected[^1].Reason); Assert.Equal(1,wire.RegisterCount);
            var applied=zone.SendNormalRetirementApplied(zone.SourceRetireConfirms[0]);
            await PumpUntil(()=>zone.NormalRetirementAppliedReceipts.Count>0 && Production.GateWayServer.GetNormalDisconnectCountsForTests().Pending==0,host,[client,retry],zone);
            Assert.Equal((0,0,0),Production.GateWayServer.GetNormalDisconnectCountsForTests());
            // 完了が 1 行出る。途中の段階は、進んだときだけ 1 行ずつ出ている。
            string completed=Assert.Single(Logged("RetirementCompleted"));
            Assert.Contains(begun.Split(' ').Single(part=>part.StartsWith("retirement=",StringComparison.Ordinal)),completed);
            Assert.Contains(" pending=0 ",completed);
            string[] phases=Logged("RetirementPhase").Select(line=>line[(line.LastIndexOf("phase=",StringComparison.Ordinal)+6)..]).ToArray();
            Assert.Equal(phases.Distinct().Count(),phases.Length);
            Assert.Contains("AwaitingCloseReady",phases); Assert.Contains("AwaitingDisconnectApplied",phases);
            Assert.Empty(Logged("RetirementDeadlineExceeded")); Assert.Empty(Logged("RetirementRecoveryRequired"));
            AssertRetirementLogHasNoIdentity();
            zone.SendNormalRetirementApplied(applied);
            await PumpUntil(()=>zone.NormalRetirementAppliedReceipts.Count>=2,host,[client,retry],zone);
            Assert.Single(wire.CloseRequests);
            Assert.Equal(0,host.PendingZoneAdmissionCommitCount);
            retry.SendHello();
            await PumpUntil(()=>retry.Accepted.Count==1 && Unique(zone.Commits).Length==2,host,[client,retry],zone);
            Assert.Equal(2,wire.RegisterCount);
        }
        finally
        {
            host?.Dispose(); Console.SetOut(previousOut); Console.SetError(previousError);
            Production.GateWayServer.NormalDisconnectDiagnosticLog=previousRetirementLog;
            Production.GateWayServer.NormalDisconnectRetirementDeadline=previousDeadline;
        }
    }
    internal const string ConnectionKey = "actual-zone-event-connection-key";

    internal const string ServerSecret = "actual-zone-event-server-secret";

    [Fact]
    public async Task ExecutableHost_DisconnectChangePreservesExistingReplacementFirstRegressions()
    {
        await using var redis=new OwnedDisconnectRedisFixture(); await redis.StartAsync();
        // Existing executable-host regression helpers receive only this newly owned fixture's endpoint.
        // The shared collection fixture remains disabled and no existing store/container is selected.
        var adapter=new RedisContainerFixture();
        typeof(RedisContainerFixture).GetProperty(nameof(RedisContainerFixture.ConnectionString))!.SetValue(adapter,redis.ConnectionString);
        var existing=new RedisRealtimeIntegrationTests(adapter);
        TextWriter previousOut=Console.Out,previousError=Console.Error;Console.SetOut(TextWriter.Null);Console.SetError(TextWriter.Null);
        try
        {
            await existing.ExecutableHost_NormalSameAuthReplacementClosesRetiresConfirmsThenAcceptsFreshPlacement(true);
            await existing.ExecutableHost_NormalDifferentAuthPinsOldConsumerAndRegistersOnlyAfterSourceRetirement(true);
            await existing.ExecutableHost_NormalReplacementSurvivesIncomingDisconnectAndExactReauthentication(true);
            await existing.ExecutableHost_NormalReplacementRebindsTheFrozenSourceBeforeClosingItOnTheNewCurrentZonePeer(true);
        }
        finally { Console.SetOut(previousOut);Console.SetError(previousError); }
    }
    internal const string ValidatorSecret = "actual-zone-event-validator-secret";
    internal const string ActiveLeaseSecret = "actual-zone-event-active-secret";
    internal const string RecoveryLeaseSecret = "actual-zone-event-recovery-secret";

    [Fact]
    public async Task ExecutableHost_RefreshBusyUdpHintResendsProductFrozenGatherOnlyAfterExactZoneGrant()
    {
        Assert.True(DockerAvailability.IsAvailable, "This actual-host Fact requires the isolated Redis fixture.");
        const string user = "refresh-wire", node = "forest-tree";
        string auth = Guid.NewGuid().ToString("D"), managerId = Guid.NewGuid().ToString("D");
        string prefix = "actual-refresh-wire-" + Guid.NewGuid().ToString("N");
        await using var manager = await ZoneManagerHost.StartAsync(fixture.ConnectionString, prefix);
        Production.GatewayRunHandle? host = null;
        PlayerSnapshot? expectedGatherPlayer = null;
        using var wire = new EventAndValidatorHandler(manager.Origin,
            () => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint))
        {
            GatherCommandResponse = envelope =>
            {
                var player = new PlayerSnapshot { UserId = user, ProgressRevision = 1,
                    CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                    Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [],
                    Quests = [], LearnedSkillIds = [], SkillLoadout = ["", "", "", "", "", ""], EnemyKills = [] };
                expectedGatherPlayer = player;
                return new NormalProgressResponse { Outcome = "Ok", Recorded = true,
                    CommandEpoch = envelope.Command.CommandEpoch, NextSequence = envelope.Command.Sequence + 1,
                    ProgressRevision = 1, ChangedDomains = ["Inventory"], Player = player };
            },
        };
        using var zone = new ZonePeer(managerId, "Zone_RefreshWire", 71, 1) { AutoGatherGrant = false, ObserveGatherPermitTiming = true };
        using var client = new AdmissionClient(user, auth, observePackets: true);
        Assert.True(zone.Start()); Assert.True(client.Start());
        using var topology = ConnectionMultiplexer.Connect(fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_RefreshWire", 71, zone.Port);
        var zones = new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
            { ZoneId = managerId, ZoneName = "Zone_RefreshWire", Ip = "127.0.0.1", Port = zone.Port });
        try
        {
            var security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => "actual-zone-event-auth-secret",
                "GATEWAY_SERVER_SECRET" => ServerSecret, "GATEWAY_CONNECTION_KEY" => ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET" => "actual-refresh-wire-progress-secret",
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => fixture.ConnectionString,
                "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
            });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable
                    ? "gateway-refresh-wire" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, fixture.ConnectionString, prefix),
                DateTime.UtcNow, manager.Origin, Production.GatewayProgressStartupPath.Remote, 0, 0, 2, wire,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2, zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            client.Connect(host.ClientPort);
            await PumpUntil(() => client.Connected, host, client, zone);
            client.SendHello();
            await PumpUntil(() => zone.Registered && Unique(zone.Commits).Length==1 && client.Accepted.Count == 1,
                host, client, zone);
            Assert.True(host.TryGetSession(auth, out Production.GatewaySession? current));
            var accepted = Assert.Single(client.Accepted);
            var state = new ClientProgressCommandState(); var identity = new ClientProgressIdentity(user, auth);
            Assert.True(state.ApplyAccepted(identity, accepted.ProtocolVersion, accepted.CommandEpoch,
                accepted.NextSequence, accepted.ProgressRevision));
            Assert.True(state.TryGetNextMetadata(identity, out var metadata));
            var processor = (NetPacketProcessor)typeof(AdmissionClient).GetField("_processor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            var peer = (NetPeer)typeof(AdmissionClient).GetField("_peer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::GatherRequestPacket { GatherNodeId = node, ProtocolVersion = 2,
                CommandEpoch = metadata.CommandEpoch, Sequence = metadata.Sequence, ExpectedProgressRevision = metadata.ExpectedProgressRevision });
            byte[] frozen = writer.CopyData();
            Assert.True(state.TryFreezePending(identity, "Gather", metadata, frozen, out _, node));

            wire.ArmInvalidationRead();
            current!.RemoteNextInvalidationPollUtc = DateTime.UtcNow;
            await PumpUntil(() => wire.HeldInvalidationReadStarted, host, client, zone);
            peer.Send(frozen, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => client.Terminals.Any(t => t.Operation == "Gather" && t.Outcome == "Busy"), host, client, zone);
            var busy = Assert.Single(client.Terminals.Where(t => t.Operation == "Gather"));
            Assert.False(busy.Recorded); Assert.Equal(2, busy.ProtocolVersion);
            Assert.Equal(metadata.CommandEpoch, busy.CommandEpoch); Assert.Equal(metadata.Sequence, busy.RequestedSequence);
            Assert.Equal(metadata.Sequence, busy.NextSequence); Assert.Equal(metadata.ExpectedProgressRevision, busy.ProgressRevision);
            Assert.Equal("GatherRefreshRetry:" + node, busy.Message);
            Assert.Empty(zone.GatherPermitRequests); Assert.Empty(wire.GatherCommands);
            Assert.Single(client.Accepted); Assert.False(wire.InvalidationsReleased);
            // Convert only the decoded wire DTO's assembly identity; never manufacture the Busy hint.
            ProgressTerminalPacket hint = JsonSerializer.Deserialize<ProgressTerminalPacket>(JsonSerializer.Serialize(busy))!;
            Assert.True(state.TryScheduleGatherRefreshRetry(identity, hint, 1, 10_000));
            Assert.False(state.TryGetGatherRefreshRetry(identity, 1, true, 10_749, out _));
            Assert.True(state.TryGetGatherRefreshRetry(identity, 1, true, 10_750, out byte[] retry));
            Assert.Equal(frozen, retry); Assert.True(state.HasPendingCommand);
            wire.ReleaseInvalidationRead();
            await PumpUntil(() => wire.InvalidationsReleased, host, client, zone);
            // Finish the real HTTP completion/main-loop release before sending the saved bytes.
            await PumpForAsync(host, [client], [zone], 30);
            peer.Send(retry, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => zone.GatherPermitRequests.Count == 1, host, client, zone);
            var permit = Assert.Single(zone.GatherPermitRequests);
            Assert.Equal(node, permit.NodeId); Assert.Equal(auth, permit.SessionId);
            Assert.Equal(metadata.CommandEpoch, permit.CommandEpoch); Assert.Equal(metadata.Sequence, permit.Sequence);
            zone.SendGatherGrant(permit, wrong: true);
            await PumpForAsync(host, [client], [zone], 30);
            Assert.Empty(wire.GatherCommands);
            zone.SendGatherGrant(permit, wrong: false);
            await PumpUntil(() => client.Terminals.Any(t => t.Operation == "Gather" && t.Outcome == "Ok"), host, client, zone);
            var terminal = Assert.Single(client.Terminals.Where(t => t.Operation == "Gather" && t.Recorded));
            Assert.Equal("Ok", terminal.Outcome); Assert.Equal(metadata.CommandEpoch, terminal.CommandEpoch);
            Assert.Equal(metadata.Sequence, terminal.RequestedSequence); Assert.Equal(metadata.Sequence + 1, terminal.NextSequence);
            Assert.Equal(1, terminal.ProgressRevision);
            // Gather permits project the canonical refresh as Invalidation (kind 3), then send
            // the exact command terminal on the same reliable ordered Control channel.
            await PumpUntil(() => client.BatchEnds.Any(batch => batch.Kind == 3 && batch.ProgressRevision == 1),
                host, client, zone);
            var end = Assert.Single(client.BatchEnds.Where(batch => batch.Kind == 3 && batch.ProgressRevision == 1));
            var begin = Assert.Single(client.BatchBegins.Where(batch => batch.BatchSequence == end.BatchSequence));
            Assert.Equal(JsonSerializer.Serialize(begin), JsonSerializer.Serialize(end));
            var admission = Assert.Single(client.BatchBegins.Where(batch => batch.Kind == 1));
            var player = Assert.IsType<PlayerSnapshot>(expectedGatherPlayer);
            const BindingFlags catalogFlags = BindingFlags.Static | BindingFlags.NonPublic;
            object ReadCatalog(string fieldName)
            {
                FieldInfo? field = typeof(Production.GateWayServer).GetField(fieldName, catalogFlags);
                Assert.NotNull(field);
                object? value = field.GetValue(null);
                Assert.NotNull(value);
                return value;
            }
            object ReadProperty(object value, string propertyName)
            {
                PropertyInfo? property = value.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
                Assert.NotNull(property);
                object? result = property.GetValue(value);
                Assert.NotNull(result);
                return result;
            }
            object[] ReadCollection(object value, string propertyName) =>
                Assert.IsAssignableFrom<System.Collections.IEnumerable>(ReadProperty(value, propertyName)).Cast<object>().ToArray();
            // The catalog implementations belong to ProgressDomain, not the gatewayapp alias.
            // Read the actual host's immutable objects without binding to a duplicate linked type.
            object[] quests = ReadCollection(ReadCatalog("CurrentQuestCatalog"), "Quests");
            object[] skills = ReadCollection(ReadCatalog("CurrentSkillCatalog"), "Skills");
            object[] items = ReadCollection(ReadCatalog("CurrentItemCatalog"), "Items");
            var acceptedQuests = player.Quests.ToDictionary(quest => quest.QuestId, StringComparer.Ordinal);
            // ProjectRemoteSnapshot emits fixed slots, all catalog quests/skills/items and
            // snapshot-sized loadout/enemy entries. Invalidation excludes shop/recipe catalogs.
            var expectedEnd = new gatewayapp::ProgressStateBatchEndPacket
            {
                ProtocolVersion = 2, BatchSequence = admission.BatchSequence + 1, Kind = 3,
                Operation = string.Empty, CommandEpoch = 0, RequestedSequence = 0,
                ProgressRevision = player.ProgressRevision, ChangedDomainMask = 127,
                InventorySlotCount = 24, EquipmentSlotCount = 3, CurrencyCount = 1, StatusCount = 1,
                QuestCount = quests.Length,
                QuestObjectiveCount = quests.Sum(definition => acceptedQuests.TryGetValue(Assert.IsType<string>(ReadProperty(definition, "Id")), out var quest)
                    ? quest.ObjectiveCounts.Length : ReadCollection(definition, "Objectives").Length),
                SkillCount = skills.Length, SkillLoadoutCount = player.SkillLoadout.Length,
                CompendiumCount = items.Length + player.EnemyKills.Length,
                ShopCatalogCount = 0, RecipeCount = 0, RecipeIngredientCount = 0,
            };
            Assert.Equal(JsonSerializer.Serialize(expectedEnd), JsonSerializer.Serialize(end));
            int endIndex = client.ReceivedPackets.FindIndex(received => received.Packet is gatewayapp::ProgressStateBatchEndPacket batch &&
                batch.BatchSequence == end.BatchSequence);
            int terminalIndex = client.ReceivedPackets.FindIndex(received => received.Packet is gatewayapp::ProgressTerminalPacket packet &&
                packet.Recorded && packet.Operation == "Gather" && packet.CommandEpoch == metadata.CommandEpoch && packet.RequestedSequence == metadata.Sequence);
            Assert.True(endIndex >= 0 && terminalIndex > endIndex, "Canonical batch must finish before its Gather terminal.");
            var posted = Assert.Single(wire.GatherCommands);
            Assert.Equal(node, posted.Command.GatherNodeId); Assert.Equal(auth, posted.AuthSessionId);
            Assert.Equal(metadata.ExpectedProgressRevision, posted.Command.ExpectedProgressRevision);
            // Product Client.OnProgressBatchEnd commits kind 3 before OnProgressTerminal treats
            // the equal-revision recorded terminal as the completion of the frozen command.
            state.ObserveCommittedRevision(end.ProgressRevision);
            Assert.True(state.HasPendingCommand); Assert.Equal(metadata.Sequence, state.NextSequence);
            ProgressTerminalPacket completed = JsonSerializer.Deserialize<ProgressTerminalPacket>(JsonSerializer.Serialize(terminal))!;
            Assert.True(state.TryCompleteTerminal(identity, completed, out _)); Assert.False(state.HasPendingCommand);
            Assert.Equal(1, state.ProgressRevision); Assert.Equal(metadata.Sequence + 1, state.NextSequence);
            Assert.False(state.TryGetGatherRefreshRetry(identity, 1, true, 20_000, out _));
            await PumpForAsync(host, [client], [zone], 50);
            Assert.Single(wire.GatherCommands);
            // AwaitingGrant retransmits the unchanged authority request on its application retry
            // timer. A wrong grant must not suppress that retry, create a new permit, or execute HTTP.
            string exactPermit = JsonSerializer.Serialize(permit);
            Assert.All(zone.GatherPermitRequests, request => Assert.Equal(exactPermit, JsonSerializer.Serialize(request)));
            Assert.Single(zone.GatherPermitRequests.Select(request => JsonSerializer.Serialize(request)).Distinct(StringComparer.Ordinal));
            Assert.Equal(zone.GatherPermitRequests.Count, zone.GatherPermitReceiveTimestamps.Count);
            long firstArrival = zone.GatherPermitReceiveTimestamps[0];
            Console.WriteLine("[RefreshWirePermitHistory] " + JsonSerializer.Serialize(zone.GatherPermitRequests.Select((request, index) => new
            {
                RelativeArrivalMilliseconds = (zone.GatherPermitReceiveTimestamps[index] - firstArrival) * 1000d / Stopwatch.Frequency,
                Request = request,
            })));
            Assert.False(state.HasPendingCommand);
            Assert.False(state.TryGetGatherRefreshRetry(identity, 1, true, 30_000, out _));
            Assert.Single(client.Terminals.Where(t => t.Operation == "Gather" && t.Recorded));
            Assert.Single(client.Accepted); // Busy does not re-admit the client.
        }
        finally { wire.ReleaseInvalidationRead(); host?.Dispose(); }
    }

    public static IEnumerable<object[]> RedisCases()
    {
        if (DockerAvailability.IsAvailable)
            yield return [true];
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_OnlyTheCurrentZoneCanPostItsFrozenEventAfterTheRealLeaseValidatorAcceptsIt(bool dockerCase)
    {
        Assert.True(dockerCase);
        const int routingZoneId = 71;
        const long zoneGeneration = 1;
        const long sessionEpoch = 3;
        const long eventSequence = 33;
        const string userId = "bob";
        const string eventId = "11111111-1111-1111-1111-111111111111";
        string managerId = "33333333-3333-3333-3333-333333333333";
        string holderId = Guid.NewGuid().ToString("N");
        string requestId = Guid.NewGuid().ToString("N");
        string attemptId = Guid.NewGuid().ToString("D");
        string prefix = "actual-zone-event-" + Guid.NewGuid().ToString("N");

        await using var manager = await ZoneManagerHost.StartAsync(fixture.ConnectionString, prefix);
        Production.GatewayRunHandle? host = null;
        using var wire = new EventAndValidatorHandler(manager.Origin, () => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        using var oldZone = new ZonePeer(managerId, "Zone_ActualEvent", routingZoneId, zoneGeneration, autoReady:false);
        using var currentZone = new ZonePeer(managerId, "Zone_ActualEvent", routingZoneId, zoneGeneration) { AutoNormalCloseReady = false };
        Assert.True(oldZone.Start());
        Assert.True(currentZone.Start());
        using var topology = ConnectionMultiplexer.Connect(fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_ActualEvent", routingZoneId, oldZone.Port);

        using var firstClient = new AdmissionClient(userId, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        using var secondClient = new AdmissionClient("bob", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        Assert.True(firstClient.Start());
        Assert.True(secondClient.Start());
        var zones = new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_ActualEvent", Ip = "127.0.0.1", Port = oldZone.Port });
        try
        {
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development",
                "AUTH_TOKEN_SECRET" => "actual-zone-event-auth-secret",
                "GATEWAY_SERVER_SECRET" => ServerSecret,
                "GATEWAY_CONNECTION_KEY" => ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote",
                "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET" => "actual-zone-event-progress-secret",
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => ValidatorSecret, "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis",
                "GATEWAY_REDIS_CONNECTION_STRING" => fixture.ConnectionString,
                "GATEWAY_REDIS_PREFIX" => prefix,
                _ => null,
            });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-actual-event" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, fixture.ConnectionString, prefix),
                DateTime.UtcNow,
                manager.Origin,
                Production.GatewayProgressStartupPath.Remote,
                0,
                0,
                2,
                wire,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2),
                2,
                zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            firstClient.Connect(host.ClientPort);
            await PumpUntil(() => firstClient.Connected, host, firstClient, oldZone, currentZone);
            firstClient.SendHello();
            await PumpUntil(() => oldZone.Registered, host, firstClient, oldZone, currentZone);
            Assert.True(host.IsCurrentZoneManagerRegistered(managerId));
            oldZone.SendWrongKind(new gatewayapp::ZoneProgressEventTerminal2Packet
            {
                ProtocolVersion = 2,
                Outcome = "Recorded",
                AttemptId = Guid.NewGuid().ToString("D"),
                RuntimeGeneration = zoneGeneration,
                FencingToken = 1,
                PlacementId = Guid.NewGuid().ToString("D"),
                EventId = Guid.NewGuid().ToString("D"),
                EventSequence = 1,
                EventKind = "EnemyKilled",
                SavedBytesSha256 = new string('a', 64),
            });
            await PumpUntil(() => !host.IsCurrentZoneManagerRegistered(managerId), host, firstClient, oldZone, currentZone);
            oldZone.Stop();
            await PumpForAsync(host,firstClient,oldZone,currentZone,100);
            SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_ActualEvent", routingZoneId, currentZone.Port);
            zones.Current = new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_ActualEvent", Ip = "127.0.0.1", Port = currentZone.Port };
            secondClient.Connect(host.ClientPort);
            await PumpUntil(() => secondClient.Connected, host, secondClient, oldZone, currentZone);
            secondClient.SendHello();
            await PumpUntil(() => currentZone.Registered && Unique(currentZone.Commits).Length==1 && host.PendingZoneAdmissionCommitCount == 0 &&
                host.IsCurrentZoneManagerRegistered(managerId), host, secondClient,
                () => $"registered={currentZone.Registered}; commits={currentZone.Commits.Count}; pending={host.PendingZoneAdmissionCommitCount}; " +
                    $"begin={currentZone.NormalCloseBegins.Count}; retire={currentZone.SourceRetires.Count}; confirm={currentZone.SourceRetireConfirms.Count}",
                oldZone, currentZone);
            gatewayapp::ZoneAdmissionCommitted2Packet activeCommit = Assert.Single(Unique(currentZone.Commits));
            Assert.Equal("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",activeCommit.AuthSessionId);
            Assert.Empty(currentZone.NormalCloseBegins);
            Assert.Empty(currentZone.SourceRetires);
            Assert.Empty(currentZone.SourceRetireConfirms);
            Assert.Empty(oldZone.NormalCloseBegins);
            Assert.Empty(oldZone.SourceRetires);
            Assert.Empty(oldZone.SourceRetireConfirms);
            Assert.Equal((userId, sessionEpoch, managerId), (activeCommit.UserId, activeCommit.SessionEpoch, activeCommit.ZoneId));
            string placementId = activeCommit.PlacementId;

            currentZone.SendGameplayBinding(activeCommit, 701);
            await PumpForAsync(host, secondClient, oldZone, currentZone, 40);
            secondClient.SendGameplay(new gatewayapp::NetworkPackets.Movement.MoveInputPacket { EntityId = 701, InputX = 1 });
            await PumpUntil(() => currentZone.GameplayPayloads.Count == 1, host, secondClient, oldZone, currentZone);
            secondClient.SendGameplay(new gatewayapp::NetworkPackets.Movement.MoveInputPacket { EntityId = 702, InputX = 1 });
            secondClient.SendGameplay(new gatewayapp::NetworkPackets.Combat.AttackRequestPacket { EntityId = 702, DirX = 1 });
            secondClient.SendGameplay(new gatewayapp::NetworkPackets.Combat.DodgeRequestPacket { EntityId = 702, DirX = 1 });
            await PumpForAsync(host, secondClient, oldZone, currentZone, 60);
            Assert.Single(currentZone.GameplayPayloads);
            var staleBinding = Clone(activeCommit);
            staleBinding.AdmissionAttemptId = Guid.NewGuid().ToString("D");
            currentZone.SendGameplayBinding(staleBinding, 702);
            await PumpForAsync(host, secondClient, oldZone, currentZone, 40);
            secondClient.SendGameplay(new gatewayapp::NetworkPackets.Movement.MoveInputPacket { EntityId = 701, InputX = 1 });
            await PumpUntil(() => currentZone.GameplayPayloads.Count == 2, host, secondClient, oldZone, currentZone);
            Assert.Empty(oldZone.GameplayPayloads);

            byte[] frozenSavedBytes = EventBytes(eventId, userId, sessionEpoch, placementId, eventSequence, managerId);
            string frozenHash = Convert.ToHexString(SHA256.HashData(frozenSavedBytes)).ToLowerInvariant();
            (long token, long expiresUnixMilliseconds) = await AcquireLeaseAsync(manager.Origin, holderId, requestId, managerId,
                zoneGeneration, userId, sessionEpoch, placementId);

            gatewayapp::ZoneProgressEventRequest2Packet wrongChannel = EventRequest(Guid.NewGuid().ToString("D"), holderId, requestId, Guid.NewGuid().ToString("D"), zoneGeneration,
                userId, sessionEpoch, placementId, token, expiresUnixMilliseconds, frozenSavedBytes);
            currentZone.SendWrongChannel(wrongChannel, 0);
            currentZone.SendWrongChannel(wrongChannel, 1);
            currentZone.SendWrongChannel(wrongChannel, 2);
            currentZone.SendWrongDelivery(wrongChannel);
            await PumpForAsync(host, secondClient, oldZone, currentZone, 40);
            Assert.Empty(wire.ValidatorRequests);
            Assert.Empty(wire.ProgressRequests);
            Assert.Empty(oldZone.Terminals);
            Assert.Empty(currentZone.Terminals);

            currentZone.Send(EventRequest(attemptId, holderId, requestId, managerId, zoneGeneration, userId, sessionEpoch,
                placementId, token, expiresUnixMilliseconds, frozenSavedBytes));
            frozenSavedBytes[0] ^= 0xff; // The UDP write and the bridge must retain their own immutable copies.

            await PumpUntil(() => wire.ValidatorRequests.Count == 1 && wire.ProgressRequests.Count == 1 && currentZone.Terminals.Count == 1 &&
                host.PendingZoneEventCompletionPermitCount == 0, host, secondClient,
                () => $"validator={wire.ValidatorRequests.Count}; progress={wire.ProgressRequests.Count}; terminal={currentZone.Terminals.Count}; permits={host.PendingZoneEventCompletionPermitCount}", oldZone, currentZone);

            Assert.Single(wire.ValidatorRequests);
            using (JsonDocument validator = JsonDocument.Parse(Assert.Single(wire.ValidatorRequests).Body))
            {
                JsonElement body = validator.RootElement;
                Assert.Equal(holderId, body.GetProperty("HolderId").GetString());
                Assert.Equal(requestId, body.GetProperty("RequestId").GetString());
                Assert.Equal(managerId, body.GetProperty("ZoneId").GetString());
                Assert.Equal(zoneGeneration, body.GetProperty("RuntimeGeneration").GetInt64());
                Assert.Equal(userId, body.GetProperty("UserId").GetString());
                Assert.Equal(sessionEpoch, body.GetProperty("SessionEpoch").GetInt64());
                Assert.Equal(placementId, body.GetProperty("PlacementId").GetString());
                Assert.Equal("Active", body.GetProperty("Mode").GetString());
                Assert.Equal(token.ToString(System.Globalization.CultureInfo.InvariantCulture), body.GetProperty("FencingToken").GetString());
                Assert.Equal(expiresUnixMilliseconds, body.GetProperty("ExpiresUnixMilliseconds").GetInt64());
            }
            Assert.Equal(ValidatorSecret, Assert.Single(wire.ValidatorRequests).Credential);

            using (JsonDocument progress = JsonDocument.Parse(Assert.Single(wire.ProgressRequests)))
            {
                JsonElement body = progress.RootElement;
                Assert.Equal(eventId, body.GetProperty("EventId").GetString());
                Assert.Equal("EnemyKilled", body.GetProperty("EventKind").GetString());
                Assert.Equal(userId, body.GetProperty("UserId").GetString());
                Assert.Equal(sessionEpoch, body.GetProperty("SessionEpoch").GetInt64());
                Assert.Equal(placementId, body.GetProperty("PlacementId").GetString());
                Assert.Equal(eventSequence, body.GetProperty("EventSequence").GetInt64());
                Assert.Equal(managerId, body.GetProperty("ZoneId").GetString());
            }

            gatewayapp::ZoneProgressEventTerminal2Packet terminal = Assert.Single(currentZone.Terminals);
            Assert.Equal(attemptId, terminal.AttemptId);
            Assert.Equal(zoneGeneration, terminal.RuntimeGeneration);
            Assert.Equal(token, terminal.FencingToken);
            Assert.Equal(placementId, terminal.PlacementId);
            Assert.Equal(eventId, terminal.EventId);
            Assert.Equal(eventSequence, terminal.EventSequence);
            Assert.Equal("EnemyKilled", terminal.EventKind);
            Assert.Equal(frozenHash, terminal.SavedBytesSha256);
            Assert.True(terminal.Recorded);
            Assert.Equal("Ok", terminal.Outcome);
            Assert.Empty(oldZone.Terminals);
            Assert.Equal(0, host.PendingZoneEventCompletionPermitCount);

            Assert.True(host.TryGetSession(activeCommit.SessionId, out Production.GatewaySession? connectedSession));
            connectedSession!.ClientPeer.Disconnect();
            secondClient.Stop();
            // Disconnect-first keeps the exact placement current until the Zone reports its final sequence,
            // so an event the Zone posts while Close is being prepared still reaches its durable terminal.
            await PumpUntil(() => Unique(currentZone.NormalCloseBegins).Length==1, host, firstClient, oldZone, currentZone);
            string offlineEventId = "55555555-5555-5555-5555-555555555555";
            string offlineAttemptId = Guid.NewGuid().ToString("D");
            byte[] offlineBytes = EventBytes(offlineEventId, userId, sessionEpoch, placementId, eventSequence + 1, managerId);
            currentZone.Send(EventRequest(offlineAttemptId, holderId, requestId, managerId, zoneGeneration, userId, sessionEpoch,
                placementId, token, expiresUnixMilliseconds, offlineBytes));
            await PumpUntil(() => currentZone.Terminals.Count == 2 && host.PendingZoneEventCompletionPermitCount == 0,
                host, firstClient, oldZone, currentZone);
            Assert.Equal(offlineAttemptId, currentZone.Terminals[1].AttemptId);
        }
        finally
        {
            host?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_RemoteFriendUsesAuthenticatedConsumerAndReturnsPresenceDecoratedAtomicSnapshots(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string managerId = "56565656-5656-5656-5656-565656565656";
        const string zoneName = "Zone_Friend";
        const int routingZoneId = 91;
        const string aliceAuthSessionId = "11111111-1111-1111-1111-111111111111";
        const string bobAuthSessionId = "22222222-2222-2222-2222-222222222222";
        const string operationId = "33333333-3333-3333-3333-333333333333";
        const string invalidProtocolOperationId = "44444444-4444-4444-4444-444444444444";
        string prefix = "actual-friend-" + Guid.NewGuid().ToString("N");

        await using var manager = await ZoneManagerHost.StartAsync(fixture.ConnectionString, prefix);
        Production.GatewayRunHandle? host = null;
        using var wire = new EventAndValidatorHandler(manager.Origin, () => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        using var zone = new ZonePeer(managerId, zoneName, routingZoneId, 1);
        using var alice = new AdmissionClient("alice", aliceAuthSessionId, observePackets: true);
        using var bob = new AdmissionClient("bob", bobAuthSessionId, observePackets: true);
        Assert.True(zone.Start());
        Assert.True(alice.Start());
        Assert.True(bob.Start());
        using var topology = ConnectionMultiplexer.Connect(fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, zoneName, routingZoneId, zone.Port);
        var zones = new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
        {
            ZoneId = managerId,
            ZoneName = zoneName,
            Ip = "127.0.0.1",
            Port = zone.Port,
        });
        try
        {
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development",
                "AUTH_TOKEN_SECRET" => "actual-zone-event-auth-secret",
                "GATEWAY_SERVER_SECRET" => ServerSecret,
                "GATEWAY_CONNECTION_KEY" => ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote",
                "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET" => "actual-friend-progress-secret",
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis",
                "GATEWAY_REDIS_CONNECTION_STRING" => fixture.ConnectionString,
                "GATEWAY_REDIS_PREFIX" => prefix,
                _ => null,
            });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-actual-friend" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, fixture.ConnectionString, prefix),
                DateTime.UtcNow,
                manager.Origin,
                Production.GatewayProgressStartupPath.Remote,
                0,
                0,
                2,
                wire,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2),
                2,
                zones,
                ZoneOutboxMaximumActivePlacements: 2,
                GatewayMaximumRegisteredZones: 1));

            AdmissionClient[] clients = [alice, bob];
            alice.Connect(host.ClientPort);
            bob.Connect(host.ClientPort);
            await PumpUntil(() => alice.Connected && bob.Connected, host, clients, zone);
            alice.SendHello();
            bob.SendHello();
            await PumpUntil(() => zone.Registered && Unique(zone.Commits).Length==2 && host.PendingZoneAdmissionCommitCount == 0, host, clients, zone);
            Assert.Equal(["alice", "bob"], zone.Commits.Select(commit => commit.UserId).OrderBy(userId => userId, StringComparer.Ordinal).ToArray());

            await PumpForAsync(host, clients, [zone], 30);
            Assert.Empty(wire.FriendReads);
            Assert.Empty(alice.FriendBegins);
            Assert.Empty(bob.FriendBegins);

            alice.SendFriendRequest(invalidProtocolOperationId, "Request", "bob", 0, protocolVersion: 99);
            await PumpUntil(() => alice.FriendTerminals.Any(terminal => terminal.OperationId == invalidProtocolOperationId), host, clients, zone);
            gatewayapp::FriendOperationResultPacket invalidProtocol = Assert.Single(alice.FriendTerminals);
            Assert.Equal((1, invalidProtocolOperationId, "Request", "InvalidInput", false),
                (invalidProtocol.ProtocolVersion, invalidProtocol.OperationId, invalidProtocol.Operation, invalidProtocol.Outcome, invalidProtocol.Recorded));
            Assert.Empty(wire.FriendCommands);
            alice.FriendTerminals.Clear();

            alice.RequestFriendCandidates();
            await PumpUntil(() => alice.FriendCandidateEnds.Count == 1, host, clients, zone);
            gatewayapp::FriendCandidateBeginPacket candidateBegin = Assert.Single(alice.FriendCandidateBegins);
            gatewayapp::FriendCandidatePacket candidate = Assert.Single(alice.FriendCandidates);
            gatewayapp::FriendCandidateEndPacket candidateEnd = Assert.Single(alice.FriendCandidateEnds);
            Assert.Equal((1, candidateBegin.BatchSequence, 1), (candidateBegin.ProtocolVersion, candidate.BatchSequence, candidateBegin.CandidateCount));
            Assert.Equal((candidateBegin.BatchSequence, 0, "bob", zoneName, true), (candidateEnd.BatchSequence, candidate.CandidateIndex, candidate.UserId, candidate.ZoneName, candidate.IsOnline));
            Assert.Equal((candidateBegin.BatchSequence, candidateBegin.CandidateCount), (candidateEnd.BatchSequence, candidateEnd.CandidateCount));

            wire.FailNextFriendCommandAfterRecord = true;
            alice.SendFriendRequest(operationId, "Request", "bob", 0);
            await PumpForAsync(host, clients, [zone], 60);
            Assert.Empty(alice.FriendTerminals);
            Assert.Empty(alice.FriendBegins);
            Assert.Empty(wire.FriendReads);

            alice.SendFriendRequest(operationId, "Request", "bob", 0);
            await PumpUntil(() => alice.FriendTerminals.Any(terminal => terminal.OperationId == operationId) && alice.FriendEnds.Count == 1, host, clients, zone);
            FriendCommandRequest[] commands = wire.FriendCommands.ToArray();
            Assert.Equal(2, commands.Length);
            Assert.All(commands, replay => Assert.Equal(operationId, replay.OperationId));
            FriendCommandRequest command = commands[1];
            Assert.Equal((1, "alice", aliceAuthSessionId, operationId, "Request", "bob", 0),
                (command.ProtocolVersion, command.UserId, command.AuthSessionId, command.OperationId, command.Operation, command.TargetUserId, command.ExpectedPairRevision));
            Assert.True(command.SessionEpoch > 0 && command.ConsumerEpoch > 0 && command.RoutingOwnerFencingToken > 0);
            Assert.True(Guid.TryParseExact(command.ConsumerClaimId, "D", out _));
            Assert.Equal("gateway-actual-friend", command.GatewayInstanceId);

            gatewayapp::FriendSnapshotBeginPacket aliceBegin = Assert.Single(alice.FriendBegins);
            gatewayapp::FriendSnapshotEntryPacket aliceEntry = Assert.Single(alice.FriendEntries);
            gatewayapp::FriendSnapshotEndPacket aliceEnd = Assert.Single(alice.FriendEnds);
            gatewayapp::FriendOperationResultPacket aliceTerminal = Assert.Single(alice.FriendTerminals);
            int beginOrder = alice.ReceivedOrder.IndexOf(typeof(gatewayapp::FriendSnapshotBeginPacket));
            int entryOrder = alice.ReceivedOrder.IndexOf(typeof(gatewayapp::FriendSnapshotEntryPacket));
            int endOrder = alice.ReceivedOrder.IndexOf(typeof(gatewayapp::FriendSnapshotEndPacket));
            int terminalOrder = alice.ReceivedOrder.FindLastIndex(type => type == typeof(gatewayapp::FriendOperationResultPacket));
            Assert.True(beginOrder < entryOrder && entryOrder < endOrder && endOrder < terminalOrder);
            Assert.Equal((1, aliceBegin.BatchSequence, 0, 0, 1), (aliceBegin.ProtocolVersion, aliceEntry.BatchSequence, aliceBegin.FriendCount, aliceBegin.IncomingCount, aliceBegin.OutgoingCount));
            Assert.Equal((aliceBegin.BatchSequence, aliceBegin.Revision, 2, 0, "bob", "Pending", "alice", 1, zoneName, true),
                (aliceEntry.BatchSequence, aliceEntry.Revision, aliceEntry.Bucket, aliceEntry.EntryIndex, aliceEntry.UserId, aliceEntry.State, aliceEntry.RequesterUserId, aliceEntry.PairRevision, aliceEntry.ZoneName, aliceEntry.IsOnline));
            Assert.Equal((aliceBegin.BatchSequence, aliceBegin.Revision, 0, 0, 1), (aliceEnd.BatchSequence, aliceEnd.Revision, aliceEnd.FriendCount, aliceEnd.IncomingCount, aliceEnd.OutgoingCount));
            Assert.Equal((1, operationId, "Request", "Changed", true, 1), (aliceTerminal.ProtocolVersion, aliceTerminal.OperationId, aliceTerminal.Operation, aliceTerminal.Outcome, aliceTerminal.Recorded, aliceTerminal.PairRevision));

            bob.RequestFriendSnapshot();
            await PumpUntil(() => bob.FriendEnds.Count == 1, host, clients, zone);
            FriendReadRequest[] reads = wire.FriendReads.ToArray();
            Assert.Equal(2, reads.Length);
            FriendReadRequest bobRead = Assert.Single(reads, read => read.UserId == "bob");
            Assert.Equal((1, "bob", bobAuthSessionId), (bobRead.ProtocolVersion, bobRead.UserId, bobRead.AuthSessionId));
            Assert.True(bobRead.SessionEpoch > 0 && bobRead.ConsumerEpoch > 0 && bobRead.RoutingOwnerFencingToken > 0);
            gatewayapp::FriendSnapshotBeginPacket bobBegin = Assert.Single(bob.FriendBegins);
            gatewayapp::FriendSnapshotEntryPacket bobEntry = Assert.Single(bob.FriendEntries);
            gatewayapp::FriendSnapshotEndPacket bobEnd = Assert.Single(bob.FriendEnds);
            Assert.Equal((bobBegin.BatchSequence, bobBegin.Revision, 0, 1, 0), (bobEnd.BatchSequence, bobEnd.Revision, bobBegin.FriendCount, bobBegin.IncomingCount, bobBegin.OutgoingCount));
            Assert.Equal((bobBegin.BatchSequence, bobBegin.Revision, 1, 0, "alice", "Pending", "alice", 1, zoneName, true),
                (bobEntry.BatchSequence, bobEntry.Revision, bobEntry.Bucket, bobEntry.EntryIndex, bobEntry.UserId, bobEntry.State, bobEntry.RequesterUserId, bobEntry.PairRevision, bobEntry.ZoneName, bobEntry.IsOnline));

            alice.FriendCandidateBegins.Clear();
            alice.FriendCandidates.Clear();
            alice.FriendCandidateEnds.Clear();
            alice.RequestFriendCandidates();
            await PumpUntil(() => alice.FriendCandidateEnds.Count == 1, host, clients, zone);
            Assert.Equal(0, Assert.Single(alice.FriendCandidateBegins).CandidateCount);
            Assert.Empty(alice.FriendCandidates);
            Assert.Equal(0, Assert.Single(alice.FriendCandidateEnds).CandidateCount);
        }
        finally
        {
            host?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_RejectsNonAdjacentStarterTownNamedTransferBeforePendingState(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string sourceManagerId = "41414141-4141-4141-4141-414141414141";
        const string destinationManagerId = "42424242-4242-4242-4242-424242424242";
        string prefix = "startertown-nonadjacent-" + Guid.NewGuid().ToString("N");
        await using var manager = await ZoneManagerHost.StartAsync(fixture.ConnectionString, prefix);
        Production.GatewayRunHandle? host = null;
        using var wire = new EventAndValidatorHandler(manager.Origin, () => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        using var source = new ZonePeer(sourceManagerId, "StarterTownWest", 22, 1);
        using var destination = new ZonePeer(destinationManagerId, "StarterTownEast", 23, 1);
        Assert.True(source.Start());
        Assert.True(destination.Start());
        using var topology = ConnectionMultiplexer.Connect(fixture.ConnectionString);
        IDatabase database = topology.GetDatabase();
        SeedGhostZoneAuthority(database, prefix, sourceManagerId, "StarterTownWest", 22, source.Port);
        SeedGhostZoneAuthority(database, prefix, destinationManagerId, "StarterTownEast", 23, destination.Port);
        using var client = new AdmissionClient("startertown-transfer-user", "77777777-7777-7777-7777-777777777777", observePackets: true);
        Assert.True(client.Start());
        var zones = new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
        {
            ZoneId = sourceManagerId, ZoneName = "StarterTownWest", Ip = "127.0.0.1", Port = source.Port,
        });
        try
        {
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development",
                "AUTH_TOKEN_SECRET" => "actual-zone-event-auth-secret",
                "GATEWAY_SERVER_SECRET" => ServerSecret,
                "GATEWAY_CONNECTION_KEY" => ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote",
                "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET" => "startertown-transfer-progress-secret",
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis",
                "GATEWAY_REDIS_CONNECTION_STRING" => fixture.ConnectionString,
                "GATEWAY_REDIS_PREFIX" => prefix,
                _ => null,
            });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-startertown-nonadjacent" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, fixture.ConnectionString, prefix), DateTime.UtcNow, manager.Origin,
                Production.GatewayProgressStartupPath.Remote, 0, 0, 2, wire, new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2, zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            client.Connect(host.ClientPort);
            await PumpUntil(() => client.Connected, host, client, source, destination);
            client.SendHello();
            await PumpUntil(() => source.Registered && Unique(source.Commits).Length==1 && host.PendingZoneAdmissionCommitCount == 0,
                host, client, source, destination);

            gatewayapp::ZoneAdmissionCommitted2Packet sourceCommit = Assert.Single(Unique(source.Commits));
            source.SendTransferRequest(sourceCommit.SessionId, "StarterTownEast");
            await PumpForAsync(host, client, source, destination, 40);

            Assert.True(host.TryGetSession(sourceCommit.SessionId, out Production.GatewaySession? session));
            Assert.False(session!.IsTransferPending);
            Assert.Equal(sourceManagerId, session.CurrentZoneManagerId);
            Assert.Empty(destination.ClientJoins);
            Assert.Empty(destination.TransferHandoffs);
        }
        finally
        {
            host?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_TransferKeepsSourceAuthorityUntilActivatedAndRetiresOnlyAfterDurableVisit(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string userId="transfer-user";
        const string authSessionId="99999999-9999-9999-9999-999999999999";
        const string sourceManagerId="12121212-1212-1212-1212-121212121212";
        const string destinationManagerId="34343434-3434-3434-3434-343434343434";
        string prefix="actual-transfer-"+Guid.NewGuid().ToString("N");
        await using var manager=await ZoneManagerHost.StartAsync(fixture.ConnectionString,prefix);
        Production.GatewayRunHandle? host=null;
        using var wire=new EventAndValidatorHandler(manager.Origin,()=>host is null?(1,"catalog"):(host.CatalogVersion,host.CatalogFingerprint));
        using var source=new ZonePeer(sourceManagerId,"Zone_Source",71,1){AutoTransferDrainReady=false,AutoSourceRetireReceipt=false};
        using var destination=new ZonePeer(destinationManagerId,"Zone_Destination",72,1){AutoTransferHandoffAck=false,AutoTransferActivated=false};
        Assert.True(source.Start());Assert.True(destination.Start());
        using var topology=ConnectionMultiplexer.Connect(fixture.ConnectionString);IDatabase database=topology.GetDatabase();
        SeedGhostZoneAuthority(database,prefix,sourceManagerId,"Zone_Source",71,source.Port);SeedGhostZoneAuthority(database,prefix,destinationManagerId,"Zone_Destination",72,destination.Port);
        using var client=new AdmissionClient(userId,authSessionId,observePackets:true);Assert.True(client.Start());
        var zones=new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=sourceManagerId,ZoneName="Zone_Source",Ip="127.0.0.1",Port=source.Port});
        try
        {
            Production.GatewaySecurityOptions security=Production.GatewaySecurityOptions.FromEnvironment(name=>name switch
            {
                "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-zone-event-auth-secret","GATEWAY_SERVER_SECRET"=>ServerSecret,
                "GATEWAY_CONNECTION_KEY"=>ConnectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET"=>"actual-transfer-progress-secret","ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=","GATEWAY_REALTIME_STORE"=>"redis",
                "GATEWAY_REDIS_CONNECTION_STRING"=>fixture.ConnectionString,"GATEWAY_REDIS_PREFIX"=>prefix,_=>null,
            });
            host=Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-actual-transfer":null,"host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,fixture.ConnectionString,prefix),DateTime.UtcNow,manager.Origin,
                Production.GatewayProgressStartupPath.Remote,0,0,2,wire,new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,zones,
                ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2));
            client.Connect(host.ClientPort);await PumpUntil(()=>client.Connected,host,client,source,destination);client.SendHello();
            await PumpUntil(()=>source.Registered&&Unique(source.Commits).Length==1&&host.PendingZoneAdmissionCommitCount==0,host,client,source,destination);
            gatewayapp::ZoneAdmissionCommitted2Packet sourceCommit=Assert.Single(Unique(source.Commits));Assert.True(host.TryGetSession(sourceCommit.SessionId,out Production.GatewaySession? session));Assert.Equal(sourceManagerId,session!.CurrentZoneManagerId);

            source.SendGhostUpdate(401,float.NaN);
            await PumpForAsync(host,client,source,destination,40);
            Assert.Empty(destination.GhostUpdates);

            zones.Current=new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=destinationManagerId,ZoneName="Zone_Destination",Ip="127.0.0.1",Port=destination.Port};
            source.SendTransferRequest(sourceCommit.SessionId,"Zone_Destination",velocityX:float.NaN);
            await PumpForAsync(host,client,source,destination,40);
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out session));
            Assert.False(session!.IsTransferPending);
            Assert.Equal(sourceManagerId,session.CurrentZoneManagerId);
            Assert.Empty(destination.ClientJoins);
            Assert.Empty(destination.TransferHandoffs);

            source.SendTransferRequest(sourceCommit.SessionId,"Zone_Destination");
            await PumpUntil(()=>destination.Registered&&Unique(destination.ClientJoins).Length==1&&destination.TransferHandoffs.Count>=1,host,client,source,destination);
            gatewayapp::ClientJoin2Packet destinationJoin=Assert.Single(Unique(destination.ClientJoins));Assert.Equal("Transfer",destinationJoin.AdmissionPurpose);Assert.Empty(destination.Commits);
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out session));Assert.Equal(sourceManagerId,session!.CurrentZoneManagerId);

            gatewayapp::ZoneTransferSkillHandoff2Packet handoff=destination.TransferHandoffs[0];destination.SendTransferHandoffAck(handoff);
            await PumpUntil(()=>source.TransferDrainBegins.Count>=1,host,client,source,destination);
            Seamless.ZoneTransfer.ZoneTransferDrainBegin2Packet firstBegin=source.TransferDrainBegins[0];
            Assert.Equal(handoff.PayloadBase64,firstBegin.HandoffPayloadBase64);Assert.Equal(handoff.Mac,firstBegin.HandoffMac);
            Assert.True(Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.CanonicalGuid(firstBegin.RetirementId));
            Assert.True(Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.TryReadDrainBeginEvidence(firstBegin,
                Convert.FromBase64String("AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA="),out _,out _));
            int beginCount=source.TransferDrainBegins.Count;destination.SendTransferHandoffAck(handoff);
            await PumpUntil(()=>source.TransferDrainBegins.Count>beginCount,host,client,source,destination);
            Assert.True(string.Equals(JsonSerializer.Serialize(firstBegin),JsonSerializer.Serialize(source.TransferDrainBegins[^1]),StringComparison.Ordinal),
                "retry must retain the exact Begin bytes and RetirementId");
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out session));Assert.Equal(sourceManagerId,session!.CurrentZoneManagerId);Assert.Empty(destination.TransferCommits);

            source.SendTransferDrainReady(source.TransferDrainBegins[0]);
            await PumpUntil(()=>destination.TransferCommits.Count>=1,host,client,source,destination);
            Seamless.ZoneTransfer.ZoneTransferCommit2Packet commit=destination.TransferCommits[0];Assert.True(host.TryGetSession(sourceCommit.SessionId,out session));Assert.Equal(sourceManagerId,session!.CurrentZoneManagerId);Assert.Empty(source.SourceRetires);
            string holderId=Guid.NewGuid().ToString("N"),requestId=Guid.NewGuid().ToString("N"),attemptId=Guid.NewGuid().ToString("D");
            (long token,long expires)=await AcquireLeaseAsync(manager.Origin,holderId,requestId,destinationManagerId,1,userId,destinationJoin.SessionEpoch,destinationJoin.PlacementId);
            byte[] visit=TransferEventBytes(commit.TransferId,userId,destinationJoin.SessionEpoch,destinationJoin.PlacementId,1,destinationManagerId);
            destination.Send(EventRequest(attemptId,holderId,requestId,destinationManagerId,1,userId,destinationJoin.SessionEpoch,destinationJoin.PlacementId,token,expires,visit));
            await PumpUntil(()=>destination.Terminals.Count>=1&&wire.ProgressRequests.Count>=1,host,client,source,destination);
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out session));Assert.Equal(sourceManagerId,session!.CurrentZoneManagerId);Assert.Empty(source.SourceRetires);
            destination.SendTargeted(sourceCommit.SessionId,0,new gatewayapp::ChatMessagePacket{Channel=0,SenderUserId="destination",Text="buffered-before-binding"});
            await PumpForAsync(host,client,source,destination,20);Assert.Empty(client.ChatMessages);
            destination.SendTransferActivated(commit);
            await PumpUntil(()=>host.TryGetSession(sourceCommit.SessionId,out Production.GatewaySession? active)&&
                active!.CurrentZoneManagerId==destinationManagerId&&client.ZoneBindings.Any(binding=>binding.ZoneId==destination.RoutingId),
                host,client,source,destination);
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out session));
            Assert.Equal(0,session!.CurrentTransferSequence);Assert.True(session.IsTransferPending);
            gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket destinationBinding=client.ZoneBindings.Last(binding=>binding.ZoneId==destination.RoutingId);
            Assert.Equal(72,destinationBinding.ZoneId);Assert.False(string.IsNullOrWhiteSpace(destinationBinding.BootLifecycleId));Assert.Empty(client.ChatMessages);
            destination.SendAdminObjectState(new gatewayapp::AdminObjectStatePacket
            {
                EntityId=401,ObjectId="binding-gated-object",PrefabId="builtin/Cube",WorldRevision=1,
                X=5,Y=2,Z=5,ScaleX=1,ScaleY=1,ScaleZ=1,
            });
            await PumpForAsync(host,client,source,destination,20);Assert.Empty(client.AdminObjectStates);
            client.AcknowledgeZoneBinding(destinationBinding);
            await PumpUntil(()=>client.ChatMessages.Any(packet=>packet.Text=="buffered-before-binding")&&
                client.AdminObjectStates.Any(packet=>packet.ObjectId=="binding-gated-object"),host,client,source,destination);
            destination.SendTargeted(sourceCommit.SessionId,0,new gatewayapp::ChatMessagePacket{Channel=0,SenderUserId="destination",Text="forwarded-after-binding"});
            await PumpUntil(()=>client.ChatMessages.Any(packet=>packet.Text=="forwarded-after-binding"),host,client,source,destination);
            // retirement は未完了でも destination は current に切り替わり、routing 用の pending は
            // activation 時に解消される。ACK 後の targeted payload は新 frame として client へ届く。
            await PumpUntil(()=>host.TryGetSession(sourceCommit.SessionId,out Production.GatewaySession? activated)&&
                activated!.PendingTransferZonePeer is null&&activated.CurrentZoneManagerId==destinationManagerId&&
                !activated.IsAwaitingZoneBindingAcknowledgement,host,client,source,destination);
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out Production.GatewaySession? activated));
            byte[] postActivationPayload=[0xD1,0x7A];
            destination.SendTargetedPayload(sourceCommit.SessionId,activated.CurrentTransferSequence,postActivationPayload);
            await PumpUntil(()=>client.FramePayloads.Any(payload=>payload.SequenceEqual(postActivationPayload)),host,client,source,destination);
            await PumpUntil(()=>source.SourceRetires.Count>=1,host,client,
                ()=> $"transfer visit did not authorize retirement; terminals={destination.Terminals.Count}, progressRequests={wire.ProgressRequests.Count}",
                source,destination);
            gatewayapp::ZoneSourceRetire2Packet retire=source.SourceRetires[0];Assert.Equal(sourceCommit.TransferId,retire.TransferId);Assert.Empty(source.SourceRetireConfirms);
            source.SendInvalidSourceRetireReceipt(retire);await PumpForAsync(host,client,source,destination,80);Assert.Empty(source.SourceRetireConfirms);
            source.SendSourceRetireReceipt(retire,false);await PumpUntil(()=>source.SourceRetireConfirms.Count>=1,host,client,source,destination);
            gatewayapp::ZoneSourceRetireConfirm2Packet firstConfirm=Assert.Single(Unique(source.SourceRetireConfirms));
            Assert.Equal(sourceCommit.TransferId,firstConfirm.TransferId);Assert.True(host.TryGetSession(sourceCommit.SessionId,out session));Assert.Equal(destinationManagerId,session!.CurrentZoneManagerId);Assert.True(session.IsTransferPending);

            zones.Current=new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=sourceManagerId,ZoneName="Zone_Source",Ip="127.0.0.1",Port=source.Port};
            int sourceJoinCount=source.ClientJoins.Count;
            destination.SendTransferRequest(sourceCommit.SessionId,"Zone_Source",17);
            destination.SendTransferRequest(sourceCommit.SessionId,"Zone_Source",99);
            await PumpForAsync(host,client,source,destination,40);
            Assert.Equal(sourceJoinCount,source.ClientJoins.Count);

            source.DisconnectGateway();await PumpForAsync(host,client,source,destination,80);source.ResetRegistration();
            using(var reconnectClient=new AdmissionClient("transfer-reconnect-helper","77777777-7777-7777-7777-777777777777"))
            {
                Assert.True(reconnectClient.Start());reconnectClient.Connect(host.ClientPort);
                await PumpUntil(()=>reconnectClient.Connected,host,reconnectClient,source,destination);reconnectClient.SendHello();
                await PumpUntil(()=>source.Registered&&source.GatewayConnected,host,reconnectClient,source,destination);
            }
            source.SendSourceRetireReceipt(retire,false,firstConfirm.ReceiptId);
            await PumpUntil(()=>source.SourceRetireConfirms.Count>=2,host,client,source,destination);
            gatewayapp::ZoneSourceRetireConfirm2Packet reboundConfirm=source.SourceRetireConfirms[^1];
            destination.SendTransferRetirementApplied(source.TransferDrainBegins[0],reboundConfirm);
            await PumpForAsync(host,client,source,destination,40);Assert.Empty(destination.TransferRetirementAppliedReceipts);
            Seamless.ZoneTransfer.ZoneTransferRetirementApplied2Packet applied=source.SendTransferRetirementApplied(source.TransferDrainBegins[0],reboundConfirm);
            await PumpUntil(()=>source.TransferRetirementAppliedReceipts.Count>=1,host,client,source,destination);
            Seamless.ZoneTransfer.ZoneTransferRetirementAppliedReceipt2Packet appliedReceipt=Assert.Single(Unique(source.TransferRetirementAppliedReceipts));
            Assert.Equal(applied.AppliedId,appliedReceipt.AppliedId);Assert.Equal(applied.SourceRetireReceiptId,appliedReceipt.SourceRetireReceiptId);
            Assert.True(Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.Verify(appliedReceipt,Convert.FromBase64String("AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=")));
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out session));Assert.True(session!.IsTransferPending);
            source.SendTransferRetirementApplied(applied);
            await PumpUntil(()=>source.TransferRetirementAppliedReceipts.Count>=2,host,client,source,destination);
            Assert.Equal(JsonSerializer.Serialize(appliedReceipt),JsonSerializer.Serialize(source.TransferRetirementAppliedReceipts[1]));

            await PumpUntil(()=>source.ClientJoins.Count>=2&&source.TransferHandoffs.Count>=1&&source.TransferCommits.Count>=1,host,client,destination,source);
            gatewayapp::ClientJoin2Packet chainedDestination=source.ClientJoins[^1];
            Assert.Equal(17,chainedDestination.SpawnX);
            Seamless.ZoneTransfer.ZoneTransferCommit2Packet chainedCommit=source.TransferCommits[^1];
            await PumpUntil(()=>host.TryGetSession(sourceCommit.SessionId,out Production.GatewaySession? chained)&&chained!.CurrentZoneManagerId==sourceManagerId,host,client,destination,source);
            Assert.Empty(destination.SourceRetires);
            string chainedHolder=Guid.NewGuid().ToString("N"),chainedRequest=Guid.NewGuid().ToString("N"),chainedAttempt=Guid.NewGuid().ToString("D");
            (long chainedToken,long chainedExpires)=await AcquireLeaseAsync(manager.Origin,chainedHolder,chainedRequest,sourceManagerId,1,userId,chainedDestination.SessionEpoch,chainedDestination.PlacementId);
            byte[] chainedVisit=TransferEventBytes(chainedCommit.TransferId,userId,chainedDestination.SessionEpoch,chainedDestination.PlacementId,1,sourceManagerId);
            source.Send(EventRequest(chainedAttempt,chainedHolder,chainedRequest,sourceManagerId,1,userId,chainedDestination.SessionEpoch,chainedDestination.PlacementId,chainedToken,chainedExpires,chainedVisit));
            await PumpUntil(()=>destination.SourceRetires.Count>=1,host,client,destination,source);
            gatewayapp::ZoneSourceRetire2Packet chainedRetire=Assert.Single(Unique(destination.SourceRetires));
            Assert.Equal(destinationJoin.TransferId,chainedRetire.TransferId);
            Assert.NotEqual(chainedCommit.TransferId,chainedRetire.TransferId);
        }
        finally{host?.Dispose();}
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_TransferOwnerLossAfterDrainStopsRetriesAndKeepsRecoveryObligation(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string userId="transfer-owner-loss";
        const string authSessionId="89898989-8989-8989-8989-898989898989";
        const string sourceManagerId="13131313-1313-1313-1313-131313131313";
        const string destinationManagerId="35353535-3535-3535-3535-353535353535";
        string prefix="actual-transfer-owner-loss-"+Guid.NewGuid().ToString("N");
        await using var manager=await ZoneManagerHost.StartAsync(fixture.ConnectionString,prefix);
        Production.GatewayRunHandle? host=null;
        using var wire=new EventAndValidatorHandler(manager.Origin,()=>host is null?(1,"catalog"):(host.CatalogVersion,host.CatalogFingerprint));
        using var source=new ZonePeer(sourceManagerId,"Zone_Source",73,1){AutoTransferDrainReady=false};
        using var destination=new ZonePeer(destinationManagerId,"Zone_Destination",74,1){AutoTransferHandoffAck=false,AutoTransferActivated=false};
        Assert.True(source.Start());Assert.True(destination.Start());
        using var topology=ConnectionMultiplexer.Connect(fixture.ConnectionString);IDatabase database=topology.GetDatabase();
        SeedGhostZoneAuthority(database,prefix,sourceManagerId,"Zone_Source",73,source.Port);SeedGhostZoneAuthority(database,prefix,destinationManagerId,"Zone_Destination",74,destination.Port);
        using var client=new AdmissionClient(userId,authSessionId);Assert.True(client.Start());
        var zones=new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=sourceManagerId,ZoneName="Zone_Source",Ip="127.0.0.1",Port=source.Port});
        try
        {
            Production.GatewaySecurityOptions security=Production.GatewaySecurityOptions.FromEnvironment(name=>name switch
            {
                "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-zone-event-auth-secret","GATEWAY_SERVER_SECRET"=>ServerSecret,
                "GATEWAY_CONNECTION_KEY"=>ConnectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET"=>"actual-transfer-progress-secret","ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=","GATEWAY_REALTIME_STORE"=>"redis",
                "GATEWAY_REDIS_CONNECTION_STRING"=>fixture.ConnectionString,"GATEWAY_REDIS_PREFIX"=>prefix,_=>null,
            });
            host=Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-owner-loss":null,"host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,fixture.ConnectionString,prefix),DateTime.UtcNow,manager.Origin,
                Production.GatewayProgressStartupPath.Remote,0,0,2,wire,new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,zones,
                ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2));
            client.Connect(host.ClientPort);await PumpUntil(()=>client.Connected,host,client,source,destination);client.SendHello();
            await PumpUntil(()=>source.Registered&&Unique(source.Commits).Length==1&&host.PendingZoneAdmissionCommitCount==0,host,client,source,destination);
            gatewayapp::ZoneAdmissionCommitted2Packet sourceCommit=Assert.Single(Unique(source.Commits));
            zones.Current=new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=destinationManagerId,ZoneName="Zone_Destination",Ip="127.0.0.1",Port=destination.Port};
            source.SendTransferRequest(sourceCommit.SessionId,"Zone_Destination");
            await PumpUntil(()=>destination.Registered&&destination.TransferHandoffs.Count>=1,host,client,source,destination);
            destination.SendTransferHandoffAck(destination.TransferHandoffs[0]);
            await PumpUntil(()=>source.TransferDrainBegins.Count>=1,host,client,source,destination);
            client.Disconnect();
            source.SendTransferDrainReady(source.TransferDrainBegins[0]);
            int begins=await SettledCountAsync(()=>source.TransferDrainBegins.Count,host,client,source,destination);
            await PumpThroughRetryWindowAsync(host,client,source,destination);
            Assert.Equal(begins,source.TransferDrainBegins.Count);
            Assert.Empty(wire.SwitchRequests);
            Assert.Empty(destination.TransferCommits);Assert.Empty(source.SourceRetires);
            Assert.False(host.TryGetSession(sourceCommit.SessionId,out _));
        }
        finally{host?.Dispose();}
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_CurrentOwnerLossRejectsLateActivatedVisitReceiptAndApplied(bool dockerCase)
    {
        Assert.True(dockerCase);
        foreach(string boundary in new[]{"Activated","Visit","Receipt","Applied"})
        {
            string suffix=boundary.ToLowerInvariant(),userId="transfer-owner-"+suffix,authSessionId=Guid.NewGuid().ToString("D");
            string sourceManagerId=Guid.NewGuid().ToString("D"),destinationManagerId=Guid.NewGuid().ToString("D");
            string prefix="actual-transfer-owner-boundary-"+suffix+"-"+Guid.NewGuid().ToString("N");
            await using var manager=await ZoneManagerHost.StartAsync(fixture.ConnectionString,prefix);Production.GatewayRunHandle? host=null;
            using var wire=new EventAndValidatorHandler(manager.Origin,()=>host is null?(1,"catalog"):(host.CatalogVersion,host.CatalogFingerprint));
            using var source=new ZonePeer(sourceManagerId,"Zone_Source",81,1){AutoSourceRetireReceipt=false};
            using var destination=new ZonePeer(destinationManagerId,"Zone_Destination",82,1){AutoTransferActivated=false};
            Assert.True(source.Start());Assert.True(destination.Start());using var topology=ConnectionMultiplexer.Connect(fixture.ConnectionString);IDatabase database=topology.GetDatabase();
            SeedGhostZoneAuthority(database,prefix,sourceManagerId,"Zone_Source",81,source.Port);SeedGhostZoneAuthority(database,prefix,destinationManagerId,"Zone_Destination",82,destination.Port);
            using var client=new AdmissionClient(userId,authSessionId,observePackets:true);Assert.True(client.Start());
            var zones=new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=sourceManagerId,ZoneName="Zone_Source",Ip="127.0.0.1",Port=source.Port});
            try
            {
                Production.GatewaySecurityOptions security=Production.GatewaySecurityOptions.FromEnvironment(name=>name switch
                {
                    "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-zone-event-auth-secret","GATEWAY_SERVER_SECRET"=>ServerSecret,
                    "GATEWAY_CONNECTION_KEY"=>ConnectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/",
                    "PROGRESS_SERVICE_SECRET"=>"actual-transfer-progress-secret","ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>ValidatorSecret,
                    "ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=","GATEWAY_REALTIME_STORE"=>"redis",
                    "GATEWAY_REDIS_CONNECTION_STRING"=>fixture.ConnectionString,"GATEWAY_REDIS_PREFIX"=>prefix,_=>null,
                });
                host=Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                    Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-owner-"+suffix:null,"host"),
                    new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,fixture.ConnectionString,prefix),DateTime.UtcNow,manager.Origin,
                    Production.GatewayProgressStartupPath.Remote,0,0,2,wire,new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,zones,
                    ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2));
                client.Connect(host.ClientPort);await PumpUntil(()=>client.Connected,host,client,source,destination);client.SendHello();
                await PumpUntil(()=>source.Registered&&Unique(source.Commits).Length==1&&host.PendingZoneAdmissionCommitCount==0,host,client,source,destination);
                gatewayapp::ZoneAdmissionCommitted2Packet sourceCommit=Assert.Single(Unique(source.Commits));
                zones.Current=new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=destinationManagerId,ZoneName="Zone_Destination",Ip="127.0.0.1",Port=destination.Port};
                source.SendTransferRequest(sourceCommit.SessionId,"Zone_Destination");
                await PumpUntil(()=>destination.Registered&&destination.TransferCommits.Count>=1,host,client,source,destination);
                Seamless.ZoneTransfer.ZoneTransferCommit2Packet commit=destination.TransferCommits[0];
                if(boundary=="Activated")
                {
                    client.Disconnect();destination.SendTransferActivated(commit);await PumpForAsync(host,client,source,destination,120);
                    Assert.Empty(source.SourceRetires);Assert.False(host.TryGetSession(sourceCommit.SessionId,out _));continue;
                }
                destination.SendTransferActivated(commit);
                await PumpUntil(()=>host.TryGetSession(sourceCommit.SessionId,out Production.GatewaySession? active)&&active!.CurrentZoneManagerId==destinationManagerId,host,client,source,destination);
                gatewayapp::ClientJoin2Packet destinationJoin=Assert.Single(Unique(destination.ClientJoins));
                string holder=Guid.NewGuid().ToString("N"),request=Guid.NewGuid().ToString("N");
                (long token,long expires)=await AcquireLeaseAsync(manager.Origin,holder,request,destinationManagerId,1,userId,destinationJoin.SessionEpoch,destinationJoin.PlacementId);
                gatewayapp::ZoneProgressEventRequest2Packet visit=EventRequest(Guid.NewGuid().ToString("D"),holder,request,destinationManagerId,1,userId,destinationJoin.SessionEpoch,destinationJoin.PlacementId,token,expires,TransferEventBytes(commit.TransferId,userId,destinationJoin.SessionEpoch,destinationJoin.PlacementId,1,destinationManagerId));
                if(boundary=="Visit")
                {
                    client.Disconnect();destination.Send(visit);await PumpForAsync(host,client,source,destination,180);
                    Assert.Empty(source.SourceRetires);Assert.False(host.TryGetSession(sourceCommit.SessionId,out _));continue;
                }
                destination.Send(visit);await PumpUntil(()=>source.SourceRetires.Count>=1,host,client,source,destination);
                gatewayapp::ZoneSourceRetire2Packet retire=Assert.Single(Unique(source.SourceRetires));
                if(boundary=="Receipt")
                {
                    client.Disconnect();source.SendSourceRetireReceipt(retire,false);await PumpForAsync(host,client,source,destination,120);
                    Assert.Empty(source.SourceRetireConfirms);Assert.False(host.TryGetSession(sourceCommit.SessionId,out _));continue;
                }
                source.SendSourceRetireReceipt(retire,false);await PumpUntil(()=>source.SourceRetireConfirms.Count>=1,host,client,source,destination);
                client.Disconnect();source.SendTransferRetirementApplied(source.TransferDrainBegins[0],source.SourceRetireConfirms[0]);await PumpForAsync(host,client,source,destination,120);
                Assert.Empty(source.TransferRetirementAppliedReceipts);Assert.False(host.TryGetSession(sourceCommit.SessionId,out _));
            }
            finally{host?.Dispose();}
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_TransferSwitchCompletionAfterClientOwnerLossCannotCommitOrRoute(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string userId="transfer-switch-completion-loss",authSessionId="78787878-7878-7878-7878-787878787878";
        const string sourceManagerId="15151515-1515-1515-1515-151515151515",destinationManagerId="37373737-3737-3737-3737-373737373737";
        string prefix="actual-transfer-switch-completion-loss-"+Guid.NewGuid().ToString("N");
        await using var manager=await ZoneManagerHost.StartAsync(fixture.ConnectionString,prefix);Production.GatewayRunHandle? host=null;
        using var wire=new EventAndValidatorHandler(manager.Origin,()=>host is null?(1,"catalog"):(host.CatalogVersion,host.CatalogFingerprint)){HoldSwitchResponse=true};
        using var source=new ZonePeer(sourceManagerId,"Zone_Source",77,1);using var destination=new ZonePeer(destinationManagerId,"Zone_Destination",78,1);
        Assert.True(source.Start());Assert.True(destination.Start());using var topology=ConnectionMultiplexer.Connect(fixture.ConnectionString);IDatabase database=topology.GetDatabase();
        SeedGhostZoneAuthority(database,prefix,sourceManagerId,"Zone_Source",77,source.Port);SeedGhostZoneAuthority(database,prefix,destinationManagerId,"Zone_Destination",78,destination.Port);
        using var client=new AdmissionClient(userId,authSessionId);Assert.True(client.Start());
        var zones=new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=sourceManagerId,ZoneName="Zone_Source",Ip="127.0.0.1",Port=source.Port});
        try
        {
            Production.GatewaySecurityOptions security=Production.GatewaySecurityOptions.FromEnvironment(name=>name switch
            {
                "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-zone-event-auth-secret","GATEWAY_SERVER_SECRET"=>ServerSecret,
                "GATEWAY_CONNECTION_KEY"=>ConnectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET"=>"actual-transfer-progress-secret","ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=","GATEWAY_REALTIME_STORE"=>"redis",
                "GATEWAY_REDIS_CONNECTION_STRING"=>fixture.ConnectionString,"GATEWAY_REDIS_PREFIX"=>prefix,_=>null,
            });
            host=Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-switch-completion-loss":null,"host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,fixture.ConnectionString,prefix),DateTime.UtcNow,manager.Origin,
                Production.GatewayProgressStartupPath.Remote,0,0,2,wire,new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,zones,
                ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2));
            client.Connect(host.ClientPort);await PumpUntil(()=>client.Connected,host,client,source,destination);client.SendHello();
            await PumpUntil(()=>source.Registered&&Unique(source.Commits).Length==1&&host.PendingZoneAdmissionCommitCount==0,host,client,source,destination);
            gatewayapp::ZoneAdmissionCommitted2Packet sourceCommit=Assert.Single(Unique(source.Commits));
            zones.Current=new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=destinationManagerId,ZoneName="Zone_Destination",Ip="127.0.0.1",Port=destination.Port};
            source.SendTransferRequest(sourceCommit.SessionId,"Zone_Destination");
            await PumpUntil(()=>destination.Registered&&source.TransferDrainBegins.Count>=1,host,client,source,destination);
            await PumpUntil(()=>wire.SwitchRequests.Count==1,host,client,source,destination);
            client.Disconnect();wire.ReleaseSwitchResponse();await PumpForAsync(host,client,source,destination,300);
            Assert.Single(wire.SwitchRequests);Assert.Empty(destination.TransferCommits);Assert.Empty(source.SourceRetires);
            Assert.False(host.TryGetSession(sourceCommit.SessionId,out _));
        }
        finally{wire.ReleaseSwitchResponse();host?.Dispose();}
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_TransferOwnerLossBeforeDrainCancelsExactPreparedDestination(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string userId="transfer-pre-drain-loss";
        const string authSessionId="79797979-7979-7979-7979-797979797979";
        const string sourceManagerId="14141414-1414-1414-1414-141414141414";
        const string destinationManagerId="36363636-3636-3636-3636-363636363636";
        string prefix="actual-transfer-pre-drain-loss-"+Guid.NewGuid().ToString("N");
        await using var manager=await ZoneManagerHost.StartAsync(fixture.ConnectionString,prefix);
        Production.GatewayRunHandle? host=null;
        using var wire=new EventAndValidatorHandler(manager.Origin,()=>host is null?(1,"catalog"):(host.CatalogVersion,host.CatalogFingerprint));
        using var source=new ZonePeer(sourceManagerId,"Zone_Source",75,1);
        using var destination=new ZonePeer(destinationManagerId,"Zone_Destination",76,1,autoReceipt:true,autoReady:false){AutoTransferHandoffAck=false};
        Assert.True(source.Start());Assert.True(destination.Start());
        using var topology=ConnectionMultiplexer.Connect(fixture.ConnectionString);IDatabase database=topology.GetDatabase();
        SeedGhostZoneAuthority(database,prefix,sourceManagerId,"Zone_Source",75,source.Port);SeedGhostZoneAuthority(database,prefix,destinationManagerId,"Zone_Destination",76,destination.Port);
        using var client=new AdmissionClient(userId,authSessionId);Assert.True(client.Start());
        var zones=new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=sourceManagerId,ZoneName="Zone_Source",Ip="127.0.0.1",Port=source.Port});
        try
        {
            Production.GatewaySecurityOptions security=Production.GatewaySecurityOptions.FromEnvironment(name=>name switch
            {
                "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-zone-event-auth-secret","GATEWAY_SERVER_SECRET"=>ServerSecret,
                "GATEWAY_CONNECTION_KEY"=>ConnectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET"=>"actual-transfer-progress-secret","ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=","GATEWAY_REALTIME_STORE"=>"redis",
                "GATEWAY_REDIS_CONNECTION_STRING"=>fixture.ConnectionString,"GATEWAY_REDIS_PREFIX"=>prefix,_=>null,
            });
            host=Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-pre-drain-loss":null,"host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,fixture.ConnectionString,prefix),DateTime.UtcNow,manager.Origin,
                Production.GatewayProgressStartupPath.Remote,0,0,2,wire,new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,zones,
                ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2));
            client.Connect(host.ClientPort);await PumpUntil(()=>client.Connected,host,client,source,destination);client.SendHello();
            await PumpUntil(()=>source.Registered&&Unique(source.Commits).Length==1&&host.PendingZoneAdmissionCommitCount==0,host,client,source,destination);
            gatewayapp::ZoneAdmissionCommitted2Packet sourceCommit=Assert.Single(Unique(source.Commits));
            zones.Current=new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=destinationManagerId,ZoneName="Zone_Destination",Ip="127.0.0.1",Port=destination.Port};
            source.SendTransferRequest(sourceCommit.SessionId,"Zone_Destination");
            await PumpUntil(()=>destination.Registered&&destination.TransferHandoffs.Count>=1,host,client,source,destination);
            gatewayapp::ClientJoin2Packet prepared=Assert.Single(Unique(destination.ClientJoins));
            client.Disconnect();
            destination.SendInitialReady(prepared);
            destination.SendTransferHandoffAck(destination.TransferHandoffs[0]);
            await PumpUntil(()=>destination.InitialCancels.Count>=1,host,client,source,destination);
            gatewayapp::ZoneInitialAdmissionCancel2Packet cancel=Assert.Single(Unique(destination.InitialCancels));
            Assert.Equal(prepared.SessionId,cancel.SessionId);Assert.Equal(prepared.PlacementId,cancel.PlacementId);Assert.Equal(prepared.AdmissionAttemptId,cancel.AdmissionAttemptId);Assert.Equal(prepared.TransferId,cancel.TransferId);
            Assert.False(host.TryGetSession(sourceCommit.SessionId,out _));
            Assert.Empty(source.TransferDrainBegins);Assert.Empty(destination.TransferCommits);Assert.Empty(source.SourceRetires);
        }
        finally{host?.Dispose();}
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_TransferAdmissionFailureRequiresExactDestinationAndOnlyCancelsBeforeDrain(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string userId="transfer-admission-failure";
        const string authSessionId="67676767-6767-6767-6767-676767676767";
        const string sourceManagerId="23232323-2323-2323-2323-232323232323";
        const string destinationManagerId="45454545-4545-4545-4545-454545454545";
        string prefix="actual-transfer-admission-failure-"+Guid.NewGuid().ToString("N");
        await using var manager=await ZoneManagerHost.StartAsync(fixture.ConnectionString,prefix);
        Production.GatewayRunHandle? host=null;
        using var wire=new EventAndValidatorHandler(manager.Origin,()=>host is null?(1,"catalog"):(host.CatalogVersion,host.CatalogFingerprint));
        using var source=new ZonePeer(sourceManagerId,"Zone_Source",83,1){AutoTransferDrainReady=false};
        using var destination=new ZonePeer(destinationManagerId,"Zone_Destination",84,1,autoReceipt:true,autoReady:false){AutoTransferHandoffAck=false};
        Assert.True(source.Start());Assert.True(destination.Start());
        using var topology=ConnectionMultiplexer.Connect(fixture.ConnectionString);IDatabase database=topology.GetDatabase();
        SeedGhostZoneAuthority(database,prefix,sourceManagerId,"Zone_Source",83,source.Port);SeedGhostZoneAuthority(database,prefix,destinationManagerId,"Zone_Destination",84,destination.Port);
        using var client=new AdmissionClient(userId,authSessionId);Assert.True(client.Start());
        var zones=new SwitchingZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=sourceManagerId,ZoneName="Zone_Source",Ip="127.0.0.1",Port=source.Port});
        try
        {
            Production.GatewaySecurityOptions security=Production.GatewaySecurityOptions.FromEnvironment(name=>name switch
            {
                "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-zone-event-auth-secret","GATEWAY_SERVER_SECRET"=>ServerSecret,
                "GATEWAY_CONNECTION_KEY"=>ConnectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET"=>"actual-transfer-progress-secret","ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=","GATEWAY_REALTIME_STORE"=>"redis",
                "GATEWAY_REDIS_CONNECTION_STRING"=>fixture.ConnectionString,"GATEWAY_REDIS_PREFIX"=>prefix,_=>null,
            });
            host=Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-admission-failure":null,"host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,fixture.ConnectionString,prefix),DateTime.UtcNow,manager.Origin,
                Production.GatewayProgressStartupPath.Remote,0,0,2,wire,new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,zones,
                ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2));
            client.Connect(host.ClientPort);await PumpUntil(()=>client.Connected,host,client,source,destination);client.SendHello();
            await PumpUntil(()=>source.Registered&&Unique(source.Commits).Length==1&&host.PendingZoneAdmissionCommitCount==0,host,client,source,destination);
            gatewayapp::ZoneAdmissionCommitted2Packet sourceCommit=Assert.Single(Unique(source.Commits));
            zones.Current=new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo{ZoneId=destinationManagerId,ZoneName="Zone_Destination",Ip="127.0.0.1",Port=destination.Port};

            source.SendTransferRequest(sourceCommit.SessionId,"Zone_Destination");
            await PumpUntil(()=>destination.Registered&&Unique(destination.ClientJoins).Length==1&&destination.TransferHandoffs.Count>=1,host,client,source,destination);
            gatewayapp::ClientJoin2Packet firstJoin=destination.ClientJoins[0];
            source.SendInitialResult(firstJoin,"RecoveryRequired","AdmissionTimeout");
            destination.SendInitialResult(firstJoin,"RecoveryRequired","AdmissionTimeout",packet=>packet.PlacementId=Guid.NewGuid().ToString("D"));
            await PumpForAsync(host,client,source,destination,80);
            Assert.Empty(destination.InitialCancels);
            Assert.True(Production.GateWayServer.TryGetRemoteTransferPhaseForTests(sourceCommit.SessionId,out string firstPhase));
            Assert.Equal("HandoffSent",firstPhase);

            destination.SendInitialResult(firstJoin,"RecoveryRequired","AdmissionTimeout");
            await PumpUntil(()=>Unique(destination.InitialCancels).Length==1&&host.TryGetSession(sourceCommit.SessionId,out Production.GatewaySession? current)&&!current!.IsTransferPending&&
                !Production.GateWayServer.TryGetRemoteTransferPhaseForTests(sourceCommit.SessionId,out _),host,client,source,destination);
            gatewayapp::ZoneInitialAdmissionCancel2Packet cancel=Assert.Single(Unique(destination.InitialCancels));
            Assert.Equal((firstJoin.SessionId,firstJoin.PlacementId,firstJoin.AdmissionAttemptId,firstJoin.TransferId),
                (cancel.SessionId,cancel.PlacementId,cancel.AdmissionAttemptId,cancel.TransferId));
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out Production.GatewaySession? sourceSession));
            Assert.Equal(sourceManagerId,sourceSession!.CurrentZoneManagerId);

            int handoffsBeforeSecond=destination.TransferHandoffs.Count;
            source.SendTransferRequest(sourceCommit.SessionId,"Zone_Destination");
            await PumpUntil(()=>Unique(destination.ClientJoins).Length==2&&destination.TransferHandoffs.Count>handoffsBeforeSecond,host,client,source,destination);
            gatewayapp::ClientJoin2Packet secondJoin=Unique(destination.ClientJoins)[1];
            destination.SendInitialReady(secondJoin);
            destination.SendTransferHandoffAck(destination.TransferHandoffs[^1]);
            await PumpUntil(()=>source.TransferDrainBegins.Count>=1&&Production.GateWayServer.TryGetRemoteTransferPhaseForTests(sourceCommit.SessionId,out string phase)&&phase=="DrainBegun",host,client,source,destination);
            destination.SendInitialResult(secondJoin,"RecoveryRequired","AdmissionTimeout");
            await PumpUntil(()=>Production.GateWayServer.TryGetRemoteTransferPhaseForTests(sourceCommit.SessionId,out string phase)&&phase=="RecoveryRequired",host,client,source,destination);
            int begins=await SettledCountAsync(()=>source.TransferDrainBegins.Count,host,client,source,destination);
            await PumpThroughRetryWindowAsync(host,client,source,destination);
            Assert.Single(Unique(destination.InitialCancels));
            Assert.Equal(begins,source.TransferDrainBegins.Count);
            Assert.Empty(destination.TransferCommits);
            Assert.True(host.TryGetSession(sourceCommit.SessionId,out sourceSession));
            Assert.Equal(sourceManagerId,sourceSession!.CurrentZoneManagerId);
            Assert.True(sourceSession.IsTransferPending);
        }
        finally{host?.Dispose();}
    }

    internal static gatewayapp::ZoneProgressEventRequest2Packet EventRequest(string attemptId, string holderId, string requestId, string zoneId,
        long generation, string userId, long sessionEpoch, string placementId, long token, long expiresUnixMilliseconds, byte[] savedBytes) => new()
    {
        ProtocolVersion = 2,
        AttemptId = attemptId,
        HolderId = holderId,
        RequestId = requestId,
        ZoneId = zoneId,
        RuntimeGeneration = generation,
        UserId = userId,
        SessionEpoch = sessionEpoch,
        PlacementId = placementId,
        Mode = "Active",
        FencingToken = token,
        ExpiresUnixMilliseconds = expiresUnixMilliseconds,
        SavedBytes = savedBytes,
    };

    internal static async Task<(long Token, long ExpiresUnixMilliseconds)> AcquireLeaseAsync(Uri origin, string holderId, string requestId,
        string zoneId, long generation, string userId, long sessionEpoch, string placementId, long ttlMilliseconds = 30_000)
    {
        using var client = new HttpClient { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(5) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/zone-outbox-leases/acquire")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                HolderId = holderId,
                RequestId = requestId,
                ZoneId = zoneId,
                RuntimeGeneration = generation,
                UserId = userId,
                SessionEpoch = sessionEpoch,
                PlacementId = placementId,
                Mode = "Active",
                TtlMilliseconds = ttlMilliseconds,
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Zone-Outbox-Lease-Credential", ActiveLeaseSecret);
        using HttpResponseMessage response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.Equal("Acquired", reply.RootElement.GetProperty("Outcome").GetString());
        return (reply.RootElement.GetProperty("FencingToken").GetInt64(), reply.RootElement.GetProperty("ExpiresUnixMilliseconds").GetInt64());
    }

    internal static async Task<long> RenewLeaseAsync(Uri origin, string holderId, string requestId,
        string zoneId, long generation, string userId, long sessionEpoch, string placementId, long token, long ttlMilliseconds)
    {
        using var client = new HttpClient { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(5) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/zone-outbox-leases/renew")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                HolderId = holderId,
                RequestId = requestId,
                ZoneId = zoneId,
                RuntimeGeneration = generation,
                UserId = userId,
                SessionEpoch = sessionEpoch,
                PlacementId = placementId,
                Mode = "Active",
                TtlMilliseconds = ttlMilliseconds,
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Zone-Outbox-Lease-Credential", ActiveLeaseSecret);
        request.Headers.Add("X-Zone-Outbox-Fencing-Token", token.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using HttpResponseMessage response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using JsonDocument reply = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.Equal("Renewed", reply.RootElement.GetProperty("Outcome").GetString());
        Assert.Equal(token, reply.RootElement.GetProperty("FencingToken").GetInt64());
        return reply.RootElement.GetProperty("ExpiresUnixMilliseconds").GetInt64();
    }

    private static Task PumpUntil(Func<bool> condition, Production.GatewayRunHandle host, AdmissionClient client, params ZonePeer[] zones)
        => PumpUntil(condition, host, client, null, zones);

    private static async Task PumpUntil(Func<bool> condition, Production.GatewayRunHandle host, AdmissionClient client, Func<string>? timeoutDetail, params ZonePeer[] zones)
    {
        for (int i = 0; i < 1_500 && !condition(); i++)
        {
            client.Poll();
            foreach (ZonePeer zone in zones) zone.Poll();
            host.Tick();
            await Task.Delay(2);
        }
        Assert.True(condition(), timeoutDetail?.Invoke() ?? "Timed out waiting for the Gateway Zone event host boundary.");
    }

    private static async Task PumpUntil(Func<bool> condition, Production.GatewayRunHandle host, IReadOnlyList<AdmissionClient> clients, params ZonePeer[] zones)
    {
        for (int i = 0; i < 1_500 && !condition(); i++)
        {
            foreach (AdmissionClient client in clients) client.Poll();
            foreach (ZonePeer zone in zones) zone.Poll();
            host.Tick();
            await Task.Delay(2);
        }
        Assert.True(condition(), "Timed out waiting for the Gateway two-client friend host boundary.");
    }

    // The Gateway resends Zone control obligations (commit, join, cancel, drain, retire) until the Zone answers,
    // so an identical retransmission queued before a wait condition held can still arrive afterwards.
    // Exact duplicates are one obligation; a changed field is still counted as a distinct packet.
    private static T[] Unique<T>(IEnumerable<T> packets) =>
        packets.DistinctBy(packet => JsonSerializer.Serialize(packet), StringComparer.Ordinal).ToArray();

    // Deliver retransmissions sent before the Gateway observed the terminal event, then freeze the count
    // that later retries must not exceed.
    private static async Task<int> SettledCountAsync(Func<int> count, Production.GatewayRunHandle host, AdmissionClient client, ZonePeer first, ZonePeer second)
    {
        await PumpForAsync(host, client, first, second, 20);
        return count();
    }

    // Wall-clock window longer than the 2 s maximum retry delay, so a retry that has not stopped is due
    // within it however fast or slow each pump cycle is.
    private static async Task PumpThroughRetryWindowAsync(Production.GatewayRunHandle host, AdmissionClient client, ZonePeer first, ZonePeer second)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(2.5)) await PumpForAsync(host, client, first, second, 1);
    }

    private static async Task PumpForAsync(Production.GatewayRunHandle host, AdmissionClient client, ZonePeer first, ZonePeer second, int cycles)
    {
        for (int i = 0; i < cycles; i++)
        {
            client.Poll();
            first.Poll();
            second.Poll();
            host.Tick();
            await Task.Delay(2);
        }
    }

    private static async Task PumpForAsync(Production.GatewayRunHandle host, IReadOnlyList<AdmissionClient> clients, IReadOnlyList<ZonePeer> zones, int cycles)
    {
        for (int i = 0; i < cycles; i++)
        {
            foreach (AdmissionClient client in clients) client.Poll();
            foreach (ZonePeer zone in zones) zone.Poll();
            host.Tick();
            await Task.Delay(2);
        }
    }

    private static byte[] EventBytes(string eventId, string userId, long sessionEpoch, string placementId, long sequence, string zoneId)
    {
        using var stream = new MemoryStream();
        WriteInt32(stream, unchecked((int)0x5A504556));
        stream.WriteByte(1);
        WriteInt32(stream, 2);
        stream.WriteByte(1);
        WriteString(stream, eventId);
        WriteString(stream, userId);
        WriteInt64(stream, sessionEpoch);
        WriteString(stream, placementId);
        WriteInt64(stream, sequence);
        WriteString(stream, zoneId);
        WriteString(stream, string.Empty);
        WriteString(stream, "wolf");
        return stream.ToArray();
    }

    internal static byte[] TransferEventBytes(string transferId,string userId,long sessionEpoch,string placementId,long sequence,string zoneId)
    {
        using var stream=new MemoryStream();WriteInt32(stream,unchecked((int)0x5A504556));stream.WriteByte(1);WriteInt32(stream,2);stream.WriteByte(2);
        WriteString(stream,transferId);WriteString(stream,userId);WriteInt64(stream,sessionEpoch);WriteString(stream,placementId);WriteInt64(stream,sequence);WriteString(stream,zoneId);WriteString(stream,transferId);WriteString(stream,string.Empty);return stream.ToArray();
    }

    private static void WriteInt32(Stream stream, int value)
    {
        for (int i = 3; i >= 0; i--) stream.WriteByte((byte)(value >> (8 * i)));
    }

    private static void WriteInt64(Stream stream, long value)
    {
        unchecked { for (int i = 7; i >= 0; i--) stream.WriteByte((byte)(value >> (8 * i))); }
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    internal static void SeedGhostZoneAuthority(IDatabase database, string prefix, string managerId, string zoneName, int zoneId, int port)
    {
        database.HashSet(prefix + ":{zone-registry}:zones", managerId,
            JsonSerializer.Serialize(new { id = managerId, z = zoneId, g = 1, n = zoneName, ip = "127.0.0.1", p = port, e = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds() }));
        database.StreamAdd(prefix + $":{{zone-registry}}:ghost-topology:{zoneId}:bus", "data", "fixture");
    }

    internal sealed class AdmissionClient : IDisposable
    {
        private readonly EventBasedNetListener _listener = new();
        private readonly NetPacketProcessor _processor = new();
        private readonly NetPacketProcessor _framedPayloadProcessor = new();
        private readonly NetManager _manager;
        private readonly string _userId;
        private readonly string _authSessionId;
        private readonly string _authSecret;
        private readonly bool _observePackets;
        private NetPeer? _peer;
        private string? _activeBindingNonce;
        internal bool Connected => _peer?.ConnectionState == ConnectionState.Connected;
        internal List<Type> ReceivedOrder { get; } = [];
        internal List<ReceivedPacket> ReceivedPackets { get; } = [];
        internal List<gatewayapp::SessionAcceptedPacket> Accepted { get; } = [];
        internal List<gatewayapp::SessionRejectedPacket> Rejected { get; } = [];
        internal List<gatewayapp::ProgressTerminalPacket> Terminals { get; } = [];
        internal List<gatewayapp::ProgressStateBatchBeginPacket> BatchBegins { get; } = [];
        internal List<gatewayapp::ProgressStateBatchEndPacket> BatchEnds { get; } = [];
        internal List<gatewayapp::InventorySlotStatePacket> Inventory { get; } = [];
        internal List<gatewayapp::FriendSnapshotBeginPacket> FriendBegins { get; } = [];
        internal List<gatewayapp::FriendSnapshotEntryPacket> FriendEntries { get; } = [];
        internal List<gatewayapp::FriendSnapshotEndPacket> FriendEnds { get; } = [];
        internal List<gatewayapp::FriendOperationResultPacket> FriendTerminals { get; } = [];
        internal List<gatewayapp::FriendCandidateBeginPacket> FriendCandidateBegins { get; } = [];
        internal List<gatewayapp::FriendCandidatePacket> FriendCandidates { get; } = [];
        internal List<gatewayapp::FriendCandidateEndPacket> FriendCandidateEnds { get; } = [];
        internal List<gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket> ZoneBindings { get; } = [];
        internal List<gatewayapp::ChatMessagePacket> ChatMessages { get; } = [];
        internal List<gatewayapp::AdminObjectStatePacket> AdminObjectStates { get; } = [];
        internal List<byte[]> FramePayloads { get; } = [];
        internal int ReceivedDatagrams { get; private set; }
        internal List<string> DisconnectReasons { get; } = [];
        internal AdmissionClient(string userId, string authSessionId, string authSecret = "actual-zone-event-auth-secret", bool observePackets = false)
        {
            _userId = userId;
            _authSessionId = authSessionId;
            _authSecret = authSecret;
            _observePackets = observePackets;
            _manager = new NetManager(_listener) { AutoRecycle = true, ChannelsCount = 3 };
            _listener.PeerConnectedEvent += peer => _peer = peer;
            _listener.PeerDisconnectedEvent += (_, info) => DisconnectReasons.Add(info.Reason.ToString());
            // Zone binding は観測用途ではなく接続継続に必須なので、observePackets=false でも ACK を返す。
            Subscribe<gatewayapp::SessionAcceptedPacket>(Accepted);
            Subscribe<gatewayapp::SessionRejectedPacket>(Rejected);
            Subscribe<gatewayapp::ProgressTerminalPacket>(Terminals);
            Subscribe<gatewayapp::ProgressStateBatchBeginPacket>(BatchBegins);
            Subscribe<gatewayapp::ProgressStateBatchEndPacket>(BatchEnds);
            Subscribe<gatewayapp::InventorySlotStatePacket>(Inventory);
            Subscribe<gatewayapp::FriendSnapshotBeginPacket>(FriendBegins);
            Subscribe<gatewayapp::FriendSnapshotEntryPacket>(FriendEntries);
            Subscribe<gatewayapp::FriendSnapshotEndPacket>(FriendEnds);
            Subscribe<gatewayapp::FriendOperationResultPacket>(FriendTerminals);
            Subscribe<gatewayapp::FriendCandidateBeginPacket>(FriendCandidateBegins);
            Subscribe<gatewayapp::FriendCandidatePacket>(FriendCandidates);
            Subscribe<gatewayapp::FriendCandidateEndPacket>(FriendCandidateEnds);
            _processor.SubscribeReusable<gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket, NetPeer>((packet, peer) =>
            {
                gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket binding = Clone(packet);
                if (_observePackets)
                    ZoneBindings.Add(binding);
                _activeBindingNonce = binding.BindingNonce;
                if (_observePackets)
                    return;
                var writer = new NetDataWriter();
                _processor.Write(writer, new gatewayapp::NetworkPackets.Zone.ZoneBindingAcknowledgedPacket
                {
                    ZoneId = binding.ZoneId,
                    BootLifecycleId = binding.BootLifecycleId,
                    BindingNonce = binding.BindingNonce,
                });
                peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            });
            _processor.SubscribeReusable<gatewayapp::NetworkPackets.Zone.ZoneFramePayloadPacket, NetPeer>((packet, peer) =>
            {
                if (!_observePackets || !string.Equals(packet.BindingNonce, _activeBindingNonce, StringComparison.Ordinal))
                    return;
                byte[] payload = (byte[])packet.Payload.Clone();
                FramePayloads.Add(payload);
                if (payload.AsSpan().StartsWith(PacketTypeHeader<gatewayapp::ChatMessagePacket>.Value) ||
                    payload.AsSpan().StartsWith(PacketTypeHeader<gatewayapp::AdminObjectStatePacket>.Value))
                    _framedPayloadProcessor.ReadAllPackets(new NetDataReader(payload), peer);
            });
            Subscribe<gatewayapp::ChatMessagePacket>(ChatMessages);
            Subscribe<gatewayapp::AdminObjectStatePacket>(AdminObjectStates);
            Subscribe(_framedPayloadProcessor, ChatMessages);
            Subscribe(_framedPayloadProcessor, AdminObjectStates);
            Ignore<gatewayapp::EquipmentSlotStatePacket>(); Ignore<gatewayapp::CurrencyStatePacket>();
            Ignore<gatewayapp::StatusStatePacket>(); Ignore<gatewayapp::QuestStatePacket>();
            Ignore<gatewayapp::QuestObjectiveStatePacket>(); Ignore<gatewayapp::SkillStatePacket>();
            Ignore<gatewayapp::SkillLoadoutStatePacket>(); Ignore<gatewayapp::CompendiumEntryStatePacket>();
            Ignore<gatewayapp::ShopCatalogEntryPacket>(); Ignore<gatewayapp::RecipeStatePacket>();
            Ignore<gatewayapp::RecipeIngredientStatePacket>(); Ignore<gatewayapp::PartyStatePacket>();
            Ignore<gatewayapp::PartyMemberStatePacket>(); Ignore<gatewayapp::GuildStatePacket>();
            Ignore<gatewayapp::GuildMemberStatePacket>(); Ignore<gatewayapp::ActivityLogPacket>();
            Ignore<gatewayapp::GuildTerminal2Packet>(); Ignore<gatewayapp::GuildState2BeginPacket>();
            Ignore<gatewayapp::GuildState2MemberPacket>(); Ignore<gatewayapp::GuildState2EndPacket>();
            Ignore<gatewayapp::GuildInviteDelivery2Packet>(); Ignore<gatewayapp::GuildCandidatePacket>();
            Ignore<gatewayapp::PartyCandidatePacket>(); Ignore<gatewayapp::PartyInvitePacket>();
            Ignore<gatewayapp::GuildInvitePacket>(); Ignore<gatewayapp::QuestRewardGrantedPacket>();
            Ignore<gatewayapp::GatherResultPacket>(); Ignore<gatewayapp::AdventureOperationPermitPacket>();
            _listener.NetworkReceiveEvent += (peer, reader, _, _) =>
            {
                try { ReceivedDatagrams++; _processor.ReadAllPackets(reader, peer); }
                finally { reader.Recycle(); }
            };
        }
        private void Subscribe<T>(List<T> received) where T : class, new() => Subscribe(_processor, received);
        private void Subscribe<T>(NetPacketProcessor processor, List<T> received) where T : class, new() =>
            processor.SubscribeReusable<T, NetPeer>((packet, _) =>
            {
                if (!_observePackets)
                    return;
                T copy = Clone(packet);
                received.Add(copy);
                ReceivedOrder.Add(typeof(T));
                ReceivedPackets.Add(new ReceivedPacket(typeof(T), copy));
            });
        private void Ignore<T>() where T : class, new() => _processor.SubscribeReusable<T, NetPeer>((_, _) => { });
        internal bool Start() => _manager.Start();
        internal void Connect(int port) => _manager.Connect("127.0.0.1", port, ConnectionKey);
        internal void Poll() => _manager.PollEvents();
        internal void Disconnect() => Assert.IsType<NetPeer>(_peer).Disconnect();
        internal void Stop() => _manager.Stop();
        internal void SendHello()
        {
            NetPeer peer = Assert.IsType<NetPeer>(_peer);
            var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = _userId, InitialZoneId = -1, AuthToken = Backend.Shared.AuthTokenCodec.IssueV3(_userId, _userId, Guid.Parse(_authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), _authSecret) });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        internal void SendGather(long commandEpoch, long sequence, long revision)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_peer);
            var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::GatherRequestPacket { GatherNodeId = "forest-tree", ProtocolVersion = 2,
                CommandEpoch = commandEpoch, Sequence = sequence, ExpectedProgressRevision = revision });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        internal void SendFriendRequest(string operationId, string operation, string targetUserId, long expectedRevision, int protocolVersion = 1)
        {
            var writer = new NetDataWriter(); _processor.Write(writer, new gatewayapp::FriendRequestPacket
            { ProtocolVersion = protocolVersion, OperationId = operationId, Operation = operation, TargetUserId = targetUserId, ExpectedPairRevision = expectedRevision });
            Assert.IsType<NetPeer>(_peer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        internal void RequestFriendSnapshot()
        {
            var writer = new NetDataWriter(); _processor.Write(writer, new gatewayapp::FriendSnapshotRequestPacket { ProtocolVersion = 1 });
            Assert.IsType<NetPeer>(_peer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        internal void SendGameplay<T>(T packet) where T : class, new()
        {
            var writer = new NetDataWriter();
            _processor.Write(writer, packet);
            Assert.IsType<NetPeer>(_peer).Send(writer, NetChannels.Gameplay, DeliveryMethod.ReliableOrdered);
        }
        internal void RequestFriendCandidates()
        {
            var writer = new NetDataWriter(); _processor.Write(writer, new gatewayapp::FriendCandidateRequestPacket { ProtocolVersion = 1 });
            Assert.IsType<NetPeer>(_peer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        internal void AcknowledgeZoneBinding(gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket binding)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_peer);
            var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::NetworkPackets.Zone.ZoneBindingAcknowledgedPacket
            {
                ZoneId=binding.ZoneId,BootLifecycleId=binding.BootLifecycleId,BindingNonce=binding.BindingNonce,
            });
            peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        }
        public void Dispose() => _manager.Stop();

        internal sealed record ReceivedPacket(Type Type, object Packet);

        private static class PacketTypeHeader<T> where T : class, new()
        {
            internal static readonly byte[] Value = Create();

            private static byte[] Create()
            {
                var writer = new NetDataWriter();
                var processor = new NetPacketProcessor();
                processor.Write(writer, new T());
                return writer.CopyData()[..sizeof(ulong)];
            }
        }
    }

    internal sealed class ZonePeer : IDisposable
    {
        private readonly EventBasedNetListener _listener = new();
        private readonly NetPacketProcessor _processor = new();
        private readonly NetPacketProcessor _eventProcessor = new();
        private readonly Seamless.Networking.BoundedEventChannelPolicy _eventPolicy;
        private readonly NetManager _manager;
        private NetPeer? _gateway;

        private readonly bool _autoReceipt;
        private readonly bool _autoReady;
        private readonly string _bootLifecycleId;
        internal List<gatewayapp::ZoneProgressEventTerminal2Packet> Terminals { get; } = [];
        internal List<gatewayapp::ZoneAdmissionCommitted2Packet> Commits { get; } = [];
        internal List<byte[]> GameplayPayloads { get; } = [];
        internal List<gatewayapp::ZoneNormalCloseBegin2Packet> NormalCloseBegins { get; } = [];
        internal List<gatewayapp::ZoneSourceRetire2Packet> SourceRetires { get; } = [];
        internal List<gatewayapp::ZoneSourceRetireConfirm2Packet> SourceRetireConfirms { get; } = [];
        internal List<gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet> NormalRetirementAppliedReceipts { get; } = [];
        internal List<gatewayapp::ZoneGatherPermitRequest2Packet> GatherPermitRequests { get; } = [];
        internal bool ObserveGatherPermitTiming { get; set; }
        internal List<long> GatherPermitReceiveTimestamps { get; } = [];
        internal List<gatewayapp::ZoneGatherPermitRecoveryClaim2> GatherRecoveryClaims { get; } = [];
        internal List<gatewayapp::ZoneGatherPermitRelease2Packet> GatherPermitReleases { get; } = [];
        internal List<gatewayapp::ClientJoin2Packet> ClientJoins { get; } = [];
        internal List<Type> ControlReceiveOrder { get; } = [];
        internal List<gatewayapp::ZoneInitialAdmissionCancel2Packet> InitialCancels { get; } = [];
        internal List<gatewayapp::ZoneTransferSkillHandoff2Packet> TransferHandoffs { get; } = [];
        internal List<Seamless.ZoneTransfer.ZoneTransferDrainBegin2Packet> TransferDrainBegins { get; } = [];
        internal List<Seamless.ZoneTransfer.ZoneTransferCommit2Packet> TransferCommits { get; } = [];
        internal List<Seamless.ZoneTransfer.ZoneTransferRetirementAppliedReceipt2Packet> TransferRetirementAppliedReceipts { get; } = [];
        internal List<gatewayapp::ZoneLifecycleRecoveryOwnerBindingReply2Packet> LifecycleOwnerReplies { get; } = [];
        internal List<gatewayapp::EntityGhostUpdatePacket> GhostUpdates { get; } = [];
        internal long NormalCloseFinalSequence { get; set; }
        internal bool AutoGatherGrant { get; set; } = true;
        internal bool AutoGatherReleaseReceipt { get; set; } = true;
        internal bool AutoNormalCloseReady { get; set; } = true;
        internal bool AutoSourceRetireReceipt { get; set; } = true;
        internal bool AutoTransferHandoffAck { get; set; } = true;
        internal bool AutoTransferDrainReady { get; set; } = true;
        internal bool AutoTransferActivated { get; set; } = true;
        internal bool Registered { get; private set; }
        internal int RegistrationCount { get; private set; }
        internal int RoutingId { get; }
        internal int Port => _manager.LocalPort;

        internal ZonePeer(string managerId, string name, int routingId, long generation, bool autoReceipt = true, bool autoReady = true)
        {
            RoutingId = routingId;
            _autoReceipt = autoReceipt;
            _autoReady = autoReady;
            _bootLifecycleId = Guid.Parse(managerId).ToString("N");
            _eventPolicy = new Seamless.Networking.BoundedEventChannelPolicy(
                new Seamless.Networking.BoundedEventChannelCapacity(2, 1),
                Seamless.Networking.BoundedEventChannelPolicy.PacketHash<gatewayapp::ZoneProgressEventTerminal2Packet>());
            _manager = new NetManager(_listener)
            {
                AutoRecycle = true,
                ChannelsCount = 4,
                MtuDiscovery = false,
                MtuOverride = 0,
            };
            _manager.ConfigureChannelThreeFragmentPolicy(_eventPolicy);
            _listener.ConnectionRequestEvent += request => request.AcceptIfKey(ConnectionKey);
            _listener.PeerDisconnectedEvent += (peer, _) =>
            {
                _eventPolicy.Invalidate(peer);
                if(ReferenceEquals(_gateway,peer)){_gateway=null;Registered=false;}
            };
            _processor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((hello, peer) =>
            {
                Assert.Equal(ServerSecret, hello.ServerSecret);
                Assert.Equal(Seamless.Networking.BoundedEventChannelCapacity.FixedMtu, peer.Mtu);
                Assert.True(_eventPolicy.Prepare(peer));
                Assert.True(_manager.ActivateChannelThree(peer));
                Assert.True(_eventPolicy.PublishPreparedCurrent(peer));
                _gateway = peer;
                var writer = new NetDataWriter();
                _processor.Write(writer, new gatewayapp::ZoneRegister4Packet
                {
                    ProtocolVersion = 4,
                    ServerSecret = ServerSecret,
                    ZoneId = routingId,
                    ZoneManagerId = managerId,
                    ZoneName = name,
                    ZoneGeneration = generation,
                    CoordinateProtocolVersion = 1,
                    BootLifecycleId = _bootLifecycleId,
                });
                peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            });
            _processor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((packet, _) =>
            {
                Registered = packet.Accepted;
                if (packet.Accepted) RegistrationCount++;
            });
            _processor.SubscribeReusable<gatewayapp::ZoneLifecycleRecoveryOwnerBindingReply2Packet, NetPeer>((packet, _) =>
                LifecycleOwnerReplies.Add(Clone(packet)));
            _processor.SubscribeReusable<gatewayapp::EntityGhostUpdatePacket, NetPeer>((packet, _) => GhostUpdates.Add(Clone(packet)));
            _processor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
            {
                ClientJoins.Add(Clone(packet));
                ControlReceiveOrder.Add(typeof(gatewayapp::ClientJoin2Packet));
                if(!_autoReady) return;
                var writer = new NetDataWriter();
                _processor.Write(writer, new gatewayapp::ZoneInitialAdmissionResult2Packet { ProtocolVersion = packet.ProtocolVersion, Outcome = "Ready", SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId, SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId, GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken, PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration, AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId });
                peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            });
            _eventProcessor.SubscribeReusable<gatewayapp::ZoneProgressEventTerminal2Packet, NetPeer>((packet, _) => Terminals.Add(Clone(packet)));
            _processor.SubscribeReusable<gatewayapp::ZoneAdmissionCommitted2Packet, NetPeer>((packet, peer) =>
            {
                Commits.Add(Clone(packet));
                if (!_autoReceipt) return;
                var writer = new NetDataWriter();
                _processor.Write(writer, new gatewayapp::ZoneAdmissionCommittedReceipt2Packet { ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId, SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId, GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken, PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration, AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId });
                peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            });
            _processor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((packet, _) => InitialCancels.Add(Clone(packet)));
            _processor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet, NetPeer>((_, _) => { });
            _processor.SubscribeReusable<gatewayapp::ZoneTransferSkillHandoff2Packet, NetPeer>((packet, _) =>
            {
                TransferHandoffs.Add(Clone(packet));
                if (AutoTransferHandoffAck) SendTransferHandoffAck(packet);
            });
            _processor.SubscribeReusable<Seamless.ZoneTransfer.ZoneTransferDrainBegin2Packet, NetPeer>((packet, _) =>
            {
                TransferDrainBegins.Add(Clone(packet));
                if (AutoTransferDrainReady) SendTransferDrainReady(packet);
            });
            _processor.SubscribeReusable<Seamless.ZoneTransfer.ZoneTransferCommit2Packet, NetPeer>((packet, _) =>
            {
                TransferCommits.Add(Clone(packet));
                if (AutoTransferActivated) SendTransferActivated(packet);
            });
            _processor.SubscribeReusable<Seamless.ZoneTransfer.ZoneTransferRetirementAppliedReceipt2Packet, NetPeer>((packet, _) =>
                TransferRetirementAppliedReceipts.Add(Clone(packet)));
            _processor.SubscribeReusable<gatewayapp::ZoneNormalCloseBegin2Packet, NetPeer>((packet, peer) =>
            {
                NormalCloseBegins.Add(Clone(packet));
                if (AutoNormalCloseReady) SendNormalCloseReady(packet, false);
            });
            _processor.SubscribeReusable<gatewayapp::ZoneGatherPermitRequest2Packet, NetPeer>((packet, peer) =>
            {
                GatherPermitRequests.Add(Clone(packet));
                if (ObserveGatherPermitTiming && GatherPermitReceiveTimestamps.Count < 256)
                    GatherPermitReceiveTimestamps.Add(Stopwatch.GetTimestamp());
                if (AutoGatherGrant) SendGatherGrant(packet, false);
            });
            _processor.SubscribeReusable<gatewayapp::ZoneGatherPermitRecoveryClaim2, NetPeer>((packet, _) =>
                GatherRecoveryClaims.Add(Clone(packet)));
            _processor.SubscribeReusable<gatewayapp::ZoneGatherPermitRelease2Packet, NetPeer>((packet, peer) =>
            {
                GatherPermitReleases.Add(Clone(packet));
                if (AutoGatherReleaseReceipt) SendGatherReleaseReceipt(packet, false);
            });
            _processor.SubscribeReusable<gatewayapp::ZoneSourceRetire2Packet, NetPeer>((packet, peer) =>
            {
                SourceRetires.Add(Clone(packet));
                if (AutoSourceRetireReceipt) SendSourceRetireReceipt(packet, false);
            });
            _processor.SubscribeReusable<gatewayapp::ZoneSourceRetireConfirm2Packet, NetPeer>((packet, _) =>
                SourceRetireConfirms.Add(Clone(packet)));
            _processor.SubscribeReusable<gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet, NetPeer>((packet, _) =>
                NormalRetirementAppliedReceipts.Add(Clone(packet)));
            _processor.SubscribeReusable<gatewayapp::ClientJoinPacket, NetPeer>((_, _) => { });
            _processor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
            _listener.NetworkReceiveEvent += (peer, reader, channel, delivery) =>
            {
                if (channel == NetChannels.Gameplay)
                {
                    GameplayPayloads.Add(reader.GetRemainingBytes());
                }
                else if (channel == 3)
                {
                    Assert.Equal(DeliveryMethod.ReliableOrdered, delivery);
                    _eventProcessor.ReadAllPackets(reader, peer);
                }
                else
                {
                    _processor.ReadAllPackets(reader, peer);
                }
                reader.Recycle();
            };
        }

        internal bool Start() => _manager.Start(0);
        internal void Stop() => _manager.Stop();
        internal bool GatewayConnected => _gateway?.ConnectionState == ConnectionState.Connected;
        internal void DisconnectGateway() => Assert.IsType<NetPeer>(_gateway).Disconnect();
        internal void ResetRegistration() => Registered=false;
        internal void Connect(int gatewayPort) => _manager.Connect("127.0.0.1", gatewayPort, ConnectionKey);
        internal void Poll() => _manager.PollEvents();
        internal void SendTargetedPayload(string sessionId, int transferSequence, byte[] payload)
            => SendControl(new gatewayapp::TargetedPacket
            {
                SessionId = sessionId,
                TransferSequence = transferSequence,
                Payload = payload,
            });
        internal void SendAdminObjectState(gatewayapp::AdminObjectStatePacket packet)=>SendControl(packet);
        internal void SendTransferRequest(string sessionId,string targetZoneName,float spawnX=7,float velocityX=1,float velocityY=0,float velocityZ=0)
        {
            SendControl(new gatewayapp::ZoneTransferRequestPacket{SessionId=sessionId,TargetZoneName=targetZoneName,SpawnX=spawnX,SpawnY=2,SpawnZ=9,VelocityX=velocityX,VelocityY=velocityY,VelocityZ=velocityZ});
        }
        internal void SendGhostUpdate(int entityId,float velocityX=1)
            => SendControl(new gatewayapp::EntityGhostUpdatePacket{EntityId=entityId,EntityType="Entity/Player",X=1,Y=2,Z=3,VelocityX=velocityX});
        internal void SendTargeted<T>(string sessionId,int transferSequence,T payload) where T:class,new()
        {
            var writer=new NetDataWriter();_processor.Write(writer,payload);
            SendControl(new gatewayapp::TargetedPacket{SessionId=sessionId,TransferSequence=transferSequence,Payload=writer.CopyData()});
        }
        internal void SendTransferHandoffAck(gatewayapp::ZoneTransferSkillHandoff2Packet packet)
        {
            Assert.True(Seamless.ZoneTransfer.ZoneTransferSkillHandoffPayload.TryDecodeBase64(packet.PayloadBase64,out Seamless.ZoneTransfer.ZoneTransferSkillHandoffPayload payload));
            SendControl(new gatewayapp::ZoneTransferSkillHandoffAck2Packet{HandoffId=payload.HandoffId,TransferId=payload.TransferId,PayloadBase64=packet.PayloadBase64,PayloadHash=packet.PayloadHash,Acknowledgement=packet.PayloadBase64+"."+packet.PayloadHash});
        }
        internal void SendInitialReady(gatewayapp::ClientJoin2Packet packet)=>SendInitialResult(packet,"Ready",string.Empty);
        internal void SendInitialResult(gatewayapp::ClientJoin2Packet packet,string outcome,string reason,Action<gatewayapp::ZoneInitialAdmissionResult2Packet>? mutate=null)
        {
            var result=new gatewayapp::ZoneInitialAdmissionResult2Packet
            {
            ProtocolVersion=packet.ProtocolVersion,Outcome=outcome,Reason=reason,SessionId=packet.SessionId,UserId=packet.UserId,AuthSessionId=packet.AuthSessionId,
            SessionEpoch=packet.SessionEpoch,ConsumerEpoch=packet.ConsumerEpoch,ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
            RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,
            ZoneGeneration=packet.ZoneGeneration,AdmissionAttemptId=packet.AdmissionAttemptId,AdmissionPurpose=packet.AdmissionPurpose,TransferId=packet.TransferId,
            };
            mutate?.Invoke(result);
            SendControl(result);
        }
        internal void SendTransferDrainReady(Seamless.ZoneTransfer.ZoneTransferDrainBegin2Packet packet)
        {
            var ready=new Seamless.ZoneTransfer.ZoneTransferDrainReady2Packet{FinalEventSequence=0};Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.CopyIdentity(packet,ready);ready.Mac=Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.Sign(ready,TransferKey());SendControl(ready);
        }
        internal void SendTransferActivated(Seamless.ZoneTransfer.ZoneTransferCommit2Packet packet)
        {
            var activated=new Seamless.ZoneTransfer.ZoneTransferActivated2Packet{FinalEventSequence=packet.FinalEventSequence,SwitchInputHash=packet.SwitchInputHash,ActivationReceiptId="88888888-8888-8888-8888-888888888888"};Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.CopyIdentity(packet,activated);activated.Mac=Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.Sign(activated,TransferKey());SendControl(activated);
        }
        internal Seamless.ZoneTransfer.ZoneTransferRetirementApplied2Packet SendTransferRetirementApplied(
            Seamless.ZoneTransfer.ZoneTransferDrainBegin2Packet begin,gatewayapp::ZoneSourceRetireConfirm2Packet confirm,bool wrong=false)
        {
            var applied=new Seamless.ZoneTransfer.ZoneTransferRetirementApplied2Packet{FinalEventSequence=confirm.FinalEventSequence,
                RetirementId=wrong?"99999999-9999-9999-9999-999999999999":confirm.RetirementId,SourceRetireReceiptId=confirm.ReceiptId,
                AppliedId="66666666-6666-6666-6666-666666666666"};
            Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.CopyIdentity(begin,applied);
            applied.Mac=Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical.Sign(applied,TransferKey());SendControl(applied);return Clone(applied);
        }
        internal void SendTransferRetirementApplied(Seamless.ZoneTransfer.ZoneTransferRetirementApplied2Packet packet)=>SendControl(Clone(packet));
        internal gatewayapp::ZoneNormalRetirementApplied2Packet SendNormalRetirementApplied(gatewayapp::ZoneSourceRetireConfirm2Packet confirm)
        {
            var applied=new gatewayapp::ZoneNormalRetirementApplied2Packet
            {
                ProtocolVersion=confirm.ProtocolVersion,SessionId=confirm.SessionId,UserId=confirm.UserId,AuthSessionId=confirm.AuthSessionId,
                SessionEpoch=confirm.SessionEpoch,ConsumerEpoch=confirm.ConsumerEpoch,ConsumerClaimId=confirm.ConsumerClaimId,
                GatewayInstanceId=confirm.GatewayInstanceId,RoutingOwnerFencingToken=confirm.RoutingOwnerFencingToken,
                PlacementId=confirm.PlacementId,ZoneId=confirm.ZoneId,ZoneName=confirm.ZoneName,ZoneGeneration=confirm.ZoneGeneration,
                AdmissionAttemptId=confirm.AdmissionAttemptId,AdmissionPurpose=confirm.AdmissionPurpose,TransferId=confirm.TransferId,
                RetirementId=confirm.RetirementId,RetirementReason=confirm.RetirementReason,FinalEventSequence=confirm.FinalEventSequence,
                SourceRetireReceiptId=confirm.ReceiptId,AppliedId="55555555-5555-5555-5555-555555555555",
            };
            SendControl(applied);return Clone(applied);
        }
        internal void SendNormalRetirementApplied(gatewayapp::ZoneNormalRetirementApplied2Packet packet)=>SendControl(Clone(packet));
        internal void SendInvalidSourceRetireReceipt(gatewayapp::ZoneSourceRetire2Packet packet)
        {
            SendSourceRetireReceipt(packet,false,string.Empty);
        }
        internal void SendGameplayBinding(gatewayapp::ZoneAdmissionCommitted2Packet commit, int entityId)
        {
            var binding = JsonSerializer.Deserialize<gatewayapp::PlayerEntityBinding2Packet>(JsonSerializer.Serialize(commit))!;
            binding.EntityId = entityId;
            SendControl(binding);
        }
        private void SendControl<T>(T packet) where T:class,new()
        {
            NetPeer peer=Assert.IsType<NetPeer>(_gateway);var writer=new NetDataWriter();_processor.Write(writer,packet);peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        }
        private static byte[] TransferKey()=>Convert.FromBase64String("AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=");
        internal void Send(gatewayapp::ZoneProgressEventRequest2Packet packet)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway);
            var writer = new NetDataWriter();
            _eventProcessor.Write(writer, packet);
            peer.Send(writer, 3, DeliveryMethod.ReliableOrdered);
        }
        internal void SendWrongChannel(gatewayapp::ZoneProgressEventRequest2Packet packet, byte channel)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway);
            var writer = new NetDataWriter();
            _eventProcessor.Write(writer, packet);
            peer.Send(writer, channel, DeliveryMethod.ReliableOrdered);
        }
        internal void SendWrongDelivery(gatewayapp::ZoneProgressEventRequest2Packet packet)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway);
            var writer = new NetDataWriter();
            _eventProcessor.Write(writer, packet);
            peer.Send(writer, 3, DeliveryMethod.Unreliable);
        }
        internal void SendLifecycleRecovery<T>(T packet) where T : class, new()
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway);
            var writer = new NetDataWriter();
            _processor.Write(writer, packet);
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        internal void SendWrongKind(gatewayapp::ZoneProgressEventTerminal2Packet packet)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway);
            var writer = new NetDataWriter();
            _eventProcessor.Write(writer, packet);
            peer.Send(writer, 3, DeliveryMethod.ReliableOrdered);
        }
        internal void SendGatherGrant(gatewayapp::ZoneGatherPermitRequest2Packet packet, bool wrong)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway); var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::ZoneGatherPermitGrant2Packet
            {
                SessionId=packet.SessionId,UserId=packet.UserId,AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,
                ConsumerEpoch=packet.ConsumerEpoch,ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
                RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,ZoneId=packet.ZoneId,
                ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,AdmissionAttemptId=packet.AdmissionAttemptId,
                AdmissionPurpose=packet.AdmissionPurpose,TransferId=packet.TransferId,
                PermitId=wrong ? "99999999-9999-9999-9999-999999999999" : packet.PermitId,
                CommandEpoch=packet.CommandEpoch,Sequence=packet.Sequence,Operation=packet.Operation,
                CommandInputHash=packet.CommandInputHash,FrozenRequestByteCount=packet.FrozenRequestByteCount,
            });
            peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        }
        internal void SendGatherRecoveryOffer(gatewayapp::ZoneGatherPermitRecoveryOffer2 packet)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway); var writer = new NetDataWriter();
            _processor.Write(writer, packet);
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }
        internal void SendGatherReleaseReceipt(gatewayapp::ZoneGatherPermitRelease2Packet packet, bool wrong)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway); var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::ZoneGatherPermitReleaseReceipt2Packet
            {
                SessionId=packet.SessionId,UserId=packet.UserId,AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,
                ConsumerEpoch=packet.ConsumerEpoch,ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
                RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,ZoneId=packet.ZoneId,
                ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,AdmissionAttemptId=packet.AdmissionAttemptId,
                AdmissionPurpose=packet.AdmissionPurpose,TransferId=packet.TransferId,
                PermitId=wrong ? "99999999-9999-9999-9999-999999999999" : packet.PermitId,
                CommandEpoch=packet.CommandEpoch,Sequence=packet.Sequence,Operation=packet.Operation,
                CommandInputHash=packet.CommandInputHash,FrozenRequestByteCount=packet.FrozenRequestByteCount,
            });
            peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        }
        internal void SendNormalCloseReady(gatewayapp::ZoneNormalCloseBegin2Packet packet, bool wrong)
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway); var writer = new NetDataWriter();
            _processor.Write(writer, new gatewayapp::ZoneNormalCloseReady2Packet
            {
                ProtocolVersion=packet.ProtocolVersion,SessionId=packet.SessionId,UserId=packet.UserId,
                AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,ConsumerEpoch=packet.ConsumerEpoch,
                ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
                RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,
                ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,
                AdmissionAttemptId=packet.AdmissionAttemptId,AdmissionPurpose=packet.AdmissionPurpose,
                TransferId=packet.TransferId,RetirementId=wrong ? "99999999-9999-9999-9999-999999999999" : packet.RetirementId,
                FinalEventSequence=NormalCloseFinalSequence,
            });
            peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        }
        internal void SendSourceRetireReceipt(gatewayapp::ZoneSourceRetire2Packet packet, bool wrong,string receiptId="77777777-7777-7777-7777-777777777777")
        {
            NetPeer peer = Assert.IsType<NetPeer>(_gateway); var writer = new NetDataWriter();
            _processor.Write(writer,new gatewayapp::ZoneSourceRetireReceipt2Packet
            {
                ProtocolVersion=packet.ProtocolVersion,SessionId=packet.SessionId,UserId=packet.UserId,
                AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,ConsumerEpoch=packet.ConsumerEpoch,
                ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
                RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,
                ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,
                AdmissionAttemptId=packet.AdmissionAttemptId,AdmissionPurpose=packet.AdmissionPurpose,
                TransferId=packet.TransferId,RetirementId=wrong ? "99999999-9999-9999-9999-999999999999" : packet.RetirementId,RetirementReason=packet.RetirementReason,
                FinalEventSequence=packet.FinalEventSequence,
                ReceiptId=receiptId,
            });
            peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        }
        public void Dispose() => _manager.Stop();
    }

    internal sealed class SwitchingZoneManager(gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo zone) : Production.IZoneManagerGatewayClient
    {
        internal gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo Current { get; set; } = zone;
        internal bool Found { get; set; } = true;
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> GetZoneAsync(gatewayapp::GatewayServer.ZoneManager.V1.GetZoneRequest request,
            Metadata headers, DateTime deadline) => Task.FromResult(Found
                ? new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply { Found = true, Zone = Current }
                : new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply { Found = false });
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline) => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply());
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneRequest request, Metadata headers) => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply());
    }

    private sealed record ValidatorRequest(string Body, string Credential);

    private sealed class EventAndValidatorHandler(Uri validatorOrigin, Func<(int Version, string Fingerprint)> catalog) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _forward = new(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true);
        private readonly object _gate = new();
        private readonly List<ValidatorRequest> _validatorRequests = [];
        private readonly List<string> _progressRequests = [];
        private readonly List<string> _switchRequests = [];
        private readonly TaskCompletionSource _releaseSwitch=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _registerCount;
        internal int RegisterCount => Volatile.Read(ref _registerCount);
        private readonly List<ZonePlacementCloseRequest> _closeRequests=[];
        internal IReadOnlyList<ZonePlacementCloseRequest> CloseRequests { get { lock(_gate) return _closeRequests.ToArray(); } }
        private readonly Dictionary<string, FriendPairSnapshot> _friends = new(StringComparer.Ordinal);
        private readonly List<FriendCommandRequest> _friendCommands = [];
        private readonly List<FriendReadRequest> _friendReads = [];
        internal IReadOnlyList<ValidatorRequest> ValidatorRequests { get { lock (_gate) return _validatorRequests.ToArray(); } }
        internal IReadOnlyList<string> ProgressRequests { get { lock (_gate) return _progressRequests.ToArray(); } }
        internal IReadOnlyList<string> SwitchRequests { get { lock (_gate) return _switchRequests.ToArray(); } }
        internal IReadOnlyList<FriendCommandRequest> FriendCommands { get { lock (_gate) return _friendCommands.ToArray(); } }
        internal IReadOnlyList<FriendReadRequest> FriendReads { get { lock (_gate) return _friendReads.ToArray(); } }
        internal bool HoldSwitchResponse{get;set;}
        /// <summary>真の間、placement の close の応答を返さない（Progress が応えない状況）。要求は記録する。</summary>
        internal bool HoldCloseResponse{get;set;}
        private readonly TaskCompletionSource _releaseClose=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ReleaseCloseResponse()=>_releaseClose.TrySetResult();
        /// <summary>close に順に返す結果。空なら Ok。</summary>
        internal Queue<string> CloseOutcomes { get; }=new();
        private readonly List<long> _closeRequestTimestamps=[];
        /// <summary>close の要求を受けた時刻（Stopwatch の値）。</summary>
        internal IReadOnlyList<long> CloseRequestTimestamps { get { lock(_gate) return _closeRequestTimestamps.ToArray(); } }
        private readonly TaskCompletionSource _heldInvalidationRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseInvalidationRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _holdInvalidationRead, _invalidationsReleased;
        private readonly List<NormalProgressCommandEnvelope> _gatherCommands = [];
        private PlayerSnapshot? _gatherPlayer;
        internal Func<NormalProgressCommandEnvelope, NormalProgressResponse>? GatherCommandResponse { get; init; }
        internal IReadOnlyList<NormalProgressCommandEnvelope> GatherCommands { get { lock (_gate) return _gatherCommands.ToArray(); } }
        internal bool HeldInvalidationReadStarted => _heldInvalidationRead.Task.IsCompleted;
        internal bool InvalidationsReleased => Volatile.Read(ref _invalidationsReleased) != 0;
        internal void ArmInvalidationRead() => Volatile.Write(ref _holdInvalidationRead, 1);
        internal void ReleaseInvalidationRead() => _releaseInvalidationRead.TrySetResult();
        internal bool FailNextFriendCommandAfterRecord { get; set; }
        internal void ReleaseSwitchResponse()=>_releaseSwitch.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null && validatorOrigin.IsBaseOf(request.RequestUri))
            {
                string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                string credential = request.Headers.TryGetValues("X-Zone-Outbox-Lease-Validator-Credential", out IEnumerable<string>? values) ? values.Single() : string.Empty;
                lock (_gate) _validatorRequests.Add(new ValidatorRequest(body, credential));
                return await _forward.SendAsync(request, cancellationToken);
            }

            if (request.RequestUri!.AbsolutePath == "/api/progress/normal/session")
            {
                NormalSessionRequest session = (await JsonSerializer.DeserializeAsync<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                (int version, string fingerprint) = catalog();
                int register = Interlocked.Increment(ref _registerCount);
                return Json(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 1 + register, ConsumerEpoch = 2 + register, CommandEpoch = 1, NextSequence = 1, CatalogVersion = version, CatalogFingerprint = fingerprint, Player = new PlayerSnapshot { UserId = session.UserId, CatalogVersion = version, CatalogFingerprint = fingerprint, ProgressRevision = 0, Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = GatherCommandResponse is null ? [] : ["", "", "", "", "", ""], EnemyKills = [] } });
            }
            if (request.RequestUri.AbsolutePath is "/api/progress/placements/prepare" or "/api/progress/placements/activate")
            {
                ZonePlacementRequest placement = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement.PlacementId });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/placements/prepared/cancel")
            {
                PreparedPlacementCancelRequest placement = (await JsonSerializer.DeserializeAsync<PreparedPlacementCancelRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement.PlacementId });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/placements/switch")
            {
                string body=await request.Content!.ReadAsStringAsync(cancellationToken);lock(_gate)_switchRequests.Add(body);
                if(HoldSwitchResponse)await _releaseSwitch.Task.WaitAsync(cancellationToken);
                ZonePlacementSwitchRequest placement = JsonSerializer.Deserialize<ZonePlacementSwitchRequest>(body)!;
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement.Destination.PlacementId });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/placements/close")
            {
                ZonePlacementCloseRequest close = (await JsonSerializer.DeserializeAsync<ZonePlacementCloseRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                string closeOutcome;
                lock(_gate) { _closeRequests.Add(close); _closeRequestTimestamps.Add(System.Diagnostics.Stopwatch.GetTimestamp()); closeOutcome=CloseOutcomes.Count==0?"Ok":CloseOutcomes.Dequeue(); }
                if(HoldCloseResponse)await _releaseClose.Task.WaitAsync(cancellationToken);
                return Json(new ZonePlacementResponse { Outcome = closeOutcome, PlacementId = close.Placement.PlacementId });
            }
            if (request.RequestUri.AbsolutePath.StartsWith("/api/guild/", StringComparison.Ordinal))
                return Json(new GuildResponse { Outcome = "InvalidState" });
            if (request.RequestUri.AbsolutePath == "/api/friends/command")
            {
                FriendCommandRequest command = (await JsonSerializer.DeserializeAsync<FriendCommandRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                lock (_gate)
                {
                    _friendCommands.Add(command);
                    string key = string.CompareOrdinal(command.UserId, command.TargetUserId) < 0 ? command.UserId + "\u001f" + command.TargetUserId : command.TargetUserId + "\u001f" + command.UserId;
                    if (command.Operation == "Request") _friends[key] = new FriendPairSnapshot { UserId = command.UserId, OtherUserId = command.TargetUserId, State = "Pending", RequesterUserId = command.UserId, Revision = 1 };
                    FriendPairSnapshot pair = _friends.TryGetValue(key, out FriendPairSnapshot? current) ? current : new FriendPairSnapshot { UserId = command.UserId, OtherUserId = command.TargetUserId, Revision = command.ExpectedPairRevision + 1 };
                    if (FailNextFriendCommandAfterRecord)
                    {
                        FailNextFriendCommandAfterRecord = false;
                        throw new HttpRequestException("The recorded friend response was lost.");
                    }
                    return Json(new FriendResponse { Outcome = "Changed", Recorded = true, OperationId = command.OperationId, Pair = pair });
                }
            }
            if (request.RequestUri.AbsolutePath == "/api/friends/read")
            {
                FriendReadRequest read = (await JsonSerializer.DeserializeAsync<FriendReadRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                lock (_gate)
                {
                    _friendReads.Add(read);
                    FriendPairSnapshot[] incoming = _friends.Values.Where(pair => pair.OtherUserId == read.UserId && pair.State == "Pending").Select(pair => new FriendPairSnapshot { UserId = read.UserId, OtherUserId = pair.UserId, State = pair.State, RequesterUserId = pair.RequesterUserId, Revision = pair.Revision }).ToArray();
                    FriendPairSnapshot[] outgoing = _friends.Values.Where(pair => pair.UserId == read.UserId && pair.State == "Pending").ToArray();
                    return Json(new FriendResponse { Outcome = "Ok", Snapshot = new FriendSnapshot { Revision = 1, Friends = [], Incoming = incoming, Outgoing = outgoing } });
                }
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/invalidations/read")
            {
                if (Interlocked.Exchange(ref _holdInvalidationRead, 0) == 1)
                {
                    _heldInvalidationRead.TrySetResult();
                    await _releaseInvalidationRead.Task.WaitAsync(cancellationToken);
                    Volatile.Write(ref _invalidationsReleased, 1);
                }
                if (GatherCommandResponse is not null)
                    return Json(new ProgressInvalidationResponse { Outcome = "Ok" });
                return Json(new ProgressInvalidationResponse { Outcome = "Ok", Events = [new ProgressInvalidation
                    { OutboxId = "66666666-6666-6666-6666-666666666666", ProgressRevision = 3, EventKind = "ServerEvent" }] });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/normal/command" && GatherCommandResponse is not null)
            {
                var command = JsonSerializer.Deserialize<NormalProgressCommandEnvelope>(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                lock (_gate) _gatherCommands.Add(command);
                NormalProgressResponse response = GatherCommandResponse(command);
                _gatherPlayer = response.Player;
                return Json(response);
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/normal/query")
            {
                PlayerQueryRequest query = (await JsonSerializer.DeserializeAsync<PlayerQueryRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                PlayerSnapshot player = _gatherPlayer ?? Player(query.UserId);
                return Json(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = player.CatalogVersion, CatalogFingerprint = player.CatalogFingerprint, Player = player });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/invalidations/ack")
                return Json(new ProgressInvalidationResponse { Outcome = "Ok" });
            if (request.RequestUri.AbsolutePath != "/api/progress/events")
                throw new Xunit.Sdk.XunitException("Unexpected actual-host fixture HTTP path.");
            Assert.Equal("/api/progress/events", request.RequestUri.AbsolutePath);
            string progress = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_gate) _progressRequests.Add(progress);
            using JsonDocument parsed = JsonDocument.Parse(progress);
            string eventId = parsed.RootElement.GetProperty("EventId").GetString()!;
            string eventKind = parsed.RootElement.GetProperty("EventKind").GetString()!;
            return Reply(eventId, parsed.RootElement.GetProperty("UserId").GetString()!, eventKind);
        }

        private HttpResponseMessage Reply(string eventId, string userId, string eventKind = "EnemyKilled")
        {
            var response = new ProgressServerEventResponse
            {
                Outcome = "Ok",
                Recorded = true,
                EventId = eventId,
                ProgressRevision = 3,
                ChangedDomains = eventKind == "ZoneVisited" ? ["Quest"] : ["Compendium"],
                Player = Player(userId),
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(response))
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") },
                },
            };
        }
        private PlayerSnapshot Player(string userId)
        {
            (int version, string fingerprint) = catalog();
            if (GatherCommandResponse is not null)
                return new PlayerSnapshot
                {
                    UserId = userId, ProgressRevision = 0, CatalogVersion = version, CatalogFingerprint = fingerprint,
                    Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [],
                    LearnedSkillIds = [], SkillLoadout = ["", "", "", "", "", ""], EnemyKills = [],
                };
            return new PlayerSnapshot
            {
                UserId = userId, ProgressRevision = 3, CatalogVersion = version, CatalogFingerprint = fingerprint,
                Status = new ProgressStatusSnapshot { Level = 1 },
                Inventory = [new ProgressInventoryStack { StackId = "44444444-4444-4444-4444-444444444444", Slot = 0, ItemId = "potion_small", DefinitionVersion = 1, Quantity = 1 }],
                Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [],
            };
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

        protected override void Dispose(bool disposing)
        {
            if (disposing) { ReleaseInvalidationRead(); _forward.Dispose(); }
            base.Dispose(disposing);
        }
    }

    /// <summary>直近の子プロセス出力を保持するリングバッファ（起動失敗の診断用）。</summary>
    internal sealed class RecentOutputBuffer
    {
        private readonly object _gate = new();
        private readonly Queue<string> _lines = new();
        private const int Capacity = 50;

        public void Add(string? line)
        {
            if (line is null) return;
            lock (_gate)
            {
                _lines.Enqueue(line);
                while (_lines.Count > Capacity) _lines.Dequeue();
            }
        }

        public string Snapshot()
        {
            lock (_gate) return string.Join(Environment.NewLine, _lines);
        }
    }

    internal sealed class ZoneManagerHost(Process process, Uri origin, RecentOutputBuffer output) : IAsyncDisposable
    {
        internal Uri Origin { get; } = origin;

        /// <summary>起動後にプロセスが落ちた場合の診断用に、直近の子プロセス出力を公開する。</summary>
        internal string RecentOutput => output.Snapshot();

        /// <summary>
        /// csproj が埋め込んだメタデータから ZoneManagerServer.dll の絶対パスを取り出します。
        /// `dotnet run --project` は呼び出しごとに Debug ビルドを走らせるため、xunit の並列実行下では
        /// 同一プロジェクトへの並行ビルドが obj/bin のファイルロックで衝突し、子プロセスが起動直後に
        /// 終了する事故が Windows CI で発生していた。ビルド済みの dll を直接起動することでこれを避ける。
        /// </summary>
        private static string ZoneManagerServerDll()
        {
            string? value = typeof(ZoneManagerHost).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(attribute => attribute.Key == "ZoneManagerServerDll")?.Value;
            if (string.IsNullOrEmpty(value))
                throw new InvalidOperationException("AssemblyMetadata 'ZoneManagerServerDll' が埋め込まれていません。");
            string path = Path.GetFullPath(value);
            if (!File.Exists(path))
                throw new InvalidOperationException($"ZoneManagerServer.dll が見つかりません: {path}（先に該当 Configuration でビルドしてください）。");
            return path;
        }

        internal static async Task<ZoneManagerHost> StartAsync(string redisConnection, string prefix)
        {
            int port = ReservePort();
            string dll = ZoneManagerServerDll();
            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                WorkingDirectory = Path.GetDirectoryName(dll)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(dll);
            start.Environment["ZONEMANAGER_GRPC_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["ZONE_REGISTRY_STORE"] = "redis";
            start.Environment["ZONE_REGISTRY_REDIS_CONNECTION"] = redisConnection;
            start.Environment["ZONE_REGISTRY_PREFIX"] = prefix;
            start.Environment["ZONE_OUTBOX_LEASE_ACTIVE_SECRET"] = ActiveLeaseSecret;
            start.Environment["ZONE_OUTBOX_LEASE_RECOVERY_SECRET"] = RecoveryLeaseSecret;
            start.Environment["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = ValidatorSecret;
            Process? process = null;
            var output = new RecentOutputBuffer();
            try
            {
                process = Process.Start(start) ?? throw new InvalidOperationException("ZoneManager process could not start.");
                process.OutputDataReceived += (_, e) => output.Add(e.Data);
                process.ErrorDataReceived += (_, e) => output.Add(e.Data);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                Uri origin = new($"http://127.0.0.1:{port}/");
                using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(250) };
                for (int i = 0; i < 300; i++)
                {
                    if (process.HasExited)
                        throw new InvalidOperationException($"ZoneManager process exited during startup (exit code {process.ExitCode}).{Environment.NewLine}{output.Snapshot()}");
                    try
                    {
                        using HttpResponseMessage response = await client.GetAsync(origin);
                        if (response.IsSuccessStatusCode) return new ZoneManagerHost(process, origin, output);
                    }
                    catch (HttpRequestException) { }
                    catch (TaskCanceledException) { }
                    await Task.Delay(100);
                }
                throw new TimeoutException($"ZoneManager HTTP endpoint did not become ready.{Environment.NewLine}{output.Snapshot()}");
            }
            catch
            {
                if (process is not null)
                {
                    try { await StopAsync(process); }
                    finally { process.Dispose(); }
                }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await StopAsync(process); }
            finally { process.Dispose(); }
        }

        private static async Task StopAsync(Process process)
        {
            if (process.HasExited) return;
            Exception? killFailure = null;
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { return; }
            catch (Exception exception) { killFailure = exception; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!process.HasExited)
            {
                throw new TimeoutException("ZoneManager process did not stop within the bounded cleanup deadline.");
            }
            if (killFailure is not null && !process.HasExited) throw new InvalidOperationException("ZoneManager process could not be stopped.", killFailure);
        }

        private static int ReservePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

    }

    private static T Clone<T>(T packet) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(packet))!;
}
