extern alias gatewayapp;
using Production = gatewayapp::GatewayServer;

using System.Collections.Generic;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Net;
using System.Net.Http;
using System.Text;
using GatewayServer;
using LiteNetLib;
using LiteNetLib.Utils;
using Seamless.Progression;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace GatewayServer.Tests;

/// <summary>
/// 実 Redis を 1 個だけ共有する fixture。Docker が無い環境では MemberData が空になり、
/// Redis 試験を skip 表示で残さず「存在しない」ものとして扱う。
/// </summary>
public sealed class RedisContainerFixture : IAsyncLifetime
{
    private RedisContainer? _container;
    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        if (!DockerAvailability.IsAvailable) return;
        _container = new RedisBuilder("redis:7-alpine").Build();
        await _container.StartAsync();
        ConnectionString = _container.GetConnectionString();
    }

    public async Task DisposeAsync()
    {
        if (_container != null) await _container.DisposeAsync();
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RedisCollection : ICollectionFixture<RedisContainerFixture>
{
    public const string Name = "redis-realtime";
}

/// <summary>
/// 同一 Redis へ別 multiplexer で接続する #29-4 の結合試験。in-memory fake だけでは Lua と
/// pub/sub の callback 境界を確認できないため、Docker がある時だけ実物へ当てる。
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class RedisRealtimeIntegrationTests
{
    private bool _exerciseC2OwnerSteal;
    private bool _exerciseC2RegistryFlip;
    private bool _exerciseC2PresenceFailure;
    private sealed class TestChatClient(int zoneId)
    {
        public int ZoneId { get; } = zoneId;
        public string ZoneManagerId { get; } = zoneId == 7 ? "zone-manager-7" : "zone-manager-" + zoneId;
        public List<ChatMessagePacket> Received { get; } = [];
    }

    private readonly RedisContainerFixture _fixture;
    public RedisRealtimeIntegrationTests(RedisContainerFixture fixture) => _fixture = fixture;

    public static IEnumerable<object[]> RedisCases()
    {
        if (DockerAvailability.IsAvailable)
            yield return new object[] { true };
    }

    [Fact]
    public void C2CleanupReliableQueueGateRefusesTheLimitAndDisconnectedPeer()
    {
        Type serverType = typeof(Production.GatewaySecurityOptions).Assembly.GetType("GatewayServer.GateWayServer", throwOnError: true)!;
        System.Reflection.MethodInfo? found = serverType.GetMethod("CanQueueRemoteInitialCleanupControl",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(found);
        System.Reflection.MethodInfo gate = found!;
        Assert.True(Assert.IsType<bool>(gate.Invoke(null, [ConnectionState.Connected, 63])));
        Assert.False(Assert.IsType<bool>(gate.Invoke(null, [ConnectionState.Connected, 64])));
        Assert.False(Assert.IsType<bool>(gate.Invoke(null, [ConnectionState.Disconnected, 0])));
    }

    private sealed class PartyTestClient(string userId)
    {
        public string UserId { get; } = userId;
        public List<PartyInvitePacket> Invites { get; } = [];
        public List<PartyStatePacket> States { get; } = [];
        public List<PartyMemberStatePacket> Members { get; } = [];
        public List<ChatMessagePacket> Chat { get; } = [];
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_NormalSameAuthReplacementClosesRetiresConfirmsThenAcceptsFreshPlacement(bool dockerCase)
        => await RunExecutableHostNormalReplacement(dockerCase, sameAuthentication:true, disconnectIncoming:false, disconnectSource:false);

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_NormalDifferentAuthPinsOldConsumerAndRegistersOnlyAfterSourceRetirement(bool dockerCase)
        => await RunExecutableHostNormalReplacement(dockerCase, sameAuthentication:false, disconnectIncoming:false, disconnectSource:true);

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_NormalReplacementSurvivesIncomingDisconnectAndExactReauthentication(bool dockerCase)
        => await RunExecutableHostNormalReplacement(dockerCase, sameAuthentication:true, disconnectIncoming:true, disconnectSource:false);

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_NormalReplacementRebindsTheFrozenSourceBeforeClosingItOnTheNewCurrentZonePeer(bool dockerCase)
        => await RunExecutableHostNormalReplacement(dockerCase, sameAuthentication:true, disconnectIncoming:false,
            disconnectSource:false, rebindZoneAuthority:true);

    private async Task RunExecutableHostNormalReplacement(bool dockerCase,bool sameAuthentication,bool disconnectIncoming,
        bool disconnectSource,bool rebindZoneAuthority=false)
    {
        Assert.True(dockerCase);
        const string authSecret="test-auth-secret",connectionKey="test-connection-key";
        const string sessionId="00000000-0000-0000-0000-000000000517";
        const string replacementSessionId="00000000-0000-0000-0000-000000000527";
        const string managerId="00000000-0000-0000-0000-000000000518",zoneName="Zone_NormalReplacement";
        const string receiptId="00000000-0000-0000-0000-000000000519";
        string prefix="remote-normal-replacement-"+Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security=Production.GatewaySecurityOptions.FromEnvironment(name=>name switch
        {
            "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>authSecret,"GATEWAY_SERVER_SECRET"=>"test-server-secret",
            "GATEWAY_CONNECTION_KEY"=>connectionKey,"GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET"=>"test-progress-secret","ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>"test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE"=>"redis","GATEWAY_REDIS_CONNECTION_STRING"=>_fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX"=>prefix,_=>null,
        });
        var zoneListener=new EventBasedNetListener();
        var zone=new NetManager(zoneListener) { AutoRecycle=true,ChannelsCount=3 };
        var processor=new NetPacketProcessor();
        var joins=new List<gatewayapp::ClientJoin2Packet>();
        var begins=new List<gatewayapp::ZoneNormalCloseBegin2Packet>();
        var retires=new List<gatewayapp::ZoneSourceRetire2Packet>();
        var confirms=new List<gatewayapp::ZoneSourceRetireConfirm2Packet>();
        var beginPeers=new List<NetPeer>();
        var zoneGatewayPeers=new List<NetPeer>();
        gatewayapp::ZoneAdmissionCommitted2Packet? heldSourceCommit=null;
        NetPeer? currentZoneGatewayPeer=null;
        string sourcePlacementId=string.Empty;
        bool holdSourceCommit=false;
        HeldCloseCleanupProofProgressHandler? handler=null;
        int leaves=0,registerCountAtBegin=-1;
        SubscribeGatewayE2aOutboundPackets(processor,autoNormalReplacement:false,
            onCommitted: packet => { },
            shouldAutoReceipt: packet =>
            {
                if(!holdSourceCommit || packet.UserId!="alice" || packet.PlacementId!=sourcePlacementId) return true;
                heldSourceCommit=ClonePacket(packet);
                return false;
            });
        zoneListener.ConnectionRequestEvent+=request=>request.AcceptIfKey(connectionKey);
        processor.SubscribeReusable<gatewayapp::GatewayHelloPacket,NetPeer>((_,peer)=>
        {
            currentZoneGatewayPeer=peer;
            zoneGatewayPeers.Add(peer);
            SendZoneRegistration2(processor,peer,managerId,zoneName,71);
        });
        processor.SubscribeReusable<gatewayapp::ClientJoin2Packet,NetPeer>((packet,peer)=>
        {
            gatewayapp::ClientJoin2Packet exact=ClonePacket(packet); joins.Add(exact); SendZoneReady2(processor,peer,exact);
        });
        processor.SubscribeReusable<gatewayapp::ZoneNormalCloseBegin2Packet,NetPeer>((packet,peer)=>
        {
            beginPeers.Add(peer);
            registerCountAtBegin=handler?.RegisterRequests.Count ?? -1;
            gatewayapp::ZoneNormalCloseBegin2Packet exact=ClonePacket(packet); begins.Add(exact);
            var ready=new gatewayapp::ZoneNormalCloseReady2Packet { SessionId=exact.SessionId,UserId=exact.UserId,
                AuthSessionId=exact.AuthSessionId,SessionEpoch=exact.SessionEpoch,ConsumerEpoch=exact.ConsumerEpoch,
                ConsumerClaimId=exact.ConsumerClaimId,GatewayInstanceId=exact.GatewayInstanceId,
                RoutingOwnerFencingToken=exact.RoutingOwnerFencingToken,PlacementId=exact.PlacementId,ZoneId=exact.ZoneId,
                ZoneName=exact.ZoneName,ZoneGeneration=exact.ZoneGeneration,AdmissionAttemptId=exact.AdmissionAttemptId,
                AdmissionPurpose=exact.AdmissionPurpose,TransferId=exact.TransferId,RetirementId=exact.RetirementId,
                FinalEventSequence=19 };
            var writer=new NetDataWriter(); processor.Write(writer,ready); peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        });
        processor.SubscribeReusable<gatewayapp::ZoneSourceRetire2Packet,NetPeer>((packet,peer)=>
        {
            gatewayapp::ZoneSourceRetire2Packet exact=ClonePacket(packet); retires.Add(exact);
            var receipt=new gatewayapp::ZoneSourceRetireReceipt2Packet { SessionId=exact.SessionId,UserId=exact.UserId,
                AuthSessionId=exact.AuthSessionId,SessionEpoch=exact.SessionEpoch,ConsumerEpoch=exact.ConsumerEpoch,
                ConsumerClaimId=exact.ConsumerClaimId,GatewayInstanceId=exact.GatewayInstanceId,
                RoutingOwnerFencingToken=exact.RoutingOwnerFencingToken,PlacementId=exact.PlacementId,ZoneId=exact.ZoneId,
                ZoneName=exact.ZoneName,ZoneGeneration=exact.ZoneGeneration,AdmissionAttemptId=exact.AdmissionAttemptId,
                AdmissionPurpose=exact.AdmissionPurpose,TransferId=exact.TransferId,RetirementId=exact.RetirementId,
                RetirementReason=exact.RetirementReason,FinalEventSequence=exact.FinalEventSequence,ReceiptId=receiptId };
            var writer=new NetDataWriter(); processor.Write(writer,receipt); peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
        });
        processor.SubscribeReusable<gatewayapp::ZoneSourceRetireConfirm2Packet,NetPeer>((packet,_)=>confirms.Add(ClonePacket(packet)));
        processor.SubscribeReusable<gatewayapp::ClientLeavePacket,NetPeer>((_,_)=>leaves++);
        processor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket,NetPeer>((_,_)=>{ });
        zoneListener.NetworkReceiveEvent+=(peer,reader,_,_)=>{ processor.ReadAllPackets(reader,peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(),prefix,managerId,zoneName,71,zone.LocalPort);
        var firstCollector=new PacketCollector(); var firstClient=new NetManager(firstCollector.Listener) { AutoRecycle=true,ChannelsCount=3 };
        var secondCollector=new PacketCollector(); var secondClient=new NetManager(secondCollector.Listener) { AutoRecycle=true,ChannelsCount=3 };
        var triggerCollector=new PacketCollector(); var triggerClient=new NetManager(triggerCollector.Listener) { AutoRecycle=true,ChannelsCount=3 };
        Production.GatewayRunHandle? host=null;
        handler=new HeldCloseCleanupProofProgressHandler(() => host is null ? (1,"catalog") : (host.CatalogVersion,host.CatalogFingerprint),
            advanceSessionEpoch:sameAuthentication==false);
        if(!disconnectIncoming && !disconnectSource) handler.AllowClose();
        try
        {
            host=Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name=>name==Production.GatewayIdentity.GatewayIdVariable?"gateway-normal-replacement":null,"host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis,_fixture.ConnectionString,prefix),DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"),Production.GatewayProgressStartupPath.Remote,0,0,2,handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),2,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId=managerId,ZoneName=zoneName,Ip="127.0.0.1",Port=zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:2));
            Assert.True(firstClient.Start()); Assert.True(secondClient.Start());
            NetPeer firstPeer=Assert.IsType<NetPeer>(firstClient.Connect("127.0.0.1",host.ClientPort,connectionKey));
            await PumpUntil(()=>firstPeer.ConnectionState==ConnectionState.Connected,firstClient,secondClient,zone,host);
            string token=Backend.Shared.AuthTokenCodec.IssueV3("alice","Alice",Guid.Parse(sessionId),DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5),authSecret);
            var outbound=new NetPacketProcessor(); var writer=new NetDataWriter();
            outbound.Write(writer,new gatewayapp::SessionHello2Packet { ProtocolVersion=2,AuthToken=token,UserId="alice",InitialZoneId=-1 });
            firstPeer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
            await PumpUntil(()=>firstCollector.Accepted.Count==1 && joins.Count==1 && host.PendingZoneAdmissionCommitCount==0,
                firstClient,secondClient,zone,host);
            gatewayapp::ClientJoin2Packet source=joins[0];
            sourcePlacementId=source.PlacementId;

            if(rebindZoneAuthority)
            {
                NetPeer oldZoneGatewayPeer=Assert.IsType<NetPeer>(currentZoneGatewayPeer);
                holdSourceCommit=true;
                oldZoneGatewayPeer.Disconnect();
                for(int i=0;i<100 && oldZoneGatewayPeer.ConnectionState!=ConnectionState.Disconnected;i++)
                { firstClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.Equal(ConnectionState.Disconnected,oldZoneGatewayPeer.ConnectionState);

                Assert.True(triggerClient.Start());
                NetPeer triggerPeer=Assert.IsType<NetPeer>(triggerClient.Connect("127.0.0.1",host.ClientPort,connectionKey));
                for(int i=0;i<1500 && triggerPeer.ConnectionState!=ConnectionState.Connected;i++)
                { firstClient.PollEvents(); triggerClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.Equal(ConnectionState.Connected,triggerPeer.ConnectionState);
                string triggerToken=Backend.Shared.AuthTokenCodec.IssueV3("bob","Bob",Guid.NewGuid(),DateTimeOffset.UtcNow,
                    TimeSpan.FromMinutes(5),authSecret);
                writer.Reset(); outbound.Write(writer,new gatewayapp::SessionHello2Packet
                    { ProtocolVersion=2,AuthToken=triggerToken,UserId="bob",InitialZoneId=-1 });
                triggerPeer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
                for(int i=0;i<1500 && !(triggerCollector.Accepted.Count==1 && zoneGatewayPeers.Count>=2 && heldSourceCommit is not null);i++)
                { firstClient.PollEvents(); triggerClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.True(triggerCollector.Accepted.Count==1 && zoneGatewayPeers.Count>=2 && heldSourceCommit is not null,
                    $"triggerAccepted={triggerCollector.Accepted.Count}; zonePeers={zoneGatewayPeers.Count}; heldCommit={heldSourceCommit is not null}");
                Assert.NotSame(oldZoneGatewayPeer,currentZoneGatewayPeer);
            }

            NetPeer secondPeer=Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1",host.ClientPort,connectionKey));
            await PumpUntil(()=>secondPeer.ConnectionState==ConnectionState.Connected,firstClient,secondClient,zone,host);
            string replacementToken=sameAuthentication ? token : Backend.Shared.AuthTokenCodec.IssueV3("alice","Alice",Guid.Parse(replacementSessionId),DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5),authSecret);
            writer.Reset(); outbound.Write(writer,new gatewayapp::SessionHello2Packet { ProtocolVersion=2,AuthToken=replacementToken,UserId="alice",InitialZoneId=-1 });
            secondPeer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
            int expectedRegistersAtBegin=rebindZoneAuthority ? 3 : sameAuthentication ? 2 : 1;
            if(rebindZoneAuthority)
            {
                for(int i=0;i<100;i++)
                { firstClient.PollEvents(); secondClient.PollEvents(); triggerClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.Empty(begins);
                Assert.Empty(secondCollector.Accepted);
                gatewayapp::ZoneAdmissionCommitted2Packet exact=Assert.IsType<gatewayapp::ZoneAdmissionCommitted2Packet>(heldSourceCommit);
                var receiptWriter=new NetDataWriter();
                processor.Write(receiptWriter,new gatewayapp::ZoneAdmissionCommittedReceipt2Packet
                {
                    ProtocolVersion=exact.ProtocolVersion,SessionId=exact.SessionId,UserId=exact.UserId,
                    AuthSessionId=exact.AuthSessionId,SessionEpoch=exact.SessionEpoch,ConsumerEpoch=exact.ConsumerEpoch,
                    ConsumerClaimId=exact.ConsumerClaimId,GatewayInstanceId=exact.GatewayInstanceId,
                    RoutingOwnerFencingToken=exact.RoutingOwnerFencingToken,PlacementId=exact.PlacementId,
                    ZoneId=exact.ZoneId,ZoneName=exact.ZoneName,ZoneGeneration=exact.ZoneGeneration,
                    AdmissionAttemptId=exact.AdmissionAttemptId,AdmissionPurpose=exact.AdmissionPurpose,TransferId=exact.TransferId,
                });
                Assert.IsType<NetPeer>(currentZoneGatewayPeer).Send(receiptWriter,NetChannels.Control,DeliveryMethod.ReliableOrdered);
            }
            for(int i=0;i<1500 && !(handler.RegisterRequests.Count==expectedRegistersAtBegin && begins.Count==1);i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); triggerClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(handler.RegisterRequests.Count==expectedRegistersAtBegin && begins.Count==1,
                $"register={handler.RegisterRequests.Count}; begin={begins.Count}; close={handler.CloseRequests.Count}; join={joins.Count}; " +
                $"rejected={string.Join(',',secondCollector.Rejected.Select(packet=>packet.Reason))}");
            Assert.Empty(secondCollector.Accepted); Assert.Equal(rebindZoneAuthority ? 2 : 1,joins.Count);
            Assert.Equal(expectedRegistersAtBegin,registerCountAtBegin);
            if(rebindZoneAuthority)
            {
                Assert.Single(beginPeers);
                Assert.Same(currentZoneGatewayPeer,beginPeers[0]);
                Assert.DoesNotContain(beginPeers,peer=>ReferenceEquals(peer,zoneGatewayPeers[0]));
            }
            if(disconnectSource)
            {
                firstClient.Stop();
                for(int i=0;i<20;i++) { secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.Equal(0,leaves);
                handler.AllowClose();
            }
            if(disconnectIncoming)
            {
                secondClient.Stop();
                for(int i=0;i<20;i++) { firstClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                handler.AllowClose();
                for(int i=0;i<1500 && !(retires.Count==1 && confirms.Count==1);i++)
                { firstClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.True(retires.Count==1 && confirms.Count==1);
                Assert.Single(joins); Assert.Empty(secondCollector.Accepted);
                Assert.True(secondClient.Start());
                secondPeer=Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1",host.ClientPort,connectionKey));
                await PumpUntil(()=>secondPeer.ConnectionState==ConnectionState.Connected,firstClient,secondClient,zone,host);
                writer.Reset(); outbound.Write(writer,new gatewayapp::SessionHello2Packet { ProtocolVersion=2,AuthToken=replacementToken,UserId="alice",InitialZoneId=-1 });
                secondPeer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
            }
            int expectedJoins=rebindZoneAuthority ? 3 : 2;
            for(int i=0;i<1500 && !(retires.Count==1 && confirms.Count==1 && joins.Count==expectedJoins && secondCollector.Accepted.Count==1);i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); triggerClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(retires.Count==1 && confirms.Count==1 && joins.Count==expectedJoins && secondCollector.Accepted.Count==1,
                $"register={handler.RegisterRequests.Count}; close={handler.CloseRequests.Count}; retire={retires.Count}; confirm={confirms.Count}; join={joins.Count}; accepted={secondCollector.Accepted.Count}; rejected={secondCollector.Rejected.Count}");

            gatewayapp::ZoneNormalCloseBegin2Packet begin=Assert.Single(begins);
            gatewayapp::ZoneSourceRetire2Packet retire=Assert.Single(retires);
            gatewayapp::ZoneSourceRetireConfirm2Packet confirm=Assert.Single(confirms);
            Assert.Equal((source.SessionId,source.UserId,source.AuthSessionId,source.SessionEpoch,source.ConsumerEpoch,source.ConsumerClaimId,
                source.PlacementId,source.ZoneId,source.ZoneName,source.ZoneGeneration,source.AdmissionAttemptId),
                (begin.SessionId,begin.UserId,begin.AuthSessionId,begin.SessionEpoch,begin.ConsumerEpoch,begin.ConsumerClaimId,
                begin.PlacementId,begin.ZoneId,begin.ZoneName,begin.ZoneGeneration,begin.AdmissionAttemptId));
            Assert.Equal((begin.RetirementId,"Close",19L),(retire.RetirementId,retire.RetirementReason,retire.FinalEventSequence));
            Assert.Equal((receiptId,retire.RetirementId,retire.PlacementId),(confirm.ReceiptId,confirm.RetirementId,confirm.PlacementId));
            Assert.Single(handler.CloseRequests); Assert.Equal((source.PlacementId,19L),
                (handler.CloseRequests[0].Placement.PlacementId,handler.CloseRequests[0].FinalSequence));
            gatewayapp::ClientJoin2Packet successor=joins[^1];
            Assert.NotEqual(source.PlacementId,successor.PlacementId);
            Assert.Equal(0,leaves);
            string currentSessionId=sameAuthentication ? sessionId : replacementSessionId;
            Assert.True(host.TryGetSession(currentSessionId,out Production.GatewaySession? current));
            Assert.Equal(successor.ConsumerClaimId,current!.RemoteProgressConsumer?.ConsumerClaimId);
            Assert.Equal(71,current.CurrentZoneId);
            if(!sameAuthentication) Assert.False(host.TryGetSession(sessionId,out _));
        }
        finally { firstClient.Stop(); secondClient.Stop(); triggerClient.Stop(); host?.Dispose(); zone.Stop(); handler.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void PartyBus_UsesRedisAcrossConnections_WithPrefixIsolationAndInvalidPayloadContainment(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-party-it-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer first = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer second = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using var sender = new RedisPartyRealtimeBus(first, prefix);
        using var receiver = new RedisPartyRealtimeBus(second, prefix);
        using var isolated = new RedisPartyRealtimeBus(second, prefix + "-other");
        var received = new List<PartyRealtimeEnvelope>();
        var isolatedReceived = new List<PartyRealtimeEnvelope>();

        sender.Publish(new PartyRealtimeEnvelope("invite-1", "gateway-a", PartyRealtimeKind.Invite,
            "party-1", "bob", "alice", 1, "", []));
        first.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:party"), "{");

        Assert.True(SpinWait.SpinUntil(() =>
        {
            receiver.Drain(8, received.Add);
            isolated.Drain(8, isolatedReceived.Add);
            return received.Count == 1 && receiver.InvalidMessageCount == 1;
        }, TimeSpan.FromSeconds(3)));
        Assert.Empty(isolatedReceived);
        Assert.Equal("bob", received[0].UserId);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void Compositions_DeliverGlobalAndSameZoneSayToClientPacketsWithoutDuplicatingSenderEcho(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-composition-it-" + Guid.NewGuid().ToString("N");
        var options = new RedisRealtimeOptions(RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix);
        using GatewayComposition gatewayA = GatewayComposition.Create(IdentityOf("gateway-a"), DateTime.UtcNow, options);
        using GatewayComposition gatewayB = GatewayComposition.Create(IdentityOf("gateway-b"), DateTime.UtcNow, options);
        Assert.IsType<RedisGuildInviteStore>(gatewayA.GuildInviteStore);
        Assert.IsType<RedisGuildRealtimeBus>(gatewayA.GuildRealtimeBus);
        Assert.NotNull(gatewayA.TargetedForwardPublisher);
        Assert.NotNull(gatewayA.TargetedForwardConsumer);
        TestChatClient senderClient = new(zoneId: 7);
        TestChatClient sameZoneClient = new(zoneId: 7);
        TestChatClient otherZoneClient = new(zoneId: 9);
        TestChatClient[] gatewayAClients = [senderClient];
        TestChatClient[] gatewayBClients = [sameZoneClient, otherZoneClient];

        var global = new RealtimeChatEnvelope(
            "global", "gateway-a", ChatChannel.Global, "alice", 7, "forest", "everyone");
        Assert.Equal(1, DispatchToClients(global, gatewayAClients)); // 既存のローカル echo
        gatewayA.RealtimeChat.Publish(global);

        bool gatewayAGlobalRedisEchoDrained = false;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            gatewayAGlobalRedisEchoDrained |= DrainToClients(gatewayA, gatewayAClients) > 0;
            DrainToClients(gatewayB, gatewayBClients);
            return gatewayAGlobalRedisEchoDrained &&
                   sameZoneClient.Received.Count == 1 &&
                   otherZoneClient.Received.Count == 1;
        }, TimeSpan.FromSeconds(3)));

        var say = new RealtimeChatEnvelope(
            "say", "gateway-a", ChatChannel.Say, "alice", 7, "forest", "nearby", "zone-manager-7");
        Assert.Equal(1, DispatchToClients(say, gatewayAClients)); // 既存のローカル echo
        gatewayA.RealtimeChat.Publish(say);

        bool gatewayASayRedisEchoDrained = false;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            gatewayASayRedisEchoDrained |= DrainToClients(gatewayA, gatewayAClients) > 0;
            DrainToClients(gatewayB, gatewayBClients);
            return gatewayASayRedisEchoDrained && sameZoneClient.Received.Count == 2;
        }, TimeSpan.FromSeconds(3)));

        // 自分の Redis publish を A が drain しても、ローカル echo は各 1 回のまま。
        Assert.Equal(["everyone", "nearby"], senderClient.Received.Select(message => message.Text));
        Assert.Equal(["everyone", "nearby"], sameZoneClient.Received.Select(message => message.Text));
        ChatMessagePacket globalAtOtherZone = Assert.Single(otherZoneClient.Received);
        Assert.Equal((int)ChatChannel.Global, globalAtOtherZone.Channel);
        Assert.Equal("alice", globalAtOtherZone.SenderUserId);
        Assert.Equal("everyone", globalAtOtherZone.Text);
        Assert.Equal("forest", globalAtOtherZone.ZoneName);
        Assert.False(globalAtOtherZone.IsSystem);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void SeparateConnections_PubSubDeliversPrefixIsolationAndBadPayloadDoesNotStopDrain(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-it-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer senderConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer receiverConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using var senderBus = new RedisRealtimeMessageBus(senderConnection, prefix);
        using var receiverBus = new RedisRealtimeMessageBus(receiverConnection, prefix);
        using var isolatedBus = new RedisRealtimeMessageBus(receiverConnection, prefix + "-other");
        var received = new List<RealtimeChatEnvelope>();
        var isolated = new List<RealtimeChatEnvelope>();

        Assert.True(senderBus.IsReady);
        Assert.True(receiverBus.IsReady);
        senderBus.Publish(new RealtimeChatEnvelope("m1", "gateway-a", ChatChannel.Global, "alice", 7, "forest", "hello"));

        Assert.True(SpinWait.SpinUntil(() =>
        {
            receiverBus.Drain(8, received.Add);
            isolatedBus.Drain(8, isolated.Add);
            return received.Count == 1;
        }, TimeSpan.FromSeconds(3)));
        Assert.Single(received);
        Assert.Empty(isolated);

        // 壊れた JSON・欠損/null・過長・未trim・制御文字・未知enum・空valueは各 1 件だけ破棄し、
        // 次の正常 payload は届く。ここを単体 validator だけで済ませると、deserialize 後の
        // null/default が sink へ抜ける配線ミスを見逃す。
        RedisChannel channel = RedisChannel.Literal(prefix + ":realtime:chat");
        RealtimeChatEnvelope valid = new("valid", "gateway-a", ChatChannel.Global, "alice", 1, "zone", "hello");
        string[] invalidPayloads =
        [
            string.Empty,
            "{",
            "{}",
            "{\"MessageId\":\"missing-text\",\"SourceGatewayId\":\"gateway-a\",\"Channel\":2,\"SenderUserId\":\"alice\",\"ZoneId\":1,\"ZoneName\":\"zone\"}",
            JsonSerializer.Serialize(valid with { SenderUserId = null! }),
            JsonSerializer.Serialize(valid with { Text = new string('x', ChatService.MaxTextLength + 1) }),
            JsonSerializer.Serialize(valid with { ZoneName = " zone " }),
            JsonSerializer.Serialize(valid with { Text = "hello\u0001" }),
            JsonSerializer.Serialize(valid with { Channel = (ChatChannel)99 }),
            JsonSerializer.Serialize(valid with { ZoneName = string.Empty }),
        ];
        foreach (string invalidPayload in invalidPayloads)
            senderConnection.GetSubscriber().Publish(channel, invalidPayload);
        senderBus.Publish(new RealtimeChatEnvelope("m2", "gateway-a", ChatChannel.Say, "alice", 7, "forest", "next", "zone-manager-7"));
        Assert.True(SpinWait.SpinUntil(() =>
        {
            receiverBus.Drain(8, received.Add);
            return received.Count == 2 && receiverBus.InvalidMessageCount >= invalidPayloads.Length;
        }, TimeSpan.FromSeconds(3)));
        Assert.Equal("next", received[1].Text);
        Assert.Equal(invalidPayloads.Length, receiverBus.InvalidMessageCount);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void OwnershipPresenceAndRateLimit_AreFencedAndSharedAcrossConnections(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-it-" + Guid.NewGuid().ToString("N");
        DateTime t0 = DateTime.UtcNow;
        TimeSpan lease = TimeSpan.FromSeconds(30);
        using ConnectionMultiplexer aConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer bConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        var a = new RedisSessionOwnershipStore(aConnection, prefix);
        var b = new RedisSessionOwnershipStore(bConnection, prefix);
        var rateA = new RedisChatRateLimitStore(aConnection, prefix);
        var rateB = new RedisChatRateLimitStore(bConnection, prefix);

        Assert.True(a.TryAcquire("session", "gateway-a", 1, t0, lease, out SessionOwnership stale));
        Assert.False(b.TryAcquire("session", "gateway-b", 2, t0 + lease, lease, out SessionOwnership boundaryOwner));
        Assert.Equal(stale.FencingToken, boundaryOwner.FencingToken);

        DateTime afterExpiry = t0 + lease + TimeSpan.FromMilliseconds(1);
        Assert.True(b.TryAcquire("session", "gateway-b", 9, afterExpiry, lease, out SessionOwnership fresh));
        Assert.False(a.TryRenew("session", "gateway-a", stale.FencingToken, 3, afterExpiry, lease, out _));
        Assert.False(a.TryRelease("session", "gateway-a", stale.FencingToken));
        SessionOwnershipLookup current = b.Lookup("session", "gateway-b", afterExpiry);
        Assert.Equal(9, current.Ownership.ZoneId); // stale presence 更新/削除が新所有者を戻していない
        Assert.Equal(fresh.FencingToken, current.Ownership.FencingToken);
        Assert.Single(b.ListOwnedBy("gateway-b", afterExpiry));

        for (int i = 0; i < ChatService.MaxMessagesPerWindow; i++)
            Assert.True(rateA.TryConsume("alice", t0, ChatService.RateLimitWindow, ChatService.MaxMessagesPerWindow));
        Assert.False(rateB.TryConsume("alice", t0, ChatService.RateLimitWindow, ChatService.MaxMessagesPerWindow));
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task OwnershipPreservingRenewIsAtomicAndNeverRewritesTheStoredZone(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-preserve-zone-" + Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        TimeSpan lease = TimeSpan.FromSeconds(30);
        using ConnectionMultiplexer firstConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        var first = new RedisSessionOwnershipStore(firstConnection, prefix);
        var second = new RedisSessionOwnershipStore(secondConnection, prefix);

        Assert.True(first.TryAcquire("session", "gateway-a", 7, now, lease, out SessionOwnership acquired));
        Assert.True(first.TryRenew("session", "gateway-a", acquired.FencingToken, 42,
            now + TimeSpan.FromSeconds(1), lease, out SessionOwnership switched));
        Assert.False(second.TryRenewPreservingZone("session", "gateway-b", switched.FencingToken,
            now + TimeSpan.FromSeconds(2), lease, out SessionOwnership wrongGateway));
        Assert.Equal(switched, wrongGateway);
        Assert.False(second.TryRenewPreservingZone("session", "gateway-a", switched.FencingToken + 1,
            now + TimeSpan.FromSeconds(2), lease, out SessionOwnership wrongToken));
        Assert.Equal(switched, wrongToken);
        Assert.True(second.TryRenewPreservingZone("session", "gateway-a", switched.FencingToken,
            now + TimeSpan.FromSeconds(2), lease, out SessionOwnership preserved));
        Assert.Equal(42, preserved.ZoneId);
        Assert.Equal(switched.FencingToken, preserved.FencingToken);

        using var gate = new Barrier(2);
        Task<bool> preserve = Task.Run(() =>
        {
            gate.SignalAndWait();
            return first.TryRenewPreservingZone("session", "gateway-a", preserved.FencingToken,
                now + TimeSpan.FromSeconds(3), lease, out _);
        });
        Task<bool> normal = Task.Run(() =>
        {
            gate.SignalAndWait();
            return second.TryRenew("session", "gateway-a", preserved.FencingToken, 99,
                now + TimeSpan.FromSeconds(3), lease, out _);
        });
        Assert.True(await preserve);
        Assert.True(await normal);
        SessionOwnership afterRace = first.Lookup("session", "gateway-a",
            now + TimeSpan.FromSeconds(3)).Ownership;
        Assert.Equal(99, afterRace.ZoneId);
        Assert.Equal(preserved.FencingToken, afterRace.FencingToken);

        Assert.True(first.TryAcquire("boundary", "gateway-a", 5, now, lease,
            out SessionOwnership boundary));
        Assert.True(second.TryRenewPreservingZone("boundary", "gateway-a", boundary.FencingToken,
            boundary.LeaseExpiresUtc, lease, out SessionOwnership atBoundary));
        Assert.Equal(5, atBoundary.ZoneId);
        DateTime expired = atBoundary.LeaseExpiresUtc + TimeSpan.FromMilliseconds(1);
        Assert.False(first.TryRenewPreservingZone("boundary", "gateway-a", atBoundary.FencingToken,
            expired, lease, out SessionOwnership expiredOwner));
        Assert.Equal(atBoundary, expiredOwner);
        Assert.True(second.TryAcquire("boundary", "gateway-b", 9, expired, lease,
            out SessionOwnership replacement));
        Assert.False(first.TryRenewPreservingZone("boundary", "gateway-a", atBoundary.FencingToken,
            expired, lease, out SessionOwnership current));
        Assert.Equal(replacement, current);

        Assert.False(first.TryRenewPreservingZone("session", "gateway-a", afterRace.FencingToken,
            now, TimeSpan.FromTicks(1), out _));
        Assert.False(first.TryRenewPreservingZone("session", "gateway-a", afterRace.FencingToken,
            DateTime.MaxValue, lease, out _));
        Assert.Equal(99, first.Lookup("session", "gateway-a",
            now + TimeSpan.FromSeconds(3)).Ownership.ZoneId);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void OwnershipRecord_ExpiresAfterLookupGraceButFencingCounterNeverResets(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-it-" + Guid.NewGuid().ToString("N");
        TimeSpan lease = TimeSpan.FromSeconds(2);
        DateTime now = DateTime.UtcNow;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        var store = new RedisSessionOwnershipStore(connection, prefix);

        Assert.True(store.TryAcquire("session", "gateway-a", 1, now, lease, out SessionOwnership first));
        // Lookup は呼び出し側の論理時刻を受け取る。狭い sleep 窓を作らず、lease 失効直後も
        // hard expiry まで owner が既知である契約を決定的に確認する。
        DateTime justAfterLease = first.LeaseExpiresUtc + TimeSpan.FromMilliseconds(1);
        SessionOwnershipLookup expiredLease = store.Lookup("session", "gateway-a", justAfterLease);
        Assert.Equal(SessionOwnershipStatus.OwnedBySelf, expiredLease.Status);
        Assert.True(expiredLease.Ownership.IsLeaseExpired(justAfterLease));

        // hash の PEXPIREAT と sorted index の prune は実 Redis の物理時刻で別に観測する。
        // polling なら CI が長く停止しても、途中の狭い時刻帯を見逃すことで落ちない。
        Assert.True(SpinWait.SpinUntil(() =>
        {
            DateTime current = DateTime.UtcNow;
            return store.Lookup("session", "gateway-a", current).Status == SessionOwnershipStatus.Unknown &&
                   store.ListOwnedBy("gateway-a", current).Count == 0;
        }, lease + TimeSpan.FromSeconds(5)));
        Assert.True(store.TryAcquire("next", "gateway-a", 1, DateTime.UtcNow, lease, out SessionOwnership next));
        Assert.True(next.FencingToken > first.FencingToken);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task RemoteLifecycleUsesRedisOwnershipTupleBeforePresenceAndZoneAdmission(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "remote-admission-it-" + Guid.NewGuid().ToString("N");
        var options = new RedisRealtimeOptions(RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix);
        using GatewayComposition composition = GatewayComposition.Create(IdentityOf("gateway-a"), DateTime.UtcNow, options);
        GatewaySecurityOptions security = GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development",
            "GATEWAY_PROGRESS_MODE" => "remote",
            "PROGRESS_SERVICE_ADDRESS" => "https://progress.example.test/",
            "PROGRESS_SERVICE_SECRET" => "unit-test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix,
            _ => null,
        });
        using RemoteProgressRuntime runtime = RemoteProgressRuntime.Create(security, composition);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new RemoteLifecycleTransport()), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        const string auth = "00000000-0000-0000-0000-000000000011";
        var session = new GatewaySession { SessionId = auth, UserId = "alice", ClientPeer = null!, CurrentZoneId = -1 };

        Assert.True(lifecycle.TryBeginHello(session, new RemoteProgressAuthMetadata("alice", auth, "Alice"), 1, "catalog"));
        Assert.False(composition.PlayerPresence.TryGet("alice", DateTime.UtcNow, out _));
        for (int i = 0; i < 100 && !composition.Sessions.TryGetSession(auth, out _); i++)
        {
            lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
            await Task.Delay(5);
        }

        Assert.True(composition.Sessions.TryGetSession(auth, out GatewaySession? admitted));
        RemoteProgressConsumer consumer = Assert.IsType<RemoteProgressConsumer>(admitted!.RemoteProgressConsumer);
        SessionOwnershipLookup ownership = composition.SessionOwners.Lookup(auth, composition.Identity.Id, DateTime.UtcNow);
        Assert.Equal(SessionOwnershipStatus.OwnedBySelf, ownership.Status);
        Assert.Equal(ownership.Ownership.FencingToken, consumer.RoutingOwnerFencingToken);
        Assert.True(composition.PlayerPresence.TryGet("alice", DateTime.UtcNow, out PlayerPresence presence));
        Assert.Equal(auth, presence.SessionId);

        lifecycle.Disconnect(admitted);
        Assert.Equal(SessionOwnershipStatus.Unknown, composition.SessionOwners.Lookup(auth, composition.Identity.Id, DateTime.UtcNow).Status);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostZoneConnectBeforeRegisterFailureAllowsAnotherUdpPeerToCompleteRemoteAdmission(bool dockerCase)
    {
        Assert.True(dockerCase);
        await RunExecutableHostAdmissionCleanupScenario(noZone: false);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostNoZoneReplyAllowsAnotherUdpPeerToCompleteRemoteAdmission(bool dockerCase)
    {
        Assert.True(dockerCase);
        await RunExecutableHostAdmissionCleanupScenario(noZone: true);
    }

    private async Task RunExecutableHostAdmissionCleanupScenario(bool noZone)
    {
        string prefix = "remote-executable-host-" + Guid.NewGuid().ToString("N");
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-000000000401";
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development",
            "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote",
            "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix,
            _ => null,
        });

        Production.GatewayRunHandle? host = null;
        var zoneManager = new NoZoneThenPendingZoneManager();
        var zoneListener = new EventBasedNetListener();
        var zoneServer = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneListener.PeerConnectedEvent += peer => peer.Disconnect();
        Assert.True(zoneServer.Start(0));
        if (!noZone)
        {
            zoneManager.FirstZone = new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
            {
                ZoneId = "zone-connect-failure", ZoneName = "Zone_ConnectFailure", Ip = "127.0.0.1", Port = zoneServer.LocalPort
            };
        }
        var handler = new ProgressRegisterHandler(request =>
        {
            Assert.Contains(request.UserId, new[] { "alice", "bob", "carol" });
            Assert.NotNull(host);
            return new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = 1, CommandEpoch = 1, NextSequence = 1,
                CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                Player = new PlayerSnapshot
                {
                    UserId = request.UserId, ProgressRevision = 0, CatalogVersion = host.CatalogVersion,
                    CatalogFingerprint = host.CatalogFingerprint, Status = new() { Level = 1 }, Inventory = [],
                    Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = []
                }
            };
        });
        NetManager? client = null;
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-executable-host" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix),
                DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"),
                Production.GatewayProgressStartupPath.Remote,
                0,
                0,
                2,
                handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1),
                1,
                zoneManager,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            var clientListener = new EventBasedNetListener();
            client = new NetManager(clientListener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && peer.ConnectionState != ConnectionState.Connected; i++)
            {
                client.PollEvents();
                zoneServer.PollEvents();
                host.Tick();
                await Task.Delay(2);
            }
            Assert.Equal(ConnectionState.Connected, peer.ConnectionState);

            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(5), authSecret);
            var hello = new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 };
            var processor = new NetPacketProcessor();
            var writer = new NetDataWriter();
            processor.Write(writer, hello);
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);

            bool observedInitialAdmission = false;
            for (int i = 0; i < 200; i++)
            {
                client.PollEvents();
                zoneServer.PollEvents();
                host.Tick();
                observedInitialAdmission |= host.TryGetSession(authSessionId, out _);
                if (handler.RegisterCalls == 1 && zoneManager.GetZoneCalls == 1 && observedInitialAdmission &&
                    !host.TryGetSession(authSessionId, out _))
                    break;
                await Task.Delay(2);
            }
            Assert.Equal(1, handler.RegisterCalls);
            Assert.Equal(1, zoneManager.GetZoneCalls);
            Assert.True(observedInitialAdmission);
            Assert.False(host.TryGetSession(authSessionId, out _));

            var secondListener = new EventBasedNetListener();
            var secondClient = new NetManager(secondListener) { AutoRecycle = true, ChannelsCount = 3 };
            string? rejected = null;
            var secondProcessor = new NetPacketProcessor();
            secondProcessor.SubscribeReusable<gatewayapp::SessionRejectedPacket, NetPeer>((packet, _) => rejected = packet.Reason);
            secondListener.NetworkReceiveEvent += (fromPeer, reader, _, _) =>
            {
                secondProcessor.ReadAllPackets(reader, fromPeer);
                reader.Recycle();
            };
            Assert.True(secondClient.Start());
            try
            {
                NetPeer secondPeer = Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
                for (int i = 0; i < 100 && secondPeer.ConnectionState != ConnectionState.Connected; i++)
                {
                    client.PollEvents();
                    zoneServer.PollEvents();
                    secondClient.PollEvents();
                    host.Tick();
                    await Task.Delay(2);
                }
                Assert.Equal(ConnectionState.Connected, secondPeer.ConnectionState);
                const string nextAuthSessionId = "00000000-0000-0000-0000-000000000402";
                string nextToken = Backend.Shared.AuthTokenCodec.IssueV3("bob", "Bob", Guid.Parse(nextAuthSessionId), DateTimeOffset.UtcNow,
                    TimeSpan.FromMinutes(5), authSecret);
                var nextHello = new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = nextToken, UserId = "bob", InitialZoneId = -1 };
                writer.Reset();
                processor.Write(writer, nextHello);
                secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                for (int i = 0; i < 200 && !host.TryGetSession(nextAuthSessionId, out _); i++)
                {
                    client.PollEvents();
                    zoneServer.PollEvents();
                    secondClient.PollEvents();
                    host.Tick();
                    await Task.Delay(2);
                }
                Assert.True(handler.RegisterCalls == 2, rejected ?? "second hello did not register");
                Assert.True(host.TryGetSession(nextAuthSessionId, out Production.GatewaySession? session), rejected ?? host.LastRemoteAdmissionOutcome ?? "second admission did not reach directory");
                Assert.Equal("bob", session!.UserId);
                Assert.NotNull(session.RemoteProgressConsumer);
                Assert.NotNull(session.RemoteProgressSnapshot);

                secondClient.Stop();
                for (int i = 0; i < 200 && host.TryGetSession(nextAuthSessionId, out _); i++)
                {
                    client.PollEvents();
                    host.Tick();
                    await Task.Delay(2);
                }
                Assert.False(host.TryGetSession(nextAuthSessionId, out _));

                var thirdListener = new EventBasedNetListener();
                var thirdClient = new NetManager(thirdListener) { AutoRecycle = true, ChannelsCount = 3 };
                Assert.True(thirdClient.Start());
                try
                {
                    NetPeer thirdPeer = Assert.IsType<NetPeer>(thirdClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
                    for (int i = 0; i < 100 && thirdPeer.ConnectionState != ConnectionState.Connected; i++)
                    {
                        client.PollEvents();
                        zoneServer.PollEvents();
                        thirdClient.PollEvents();
                        host.Tick();
                        await Task.Delay(2);
                    }
                    const string thirdAuthSessionId = "00000000-0000-0000-0000-000000000403";
                    string thirdToken = Backend.Shared.AuthTokenCodec.IssueV3("carol", "Carol", Guid.Parse(thirdAuthSessionId), DateTimeOffset.UtcNow,
                        TimeSpan.FromMinutes(5), authSecret);
                    writer.Reset();
                    processor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = thirdToken, UserId = "carol", InitialZoneId = -1 });
                    thirdPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                    for (int i = 0; i < 200 && !host.TryGetSession(thirdAuthSessionId, out _); i++)
                    {
                        client.PollEvents();
                        zoneServer.PollEvents();
                        thirdClient.PollEvents();
                        host.Tick();
                        await Task.Delay(2);
                    }
                    Assert.Equal(3, handler.RegisterCalls);
                    Assert.True(host.TryGetSession(thirdAuthSessionId, out Production.GatewaySession? third));
                    Assert.NotNull(third!.RemoteProgressConsumer);
                    Assert.NotNull(third.RemoteProgressSnapshot);
                }
                finally { thirdClient.Stop(); }
            }
            finally
            {
                secondClient.Stop();
            }
        }
        finally
        {
            // NetManager does not implement IDisposable; Stop is its explicit resource boundary.
            client?.Stop();
            zoneServer.Stop();
            host?.Dispose();
            handler.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostOwnsResourcesAcrossFailureSequentialRestartAndStaleDispose(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "remote-host-ownership-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development",
            "AUTH_TOKEN_SECRET" => "test-auth-secret",
            "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => "test-connection-key",
            "GATEWAY_PROGRESS_MODE" => "Remote",
            "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix,
            _ => null,
        });
        Production.GatewayStartupOptions Options(int clientPort = 0, Production.IZoneManagerGatewayClient? zoneManager = null) => new(
            security,
            Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-owned-host" : null, "host"),
            new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix),
            DateTime.UtcNow,
            new Uri("http://127.0.0.1:1"),
            Production.GatewayProgressStartupPath.Remote,
            clientPort,
            0,
            2,
            new ProgressRegisterHandler(_ => throw new Xunit.Sdk.XunitException("the ownership test does not send a hello")),
            new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1),
            1,
            zoneManager ?? new NoZoneThenPendingZoneManager(),
            ZoneOutboxMaximumActivePlacements: 2,
            GatewayMaximumRegisteredZones: 2);

        Production.GatewayRunHandle? first = null;
        Production.GatewayRunHandle? current = null;
        var occupiedListener = new EventBasedNetListener();
        var occupied = new NetManager(occupiedListener) { AutoRecycle = true, ChannelsCount = 3 };
        try
        {
            var blockingDispose = new BlockingDisposeZoneManager();
            first = Production.GateWayServer.StartGatewayCore(Options(zoneManager: blockingDispose));
            Assert.Throws<InvalidOperationException>(() => Production.GateWayServer.StartGatewayCore(Options()));

            Task stopping = Task.Run(() => first.Dispose());
            await blockingDispose.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Throws<InvalidOperationException>(() => Production.GateWayServer.StartGatewayCore(Options()));
            blockingDispose.AllowDispose.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(2));
            first.Dispose();

            current = Production.GateWayServer.StartGatewayCore(Options());
            first.Dispose(); // A stale handle must not stop the newer generation.
            current.Tick();

            current.Dispose();
            current = null;
            Assert.True(occupied.Start(0));
            Assert.Throws<InvalidOperationException>(() => Production.GateWayServer.StartGatewayCore(Options(occupied.LocalPort)));
            current = Production.GateWayServer.StartGatewayCore(Options());
            current.Tick();
        }
        finally
        {
            current?.Dispose();
            first?.Dispose();
            occupied.Stop();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostShutdownCancelsPendingRemoteAdmissionAndReleasesRedisOwnership(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-000000000404";
        const string gatewayId = "gateway-pending-shutdown";
        string prefix = "remote-pending-shutdown-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development",
            "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote",
            "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix,
            _ => null,
        });
        var handler = new DelayedCancellationRegisterHandler();
        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? gatewayId : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix),
                DateTime.UtcNow, new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote,
                0, 0, 2, handler, new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new NoZoneThenPendingZoneManager(),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            var listener = new EventBasedNetListener();
            client = new NetManager(listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && peer.ConnectionState != ConnectionState.Connected; i++)
            {
                client.PollEvents();
                host.Tick();
                await Task.Delay(2);
            }
            Assert.Equal(ConnectionState.Connected, peer.ConnectionState);

            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(5), authSecret);
            var writer = new NetDataWriter();
            new NetPacketProcessor().Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 100 && !handler.RegisterStarted.Task.IsCompleted; i++)
            {
                client.PollEvents();
                host.Tick();
                await Task.Delay(2);
            }
            await handler.RegisterStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            using ConnectionMultiplexer observerConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
            var owners = new RedisSessionOwnershipStore(observerConnection, prefix);
            Assert.Equal(SessionOwnershipStatus.OwnedByOther, owners.Lookup(authSessionId, "observer", DateTime.UtcNow).Status);

            host.Dispose();
            host = null;
            await handler.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(SpinWait.SpinUntil(() => owners.Lookup(authSessionId, "observer", DateTime.UtcNow).Status == SessionOwnershipStatus.Unknown,
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            client?.Stop();
            host?.Dispose();
            handler.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableRemoteHostMalformedControlAbortsWithoutCallingLegacyRollbackAndAcceptsNextHello(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-000000000405";
        const string managerId = "00000000-0000-0000-0000-000000000408";
        string prefix = "remote-malformed-control-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development",
            "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote",
            "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix,
            _ => null,
        });
        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        NetManager? zoneServer = null;
        HttpMessageHandler? handler = null;
        TextWriter originalOut = Console.Out;
        var capturedBuffer = new StringWriter();
        TextWriter capturedOut = TextWriter.Synchronized(capturedBuffer);
        Console.SetOut(capturedOut);
        try
        {
            var zoneListener = new EventBasedNetListener();
            zoneServer = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
            int zoneJoins = 0;
            int normalCloseBegins = 0;
            int sourceRetires = 0;
            int sourceRetireConfirms = 0;
            ConfigureRemoteZone(zoneListener, managerId, "Zone_Malformed", 71, onInitialJoin: (_, _, _) =>
            {
                zoneJoins++;
            }, onNormalCloseBegin: _ => normalCloseBegins++, onSourceRetire: _ => sourceRetires++,
                onSourceRetireConfirm: _ => sourceRetireConfirms++);
            Assert.True(zoneServer.Start(0));
            var zone = new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
            {
                ZoneId = managerId, ZoneName = "Zone_Malformed", Ip = "127.0.0.1", Port = zoneServer.LocalPort,
            };
            using ConnectionMultiplexer topologyRedis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
            SeedGhostZoneAuthority(topologyRedis.GetDatabase(), prefix, managerId, "Zone_Malformed", 71, zoneServer.LocalPort);
            var register = new ProgressRegisterHandler(request =>
            {
                Assert.NotNull(host);
                return new NormalSessionResponse
                {
                    Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = 1, CommandEpoch = 1, NextSequence = 1,
                    CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                    Player = new PlayerSnapshot
                    {
                        UserId = request.UserId, ProgressRevision = 0, CatalogVersion = host.CatalogVersion,
                        CatalogFingerprint = host.CatalogFingerprint, Status = new() { Level = 1 }, Inventory = [],
                        Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [],
                    },
                };
            });
            handler = register;
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-malformed-control" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix),
                DateTime.UtcNow, new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote,
                0, 0, 2, register, new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(zone),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            client = new NetManager(new EventBasedNetListener()) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && peer.ConnectionState != ConnectionState.Connected; i++)
            {
                client.PollEvents();
                zoneServer.PollEvents();
                host.Tick();
                await Task.Delay(2);
            }
            Assert.Equal(ConnectionState.Connected, peer.ConnectionState);

            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(5), authSecret);
            var processor = new NetPacketProcessor();
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            using ConnectionMultiplexer observerConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
            var presence = new RedisPlayerPresenceStore(observerConnection, prefix);
            Production.GatewaySession? firstSession = null;
            for (int i = 0; i < 200 && firstSession is null; i++)
            {
                client.PollEvents();
                zoneServer.PollEvents();
                host.Tick();
                if (host.TryGetSession(authSessionId, out Production.GatewaySession? candidate) &&
                    candidate!.RemoteProgressConsumer is not null && candidate.RemoteProgressSnapshot is not null &&
                    presence.TryGet("alice", DateTime.UtcNow, out _) && zoneJoins == 1)
                    firstSession = candidate;
                await Task.Delay(2);
            }
            Assert.Equal(1, register.RegisterCalls);
            Assert.NotNull(firstSession);

            peer.Send(new byte[] { 0 }, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 100 && !capturedBuffer.ToString().Contains("[ERROR] NetworkReceiveEvent:", StringComparison.Ordinal); i++)
            {
                client.PollEvents();
                zoneServer.PollEvents();
                host.Tick();
                await Task.Delay(2);
            }

            writer.Reset();
            processor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            Production.GatewaySession? secondSession = null;
            for (int i = 0; i < 200 && secondSession is null; i++)
            {
                client.PollEvents();
                zoneServer.PollEvents();
                host.Tick();
                if (host.TryGetSession(authSessionId, out Production.GatewaySession? candidate) &&
                    candidate!.RemoteProgressConsumer is not null && candidate.RemoteProgressSnapshot is not null &&
                    presence.TryGet("alice", DateTime.UtcNow, out _) && zoneJoins == 2)
                    secondSession = candidate;
                await Task.Delay(2);
            }
            Assert.Equal(2, register.RegisterCalls);
            Assert.NotNull(secondSession);
            Assert.NotSame(firstSession, secondSession);
            Assert.Equal(new[] { "/api/progress/placements/prepare", "/api/progress/placements/activate", "/api/progress/placements/prepare", "/api/progress/placements/activate" }, register.PlacementPaths);
            Assert.Equal(2, register.PlacementIds.Count);
            Assert.Equal(1, register.PlacementCloseCount);
            Assert.Equal(1, normalCloseBegins);
            Assert.Equal(1, sourceRetires);
            Assert.Equal(1, sourceRetireConfirms);
        }
        finally
        {
            Console.SetOut(originalOut);
            client?.Stop();
            host?.Dispose();
            zoneServer?.Stop();
            handler?.Dispose();
        }

        const string prefixText = "[ERROR] NetworkReceiveEvent: ";
        string[] exceptionTypes = capturedBuffer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith(prefixText, StringComparison.Ordinal))
            // 例外種別の後ろには socket/channel/peer などの診断コンテキストが続く。先頭トークンだけを種別として読む。
            .Select(line => line[prefixText.Length..].Split(' ', 2)[0])
            .ToArray();
        Assert.Contains(nameof(InvalidOperationException), exceptionTypes);
        Assert.DoesNotContain(nameof(NullReferenceException), exceptionTypes);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostNewPeerRehelloCancelsTheOldDelayedZoneQueryWithoutZoneSideEffects(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-000000000404";
        const string managerId = "00000000-0000-0000-0000-000000000414";
        string prefix = "remote-host-late-query-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zoneServer = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        int zoneHellos = 0;
        int registrationAcks = 0;
        int acceptedRegistrations = 0;
        int joins = 0;
        int leaves = 0;
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            zoneHellos++;
            SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Late", 71);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            joins++;
            SendZoneReady2(zoneProcessor, peer, ClonePacket(packet));
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => leaves++);
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((packet, _) =>
        {
            registrationAcks++;
            if (packet.Accepted) acceptedRegistrations++;
        });
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            zoneProcessor.ReadAllPackets(reader, peer);
            reader.Recycle();
        };
        Assert.True(zoneServer.Start(0));

        Production.GatewayRunHandle? host = null;
        NetManager? firstClient = null;
        NetManager? secondClient = null;
        var zoneManager = new DelayedThenZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
        {
            ZoneId = managerId, ZoneName = "Zone_Late", Ip = "127.0.0.1", Port = zoneServer.LocalPort,
        });
        using ConnectionMultiplexer topologyRedis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        IDatabase topologyDatabase = topologyRedis.GetDatabase();
        long topologyExpiry = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds();
        topologyDatabase.HashSet(prefix + ":{zone-registry}:zones", managerId,
            JsonSerializer.Serialize(new { id = managerId, z = 71, g = 1, n = "Zone_Late", ip = "127.0.0.1", p = zoneServer.LocalPort, e = topologyExpiry }));
        topologyDatabase.StreamAdd(prefix + ":{zone-registry}:ghost-topology:71:bus", "data", "fixture");
        var handler = new ProgressRegisterHandler(request =>
        {
            Assert.NotNull(host);
            return new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = 1, CommandEpoch = 1, NextSequence = 1,
                CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                Player = new PlayerSnapshot
                {
                    UserId = request.UserId, ProgressRevision = 0, CatalogVersion = host.CatalogVersion,
                    CatalogFingerprint = host.CatalogFingerprint, Status = new() { Level = 1 }, Inventory = [], Equipment = [],
                    DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [],
                },
            };
        });
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-late-query" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1, zoneManager,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            firstClient = new NetManager(new EventBasedNetListener()) { AutoRecycle = true, ChannelsCount = 3 };
            secondClient = new NetManager(new EventBasedNetListener()) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(firstClient.Start());
            Assert.True(secondClient.Start());
            NetPeer firstPeer = Assert.IsType<NetPeer>(firstClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            NetPeer secondPeer = Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && (firstPeer.ConnectionState != ConnectionState.Connected || secondPeer.ConnectionState != ConnectionState.Connected); i++)
            {
                firstClient.PollEvents(); secondClient.PollEvents(); zoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.Equal(ConnectionState.Connected, firstPeer.ConnectionState);
            Assert.Equal(ConnectionState.Connected, secondPeer.ConnectionState);

            var packetProcessor = new NetPacketProcessor();
            var writer = new NetDataWriter();
            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            packetProcessor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            firstPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 200 && zoneManager.GetZoneCalls == 0; i++)
            {
                firstClient.PollEvents(); secondClient.PollEvents(); zoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.Equal(1, handler.RegisterCalls);
            Assert.Equal(1, zoneManager.GetZoneCalls);
            Assert.True(host.TryGetSession(authSessionId, out _));

            writer.Reset();
            packetProcessor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 300 && (handler.RegisterCalls < 2 || joins == 0); i++)
            {
                firstClient.PollEvents(); secondClient.PollEvents(); zoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.Equal(2, handler.RegisterCalls);
            Assert.Equal(2, zoneManager.GetZoneCalls);
            Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? current));
            Assert.NotNull(current!.RemoteProgressConsumer);
            Assert.Equal(ConnectionState.Connected, secondPeer.ConnectionState);
            Assert.True(joins == 1, $"zone hello count={zoneHellos}, registration acks={registrationAcks}, accepted registrations={acceptedRegistrations}, join count={joins}, gateway stage={host.LastRemoteAdmissionOutcome}");
            Assert.Equal(0, leaves);

            zoneManager.CompleteOldQuery();
            for (int i = 0; i < 100; i++)
            {
                firstClient.PollEvents(); secondClient.PollEvents(); zoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? afterLate));
            Assert.Same(current, afterLate);
            Assert.Equal(ConnectionState.Connected, secondPeer.ConnectionState);
            Assert.Equal(1, joins);
            Assert.Equal(0, leaves);
        }
        finally
        {
            firstClient?.Stop();
            secondClient?.Stop();
            host?.Dispose();
            zoneServer.Stop();
            handler.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostRemoteHandoffUsesTransferPurposeReadyOnlyAdmission(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-000000000405";
        const string firstManagerId = "00000000-0000-0000-0000-000000000409";
        const string secondManagerId = "00000000-0000-0000-0000-000000000410";
        string prefix = "remote-host-handoff-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var firstZoneListener = new EventBasedNetListener();
        var secondZoneListener = new EventBasedNetListener();
        var firstZone = new NetManager(firstZoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var secondZone = new NetManager(secondZoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        int initialJoins = 0;
        int preparedTransferJoins = 0;
        int transferHandoffs = 0;
        int transferJoins = 0;
        ConfigureRemoteZone(firstZoneListener, firstManagerId, "Zone_First", 71, onInitialJoin: (packet, peer, processor) =>
        {
            initialJoins++;
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::ZoneTransferRequestPacket
            {
                SessionId = packet.SessionId, TargetZoneName = "Zone_Second", SpawnX = 1, SpawnY = 2, SpawnZ = 3,
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        ConfigureRemoteZone(secondZoneListener, secondManagerId, "Zone_Second", 72, onInitialJoin: (packet, _, _) =>
        {
            if (packet.AdmissionPurpose == "Transfer") preparedTransferJoins++;
        }, onTransferJoin: (packet, peer, processor) =>
        {
            if (!packet.IsZoneTransfer) return;
            transferJoins++;
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::TransferReadyPacket { SessionId = packet.SessionId, TransferSequence = packet.TransferSequence });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        }, onTransferHandoff: _ => transferHandoffs++);
        Assert.True(firstZone.Start(0));
        Assert.True(secondZone.Start(0));
        using ConnectionMultiplexer topologyRedis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topologyRedis.GetDatabase(), prefix, firstManagerId, "Zone_First", 71, firstZone.LocalPort);
        SeedGhostZoneAuthority(topologyRedis.GetDatabase(), prefix, secondManagerId, "Zone_Second", 72, secondZone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var zones = new OrderedZoneManager(
            new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = firstManagerId, ZoneName = "Zone_First", Ip = "127.0.0.1", Port = firstZone.LocalPort },
            new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = secondManagerId, ZoneName = "Zone_Second", Ip = "127.0.0.1", Port = secondZone.LocalPort });
        var handler = new ProgressRegisterHandler(request =>
        {
            Assert.NotNull(host);
            return new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = 1, CommandEpoch = 1, NextSequence = 1,
                CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                Player = new PlayerSnapshot { UserId = request.UserId, ProgressRevision = 0, CatalogVersion = host.CatalogVersion,
                    CatalogFingerprint = host.CatalogFingerprint, Status = new() { Level = 1 }, Inventory = [], Equipment = [],
                    DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
            };
        });
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-handoff" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1, zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            client = new NetManager(new EventBasedNetListener()) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && peer.ConnectionState != ConnectionState.Connected; i++)
            {
                client.PollEvents(); firstZone.PollEvents(); secondZone.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            var processor = new NetPacketProcessor();
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::SessionHello2Packet
            {
                ProtocolVersion = 2,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret),
                UserId = "alice", InitialZoneId = -1,
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 400; i++)
            {
                client.PollEvents(); firstZone.PollEvents(); secondZone.PollEvents(); host.Tick();
                if (host.TryGetSession(authSessionId, out Production.GatewaySession? session) && session!.CurrentZoneId == 71 && preparedTransferJoins == 1 && transferHandoffs >= 1)
                    break;
                await Task.Delay(2);
            }
            Assert.Equal(1, handler.RegisterCalls);
        Assert.Equal(2, zones.GetZoneCalls);
        Assert.Equal(1, initialJoins);
        Assert.Equal(1, preparedTransferJoins);
        Assert.True(transferHandoffs >= 1);
        Assert.Equal(0, transferJoins);
        Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? admitted));
        Assert.Equal(71, admitted!.CurrentZoneId);
        Assert.True(admitted.IsTransferPending);
        }
        finally
        {
            client?.Stop();
            host?.Dispose();
            firstZone.Stop();
            secondZone.Stop();
            handler.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostDuplicateInitialZoneRegisterFinalizesOnlyOneJoin(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-000000000406";
        const string managerId = "00000000-0000-0000-0000-000000000411";
        string prefix = "remote-host-duplicate-initial-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zoneServer = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        int joins = 0;
        ConfigureRemoteZone(zoneListener, managerId, "Zone_Duplicate", 71, onInitialJoin: (_, peer, processor) =>
        {
            joins++;
            SendZoneRegistration2(processor, peer, managerId, "Zone_Duplicate", 71);
        });
        Assert.True(zoneServer.Start(0));
        using ConnectionMultiplexer topologyRedis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topologyRedis.GetDatabase(), prefix, managerId, "Zone_Duplicate", 71, zoneServer.LocalPort);
        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var zone = new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Duplicate", Ip = "127.0.0.1", Port = zoneServer.LocalPort };
        var handler = new ProgressRegisterHandler(request =>
        {
            Assert.NotNull(host);
            return new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = 1, CommandEpoch = 1, NextSequence = 1,
                CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                Player = new PlayerSnapshot { UserId = request.UserId, ProgressRevision = 0, CatalogVersion = host.CatalogVersion,
                    CatalogFingerprint = host.CatalogFingerprint, Status = new() { Level = 1 }, Inventory = [], Equipment = [],
                    DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
            };
        });
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-duplicate-initial" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1, new OrderedZoneManager(zone),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            client = new NetManager(new EventBasedNetListener()) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && peer.ConnectionState != ConnectionState.Connected; i++)
            {
                client.PollEvents(); zoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            var processor = new NetPacketProcessor();
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::SessionHello2Packet
            {
                ProtocolVersion = 2,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret),
                UserId = "alice", InitialZoneId = -1,
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 250; i++)
            {
                client.PollEvents(); zoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.Equal(1, handler.RegisterCalls);
            Assert.Equal(1, joins);
            Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? session));
            Assert.Equal(71, session!.CurrentZoneId);
            Assert.NotNull(session.ZonePeer);
        }
        finally
        {
            client?.Stop();
            host?.Dispose();
            zoneServer.Stop();
            handler.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostLateOldZoneRegisterCannotJoinOrLeaveTheRehelloGeneration(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-000000000407";
        const string delayedManagerId = "00000000-0000-0000-0000-000000000412";
        const string currentManagerId = "00000000-0000-0000-0000-000000000413";
        string prefix = "remote-host-late-register-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zoneServer = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var currentZoneListener = new EventBasedNetListener();
        var currentZoneServer = new NetManager(currentZoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        NetPeer? delayedPeer = null;
        int helloCount = 0;
        int joins = 0;
        int leaves = 0;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            if (++helloCount == 1) { delayedPeer = peer; return; }
            SendZoneRegistration2(zoneProcessor, peer, delayedManagerId, "Zone_LateRegister", 71);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            joins++;
            SendZoneReady2(zoneProcessor, peer, ClonePacket(packet));
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => leaves++);
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            zoneProcessor.ReadAllPackets(reader, peer);
            reader.Recycle();
        };
        ConfigureRemoteZone(currentZoneListener, currentManagerId, "Zone_Current", 72, onInitialJoin: (_, _, _) =>
        {
            joins++;
        });
        Assert.True(zoneServer.Start(0));
        Assert.True(currentZoneServer.Start(0));
        using ConnectionMultiplexer topologyRedis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topologyRedis.GetDatabase(), prefix, delayedManagerId, "Zone_LateRegister", 71, zoneServer.LocalPort);
        SeedGhostZoneAuthority(topologyRedis.GetDatabase(), prefix, currentManagerId, "Zone_Current", 72, currentZoneServer.LocalPort);
        var delayedZone = new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = delayedManagerId, ZoneName = "Zone_LateRegister", Ip = "127.0.0.1", Port = zoneServer.LocalPort };
        var currentZone = new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = currentManagerId, ZoneName = "Zone_Current", Ip = "127.0.0.1", Port = currentZoneServer.LocalPort };
        var zones = new OrderedZoneManager(delayedZone, currentZone);
        Production.GatewayRunHandle? host = null;
        NetManager? firstClient = null;
        NetManager? secondClient = null;
        var handler = new ProgressRegisterHandler(request =>
        {
            Assert.NotNull(host);
            return new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = 1, CommandEpoch = 1, NextSequence = 1,
                CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                Player = new PlayerSnapshot { UserId = request.UserId, ProgressRevision = 0, CatalogVersion = host.CatalogVersion,
                    CatalogFingerprint = host.CatalogFingerprint, Status = new() { Level = 1 }, Inventory = [], Equipment = [],
                    DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
            };
        });
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-late-register" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1, zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            firstClient = new NetManager(new EventBasedNetListener()) { AutoRecycle = true, ChannelsCount = 3 };
            secondClient = new NetManager(new EventBasedNetListener()) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(firstClient.Start());
            Assert.True(secondClient.Start());
            NetPeer first = Assert.IsType<NetPeer>(firstClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            NetPeer second = Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && (first.ConnectionState != ConnectionState.Connected || second.ConnectionState != ConnectionState.Connected); i++)
            {
                firstClient.PollEvents(); secondClient.PollEvents(); zoneServer.PollEvents(); currentZoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            var processor = new NetPacketProcessor();
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            first.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 200 && delayedPeer is null; i++)
            {
                firstClient.PollEvents(); secondClient.PollEvents(); zoneServer.PollEvents(); currentZoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.NotNull(delayedPeer);
            writer.Reset();
            processor.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            second.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 300 && joins == 0; i++)
            {
                firstClient.PollEvents(); secondClient.PollEvents(); zoneServer.PollEvents(); currentZoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.Equal(2, handler.RegisterCalls);
            Assert.Equal(2, zones.GetZoneCalls);
            Assert.Equal(1, joins);
            Assert.Equal(0, leaves);
            Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? current));
            Assert.Equal(ConnectionState.Connected, second.ConnectionState);

            SendZoneRegistration2(zoneProcessor, delayedPeer!, delayedManagerId, "Zone_LateRegister", 71);
            for (int i = 0; i < 100; i++)
            {
                firstClient.PollEvents(); secondClient.PollEvents(); zoneServer.PollEvents(); currentZoneServer.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? afterLate));
            Assert.Same(current, afterLate);
            Assert.Equal(ConnectionState.Connected, second.ConnectionState);
            Assert.Equal(1, joins);
            Assert.Equal(0, leaves);
        }
        finally
        {
            firstClient?.Stop();
            secondClient?.Stop();
            host?.Dispose();
            zoneServer.Stop();
            currentZoneServer.Stop();
            handler.Dispose();
        }
    }

    private static void SendZoneRegistration(NetPacketProcessor processor, NetPeer peer, string managerId, string zoneName, int zoneId)
    {
        var writer = new NetDataWriter();
        processor.Write(writer, new gatewayapp::ZoneRegisterPacket { ServerSecret = "test-server-secret", ZoneId = zoneId, ZoneManagerId = managerId, ZoneName = zoneName });
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }
    private static void SendZoneRegistration2(NetPacketProcessor processor, NetPeer peer, string managerId, string zoneName, int zoneId, long generation = 1)
    {
        var writer = new NetDataWriter();
        processor.Write(writer, new gatewayapp::ZoneRegister4Packet { ServerSecret = "test-server-secret", ZoneId = zoneId, ZoneManagerId = managerId, ZoneName = zoneName, ZoneGeneration = generation, CoordinateProtocolVersion = 1, BootLifecycleId = Guid.Parse(managerId).ToString("N") });
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostRemoteGather_UsesActiveC2PermitAndPublishesCanonicalKindThreeBeforeTerminal(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-0000000005c1";
        const string managerId = "00000000-0000-0000-0000-0000000005c2";
        string prefix = "remote-gather-canonical-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "gather-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        var commits = new List<gatewayapp::ZoneAdmissionCommitted2Packet>();
        var permits = new List<gatewayapp::ZoneGatherPermitRequest2Packet>();
        var releases = new List<gatewayapp::ZoneGatherPermitRelease2Packet>();
        NetPeer? gatewayZonePeer = null;
        SubscribeGatewayE2aOutboundPackets(zoneProcessor, autoReceipt: true, packet => commits.Add(ClonePacket(packet)));
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        { gatewayZonePeer = peer; SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Gather", 71); });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            var response = new NetDataWriter();
            zoneProcessor.Write(response, new gatewayapp::ZoneInitialAdmissionResult2Packet
            {
                Outcome = "Ready", SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId,
                SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId,
                GatewayInstanceId = packet.GatewayInstanceId, RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken,
                PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName,
                ZoneGeneration = packet.ZoneGeneration, AdmissionAttemptId = packet.AdmissionAttemptId,
                AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
            });
            peer.Send(response, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneGatherPermitRequest2Packet, NetPeer>((packet, _) => permits.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneGatherPermitRelease2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ZoneGatherPermitRelease2Packet exact = ClonePacket(packet); releases.Add(exact);
            var response = new NetDataWriter(); zoneProcessor.Write(response,
                JsonSerializer.Deserialize<gatewayapp::ZoneGatherPermitReleaseReceipt2Packet>(JsonSerializer.Serialize(exact))!);
            peer.Send(response, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_Gather", 71, zone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var api = new ProgressApiHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-gather" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo
                { ZoneId = managerId, ZoneName = "Zone_Gather", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            var received = new PacketCollector();
            client = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => received.Accepted.Count == 1 && received.Begins.Count == 1 && commits.Count == 1 &&
                host.PendingZoneAdmissionCommitCount == 0, client, zone, host);

            var gather = new gatewayapp::GatherRequestPacket { GatherNodeId = "gather-1" };
            SetMetadata(gather, 3, 9, 0);
            writer.Reset(); outbound.Write(writer, gather); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => permits.Count == 1, client, zone, host);
            Assert.Empty(api.CommandRequests);
            gatewayapp::ZoneGatherPermitGrant2Packet grant = JsonSerializer.Deserialize<gatewayapp::ZoneGatherPermitGrant2Packet>(JsonSerializer.Serialize(permits[0]))!;
            var grantWriter = new NetDataWriter(); zoneProcessor.Write(grantWriter, grant); gatewayZonePeer!.Send(grantWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.CommandRequests.Count == 1 && releases.Count == 1 && received.Terminals.Count == 1 &&
                received.Begins.Count == 2 && received.Ends.Count == 2, client, zone, host);

            ProgressStateBatchBeginPacket begin = received.Begins[^1];
            ProgressTerminalPacket terminal = Assert.Single(received.Terminals);
            Assert.Equal((2, 3, "", 0L, 0L, 1L, 127),
                (begin.ProtocolVersion, begin.Kind, begin.Operation, begin.CommandEpoch, begin.RequestedSequence, begin.ProgressRevision, begin.ChangedDomainMask));
            Assert.Equal(("Gather", "Ok", true, 3L, 9L, 10L, 1L),
                (terminal.Operation, terminal.Outcome, terminal.Recorded, terminal.CommandEpoch, terminal.RequestedSequence, terminal.NextSequence, terminal.ProgressRevision));
            Assert.True(received.Order.LastIndexOf(typeof(ProgressStateBatchEndPacket)) < received.Order.LastIndexOf(typeof(ProgressTerminalPacket)));
            Assert.Equal((1, 1, 1), (api.InvalidationReads.Count, api.Queries.Count, api.InvalidationAcks.Count));
            Assert.Equal(0, host.PendingZoneAdmissionCommitCount);
        }
        finally { client?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }


    /// <summary>
    /// remote 成果物での冒険操作: Adventure Trail Zone への admission で permit が発行され、Zone が検証した固定地点操作は
    /// canonical Gather command として Progress へ届き、完了が terminal / state batch / 操作結果として Client に戻る。
    /// Zone が拒否した要求は sequence を消費せず、通常 Zone では permit が無効化される。
    /// </summary>
    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostAdventureInteraction_RunsAsCanonicalCommandOnTheRemoteArtifact(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-0000000005c1";
        const string managerId = "00000000-0000-0000-0000-0000000005c2";
        string prefix = "remote-adventure-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "adventure-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor, autoReceipt: true, _ => { });
        var joins = new List<gatewayapp::ClientJoin2Packet>();
        var zoneInteractions = new List<gatewayapp::AdventureZoneInteractionRequestPacket>();
        bool zoneVerifies = true;
        NetPeer? gatewayZonePeer = null;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => { gatewayZonePeer = peer; SendZoneRegistration2(zoneProcessor, peer, managerId, "AdventureTrailGrassland", 12); });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ClientJoin2Packet exact = ClonePacket(packet); joins.Add(exact);
            var ready = new NetDataWriter(); zoneProcessor.Write(ready, new gatewayapp::ZoneInitialAdmissionResult2Packet
            { Outcome = "Ready", SessionId = exact.SessionId, UserId = exact.UserId, AuthSessionId = exact.AuthSessionId, SessionEpoch = exact.SessionEpoch, ConsumerEpoch = exact.ConsumerEpoch, ConsumerClaimId = exact.ConsumerClaimId, GatewayInstanceId = exact.GatewayInstanceId, RoutingOwnerFencingToken = exact.RoutingOwnerFencingToken, PlacementId = exact.PlacementId, ZoneId = exact.ZoneId, ZoneName = exact.ZoneName, ZoneGeneration = exact.ZoneGeneration, AdmissionAttemptId = exact.AdmissionAttemptId, AdmissionPurpose = exact.AdmissionPurpose, TransferId = exact.TransferId });
            peer.Send(ready, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::PlayerCombatStatsUpdatePacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::AdventureZoneInteractionRequestPacket, NetPeer>((packet, peer) =>
        {
            gatewayapp::AdventureZoneInteractionRequestPacket exact = ClonePacket(packet); zoneInteractions.Add(exact);
            // 実 Zone と同じく、Node 権威と近接を検証した結果だけを Gateway に返す。
            var result = new NetDataWriter(); zoneProcessor.Write(result, new gatewayapp::AdventureZoneInteractionResultPacket
            {
                NodeId = exact.NodeId, InteractionKind = exact.InteractionKind, InteractionExecutionId = exact.InteractionExecutionId,
                AdventureOperationPermit = exact.AdventureOperationPermit, OperationSequence = exact.OperationSequence, SessionId = exact.SessionId,
                ZoneInstanceId = exact.ZoneInstanceId, TransferGeneration = exact.TransferGeneration, UserId = exact.UserId,
                Verified = zoneVerifies, ResultCode = zoneVerifies ? "Verified" : "TooFar",
            });
            peer.Send(result, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "AdventureTrailGrassland", 12, zone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var api = new ProgressApiHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-adventure" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "AdventureTrailGrassland", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            var received = new PacketCollector();
            client = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
            var outbound = new NetPacketProcessor();
            var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1, InitialZoneName = "AdventureTrailGrassland",
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => received.Accepted.Count == 1 || received.Rejected.Count != 0, client, zone, host);
            Assert.Empty(received.Rejected);
            await PumpUntil(() => received.AdventurePermits.Count == 1, client, zone, host);

            // Zone Ready と canonical snapshot の配信が揃った後に、冒険 Zone の permit が発行される。
            gatewayapp::AdventureOperationPermitPacket permit = Assert.Single(received.AdventurePermits);
            Assert.True(permit.IsAdventureMode);
            Assert.NotEmpty(permit.AdventureOperationPermit);
            Assert.True(permit.AdventurePermitEpoch > 0);
            Assert.Equal((authSessionId, 12, managerId), (permit.SessionId, permit.ZoneId, permit.ZoneInstanceId));
            Assert.Single(joins);
            Assert.Equal(0, joins[0].FlatDefense);
            SessionAcceptedPacket accepted = Assert.Single(received.Accepted);

            // Zone が検証した固定地点の採取は canonical Gather として Progress に届く。
            var gather = new gatewayapp::AdventureInteractionRequestPacket
            {
                NodeId = "trail_grassland_iron_ore_01", InteractionKind = 3, InteractionExecutionId = Guid.NewGuid().ToString("N"),
                AdventureOperationPermit = permit.AdventureOperationPermit, OperationSequence = 1, SessionId = permit.SessionId,
                ZoneInstanceId = permit.ZoneInstanceId, TransferGeneration = permit.TransferGeneration,
                Operation = "Gather", ProtocolVersion = 2, CommandEpoch = accepted.CommandEpoch, Sequence = accepted.NextSequence, ExpectedProgressRevision = accepted.ProgressRevision,
            };
            writer.Reset(); outbound.Write(writer, gather); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => received.AdventureResults.Count == 1, client, zone, host);
            Assert.True(zoneInteractions.Count == 1, "zone did not receive the interaction: " + received.AdventureResults[0].ResultCode + " / " + received.AdventureResults[0].Message);
            gatewayapp::AdventureZoneInteractionRequestPacket zoneRequest = Assert.Single(zoneInteractions);
            Assert.Equal(("trail_grassland_iron_ore_01", 3, "alice", authSessionId), (zoneRequest.NodeId, zoneRequest.InteractionKind, zoneRequest.UserId, zoneRequest.SessionId));
            NormalProgressCommandEnvelope command = Assert.Single(api.CommandRequests);
            Assert.Equal(("Gather", "trail_grassland_iron_ore_01", accepted.CommandEpoch, accepted.NextSequence, accepted.ProgressRevision),
                (command.Command.Operation, command.Command.GatherNodeId, command.Command.CommandEpoch, command.Command.Sequence, command.Command.ExpectedProgressRevision));
            gatewayapp::AdventureOperationResultPacket result = Assert.Single(received.AdventureResults);
            Assert.Equal((gather.InteractionExecutionId, 1L, true, "Gathered", true, false),
                (result.InteractionExecutionId, result.OperationSequence, result.Succeeded, result.ResultCode, result.SequenceConsumed, result.Retryable));
            ProgressTerminalPacket terminal = Assert.Single(received.Terminals);
            Assert.Equal(("Gather", "Ok", true, accepted.NextSequence, accepted.NextSequence + 1), (terminal.Operation, terminal.Outcome, terminal.Recorded, terminal.RequestedSequence, terminal.NextSequence));
            Assert.Equal(2, received.Begins.Count);
            Assert.True(received.Order.LastIndexOf(typeof(ProgressTerminalPacket)) < received.Order.LastIndexOf(typeof(gatewayapp::AdventureOperationResultPacket)),
                "the adventure result must follow the canonical terminal so the client completes its pending command first");

            // Zone が拒否した要求は Progress に届かず、sequence を消費せず再試行できる。
            zoneVerifies = false;
            var rejected = new gatewayapp::AdventureInteractionRequestPacket
            {
                NodeId = "trail_grassland_fiber_01", InteractionKind = 3, InteractionExecutionId = Guid.NewGuid().ToString("N"),
                AdventureOperationPermit = permit.AdventureOperationPermit, OperationSequence = 2, SessionId = permit.SessionId,
                ZoneInstanceId = permit.ZoneInstanceId, TransferGeneration = permit.TransferGeneration,
                Operation = "Gather", ProtocolVersion = 2, CommandEpoch = terminal.CommandEpoch, Sequence = terminal.NextSequence, ExpectedProgressRevision = terminal.ProgressRevision,
            };
            writer.Reset(); outbound.Write(writer, rejected); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => received.AdventureResults.Count == 2, client, zone, host);
            gatewayapp::AdventureOperationResultPacket rejection = received.AdventureResults[^1];
            Assert.Equal((rejected.InteractionExecutionId, 2L, false, "TooFar", false, true),
                (rejection.InteractionExecutionId, rejection.OperationSequence, rejection.Succeeded, rejection.ResultCode, rejection.SequenceConsumed, rejection.Retryable));
            Assert.Single(api.CommandRequests);
            Assert.Single(received.Terminals);

            // 宣言 operation が Gateway の写像と食い違えば、Client の pending を InvalidInput で確定し sequence は消費しない。
            zoneVerifies = true;
            var mismatch = new gatewayapp::AdventureInteractionRequestPacket
            {
                NodeId = "trail_village_crafting_station", InteractionKind = 2, InteractionExecutionId = Guid.NewGuid().ToString("N"),
                AdventureOperationPermit = permit.AdventureOperationPermit, OperationSequence = 2, SessionId = permit.SessionId,
                ZoneInstanceId = permit.ZoneInstanceId, TransferGeneration = permit.TransferGeneration,
                Operation = "Gather", ProtocolVersion = 2, CommandEpoch = terminal.CommandEpoch, Sequence = terminal.NextSequence, ExpectedProgressRevision = terminal.ProgressRevision,
            };
            writer.Reset(); outbound.Write(writer, mismatch); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => received.AdventureResults.Count == 3 && received.Terminals.Count == 2, client, zone, host);
            Assert.Equal(("OperationMismatch", false, false), (received.AdventureResults[^1].ResultCode, received.AdventureResults[^1].SequenceConsumed, received.AdventureResults[^1].Retryable));
            Assert.Equal(("Gather", "InvalidInput", false, terminal.NextSequence), (received.Terminals[^1].Operation, received.Terminals[^1].Outcome, received.Terminals[^1].Recorded, received.Terminals[^1].RequestedSequence));
            Assert.Single(api.CommandRequests);
        }
        finally { client?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostRemoteCommandAcceptanceMatrix_UsesCanonicalHttpAndUdpPackets(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string authSessionId = "00000000-0000-0000-0000-0000000004c1";
        const string managerId = "00000000-0000-0000-0000-0000000004c2";
        string prefix = "remote-command-matrix-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "matrix-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        var admissionCommits = new List<gatewayapp::ZoneAdmissionCommitted2Packet>();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor, autoReceipt: true, packet => admissionCommits.Add(ClonePacket(packet)));
        var joins = new List<gatewayapp::ClientJoin2Packet>();
        var gatherPermitRequests = new List<gatewayapp::ZoneGatherPermitRequest2Packet>();
        var gatherPermitReleases = new List<gatewayapp::ZoneGatherPermitRelease2Packet>();
        NetPeer? gatewayZonePeer = null;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => { gatewayZonePeer = peer; SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Matrix", 71); });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ClientJoin2Packet exact = ClonePacket(packet); joins.Add(exact);
            var ready = new NetDataWriter(); zoneProcessor.Write(ready, new gatewayapp::ZoneInitialAdmissionResult2Packet
            { Outcome = "Ready", SessionId = exact.SessionId, UserId = exact.UserId, AuthSessionId = exact.AuthSessionId, SessionEpoch = exact.SessionEpoch, ConsumerEpoch = exact.ConsumerEpoch, ConsumerClaimId = exact.ConsumerClaimId, GatewayInstanceId = exact.GatewayInstanceId, RoutingOwnerFencingToken = exact.RoutingOwnerFencingToken, PlacementId = exact.PlacementId, ZoneId = exact.ZoneId, ZoneName = exact.ZoneName, ZoneGeneration = exact.ZoneGeneration, AdmissionAttemptId = exact.AdmissionAttemptId, AdmissionPurpose = exact.AdmissionPurpose, TransferId = exact.TransferId });
            peer.Send(ready, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneGatherPermitRequest2Packet, NetPeer>((packet, _) => gatherPermitRequests.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneGatherPermitRelease2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ZoneGatherPermitRelease2Packet exact = ClonePacket(packet); gatherPermitReleases.Add(exact);
            var receipt = JsonSerializer.Deserialize<gatewayapp::ZoneGatherPermitReleaseReceipt2Packet>(JsonSerializer.Serialize(exact))!;
            var response = new NetDataWriter(); zoneProcessor.Write(response, receipt); peer.Send(response, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_Matrix", 71, zone.LocalPort);
        int guildChangedMessages = 0;
        var guildRealtimeRaw = new ConcurrentQueue<string>();
        topology.GetSubscriber().Subscribe(RedisChannel.Literal(prefix + ":realtime:guild"), (_, raw) =>
        {
            Interlocked.Increment(ref guildChangedMessages);
            guildRealtimeRaw.Enqueue((string?)raw ?? string.Empty);
        });

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        NetManager? inviteTargetOldClient = null;
        NetManager? inviteTargetCurrentClient = null;
        Type? failingGuildFrame = null;
        Type? failedGuildFrame = null;
        bool oldFailureHookArmed = false;
        Func<Production.GuildInviteAcceptanceClaim, bool>? completeAcceptanceOverride = null;
        CountingInviteStore? inviteStoreCalls = null;
        var api = new ProgressApiHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-matrix" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Matrix", Ip = "127.0.0.1", Port = zone.LocalPort }),
                RemoteGuildFrameShouldFailForTesting: frame =>
                {
                    if (oldFailureHookArmed && frame is gatewayapp::GuildState2BeginPacket) return true;
                    if (failingGuildFrame is null || frame.GetType() != failingGuildFrame) return false;
                    failedGuildFrame = frame.GetType();
                    return true;
                }, GuildInviteStoreWrapperForTesting: store =>
                {
                    var completion = new CompletionOverrideInviteStore(store,
                        claim => completeAcceptanceOverride?.Invoke(claim) ?? store.TryCompleteAcceptance(claim));
                    inviteStoreCalls = new CountingInviteStore(completion);
                    return inviteStoreCalls;
                },
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            var received = new PacketCollector();
            client = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
            var outbound = new NetPacketProcessor();
            var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.SessionRequests.Count == 1 || received.Rejected.Count != 0, client, zone, host);
            Assert.Empty(received.Rejected);
            await PumpUntil(() => host.TryGetSession(authSessionId, out _) && joins.Count == 1, client, zone, host);
            await PumpUntil(() => received.Accepted.Count == 1 && received.Begins.Count == 1 && received.Ends.Count == 1 && received.Inventory.Count >= 24 && received.Equipment.Count >= 3 && received.Status.Count >= 1 && received.Quests.Count >= 3 && received.Objectives.Count >= 4 && received.Skills.Count >= 10 && received.Loadout.Count >= 6 && received.ShopCatalog.Count >= 17 && received.Recipes.Count >= 5, client, zone, host);
            await PumpUntil(() => api.GuildPaths.Contains("/api/guild/own-snapshot"), client, zone, host);

            SessionAcceptedPacket accepted = Assert.Single(received.Accepted);
            Assert.Equal(2, accepted.ProtocolVersion);
            Assert.Equal(authSessionId, accepted.SessionId);
            Assert.Equal(3, accepted.CommandEpoch);
            Assert.Equal(9, accepted.NextSequence);
            Assert.Equal(0, accepted.ProgressRevision);
            ProgressStateBatchBeginPacket admissionBegin = Assert.Single(received.Begins);
            ProgressStateBatchEndPacket admissionEnd = Assert.Single(received.Ends);
            Assert.Equal(1, admissionBegin.BatchSequence);
            Assert.Equal((2, 1, "", 0L, 0L, 0L, 255), (admissionBegin.ProtocolVersion, admissionBegin.Kind, admissionBegin.Operation, admissionBegin.CommandEpoch, admissionBegin.RequestedSequence, admissionBegin.ProgressRevision, admissionBegin.ChangedDomainMask));
            Assert.Equal((24, 3, 1, 1, 6, 13, 10, 6, 19, 18, 6, 12), BatchCounts(admissionBegin));
            Assert.Equal(BatchFields(admissionBegin), BatchFields(admissionEnd));
            Assert.Equal(24, received.Inventory.Select(x => x.SlotIndex).Distinct().Count());
            Assert.Equal(3, received.Equipment.Select(x => x.EquipSlot).Distinct().Count());
            Assert.Single(received.Currency);
            // 未受注の catalog クエストも Available として配られる（依頼人 Node / 前提条件の表示用）。
            Assert.Equal(new[] { "q_archer_hunt", "q_border_patrol", "q_slime_hunt", "q_startertown_exploration", "q_trail_guardian", "q_trail_preparation" }, received.Quests.Select(x => x.QuestId).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(13, received.Objectives.Count);
            Assert.Equal(10, received.Skills.Select(x => x.SkillId).Distinct().Count());
            Assert.Equal(6, received.Loadout.Select(x => x.Slot).Distinct().Count());
            Assert.Equal(18, received.ShopCatalog.Select(x => x.ItemId).Distinct().Count());
            Assert.Equal(6, received.Recipes.Select(x => x.RecipeId).Distinct().Count());
            Assert.Contains(received.Compendium, x => x.EntryId == "potion_small" && !x.IsEnemy && x.IsDiscovered);
            Assert.Contains(received.Compendium, x => x.EntryId == "enemy01" && x.IsEnemy && x.KillCount == (long)int.MaxValue + 1);
            StatusStatePacket initialStatus = Assert.Single(received.Status);
            Assert.Equal((3, 140, 70, 14), (initialStatus.Level, initialStatus.MaxHealth, initialStatus.MaxMana, initialStatus.Attack));
            Assert.Equal((140, 140, 14), (joins[0].CurrentHealth, joins[0].MaxHealth, joins[0].Attack));
            Assert.Equal(24, received.Order.IndexOf(typeof(InventorySlotStatePacket)) >= 0 ? received.Inventory.Count : 0);
            Assert.True(received.Order.IndexOf(typeof(ProgressStateBatchBeginPacket)) < received.Order.IndexOf(typeof(InventorySlotStatePacket)));
            Assert.True(received.Order.LastIndexOf(typeof(StatusStatePacket)) < received.Order.IndexOf(typeof(ProgressStateBatchEndPacket)));
            Assert.True(received.Order.IndexOf(typeof(ProgressStateBatchEndPacket)) < received.Order.IndexOf(typeof(SessionAcceptedPacket)));
            NormalSessionRequest registration = Assert.Single(api.SessionRequests);
            Assert.Equal((2, "alice", authSessionId, "gateway-matrix"), (registration.ProtocolVersion, registration.UserId, registration.AuthSessionId, registration.GatewayInstanceId));
            Assert.True(registration.RoutingOwnerFencingToken > 0);
            var vitalsWriter = new NetDataWriter();
            zoneProcessor.Write(vitalsWriter, new gatewayapp::PlayerVitalsReportPacket { SessionId = authSessionId, CurrentHealth = 30, MaxHealth = 140 });
            Assert.NotNull(gatewayZonePeer);
            gatewayZonePeer!.Send(vitalsWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 10; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }

            var invalid = new gatewayapp::InventoryUseRequestPacket { SlotIndex = 0, ProtocolVersion = 1, CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 0 };
            writer.Reset(); outbound.Write(writer, invalid); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => received.Terminals.Any(x => x.RequestedSequence == 9), client, zone, host);
            ProgressTerminalPacket invalidTerminal = received.Terminals.Last(x => x.RequestedSequence == 9);
            Assert.Equal(("InvalidInput", false), (invalidTerminal.Outcome, invalidTerminal.Recorded));
            Assert.Empty(api.CommandRequests);
            Assert.Single(received.Begins);
            Assert.Single(received.Ends);

            await SendCommand(new gatewayapp::InventoryUseRequestPacket { SlotIndex = 0 }, "UseItem");
            await SendCommand(new gatewayapp::InventoryDiscardRequestPacket { SlotIndex = 1, Count = 2 }, "DiscardItem");
            await SendCommand(new gatewayapp::CraftRequestPacket { RecipeId = "recipe_large_potion" }, "Craft");
            await SendCommand(new gatewayapp::GatherRequestPacket { GatherNodeId = "gather-1" }, "Gather");
            await SendCommand(new gatewayapp::EquipmentEquipRequestPacket { SlotIndex = 2 }, "Equip");
            await SendCommand(new gatewayapp::EquipmentUnequipRequestPacket { EquipSlot = 0 }, "Unequip");
            await SendCommand(new gatewayapp::ShopBuyRequestPacket { ItemId = "potion_small", Count = 1 }, "Buy");
            await SendCommand(new gatewayapp::ShopSellRequestPacket { SlotIndex = 3, Count = 1 }, "Sell");
            await SendCommand(new gatewayapp::CharacterClassChangeRequestPacket { Class = 1 }, "SetCharacterClass");
            StatusStatePacket levelFour = received.Status[^1];
            Assert.Equal((4, 50, 160, 16), (levelFour.Level, levelFour.CurrentHealth, levelFour.MaxHealth, levelFour.Attack));
            await SendCommand(new gatewayapp::QuestAcceptRequestPacket { QuestId = "q_slime_hunt" }, "AcceptQuest");
            await SendCommand(new gatewayapp::QuestAbandonRequestPacket { QuestId = "q_slime_hunt" }, "AbandonQuest");
            await SendCommand(new gatewayapp::QuestClaimRequestPacket { QuestId = "q_slime_hunt" }, "ClaimQuestReward");
            await SendCommand(new gatewayapp::SkillUnlockRequestPacket { SkillId = "skill_power_strike" }, "UnlockSkill");
            await SendCommand(new gatewayapp::SkillLoadoutAssignRequestPacket { Slot = 0, SkillId = "skill_power_strike" }, "AssignSkillLoadout");

            Assert.Equal(14, api.CommandRequests.Count);
            Assert.Equal(new[] { "UseItem", "DiscardItem", "Craft", "Gather", "Equip", "Unequip", "Buy", "Sell", "SetCharacterClass", "AcceptQuest", "AbandonQuest", "ClaimQuestReward", "UnlockSkill", "AssignSkillLoadout" }, api.CommandRequests.Select(x => x.Command.Operation));
            Assert.All(api.CommandRequests, request =>
            {
                Assert.Equal(2, request.ProtocolVersion); Assert.Equal("alice", request.UserId); Assert.Equal(authSessionId, request.AuthSessionId);
                Assert.Equal("gateway-matrix", request.GatewayInstanceId); Assert.True(request.RoutingOwnerFencingToken > 0);
            });
            Assert.Equal(14, received.Terminals.Count(x => x.Recorded && x.Outcome == "Ok"));
            Assert.Equal(15, received.Begins.Count);
            Assert.Equal(15, received.Ends.Count);

            string guildOperation = "00000000-0000-0000-0000-000000000201";
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildCreateRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = guildOperation, Name = "Guild A",
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 1, client, zone, host!);
            GuildCommandRequest guildRequest = Assert.Single(api.GuildCommands);
            Assert.True(GuildProgressClient.ValidCommandResponse(api.LastGuildResponse, guildRequest));
            await PumpUntil(() => received.GuildTerminals.Any(item => item.OperationId == guildOperation) &&
                received.GuildBegins.Any(item => item.GuildId == "guild-a"), client, zone, host!);
            gatewayapp::GuildTerminal2Packet guildTerminal = received.GuildTerminals.Single(item => item.OperationId == guildOperation);
            Assert.Equal(("Create", "Changed", true, "guild-a", 1L),
                (guildTerminal.Operation, guildTerminal.Outcome, guildTerminal.Recorded, guildTerminal.GuildId, guildTerminal.Revision));
            gatewayapp::GuildState2BeginPacket guildBegin = received.GuildBegins.First(item => item.GuildId == "guild-a" && item.Revision == 1);
            gatewayapp::GuildState2MemberPacket guildMember = received.GuildMembers.First(item => item.BatchSequence == guildBegin.BatchSequence);
            gatewayapp::GuildState2EndPacket guildEnd = received.GuildEnds.First(item => item.BatchSequence == guildBegin.BatchSequence);
            Assert.Equal((2, "guild-a", 1L, "Guild A", "alice", 1),
                (guildBegin.ProtocolVersion, guildBegin.GuildId, guildBegin.Revision, guildBegin.Name, guildBegin.MasterUserId, guildBegin.MemberCount));
            Assert.True(guildBegin.BatchSequence > 0);
            Assert.Equal((guildBegin.BatchSequence, 0, 1L, "alice"), (guildMember.BatchSequence, guildMember.MemberIndex, guildMember.JoinOrder, guildMember.UserId));
            Assert.Equal((guildBegin.BatchSequence, guildBegin.GuildId, guildBegin.Revision, 1), (guildEnd.BatchSequence, guildEnd.GuildId, guildEnd.Revision, guildEnd.MemberCount));
            Assert.True(received.GuildWireOrder.IndexOf(guildEnd) < received.GuildWireOrder.IndexOf(guildTerminal));
            Assert.Equal((2, "Create", guildOperation, "alice", authSessionId),
                (guildRequest.ProtocolVersion, guildRequest.Operation, guildRequest.OperationId, guildRequest.UserId, guildRequest.AuthSessionId));

            const string leaveOperation = "00000000-0000-0000-0000-000000000202";
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildLeaveRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = leaveOperation,
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 2 && received.GuildTerminals.Any(item => item.OperationId == leaveOperation) &&
                received.GuildBegins.Any(item => item.GuildId == string.Empty && item.MemberCount == 0), client, zone, host!);
            GuildCommandRequest leaveRequest = api.GuildCommands[^1];
            gatewayapp::GuildTerminal2Packet leaveTerminal = received.GuildTerminals.Single(item => item.OperationId == leaveOperation);
            Assert.Equal((2, "Leave", leaveOperation, "alice", authSessionId),
                (leaveRequest.ProtocolVersion, leaveRequest.Operation, leaveRequest.OperationId, leaveRequest.UserId, leaveRequest.AuthSessionId));
            Assert.Equal(("Leave", "Changed", true, "guild-a", 2L),
                (leaveTerminal.Operation, leaveTerminal.Outcome, leaveTerminal.Recorded, leaveTerminal.GuildId, leaveTerminal.Revision));

            const string recreateOperation = "00000000-0000-0000-0000-000000000203";
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildCreateRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = recreateOperation, Name = "Guild B",
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 3 && received.GuildTerminals.Any(item => item.OperationId == recreateOperation), client, zone, host!);

            const string kickOperation = "00000000-0000-0000-0000-000000000204";
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildKickRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = kickOperation, TargetUserId = "bob",
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 4 && received.GuildTerminals.Any(item => item.OperationId == kickOperation), client, zone, host!);
            GuildCommandRequest kickRequest = api.GuildCommands[^1];
            gatewayapp::GuildTerminal2Packet kickTerminal = received.GuildTerminals.Single(item => item.OperationId == kickOperation);
            Assert.Equal((2, "Kick", kickOperation, "alice", authSessionId, "bob"),
                (kickRequest.ProtocolVersion, kickRequest.Operation, kickRequest.OperationId, kickRequest.UserId, kickRequest.AuthSessionId, kickRequest.TargetUserId));
            Assert.Equal(("Kick", "Changed", true, "guild-a", 2L),
                (kickTerminal.Operation, kickTerminal.Outcome, kickTerminal.Recorded, kickTerminal.GuildId, kickTerminal.Revision));

            var acceptanceInvites = new RedisGuildInviteStore(topology, prefix);
            Assert.True(acceptanceInvites.TryIssue("alice", "guild-a", "master", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow,
                out GuildInviteRecord offered, out _));
            const string acceptOperation = "00000000-0000-0000-0000-000000000205";
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = acceptOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 5 && received.GuildTerminals.Any(item => item.OperationId == acceptOperation), client, zone, host!);
            GuildCommandRequest acceptRequest = api.GuildCommands[^1];
            gatewayapp::GuildTerminal2Packet acceptTerminal = received.GuildTerminals.Single(item => item.OperationId == acceptOperation);
            Assert.Equal((2, "AcceptInvite", acceptOperation, "alice", authSessionId, offered.GuildId, offered.FromUserId, offered.Revision),
                (acceptRequest.ProtocolVersion, acceptRequest.Operation, acceptRequest.OperationId, acceptRequest.UserId, acceptRequest.AuthSessionId,
                    acceptRequest.GuildId, acceptRequest.FromUserId, acceptRequest.InviteRevision));
            Assert.Equal(("AcceptInvite", "Changed", true, "guild-a", 3L),
                (acceptTerminal.Operation, acceptTerminal.Outcome, acceptTerminal.Recorded, acceptTerminal.GuildId, acceptTerminal.Revision));
            Assert.False(acceptanceInvites.TryGet("alice", DateTime.UtcNow, out _));

            // The eligibility HTTP response is held while the target re-Hellos. The final publish must locate
            // the current authenticated target session, rather than retain the old peer from before the read.
            const string targetAuthSessionId = "00000000-0000-0000-0000-000000000206";
            string targetToken = Backend.Shared.AuthTokenCodec.IssueV3("bob", "Bob", Guid.Parse(targetAuthSessionId),
                DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            api.InviteEligibilityStarted = new TaskCompletionSource<GuildReadRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.InviteEligibilityRelease = new TaskCompletionSource<GuildResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var targetOldReceived = new PacketCollector();
            inviteTargetOldClient = new NetManager(targetOldReceived.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(inviteTargetOldClient.Start());
            NetPeer targetOldPeer = Assert.IsType<NetPeer>(inviteTargetOldClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => targetOldPeer.ConnectionState == ConnectionState.Connected, inviteTargetOldClient, zone, host);
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "bob", InitialZoneId = -1, AuthToken = targetToken });
            targetOldPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => targetOldReceived.Accepted.Count == 1 || targetOldReceived.Rejected.Count != 0, inviteTargetOldClient, zone, host);
            Assert.Empty(targetOldReceived.Rejected);
            Assert.True(host.TryGetSession(targetAuthSessionId, out Production.GatewaySession? oldTargetSession));

            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "bob" });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.InviteEligibilityStarted.Task.IsCompleted, client, zone, host);
            GuildReadRequest eligibilityRequest = await api.InviteEligibilityStarted.Task;
            Assert.Equal((2, "InviteEligibility", "alice", authSessionId, "bob"),
                (eligibilityRequest.ProtocolVersion, eligibilityRequest.ReadKind, eligibilityRequest.UserId, eligibilityRequest.AuthSessionId, eligibilityRequest.TargetUserId));
            Assert.True(eligibilityRequest.RoutingOwnerFencingToken > 0);

            var targetCurrentReceived = new PacketCollector();
            inviteTargetCurrentClient = new NetManager(targetCurrentReceived.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(inviteTargetCurrentClient.Start());
            NetPeer targetCurrentPeer = Assert.IsType<NetPeer>(inviteTargetCurrentClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 1500 && targetCurrentPeer.ConnectionState != ConnectionState.Connected; i++)
            {
                client.PollEvents(); inviteTargetOldClient.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.Equal(ConnectionState.Connected, targetCurrentPeer.ConnectionState);
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "bob", InitialZoneId = -1, AuthToken = targetToken });
            targetCurrentPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            bool currentTargetInstalled = false;
            for (int i = 0; i < 1500 && (targetCurrentReceived.Accepted.Count != 1 || !currentTargetInstalled); i++)
            {
                client.PollEvents(); inviteTargetOldClient.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2);
                currentTargetInstalled = host.TryGetSession(targetAuthSessionId, out Production.GatewaySession? installed) &&
                    !ReferenceEquals(installed, oldTargetSession);
            }
            Assert.Single(targetCurrentReceived.Accepted);
            Assert.True(currentTargetInstalled);

            api.InviteEligibilityRelease.TrySetResult(new GuildResponse
            {
                Outcome = "Changed", GuildId = "guild-a", GuildName = "Guild B", MasterUserId = "alice", Revision = 2,
            });
            var targetInvites = new RedisGuildInviteStore(topology, prefix);
            for (int i = 0; i < 1500 && targetCurrentReceived.GuildInvites.Count != 1; i++)
            {
                client.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            gatewayapp::GuildInviteDelivery2Packet deliveredInvite = Assert.Single(targetCurrentReceived.GuildInvites);
            Assert.Empty(targetOldReceived.GuildInvites);
            Assert.Equal((2, "guild-a", "Guild B", "alice"),
                (deliveredInvite.ProtocolVersion, deliveredInvite.GuildId, deliveredInvite.GuildName, deliveredInvite.FromUserId));
            Assert.True(targetInvites.TryGet("bob", DateTime.UtcNow, out GuildInviteRecord offeredTarget));
            Assert.Equal((deliveredInvite.GuildId, deliveredInvite.FromUserId, deliveredInvite.InviteRevision),
                (offeredTarget.GuildId, offeredTarget.FromUserId, offeredTarget.Revision));
            Assert.True(SpinWait.SpinUntil(() => guildRealtimeRaw.Any(raw =>
            {
                try
                {
                    Production.GuildRealtimeEnvelope? envelope = JsonSerializer.Deserialize<Production.GuildRealtimeEnvelope>(raw);
                    return envelope is { Kind: Production.GuildRealtimeKind.Invite, UserId: "bob", GuildName: "Guild B" } &&
                        envelope.GuildId == deliveredInvite.GuildId && envelope.FromUserId == deliveredInvite.FromUserId && envelope.Revision == deliveredInvite.InviteRevision;
                }
                catch (JsonException) { return false; }
            }), TimeSpan.FromSeconds(3)));

            Assert.True(targetInvites.TryIssue("bob", "guild-replacement", "new-master", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow,
                out GuildInviteRecord replacement, out GuildInviteRecord? replaced));
            Assert.Equal(offeredTarget, Assert.IsType<GuildInviteRecord>(replaced));
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildDeclineInviteRequest2Packet
            {
                ProtocolVersion = 2, GuildId = offeredTarget.GuildId, FromUserId = offeredTarget.FromUserId, InviteRevision = offeredTarget.Revision,
            });
            targetCurrentPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 40; i++) { client.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(targetInvites.TryGet("bob", DateTime.UtcNow, out GuildInviteRecord afterOldDecline));
            Assert.Equal((replacement.GuildId, replacement.FromUserId, replacement.Revision),
                (afterOldDecline.GuildId, afterOldDecline.FromUserId, afterOldDecline.Revision));
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildDeclineInviteRequest2Packet
            {
                ProtocolVersion = 2, GuildId = replacement.GuildId, FromUserId = replacement.FromUserId, InviteRevision = replacement.Revision,
            });
            targetCurrentPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && targetInvites.TryGet("bob", DateTime.UtcNow, out _); i++)
            {
                client.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.False(targetInvites.TryGet("bob", DateTime.UtcNow, out _));

            // Redis operation exceptions are contained at the main-loop boundary. A failed remove preserves the
            // offer, and a failed issue produces neither a UDP success notification nor a pub/sub side effect.
            Assert.True(targetInvites.TryIssue("bob", "decline-throw", "master", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow,
                out GuildInviteRecord declineThrowOffer, out _));
            inviteStoreCalls!.ThrowOnRemoveExact = true;
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildDeclineInviteRequest2Packet
            {
                ProtocolVersion = 2, GuildId = declineThrowOffer.GuildId, FromUserId = declineThrowOffer.FromUserId, InviteRevision = declineThrowOffer.Revision,
            });
            targetCurrentPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 40; i++) { client.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(targetInvites.TryGet("bob", DateTime.UtcNow, out GuildInviteRecord afterThrowingDecline));
            Assert.Equal((declineThrowOffer.GuildId, declineThrowOffer.FromUserId, declineThrowOffer.Revision),
                (afterThrowingDecline.GuildId, afterThrowingDecline.FromUserId, afterThrowingDecline.Revision));
            inviteStoreCalls.ThrowOnRemoveExact = false;
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildDeclineInviteRequest2Packet
            {
                ProtocolVersion = 2, GuildId = declineThrowOffer.GuildId, FromUserId = declineThrowOffer.FromUserId, InviteRevision = declineThrowOffer.Revision,
            });
            targetCurrentPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && targetInvites.TryGet("bob", DateTime.UtcNow, out _); i++)
            {
                client.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.False(targetInvites.TryGet("bob", DateTime.UtcNow, out _));

            int deliveriesBeforeIssueThrow = targetCurrentReceived.GuildInvites.Count;
            int realtimeBeforeIssueThrow = guildRealtimeRaw.Count;
            inviteStoreCalls.ThrowOnIssue = true;
            api.InviteEligibilityStarted = new TaskCompletionSource<GuildReadRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.InviteEligibilityRelease = new TaskCompletionSource<GuildResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "bob" });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.InviteEligibilityStarted.Task.IsCompleted, client, zone, host!);
            api.InviteEligibilityRelease.TrySetResult(new GuildResponse { Outcome = "Changed", GuildId = "issue-throw", GuildName = "Issue Throw", MasterUserId = "alice", Revision = 1 });
            for (int i = 0; i < 80; i++) { client.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(deliveriesBeforeIssueThrow, targetCurrentReceived.GuildInvites.Count);
            Assert.Equal(realtimeBeforeIssueThrow, guildRealtimeRaw.Count);
            Assert.False(targetInvites.TryGet("bob", DateTime.UtcNow, out _));
            inviteStoreCalls.ThrowOnIssue = false;
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "bob" });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && (targetCurrentReceived.GuildInvites.Count != deliveriesBeforeIssueThrow + 1 ||
                !targetInvites.TryGet("bob", DateTime.UtcNow, out _)); i++)
            {
                client.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.Equal(deliveriesBeforeIssueThrow + 1, targetCurrentReceived.GuildInvites.Count);
            GuildInviteRecord afterNormalIssue = default;
            Assert.True(targetInvites.TryGet("bob", DateTime.UtcNow, out afterNormalIssue));
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildDeclineInviteRequest2Packet
            {
                ProtocolVersion = 2, GuildId = afterNormalIssue.GuildId, FromUserId = afterNormalIssue.FromUserId, InviteRevision = afterNormalIssue.Revision,
            });
            targetCurrentPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && targetInvites.TryGet("bob", DateTime.UtcNow, out _); i++)
            {
                client.PollEvents(); inviteTargetCurrentClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2);
            }
            Assert.False(targetInvites.TryGet("bob", DateTime.UtcNow, out _));

            int rejectedBeforeGuild = received.Rejected.Count;
            int chatsBeforeLegacy = received.ChatMessages.Count;
            int guildBatchesBeforeLegacy = received.GuildBegins.Count;
            Assert.NotNull(inviteStoreCalls);
            inviteStoreCalls!.Reset();
            await SendGuild(new gatewayapp::GuildCreateRequestPacket());
            await SendGuild(new gatewayapp::GuildInviteRequestPacket { TargetUserId = "bob" });
            await SendGuild(new gatewayapp::GuildInviteResponsePacket { GuildId = "guild-a", Accept = true });
            await SendGuild(new gatewayapp::GuildLeaveRequestPacket());
            await SendGuild(new gatewayapp::GuildKickRequestPacket { TargetUserId = "bob" });
            await SendGuild(new gatewayapp::GuildCandidateRequestPacket());
            Assert.Equal(rejectedBeforeGuild + 6, received.Rejected.Count);
            Assert.Equal(14, api.CommandRequests.Count);
            Assert.Equal(0, inviteStoreCalls.Calls);
            topology.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:guild"), JsonSerializer.Serialize(
                new Production.GuildRealtimeEnvelope(Guid.NewGuid().ToString("N"), "external-gateway", Production.GuildRealtimeKind.GuildChat,
                    "guild-a", 4, "alice", Text: "remote guild chat")));
            for (int i = 0; i < 80; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(chatsBeforeLegacy, received.ChatMessages.Count);
            Assert.Equal(guildBatchesBeforeLegacy, received.GuildBegins.Count);

            int statusesBeforeKill = received.Status.Count;
            var zoneWriter = new NetDataWriter();
            zoneProcessor.Write(zoneWriter, new gatewayapp::QuestKillEventPacket { SessionId = authSessionId, EnemyId = "enemy01", ExperienceReward = 100 });
            Assert.NotNull(gatewayZonePeer);
            gatewayZonePeer!.Send(zoneWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 20; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(14, api.CommandRequests.Count);
            Assert.Equal(statusesBeforeKill, received.Status.Count);

            int beginsBeforeInvalidation = received.Begins.Count;
            int endsBeforeInvalidation = received.Ends.Count;
            int inventoryBeforeReplay = received.Inventory.Count;
            int terminalsBeforeReplay = received.Terminals.Count;
            api.QueueInvalidation(20, level: 4);
            await PumpUntil(() => api.InvalidationAcks.Any(x => x.AckThroughRevision == 20) &&
                received.Begins.Count == beginsBeforeInvalidation + 1 && received.Ends.Count == endsBeforeInvalidation + 1,
                client, zone, host!);
            ProgressStateBatchBeginPacket invalidationBegin = received.Begins[^1];
            ProgressStateBatchEndPacket invalidationEnd = received.Ends[^1];
            Assert.Equal(beginsBeforeInvalidation + 1, invalidationBegin.BatchSequence);
            Assert.Equal((2, 3, "", 0L, 0L, 20L, 127), (invalidationBegin.ProtocolVersion, invalidationBegin.Kind, invalidationBegin.Operation, invalidationBegin.CommandEpoch, invalidationBegin.RequestedSequence, invalidationBegin.ProgressRevision, invalidationBegin.ChangedDomainMask));
            Assert.Equal((24, 3, 1, 1, 6, 13, 10, 6, 19, 0, 0, 0), BatchCounts(invalidationBegin));
            Assert.Equal(BatchFields(invalidationBegin), BatchFields(invalidationEnd));
            Assert.Equal(Enumerable.Range(1, received.Begins.Count).Select(value => (long)value), received.Begins.Select(packet => packet.BatchSequence));
            Assert.Equal(received.Begins.Select(packet => packet.BatchSequence), received.Ends.Select(packet => packet.BatchSequence));
            Assert.Equal(20L, Assert.Single(api.InvalidationAcks, x => x.AckThroughRevision == 20).AckThroughRevision);
            Assert.Equal(2, api.Queries.Count(query => query.AuthSessionId == authSessionId)); // Gather forced refresh plus the queued invalidation.
            Assert.Contains(api.InvalidationReads, x => x.ProtocolVersion == 2 && x.AckThroughRevision == 0);
            Assert.Equal((4, 50, 160, 16), (received.Status[^1].Level, received.Status[^1].CurrentHealth, received.Status[^1].MaxHealth, received.Status[^1].Attack));

            // A recorded result for the already-completed key is older than the durable full refresh.  It may
            // clear the command on the client, but cannot send a state batch that rolls cache/UI back.
            int beginsBeforeReplay = received.Begins.Count;
            api.QueueRecordedReplay(9, level: 3);
            var replay = new gatewayapp::SkillLoadoutAssignRequestPacket { Slot = 0, SkillId = "skill_power_strike" };
            SetMetadata(replay, 3, 22, 13);
            writer.Reset(); outbound.Write(writer, replay); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => received.Terminals.Count == terminalsBeforeReplay + 1, client, zone, host!);
            ProgressTerminalPacket replayTerminal = received.Terminals[^1];
            Assert.Equal(("AssignSkillLoadout", "Ok", true, 22L, 9L), (replayTerminal.Operation, replayTerminal.Outcome, replayTerminal.Recorded, replayTerminal.RequestedSequence, replayTerminal.ProgressRevision));
            Assert.Equal(beginsBeforeReplay, received.Begins.Count);
            Assert.Equal(inventoryBeforeReplay + 24, received.Inventory.Count);
            Assert.Equal(4, received.Status[^1].Level);

            var sendFailureOperations = new List<string>();
            foreach (Type frameType in new[] { typeof(gatewayapp::GuildState2BeginPacket), typeof(gatewayapp::GuildState2MemberPacket), typeof(gatewayapp::GuildState2EndPacket) })
            {
                int commandCount = api.GuildCommands.Count;
                int terminalCount = received.GuildTerminals.Count;
                int beginCount = received.GuildBegins.Count;
                int memberCount = received.GuildMembers.Count;
                int endCount = received.GuildEnds.Count;
                int candidateCount = received.GuildCandidates.Count;
                int changedCount = Volatile.Read(ref guildChangedMessages);
                Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? beforeFailure));
                long sequenceBeforeFailure = beforeFailure!.RemoteGuildBatchSequence;
                failingGuildFrame = frameType;
                failedGuildFrame = null;
                Assert.True(acceptanceInvites.TryIssue("alice", "guild-a", "master", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow,
                    out GuildInviteRecord failureOffer, out _));
                string failureOperation = $"00000000-0000-0000-0000-{300 + commandCount:D12}";
                sendFailureOperations.Add(failureOperation);
                writer.Reset();
                outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
                {
                    ProtocolVersion = 2, CanonicalOperationId = failureOperation, GuildId = failureOffer.GuildId,
                    FromUserId = failureOffer.FromUserId, InviteRevision = failureOffer.Revision,
                });
                peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                await PumpUntil(() => api.GuildCommands.Count == commandCount + 1 && !host.TryGetSession(authSessionId, out _), client!, zone, host);
                for (int i = 0; i < 20; i++) { client!.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.Equal(frameType, failedGuildFrame);
                Assert.Equal(terminalCount, received.GuildTerminals.Count);
                int maximumBeginIncrement = frameType == typeof(gatewayapp::GuildState2BeginPacket) ? 0 : 1;
                int maximumMemberIncrement = frameType == typeof(gatewayapp::GuildState2EndPacket) ? 2 : 0;
                Assert.InRange(received.GuildBegins.Count, beginCount, beginCount + maximumBeginIncrement);
                Assert.InRange(received.GuildMembers.Count, memberCount, memberCount + maximumMemberIncrement);
                Assert.Equal(endCount, received.GuildEnds.Count);
                Assert.Equal(candidateCount, received.GuildCandidates.Count);
                Assert.Equal(changedCount, Volatile.Read(ref guildChangedMessages));
                Assert.Equal(sequenceBeforeFailure + 1, beforeFailure.RemoteGuildBatchSequence);
                gatewayapp::GuildState2BeginPacket[] failedBegins = received.GuildBegins.Skip(beginCount).ToArray();
                gatewayapp::GuildState2MemberPacket[] partialMembers = received.GuildMembers.Skip(memberCount).ToArray();
                if (failedBegins.Length != 0)
                {
                    gatewayapp::GuildState2BeginPacket failedBegin = Assert.Single(failedBegins);
                    Assert.Equal(failureOperation, failedBegin.SourceOperationId);
                    Assert.All(partialMembers, member =>
                    {
                        Assert.Equal(failedBegin.BatchSequence, member.BatchSequence);
                        Assert.Equal((failedBegin.GuildId, failedBegin.Revision), (member.GuildId, member.Revision));
                    });
                    Assert.Equal(Enumerable.Range(0, partialMembers.Length), partialMembers.Select(member => member.MemberIndex));
                }
                else Assert.Empty(partialMembers);
                failingGuildFrame = null;
                if (frameType != typeof(gatewayapp::GuildState2EndPacket)) await Reconnect();
            }
            await Reconnect();
            foreach (string operation in sendFailureOperations.Append(acceptOperation))
            {
                if (acceptanceInvites.TryGetPendingAcceptance("alice", authSessionId, operation, out GuildInviteAcceptanceClaim leftover))
                    Assert.True(acceptanceInvites.TryCompleteAcceptance(leftover));
            }

            // Redis only carries the invalidation hint. The changed canonical state is fetched from HTTP before
            // a complete next-revision batch is emitted.
            api.SetGuildOwnSnapshot(new GuildResponse
            {
                Outcome = "Ok", GuildId = "guild-a", GuildName = "Guild C", MasterUserId = "alice", Revision = 4,
                Members =
                [
                    new Seamless.Progression.GuildMemberSnapshot { UserId = "alice", JoinOrder = 1 },
                    new Seamless.Progression.GuildMemberSnapshot { UserId = "carol", JoinOrder = 2 },
                ],
            });
            int ownReadsBeforeChangedHint = api.GuildPaths.Count(path => path == "/api/guild/own-snapshot");
            int beginsBeforeChangedHint = received.GuildBegins.Count;
            topology.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:guild"), JsonSerializer.Serialize(
                new Production.GuildRealtimeEnvelope(Guid.NewGuid().ToString("N"), "external-gateway", Production.GuildRealtimeKind.GuildChanged,
                    "guild-a", 4)));
            await PumpUntil(() => api.GuildPaths.Count(path => path == "/api/guild/own-snapshot") == ownReadsBeforeChangedHint + 1 &&
                received.GuildBegins.Count == beginsBeforeChangedHint + 1, client, zone, host!);
            gatewayapp::GuildState2BeginPacket changedHintBegin = received.GuildBegins[^1];
            gatewayapp::GuildState2EndPacket changedHintEnd = received.GuildEnds.Last(end => end.BatchSequence == changedHintBegin.BatchSequence);
            Assert.Equal(("guild-a", "Guild C", "alice", 4L, 2),
                (changedHintBegin.GuildId, changedHintBegin.Name, changedHintBegin.MasterUserId, changedHintBegin.Revision, changedHintBegin.MemberCount));
            Assert.Equal(changedHintBegin.BatchSequence, changedHintEnd.BatchSequence);
            Assert.Equal(new[] { "alice", "carol" }, received.GuildMembers.Where(member => member.BatchSequence == changedHintBegin.BatchSequence).Select(member => member.UserId));

            // Both remote HTTP operations remain in flight at disposal. Late successful HTTP responses cannot
            // cross the disposed runtime or the subsequently started host boundary.
            const string disposedCreateOperation = "00000000-0000-0000-0000-000000000501";
            api.CreateStarted = new TaskCompletionSource<GuildCommandRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.CreateRelease = new TaskCompletionSource<GuildResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.InviteEligibilityStarted = new TaskCompletionSource<GuildReadRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.InviteEligibilityRelease = new TaskCompletionSource<GuildResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            int terminalsBeforeDispose = received.GuildTerminals.Count;
            int batchesBeforeDispose = received.GuildBegins.Count;
            int invitesBeforeDispose = received.GuildInvites.Count;
            int realtimeBeforeDispose = guildRealtimeRaw.Count;
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildCreateRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = disposedCreateOperation, Name = "Disposed Guild" });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.CreateStarted.Task.IsCompleted, client, zone, host!);
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "bob" });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.InviteEligibilityStarted.Task.IsCompleted, client, zone, host!);
            oldFailureHookArmed = true;
            host.Dispose();
            host = null;
            api.CreateRelease.TrySetResult(new GuildResponse
            {
                Outcome = "Changed", Recorded = true, OperationId = disposedCreateOperation, GuildId = "disposed-guild", GuildName = "Disposed Guild",
                MasterUserId = "alice", Revision = 5, Members = [new Seamless.Progression.GuildMemberSnapshot { UserId = "alice", JoinOrder = 1 }],
            });
            api.InviteEligibilityRelease.TrySetResult(new GuildResponse
            {
                Outcome = "Changed", GuildId = "disposed-guild", GuildName = "Disposed Guild", MasterUserId = "alice", Revision = 5,
            });
            await Task.Delay(50);
            client.PollEvents(); zone.PollEvents();
            Assert.Equal(terminalsBeforeDispose, received.GuildTerminals.Count);
            Assert.Equal(batchesBeforeDispose, received.GuildBegins.Count);
            Assert.Equal(invitesBeforeDispose, received.GuildInvites.Count);
            Assert.Equal(realtimeBeforeDispose, guildRealtimeRaw.Count);
            Assert.False(targetInvites.TryGet("bob", DateTime.UtcNow, out _));

            // No old callback may attach to a fresh host. The previous host's test failure hook was armed before
            // disposal; omitting it here proves startup reset it and a normal create still projects full frames.
            api.SetGuildOwnSnapshot(new GuildResponse { Outcome = "InvalidState" });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-matrix-restart" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Matrix", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            api.CreateStarted = null;
            api.CreateRelease = null;
            api.InviteEligibilityStarted = null;
            api.InviteEligibilityRelease = null;
            await Reconnect();
            int freshTerminals = received.GuildTerminals.Count;
            int freshBatches = received.GuildBegins.Count;
            const string freshCreateOperation = "00000000-0000-0000-0000-000000000502";
            writer.Reset(); outbound.Write(writer, new gatewayapp::GuildCreateRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = freshCreateOperation, Name = "Fresh Guild" });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => received.GuildTerminals.Count == freshTerminals + 1 && received.GuildBegins.Count == freshBatches + 1,
                client, zone, host!);
            Assert.Equal(freshCreateOperation, received.GuildTerminals[^1].OperationId);
            Assert.Equal("Fresh Guild", received.GuildBegins[^1].Name);

            async Task Reconnect()
            {
                client!.Stop();
                received = new PacketCollector();
                client = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
                Assert.True(client.Start());
                peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host!.ClientPort, connectionKey));
                await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
                int ownSnapshotsBeforeReconnect = api.GuildPaths.Count(path => path == "/api/guild/own-snapshot");
                writer.Reset();
                outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                    AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
                peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                await PumpUntil(() => host.TryGetSession(authSessionId, out _) && received.Accepted.Count == 1 &&
                    api.GuildPaths.Count(path => path == "/api/guild/own-snapshot") == ownSnapshotsBeforeReconnect + 1 &&
                    received.GuildBegins.Count(begin => begin.SourceOperationId.Length == 0) == 1 &&
                    received.GuildEnds.Count(end => end.SourceOperationId.Length == 0) == 1 &&
                    received.GuildEnds.Any(end => end.SourceOperationId.Length == 0 &&
                        received.GuildBegins.Any(begin => begin.SourceOperationId.Length == 0 && begin.BatchSequence == end.BatchSequence)),
                    client, zone, host);
            }
            Assert.True(host!.TryGetSession(authSessionId, out Production.GatewaySession? maxSession));
            maxSession!.RemoteBatchSequence = long.MaxValue - 1;
            int beginsBeforeMax = received.Begins.Count;
            int terminalsBeforeMax = received.Terminals.Count;
            int commandsBeforeMax = api.CommandRequests.Count;
            long maxEpoch = maxSession.RemoteCommandEpoch;
            long maxSequence = maxSession.RemoteNextSequence;
            long maxRevision = maxSession.RemoteProgressSnapshot!.ProgressRevision;
            // The fixture's command revision counter intentionally remains behind its invalidation fixture.
            // Give this actual command a strictly newer snapshot so it must project the exact-Max batch.
            api.QueueRecordedReplay(maxRevision + 1, level: 3);
            var maxCommand = new gatewayapp::InventoryDiscardRequestPacket { SlotIndex = 0, Count = 1 };
            SetMetadata(maxCommand, maxEpoch, maxSequence, maxRevision);
            writer.Reset(); outbound.Write(writer, maxCommand); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.CommandRequests.Count == commandsBeforeMax + 1, client, zone, host);
            await PumpUntil(() => received.Begins.Count == beginsBeforeMax + 1 && received.Ends.Count == beginsBeforeMax + 1 &&
                received.Terminals.Count == terminalsBeforeMax + 1, client, zone, host);
            await PumpUntil(() => !host.TryGetSession(authSessionId, out _), client, zone, host);
            Assert.Equal(beginsBeforeMax + 1, received.Begins.Count);
            Assert.Equal(beginsBeforeMax + 1, received.Ends.Count);
            Assert.Equal(terminalsBeforeMax + 1, received.Terminals.Count);
            Assert.Equal(long.MaxValue, received.Begins[^1].BatchSequence);
            Assert.Equal(long.MaxValue, received.Ends[^1].BatchSequence);
            Assert.True(received.Order.LastIndexOf(typeof(ProgressStateBatchEndPacket)) < received.Order.LastIndexOf(typeof(ProgressTerminalPacket)));

            int commandsAfterMax = api.CommandRequests.Count;
            writer.Reset(); outbound.Write(writer, new gatewayapp::InventoryUseRequestPacket { SlotIndex = 0, ProtocolVersion = 2,
                CommandEpoch = maxEpoch, Sequence = maxSequence + 1, ExpectedProgressRevision = maxRevision });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 10; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(commandsAfterMax, api.CommandRequests.Count);

            // A fresh peer proves the Max invalidation barrier keeps its current consumer until the Ack
            // callback succeeds. The old exhausted peer cannot be reused for this admission.
            var maxInvalidationReceived = new PacketCollector();
            var maxInvalidationClient = new NetManager(maxInvalidationReceived.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(maxInvalidationClient.Start());
            NetPeer maxInvalidationPeer = Assert.IsType<NetPeer>(maxInvalidationClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => maxInvalidationPeer.ConnectionState == ConnectionState.Connected, maxInvalidationClient, zone, host);
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
            maxInvalidationPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => host.TryGetSession(authSessionId, out _), maxInvalidationClient, zone, host);
            await PumpUntil(() => maxInvalidationReceived.Begins.Count == 1 && maxInvalidationReceived.Ends.Count == 1,
                maxInvalidationClient, zone, host);
            Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? maxInvalidationSession));
            maxInvalidationSession!.RemoteBatchSequence = long.MaxValue - 1;
            var ackGate = new TaskCompletionSource<ProgressInvalidationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.AckGate = ackGate;
            int beginsBeforeMaxInvalidation = maxInvalidationReceived.Begins.Count;
            int readsBeforeMaxInvalidation = api.InvalidationReads.Count;
            int queriesBeforeMaxInvalidation = api.Queries.Count;
            int acksBeforeMaxInvalidation = api.InvalidationAcks.Count;
            int commandsBeforeMaxInvalidation = api.CommandRequests.Count;
            api.QueueInvalidation(30, level: 4);
            await PumpUntil(() => api.InvalidationAcks.Count == acksBeforeMaxInvalidation + 1,
                maxInvalidationClient, zone, host);
            Assert.Equal(beginsBeforeMaxInvalidation, maxInvalidationReceived.Begins.Count);
            Assert.Equal(beginsBeforeMaxInvalidation, maxInvalidationReceived.Ends.Count);
            Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? held));
            Assert.NotNull(held!.RemoteProgressConsumer);
            var blocked = new gatewayapp::InventoryUseRequestPacket { SlotIndex = 0, ProtocolVersion = 2,
                CommandEpoch = held.RemoteCommandEpoch, Sequence = held.RemoteNextSequence, ExpectedProgressRevision = held.RemoteProgressSnapshot!.ProgressRevision };
            writer.Reset(); outbound.Write(writer, blocked); maxInvalidationPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 10; i++) { maxInvalidationClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(commandsBeforeMaxInvalidation, api.CommandRequests.Count);
            Assert.Equal(readsBeforeMaxInvalidation + 1, api.InvalidationReads.Count);
            Assert.Equal(queriesBeforeMaxInvalidation + 1, api.Queries.Count);
            ackGate.SetResult(new ProgressInvalidationResponse { Outcome = "Ok" });
            await PumpUntil(() => !host.TryGetSession(authSessionId, out _) && maxInvalidationPeer.ConnectionState == ConnectionState.Disconnected,
                maxInvalidationClient, zone, host);
            Assert.Equal(beginsBeforeMaxInvalidation + 1, maxInvalidationReceived.Begins.Count);
            Assert.Equal(beginsBeforeMaxInvalidation + 1, maxInvalidationReceived.Ends.Count);
            Assert.Equal(long.MaxValue, maxInvalidationReceived.Begins[^1].BatchSequence);
            api.AckGate = null;
            maxInvalidationClient.Stop();

            async Task SendCommand<T>(T packet, string operation) where T : class, new()
            {
                long sequence = 9 + api.CommandRequests.Count;
                int terminalCount = received.Terminals.Count;
                int batchCount = received.Begins.Count;
                SetMetadata(packet, 3, sequence, sequence - 9);
                writer.Reset(); outbound.Write(writer, packet); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                if (operation == "Gather")
                {
                    int requestsBefore = api.CommandRequests.Count;
                    await PumpUntil(() => gatherPermitRequests.Count == 1, client, zone, host!);
                    Assert.Equal(requestsBefore, api.CommandRequests.Count);
                    gatewayapp::ZoneGatherPermitGrant2Packet grant = JsonSerializer.Deserialize<gatewayapp::ZoneGatherPermitGrant2Packet>(JsonSerializer.Serialize(gatherPermitRequests[0]))!;
                    var grantWriter = new NetDataWriter(); zoneProcessor.Write(grantWriter, grant); gatewayZonePeer!.Send(grantWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                }
                bool CommandCompleted() => api.CommandRequests.Count == sequence - 8 && received.Terminals.Count > terminalCount && received.Begins.Count == batchCount + 1 && received.Ends.Count == batchCount + 1;
                for (int i = 0; i < 1500 && !CommandCompleted(); i++) { client.PollEvents(); zone.PollEvents(); host!.Tick(); await Task.Delay(2); }
                Assert.True(CommandCompleted(), $"Command timeout: operation={operation}, http={api.CommandRequests.Count}, terminals={received.Terminals.Count}, begins={received.Begins.Count}, ends={received.Ends.Count}, permits={gatherPermitRequests.Count}, releases={gatherPermitReleases.Count}, reads={api.InvalidationReads.Count}, queries={api.Queries.Count}, acks={api.InvalidationAcks.Count}");
                ProgressTerminalPacket terminal = received.Terminals[^1];
                Assert.Equal((2, operation, "Ok", true, 3, sequence, sequence + 1), (terminal.ProtocolVersion, terminal.Operation, terminal.Outcome, terminal.Recorded, terminal.CommandEpoch, terminal.RequestedSequence, terminal.NextSequence));
                ProgressStateBatchBeginPacket begin = received.Begins[^1];
                ProgressStateBatchEndPacket end = received.Ends[^1];
                Assert.Equal(batchCount + 1, begin.BatchSequence);
                Assert.Equal((2, operation == "Gather" ? 3 : 2, operation == "Gather" ? "" : operation,
                    operation == "Gather" ? 0L : 3L, operation == "Gather" ? 0L : sequence, terminal.ProgressRevision,
                    operation == "Gather" ? 127 : CommandDomainMask(operation)),
                    (begin.ProtocolVersion, begin.Kind, begin.Operation, begin.CommandEpoch, begin.RequestedSequence, begin.ProgressRevision, begin.ChangedDomainMask));
                Assert.Equal(BatchFields(begin), BatchFields(end));
                Assert.True(received.Order.LastIndexOf(typeof(ProgressStateBatchEndPacket)) < received.Order.LastIndexOf(typeof(ProgressTerminalPacket)));
                if (operation == "Gather")
                {
                    Assert.Single(gatherPermitReleases);
                    Assert.NotEmpty(admissionCommits);
                    Assert.Equal(0, host!.PendingZoneAdmissionCommitCount);
                }
            }

            async Task SendGuild<T>(T packet) where T : class, new()
            {
                int expected = received.Rejected.Count + 1;
                writer.Reset(); outbound.Write(writer, packet); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                await PumpUntil(() => received.Rejected.Count == expected, client, zone, host!);
                Assert.Equal("RemoteGuildUnavailable", received.Rejected[^1].Reason);
            }
        }
        finally { inviteTargetCurrentClient?.Stop(); inviteTargetOldClient?.Stop(); client?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }

    [Theory]
    [InlineData(true, false, "")]
    [InlineData(true, true, "")]
    [InlineData(true, false, "attempt")]
    [InlineData(true, false, "read-generation")]
    [InlineData(true, false, "owner")]
    [InlineData(true, false, "consumer")]
    [InlineData(true, false, "peer-index")]
    public async Task ExecutableHostRemoteAcceptInviteCleanupFailureRetainsClaimWithoutPublishing(bool dockerCase, bool cleanupThrows, string staleFence)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string managerId = "00000000-0000-0000-0000-0000000004e1";
        const string authSessionId = "00000000-0000-0000-0000-0000000004c1";
        const string operation = "00000000-0000-0000-0000-0000000004c2";
        string prefix = "remote-accept-cleanup-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "cleanup-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor, autoReceipt: true);
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Cleanup", 74));
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) => SendZoneReady2(zoneProcessor, peer, ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_Cleanup", 74, zone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        Production.GatewaySession? staleSession = null;
        int cleanupCalls = 0;
        bool rejectCleanup = true;
        var api = new ProgressApiHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        var outbound = new NetPacketProcessor();
        var writer = new NetDataWriter();
        string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);

        Production.GatewayRunHandle StartHost() => Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
            security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-cleanup" : null, "host"),
            new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
            new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
            new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
            new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Cleanup", Ip = "127.0.0.1", Port = zone.LocalPort }),
            GuildInviteStoreWrapperForTesting: store => new CompletionOverrideInviteStore(store, claim =>
            {
                if (!rejectCleanup) return store.TryCompleteAcceptance(claim);
                cleanupCalls++;
                if (cleanupThrows) throw new InvalidOperationException("cleanup failure");
                if (staleFence.Length != 0)
                {
                    bool completed = store.TryCompleteAcceptance(claim);
                    switch (staleFence)
                    {
                        case "attempt": staleSession!.RemoteAttemptGeneration++; break;
                        case "read-generation": staleSession!.RemoteGuildReadGeneration++; break;
                        case "owner": staleSession!.OwnershipFencingToken++; break;
                        case "consumer": staleSession!.RemoteGuildConsumer = staleSession.RemoteGuildConsumer!.Value with { ConsumerEpoch = staleSession.RemoteGuildConsumer.Value.ConsumerEpoch + 1 }; break;
                        case "peer-index": ReplacePeerIndexWithClone(staleSession!); break;
                        default: throw new InvalidOperationException("Unknown stale fence.");
                    }
                    return completed;
                }
                return false;
            }),
            ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

        async Task<(NetManager Client, PacketCollector Received, NetPeer Peer)> ConnectAsync()
        {
            var received = new PacketCollector();
            var nextClient = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(nextClient.Start());
            NetPeer nextPeer = Assert.IsType<NetPeer>(nextClient.Connect("127.0.0.1", host!.ClientPort, connectionKey));
            await PumpUntil(() => nextPeer.ConnectionState == ConnectionState.Connected, nextClient, zone, host!);
            await SendHelloRetryingWhileRetiringAsync(nextPeer, received, writer, outbound,
                new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1, AuthToken = token },
                () => received.Accepted.Count == 1, nextClient, zone, host!);
            await PumpUntil(() => host!.TryGetSession(authSessionId, out _) && received.Accepted.Count == 1, nextClient, zone, host!);
            await PumpUntil(() => received.GuildBegins.Count == 1 && received.GuildEnds.Count == 1, nextClient, zone, host!);
            return (nextClient, received, nextPeer);
        }

        try
        {
            host = StartHost();
            (NetManager firstClient, PacketCollector firstReceived, NetPeer firstPeer) = await ConnectAsync();
            client = firstClient;
            var invites = new RedisGuildInviteStore(topology, prefix);
            Assert.True(invites.TryIssue("alice", "guild-a", "master", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow, out GuildInviteRecord offered, out _));
            Assert.True(host.TryGetSession(authSessionId, out Production.GatewaySession? before));
            long sequenceBefore = before!.RemoteGuildBatchSequence;
            int commandsBefore = api.GuildCommands.Count;
            int terminalsBefore = firstReceived.GuildTerminals.Count;
            int beginsBefore = firstReceived.GuildBegins.Count;
            int candidatesBefore = firstReceived.GuildCandidates.Count;
            staleSession = before;
            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = operation, GuildId = offered.GuildId, FromUserId = offered.FromUserId, InviteRevision = offered.Revision });
            firstPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            // Fail-closed ends the session; disconnect-first may keep the exact source retained for its durable Close.
            await PumpUntil(() => api.GuildCommands.Count == commandsBefore + 1 &&
                (!host.TryGetSession(authSessionId, out _) || Production.GateWayServer.GetNormalDisconnectCountsForTests().Retained == 1), firstClient, zone, host);
            Assert.Equal(1, cleanupCalls);
            Assert.Equal(staleFence.Length == 0, invites.TryGetPendingAcceptance("alice", authSessionId, operation, out _));
            Assert.Equal(sequenceBefore, before.RemoteGuildBatchSequence);
            Assert.Equal(terminalsBefore, firstReceived.GuildTerminals.Count);
            Assert.Equal(beginsBefore, firstReceived.GuildBegins.Count);
            Assert.Equal(candidatesBefore, firstReceived.GuildCandidates.Count);

            if (staleFence.Length != 0)
            {
                return;
            }

            rejectCleanup = false;
            firstClient.Stop();
            client = null;
            (NetManager retryClient, PacketCollector retryReceived, NetPeer retryPeer) = await ConnectAsync();
            client = retryClient;
            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = operation, GuildId = offered.GuildId, FromUserId = offered.FromUserId, InviteRevision = offered.Revision });
            retryPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == commandsBefore + 2 && retryReceived.GuildTerminals.Any(packet => packet.OperationId == operation), retryClient, zone, host);
            Assert.False(invites.TryGetPendingAcceptance("alice", authSessionId, operation, out _));
        }
        finally { client?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }


    /// <summary>
    /// Sends Hello like the product client: a SessionRetiring rejection means the previous connection's
    /// durable Close is still running, so Hello is resent until <paramref name="done"/> or another rejection.
    /// </summary>
    private static async Task SendHelloRetryingWhileRetiringAsync(NetPeer peer, PacketCollector received, NetDataWriter writer,
        NetPacketProcessor outbound, gatewayapp::SessionHello2Packet hello, Func<bool> done, NetManager client, NetManager zone,
        Production.GatewayRunHandle host)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            writer.Reset(); outbound.Write(writer, hello); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => done() || received.Rejected.Count != 0, client, zone, host);
            if (done() || received.Rejected.Any(packet => packet.Reason != "SessionRetiring")) return;
            received.Rejected.Clear();
            for (int i = 0; i < 25; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
        }
    }

    private static void ReplacePeerIndexWithClone(Production.GatewaySession session)
    {
        var clone = (Production.GatewaySession)typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null)!;
        var index = (IDictionary)typeof(Production.GateWayServer).GetField("SessionsByClient", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        index[session.ClientPeer] = clone;
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostRemoteAcceptInviteUnknownRetainsExactRedisClaimUntilRestartReplay(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string managerId = "00000000-0000-0000-0000-0000000004e2";
        const string authSessionId = "00000000-0000-0000-0000-0000000004d1";
        const string acceptedOperation = "00000000-0000-0000-0000-0000000004d2";
        const string otherOperation = "00000000-0000-0000-0000-0000000004d3";
        string prefix = "remote-accept-restart-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "restart-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        NetPeer? gatewayZonePeer = null;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            gatewayZonePeer = peer;
            SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Restart", 72);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) => SendZoneReady2(zoneProcessor, peer, ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_Restart", 72, zone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var api = new ProgressApiHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        var outbound = new NetPacketProcessor();
        var writer = new NetDataWriter();
        string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(5), authSecret);

        Production.GatewayRunHandle StartHost() => Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
            security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-restart" : null, "host"),
            new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
            new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
            new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
            new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Restart", Ip = "127.0.0.1", Port = zone.LocalPort }),
            ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

        async Task<(NetManager Client, PacketCollector Received, NetPeer Peer)> ConnectAndAdmitAsync(int expectedSessions)
        {
            var received = new PacketCollector();
            var nextClient = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(nextClient.Start());
            NetPeer peer = Assert.IsType<NetPeer>(nextClient.Connect("127.0.0.1", host!.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, nextClient, zone, host!);
            await SendHelloRetryingWhileRetiringAsync(peer, received, writer, outbound,
                new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1, AuthToken = token },
                () => api.SessionRequests.Count == expectedSessions, nextClient, zone, host!);
            Assert.Empty(received.Rejected);
            await PumpUntil(() => host!.TryGetSession(authSessionId, out _) && received.Accepted.Count == 1, nextClient, zone, host!);
            return (nextClient, received, peer);
        }

        try
        {
            host = StartHost();
            (NetManager firstClient, PacketCollector firstReceived, NetPeer firstPeer) = await ConnectAndAdmitAsync(1);
            client = firstClient;
            var invites = new RedisGuildInviteStore(topology, prefix);
            Assert.True(invites.TryIssue("alice", "guild-a", "master", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow,
                out GuildInviteRecord offered, out _));

            api.ReturnAcceptUnknownOnce = true;
            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = acceptedOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            firstPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 1, firstClient, zone, host);
            await PumpUntil(() => invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _), firstClient, zone, host);
            Assert.Empty(firstReceived.GuildTerminals);
            GuildResponse recorded = Assert.IsType<GuildResponse>(api.RecordedAccept(acceptedOperation));
            Assert.Equal(("Changed", true, "guild-a", 2), (recorded.Outcome, recorded.Recorded, recorded.GuildId, recorded.Members.Length));
            Assert.Equal(1, api.RecordedAcceptMutationCount);
            // A different master commits the kick after the target observed an unknown transport result.
            api.ApplyExternalGuildKick();

            firstClient.Stop();
            client = null;
            host.Dispose();
            host = null;

            host = StartHost();
            (NetManager secondClient, PacketCollector secondReceived, NetPeer secondPeer) = await ConnectAndAdmitAsync(2);
            client = secondClient;
            Assert.Equal(2, api.SessionRequests.Count);
            Assert.NotEqual(api.SessionRequests[0].ConsumerClaimId, api.SessionRequests[1].ConsumerClaimId);
            Assert.True(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out GuildInviteAcceptanceClaim pending));
            Assert.Equal((offered.GuildId, offered.FromUserId, offered.Revision, acceptedOperation),
                (pending.GuildId, pending.FromUserId, pending.InviteRevision, pending.OperationId));
            await PumpUntil(() => secondReceived.GuildBegins.Any(begin => begin.GuildId.Length == 0 && begin.SourceOperationId.Length == 0),
                secondClient, zone, host);

            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = otherOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 20; i++) { secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Single(api.GuildCommands);
            Assert.True(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _));
            Assert.Equal(1, api.RecordedAcceptMutationCount);

            int statesBeforeFailedReplay = secondReceived.GuildBegins.Count;
            api.ReturnOwnSnapshotUnavailableOnce = true;
            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = acceptedOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 2 && !host.TryGetSession(authSessionId, out _), secondClient, zone, host);
            Assert.Empty(secondReceived.GuildTerminals);
            Assert.Equal(statesBeforeFailedReplay, secondReceived.GuildBegins.Count);
            Assert.True(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _));

            secondClient.Stop();
            client = null;
            (NetManager thirdClient, PacketCollector thirdReceived, NetPeer thirdPeer) = await ConnectAndAdmitAsync(3);
            client = thirdClient;
            await PumpUntil(() => thirdReceived.GuildBegins.Any(begin => begin.GuildId.Length == 0 && begin.SourceOperationId.Length == 0),
                thirdClient, zone, host);
            int statesBeforeReplay = thirdReceived.GuildBegins.Count;
            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = acceptedOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            thirdPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 3 && thirdReceived.GuildTerminals.Count == 1 &&
                thirdReceived.GuildBegins.Count > statesBeforeReplay, thirdClient, zone, host);
            GuildCommandRequest replay = api.GuildCommands[^1];
            gatewayapp::GuildTerminal2Packet terminal = Assert.Single(thirdReceived.GuildTerminals);
            Assert.Equal((2, "AcceptInvite", acceptedOperation, "alice", authSessionId, offered.GuildId, offered.FromUserId, offered.Revision),
                (replay.ProtocolVersion, replay.Operation, replay.OperationId, replay.UserId, replay.AuthSessionId, replay.GuildId, replay.FromUserId, replay.InviteRevision));
            Assert.Equal(("AcceptInvite", "Changed", true, "guild-a", 3L),
                (terminal.Operation, terminal.Outcome, terminal.Recorded, terminal.GuildId, terminal.Revision));
            gatewayapp::GuildState2BeginPacket replayState = thirdReceived.GuildBegins[^1];
            gatewayapp::GuildState2EndPacket replayEnd = thirdReceived.GuildEnds.Last(end => end.BatchSequence == replayState.BatchSequence);
            Assert.Equal((string.Empty, 0L, 0, acceptedOperation),
                (replayState.GuildId, replayState.Revision, replayState.MemberCount, replayState.SourceOperationId));
            Assert.Equal(acceptedOperation, replayEnd.SourceOperationId);
            Assert.DoesNotContain(thirdReceived.GuildMembers, member => member.BatchSequence == replayState.BatchSequence);
            Assert.False(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _));
            Assert.False(invites.TryGet("alice", DateTime.UtcNow, out _));
            Assert.Equal(1, api.RecordedAcceptMutationCount);
        }
        finally { client?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostRemoteAcceptInviteUnknownDeletedRedisClaimRestartsWithRecordedLookup(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string managerId = "00000000-0000-0000-0000-0000000004e3";
        const string authSessionId = "00000000-0000-0000-0000-0000000004d1";
        const string acceptedOperation = "00000000-0000-0000-0000-0000000004d2";
        const string otherOperation = "00000000-0000-0000-0000-0000000004d3";
        string prefix = "remote-accept-restart-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "restart-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        NetPeer? gatewayZonePeer = null;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            gatewayZonePeer = peer;
            SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Restart", 72);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) => SendZoneReady2(zoneProcessor, peer, ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_Restart", 72, zone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var api = new ProgressApiHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        var outbound = new NetPacketProcessor();
        var writer = new NetDataWriter();
        string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(5), authSecret);

        Production.GatewayRunHandle StartHost() => Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
            security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-restart" : null, "host"),
            new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
            new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
            new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
            new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Restart", Ip = "127.0.0.1", Port = zone.LocalPort }),
            ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

        async Task<(NetManager Client, PacketCollector Received, NetPeer Peer)> ConnectAndAdmitAsync(int expectedSessions)
        {
            var received = new PacketCollector();
            var nextClient = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(nextClient.Start());
            NetPeer peer = Assert.IsType<NetPeer>(nextClient.Connect("127.0.0.1", host!.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, nextClient, zone, host!);
            await SendHelloRetryingWhileRetiringAsync(peer, received, writer, outbound,
                new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1, AuthToken = token },
                () => api.SessionRequests.Count == expectedSessions, nextClient, zone, host!);
            Assert.Empty(received.Rejected);
            await PumpUntil(() => host!.TryGetSession(authSessionId, out _) && received.Accepted.Count == 1, nextClient, zone, host!);
            return (nextClient, received, peer);
        }

        try
        {
            host = StartHost();
            (NetManager firstClient, PacketCollector firstReceived, NetPeer firstPeer) = await ConnectAndAdmitAsync(1);
            client = firstClient;
            var invites = new RedisGuildInviteStore(topology, prefix);
            Assert.True(invites.TryIssue("alice", "guild-a", "master", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow,
                out GuildInviteRecord offered, out _));

            api.ReturnAcceptUnknownOnce = true;
            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = acceptedOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            firstPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.GuildCommands.Count == 1, firstClient, zone, host);
            await PumpUntil(() => invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _), firstClient, zone, host);
            Assert.Empty(firstReceived.GuildTerminals);
            GuildResponse recorded = Assert.IsType<GuildResponse>(api.RecordedAccept(acceptedOperation));
            Assert.Equal(("Changed", true, "guild-a", 2), (recorded.Outcome, recorded.Recorded, recorded.GuildId, recorded.Members.Length));
            Assert.Equal(1, api.RecordedAcceptMutationCount);
            // A different master commits the kick after the target observed an unknown transport result.
            api.ApplyExternalGuildKick();
            Assert.True(topology.GetDatabase().KeyDelete(prefix + ":{gateway-realtime}:guild:invite:user:alice"));
            Assert.False(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _));

            firstClient.Stop();
            client = null;
            host.Dispose();
            host = null;

            host = StartHost();
            (NetManager secondClient, PacketCollector secondReceived, NetPeer secondPeer) = await ConnectAndAdmitAsync(2);
            client = secondClient;
            Assert.Equal(2, api.SessionRequests.Count);
            Assert.NotEqual(api.SessionRequests[0].ConsumerClaimId, api.SessionRequests[1].ConsumerClaimId);
            Assert.False(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _));
            Assert.False(invites.TryGet("alice", DateTime.UtcNow, out _));
            await PumpUntil(() => secondReceived.GuildBegins.Any(begin => begin.GuildId.Length == 0 && begin.SourceOperationId.Length == 0),
                secondClient, zone, host);

            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = otherOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 20; i++) { secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            await PumpUntil(() => api.RecordedGuildLookups.Count == 1, secondClient, zone, host);
            Assert.Single(api.GuildCommands);
            Assert.False(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _));
            Assert.Equal(1, api.RecordedAcceptMutationCount);

            int statesBeforeFailedReplay = secondReceived.GuildBegins.Count;
            api.ReturnOwnSnapshotUnavailableOnce = true;
            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = acceptedOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.RecordedGuildLookups.Count == 2 && !host.TryGetSession(authSessionId, out _), secondClient, zone, host);
            Assert.Empty(secondReceived.GuildTerminals);
            Assert.Equal(statesBeforeFailedReplay, secondReceived.GuildBegins.Count);
            Assert.False(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _));

            secondClient.Stop();
            client = null;
            (NetManager thirdClient, PacketCollector thirdReceived, NetPeer thirdPeer) = await ConnectAndAdmitAsync(3);
            client = thirdClient;
            await PumpUntil(() => thirdReceived.GuildBegins.Any(begin => begin.GuildId.Length == 0 && begin.SourceOperationId.Length == 0),
                thirdClient, zone, host);
            int statesBeforeReplay = thirdReceived.GuildBegins.Count;
            writer.Reset();
            outbound.Write(writer, new gatewayapp::GuildAcceptInviteRequest2Packet
            {
                ProtocolVersion = 2, CanonicalOperationId = acceptedOperation, GuildId = offered.GuildId,
                FromUserId = offered.FromUserId, InviteRevision = offered.Revision,
            });
            thirdPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.RecordedGuildLookups.Count == 3 && thirdReceived.GuildTerminals.Count == 1 &&
                thirdReceived.GuildBegins.Count > statesBeforeReplay, thirdClient, zone, host);
            GuildCommandRequest replay = api.RecordedGuildLookups[^1];
            gatewayapp::GuildTerminal2Packet terminal = Assert.Single(thirdReceived.GuildTerminals);
            Assert.Equal((2, "AcceptInvite", acceptedOperation, "alice", authSessionId, offered.GuildId, offered.FromUserId, offered.Revision),
                (replay.ProtocolVersion, replay.Operation, replay.OperationId, replay.UserId, replay.AuthSessionId, replay.GuildId, replay.FromUserId, replay.InviteRevision));
            Assert.Equal(("AcceptInvite", "Changed", true, "guild-a", 3L),
                (terminal.Operation, terminal.Outcome, terminal.Recorded, terminal.GuildId, terminal.Revision));
            gatewayapp::GuildState2BeginPacket replayState = thirdReceived.GuildBegins[^1];
            gatewayapp::GuildState2EndPacket replayEnd = thirdReceived.GuildEnds.Last(end => end.BatchSequence == replayState.BatchSequence);
            Assert.Equal((string.Empty, 0L, 0, acceptedOperation),
                (replayState.GuildId, replayState.Revision, replayState.MemberCount, replayState.SourceOperationId));
            Assert.Equal(acceptedOperation, replayEnd.SourceOperationId);
            Assert.DoesNotContain(thirdReceived.GuildMembers, member => member.BatchSequence == replayState.BatchSequence);
            Assert.False(invites.TryGetPendingAcceptance("alice", authSessionId, acceptedOperation, out _));
            Assert.False(invites.TryGet("alice", DateTime.UtcNow, out _));
            Assert.Equal(1, api.RecordedAcceptMutationCount);
        }
        finally { client?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHostDeferredExhaustedDisconnectBoundariesKeepPeersAndHostGenerationsIsolated(bool dockerCase)
    {
        Assert.True(dockerCase);

        // 1. A replacement peer can reclaim the auth session while the old Max terminal is still pending.
        // 3. The single Max completion has exactly one deferred physical-disconnect entry across a main-loop tick.
        DeferredExhaustedHost? rehelloHost = null;
        NetManager? replacementClient = null;
        try
        {
            rehelloHost = await StartDeferredExhaustedHostAsync("00000000-0000-0000-0000-0000000004d1");
            await rehelloHost.EnqueueMaxTerminalAsync();
            Assert.Equal(1, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
            await rehelloHost.AssertSamePeerRehelloIsRejectedAsync();

            (replacementClient, NetPeer replacementPeer, PacketCollector replacementReceived) = await rehelloHost.ConnectAndHelloAsync();
            await PumpUntil(() => rehelloHost.Host.TryGetSession(rehelloHost.AuthSessionId, out Production.GatewaySession? session) &&
                session!.RemoteBatchSequence == 1 && replacementReceived.Accepted.Count == 1,
                replacementClient, rehelloHost.Zone, rehelloHost.Host);
            Assert.Equal(ConnectionState.Connected, replacementPeer.ConnectionState);
            Assert.Equal(1, Assert.Single(replacementReceived.Begins).BatchSequence);
            Assert.Equal(1, Assert.Single(replacementReceived.Ends).BatchSequence);
            Assert.Equal(0, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
        }
        finally
        {
            replacementClient?.Stop();
            rehelloHost?.Dispose();
        }

        // 2. A peer-disconnected event before the deferred timer expires removes its exact queue entry.
        DeferredExhaustedHost? disconnectedHost = null;
        try
        {
            disconnectedHost = await StartDeferredExhaustedHostAsync("00000000-0000-0000-0000-0000000004d2");
            await disconnectedHost.EnqueueMaxTerminalAsync();
            Assert.Equal(1, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
            disconnectedHost.Client.Stop();
            for (int i = 0; i < 20 && Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount != 0; i++)
            {
                disconnectedHost.Zone.PollEvents();
                disconnectedHost.Host.Tick();
                await Task.Delay(2);
            }
            Assert.Equal(0, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
        }
        finally { disconnectedHost?.Dispose(); }

        // 4. Dispose clears deferred state.  5. A stale old-host entry cannot disconnect the next host's peer.
        DeferredExhaustedHost? oldHost = null;
        DeferredExhaustedHost? newHost = null;
        try
        {
            oldHost = await StartDeferredExhaustedHostAsync("00000000-0000-0000-0000-0000000004d3");
            await oldHost.EnqueueMaxTerminalAsync();
            Assert.Equal(1, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
            oldHost.Dispose();
            oldHost = null;
            Assert.Equal(0, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);

            newHost = await StartDeferredExhaustedHostAsync("00000000-0000-0000-0000-0000000004d4");
            for (int i = 0; i < 4; i++)
            {
                newHost.Client.PollEvents();
                newHost.Zone.PollEvents();
                newHost.Host.Tick();
                await Task.Delay(2);
            }
            Assert.Equal(ConnectionState.Connected, newHost.Peer.ConnectionState);
            Assert.True(newHost.Host.TryGetSession(newHost.AuthSessionId, out _));
            Assert.Equal(0, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
        }
        finally
        {
            newHost?.Dispose();
            oldHost?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task AdmissionFailureDeliversRejectionBeforeDeferredDisconnect(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string managerId = "00000000-0000-0000-0000-0000000004f1";
        const string authSessionId = "00000000-0000-0000-0000-0000000004f2";
        string prefix = "remote-admission-deferred-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
            SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_AdmissionDeferred", 71));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using (ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString))
            SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_AdmissionDeferred", 71, zone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var api = new DrainingSessionProgressHandler();
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-admission-deferred" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_AdmissionDeferred", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            var received = new PacketCollector();
            client = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
            var outbound = new NetPacketProcessor();
            var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "drain", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("drain", "Drain", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            // 拒否理由が先に届く。即時切断のままでは切断が先に届き、理由が失われていた。
            await PumpUntil(() => received.Rejected.Any(packet => packet.Reason == "RecoveryRequired"), client, zone, host);
            Assert.Equal(1, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
            Assert.Equal(ConnectionState.Connected, peer.ConnectionState);
            // 保留されていた物理切断が数tick後に実行される。
            await PumpUntil(() => Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount == 0, client, zone, host);
            for (int i = 0; i < 200 && peer.ConnectionState == ConnectionState.Connected; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        }
        finally { client?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task OrphanCloseRetiresDeadZoneTombstoneOnly(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string managerId = "00000000-0000-0000-0000-0000000004f5";
        const string authSessionId = "00000000-0000-0000-0000-0000000004f6";
        string prefix = "remote-orphan-close-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        var joins = new List<gatewayapp::ClientJoin2Packet>();
        NetPeer? gatewayPeer = null;
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        { gatewayPeer = peer; SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Orphan", 71); });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, _) => joins.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using (ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString))
            SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_Orphan", 71, zone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var api = new OrphanCloseProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        DateTime utcNow = DateTime.UtcNow;
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-orphan" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Orphan", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(() => utcNow);
            var received = new PacketCollector();
            client = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
            var outbound = new NetPacketProcessor();
            var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "orphan", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("orphan", "Orphan", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => joins.Count == 1, client, zone, host);
            utcNow = utcNow.AddSeconds(9);
            await PumpUntil(() => received.Rejected.Any(packet => packet.Reason == "ZoneReadyTimeout"), client, zone, host);
            Assert.Equal(1, Production.GateWayServer.RemoteInitialCleanupTombstoneCount);
            Assert.Empty(api.OrphanCloses);

            // ゾーンが現役の間は期限を過ぎても orphan-close しない。
            utcNow = utcNow.AddMinutes(11);
            for (int i = 0; i < 30; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(1, Production.GateWayServer.RemoteInitialCleanupTombstoneCount);
            Assert.Empty(api.OrphanCloses);

            // ゾーンが落ちたら orphan-close が exactly-once で飛び、tombstone が消える。
            Assert.NotNull(gatewayPeer);
            gatewayPeer!.Disconnect();
            await PumpUntil(() => api.OrphanCloses.Count == 1, client, zone, host);
            ZonePlacementResponse orphan = api.OrphanCloses[0];
            Assert.Equal(api.PreparedPlacementId, orphan.PlacementId);
            Assert.True(api.OrphanEvidenceSec >= 300);
            await PumpUntil(() => Production.GateWayServer.RemoteInitialCleanupTombstoneCount == 0, client, zone, host);
        }
        finally
        {
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(null);
            client?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose();
        }
    }

    private async Task<DeferredExhaustedHost> StartDeferredExhaustedHostAsync(string authSessionId)
    {
        const string authSecret = "test-auth-secret";
        const string connectionKey = "test-connection-key";
        const string managerId = "00000000-0000-0000-0000-0000000004e5";
        string prefix = "remote-deferred-exhausted-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret,
            "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "deferred-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
            SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Deferred", 71));
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) => SendZoneReady2(zoneProcessor, peer, ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using (ConnectionMultiplexer topology = ConnectionMultiplexer.Connect(_fixture.ConnectionString))
            SeedGhostZoneAuthority(topology.GetDatabase(), prefix, managerId, "Zone_Deferred", 71, zone.LocalPort);

        Production.GatewayRunHandle? host = null;
        NetManager? client = null;
        var api = new ProgressApiHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security, Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-deferred" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Deferred", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            var received = new PacketCollector();
            client = new NetManager(received.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
            var outbound = new NetPacketProcessor();
            var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => host.TryGetSession(authSessionId, out _) && received.Accepted.Count == 1 && received.Begins.Count == 1 && received.Ends.Count == 1,
                client, zone, host);
            return new DeferredExhaustedHost(authSessionId, authSecret, connectionKey, host, zone, client, peer, api, outbound, writer, received);
        }
        catch
        {
            client?.Stop();
            host?.Dispose();
            zone.Stop();
            api.Dispose();
            throw;
        }
    }

    private sealed class DeferredExhaustedHost : IDisposable
    {
        private readonly string _authSecret;
        private readonly string _connectionKey;
        private readonly ProgressApiHandler _api;
        private readonly NetPacketProcessor _outbound;
        private readonly NetDataWriter _writer;
        private readonly PacketCollector _received;

        internal DeferredExhaustedHost(string authSessionId, string authSecret, string connectionKey,
            Production.GatewayRunHandle host, NetManager zone, NetManager client, NetPeer peer,
            ProgressApiHandler api, NetPacketProcessor outbound, NetDataWriter writer, PacketCollector received)
        {
            AuthSessionId = authSessionId;
            _authSecret = authSecret;
            _connectionKey = connectionKey;
            Host = host;
            Zone = zone;
            Client = client;
            Peer = peer;
            _api = api;
            _outbound = outbound;
            _writer = writer;
            _received = received;
        }

        internal string AuthSessionId { get; }
        internal Production.GatewayRunHandle Host { get; }
        internal NetManager Zone { get; }
        internal NetManager Client { get; }
        internal NetPeer Peer { get; }

        internal async Task EnqueueMaxTerminalAsync()
        {
            Assert.True(Host.TryGetSession(AuthSessionId, out Production.GatewaySession? session));
            session!.RemoteBatchSequence = long.MaxValue - 1;
            int commandsBefore = _api.CommandRequests.Count;
            int batchesBefore = _received.Begins.Count;
            int terminalsBefore = _received.Terminals.Count;
            // Keep the autonomous LiteNetLib update outside the two-tick disconnect window.  Delivery here
            // therefore proves the integration host runs the executable's explicit post-tick flush.
            Host.SetClientNetworkUpdateTimeForTesting(1000);
            _api.QueueRecordedReplay(session.RemoteProgressSnapshot!.ProgressRevision + 1, level: 3);
            var command = new gatewayapp::InventoryDiscardRequestPacket { SlotIndex = 0, Count = 1 };
            SetMetadata(command, session.RemoteCommandEpoch, session.RemoteNextSequence, session.RemoteProgressSnapshot.ProgressRevision);
            _writer.Reset(); _outbound.Write(_writer, command); Peer.Send(_writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => _api.CommandRequests.Count == commandsBefore + 1 && !Host.TryGetSession(AuthSessionId, out _), Client, Zone, Host);
            for (int i = 0; i < 500 && (_received.Begins.Count != batchesBefore + 1 || _received.Ends.Count != batchesBefore + 1 ||
                _received.Terminals.Count != terminalsBefore + 1); i++)
            {
                Client.PollEvents();
                await Task.Delay(2);
            }
            Assert.Equal(batchesBefore + 1, _received.Begins.Count);
            Assert.Equal(batchesBefore + 1, _received.Ends.Count);
            Assert.Equal(terminalsBefore + 1, _received.Terminals.Count);
            Assert.Equal(ConnectionState.Connected, Peer.ConnectionState);
            // Do not advance the host once more before observing the queue: the next tick deliberately
            // decrements its physical-disconnect grace timer. The command matrix separately verifies the
            // emitted Max batch/terminal order; this fixture stays at the lifecycle boundary itself.
            Assert.Equal(1, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
        }

        internal async Task AssertSamePeerRehelloIsRejectedAsync()
        {
            int registrationsBefore = _api.SessionRequests.Count;
            _writer.Reset(); _outbound.Write(_writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(AuthSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), _authSecret) });
            Peer.Send(_writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            Client.TriggerUpdate();
            await Task.Delay(10);
            // Advance the real host once to receive the Hello.  Do not tick again while waiting for its
            // outbound packet, because the next tick is intentionally allowed to consume the final grace slot.
            Host.Tick();
            for (int i = 0; i < 100 && !_received.Rejected.Any(packet => packet.Reason == "SessionRetiring"); i++)
            {
                Client.PollEvents();
                await Task.Delay(2);
            }
            Assert.Contains(_received.Rejected, packet => packet.Reason == "SessionRetiring");
            Assert.Equal(registrationsBefore, _api.SessionRequests.Count);
            Assert.False(Host.TryGetSession(AuthSessionId, out _));
            Assert.Equal(1, Production.GateWayServer.DeferredRemoteExhaustedDisconnectCount);
        }

        internal async Task<(NetManager Client, NetPeer Peer, PacketCollector Received)> ConnectAndHelloAsync()
        {
            var nextReceived = new PacketCollector();
            var nextClient = new NetManager(nextReceived.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(nextClient.Start());
            NetPeer nextPeer = Assert.IsType<NetPeer>(nextClient.Connect("127.0.0.1", Host.ClientPort, _connectionKey));
            await PumpUntil(() => nextPeer.ConnectionState == ConnectionState.Connected, nextClient, Zone, Host);
            _writer.Reset(); _outbound.Write(_writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(AuthSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), _authSecret) });
            nextPeer.Send(_writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            return (nextClient, nextPeer, nextReceived);
        }

        public void Dispose()
        {
            Client.Stop();
            Host.Dispose();
            Zone.Stop();
            _api.Dispose();
        }
    }

    private static void ConfigureZone(EventBasedNetListener listener, string managerId, string zoneName, int zoneId,
        Action<gatewayapp::ClientJoinPacket, NetPeer, NetPacketProcessor> onJoin)
    {
        var processor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(processor);
        listener.ConnectionRequestEvent += request => request.AcceptIfKey("test-connection-key");
        processor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::ZoneRegisterPacket { ServerSecret = "test-server-secret", ZoneId = zoneId, ZoneManagerId = managerId, ZoneName = zoneName });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        processor.SubscribeReusable<gatewayapp::ClientJoinPacket, NetPeer>((packet, peer) => onJoin(packet, peer, processor));
        processor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        processor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        listener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            processor.ReadAllPackets(reader, peer);
            reader.Recycle();
        };
    }

    private static void SeedGhostZoneAuthority(IDatabase database, string prefix, string managerId, string zoneName, int zoneId, int port)
    {
        database.HashSet(prefix + ":{zone-registry}:zones", managerId,
            JsonSerializer.Serialize(new { id = managerId, z = zoneId, g = 1, n = zoneName, ip = "127.0.0.1", p = port, e = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds() }));
        database.StreamAdd(prefix + $":{{zone-registry}}:ghost-topology:{zoneId}:bus", "data", "fixture");
    }


    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_RemoteRejectsLegacyZoneRegisterWithoutRegistryOrAdmissionMutation(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000417", managerId = "00000000-0000-0000-0000-000000000418";
        string prefix = "remote-v1-register-reject-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        gatewayapp::ZoneRegisterAckPacket? acknowledgement = null;
        bool disconnected = false;
        int hellos = 0, joins = 0;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneListener.PeerDisconnectedEvent += (_, _) => disconnected = true;
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => { hellos++; SendZoneRegistration(zoneProcessor, peer, managerId, "Zone_V1Rejected", 71); });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((packet, _) => acknowledgement = ClonePacket(packet));
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((_, _) => joins++);
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        IDatabase database = redis.GetDatabase();
        SeedGhostZoneAuthority(database, prefix, managerId, "Zone_V1Rejected", 71, zone.LocalPort);
        RedisValue originalRegistry = database.HashGet(prefix + ":{zone-registry}:zones", managerId);
        Production.GatewayRunHandle? host = null;
        var handler = new ProgressRegisterHandler(request => new NormalSessionResponse
        {
            Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 1, NextSequence = 1,
            CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
            Player = new PlayerSnapshot { UserId = request.UserId, CatalogVersion = host.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                ProgressRevision = 0, Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
        });
        var collector = new PacketCollector();
        var client = new NetManager(collector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-v1-reject" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_V1Rejected", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && peer.ConnectionState != ConnectionState.Connected; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet
            {
                ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret),
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 500 && !disconnected; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(hellos > 0);
            Assert.True(disconnected);
            Assert.True(acknowledgement is null || (!acknowledgement.Accepted && acknowledgement.Reason == "ZoneRegister2 is required for remote progress."));
            Assert.Equal(0, joins); Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
            Assert.Equal(originalRegistry, database.HashGet(prefix + ":{zone-registry}:zones", managerId));
        }
        finally { client.Stop(); host?.Dispose(); zone.Stop(); handler.Dispose(); }
    }


    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2ReadyDeadlineBeginsAtFirstJoinAndDoesNotExtendBeforeLateReady(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000450", managerId = "00000000-0000-0000-0000-000000000451";
        string prefix = "remote-c2-deadline-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        NetPeer? zonePeer = null; gatewayapp::ClientJoin2Packet? join = null; int joins = 0;
        var cancels = new List<gatewayapp::ZoneInitialAdmissionCancel2Packet>();
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            zonePeer = peer; var writer = new NetDataWriter();
            zoneProcessor.Write(writer, new gatewayapp::ZoneRegister4Packet { ServerSecret = "test-server-secret", ZoneId = 72, ZoneManagerId = managerId, ZoneName = "Zone_C2Deadline", ZoneGeneration = 1, CoordinateProtocolVersion = 1, BootLifecycleId = Guid.Parse(managerId).ToString("N") });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, _) => { joins++; join = ClonePacket(packet); });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((packet, _) => cancels.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, "Zone_C2Deadline", 72, zone.LocalPort);
        var presence = new RedisPlayerPresenceStore(redis, prefix);
        Production.GatewayRunHandle? host = null;
        var api = new GateableC2ProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        var collector = new PacketCollector();
        var client = new NetManager(collector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        DateTime utcNow = new(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-c2-deadline" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_C2Deadline", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(() => utcNow);
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, UserId = "alice", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret) });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.PrepareCalls == 1, client, zone, host);

            utcNow = utcNow.AddSeconds(9);
            for (int i = 0; i < 30; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(0, joins); Assert.Empty(cancels); Assert.Empty(collector.Rejected);

            api.AllowPrepare();
            await PumpUntil(() => api.ActivateCalls == 1, client, zone, host);
            api.AllowActivate();
            await PumpUntil(() => join is not null, client, zone, host);
            gatewayapp::ClientJoin2Packet exact = Assert.IsType<gatewayapp::ClientJoin2Packet>(join);
            Assert.Equal(1, joins); Assert.Empty(cancels); Assert.Empty(collector.Accepted); Assert.Empty(collector.Rejected);
            Assert.False(presence.TryGet("alice", DateTime.UtcNow, out _));

            utcNow = utcNow.AddSeconds(7).AddMilliseconds(999);
            for (int i = 0; i < 30; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(1, joins); Assert.Empty(cancels); Assert.Empty(collector.Accepted); Assert.Empty(collector.Rejected);

            utcNow = utcNow.AddMilliseconds(1);
            await PumpUntil(() => cancels.Count == 1 && collector.Rejected.Count == 1, client, zone, host);
            Assert.Equal("ReadyDeadline", cancels[0].Reason); Assert.Equal("ZoneReadyTimeout", collector.Rejected[0].Reason);
            Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins); Assert.False(presence.TryGet("alice", DateTime.UtcNow, out _));

            var readyWriter = new NetDataWriter();
            zoneProcessor.Write(readyWriter, new gatewayapp::ZoneInitialAdmissionResult2Packet { ProtocolVersion = 2, Outcome = "Ready", SessionId = exact.SessionId, UserId = exact.UserId,
                AuthSessionId = exact.AuthSessionId, SessionEpoch = exact.SessionEpoch, ConsumerEpoch = exact.ConsumerEpoch, ConsumerClaimId = exact.ConsumerClaimId,
                GatewayInstanceId = exact.GatewayInstanceId, RoutingOwnerFencingToken = exact.RoutingOwnerFencingToken, PlacementId = exact.PlacementId,
                ZoneId = exact.ZoneId, ZoneName = exact.ZoneName, ZoneGeneration = exact.ZoneGeneration, AdmissionAttemptId = exact.AdmissionAttemptId, AdmissionPurpose = exact.AdmissionPurpose, TransferId = exact.TransferId });
            zonePeer!.Send(readyWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 30; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins); Assert.Single(collector.Rejected); Assert.Single(cancels);
        }
        finally { Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(null); client.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2CommittedReceiptRequiresExactTupleAfterAccepted(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000512", managerId = "00000000-0000-0000-0000-000000000513";
        const int routingZoneId = 73;
        string prefix = "remote-c2-commit-receipt-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        var oldCommits = new List<gatewayapp::ZoneAdmissionCommitted2Packet>();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor, autoReceipt: false, packet => oldCommits.Add(ClonePacket(packet)));
        var replacementListener = new EventBasedNetListener();
        var replacement = new NetManager(replacementListener) { AutoRecycle = true, ChannelsCount = 3 };
        var replacementProcessor = new NetPacketProcessor();
        var replacementCommits = new List<gatewayapp::ZoneAdmissionCommitted2Packet>();
        string? frozenCommitSessionId = null;
        SubscribeGatewayE2aOutboundPackets(replacementProcessor, autoReceipt: true, packet => replacementCommits.Add(ClonePacket(packet)),
            packet => frozenCommitSessionId is null || packet.SessionId != frozenCommitSessionId);
        NetPeer? zonePeer = null;
        NetPeer? replacementPeer = null;
        bool replacementRegistered = false;
        string replacementRegistrationReason = string.Empty;
        gatewayapp::ClientJoin2Packet? join = null;
        var replacementJoins = new List<gatewayapp::ClientJoin2Packet>();
        int oldCommitCountAtReplacement = 0;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            zonePeer = peer;
            SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_C2Commit", routingZoneId);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            join = ClonePacket(packet);
            SendZoneReady2(zoneProcessor, peer, join);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        replacementListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        replacementProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => { replacementPeer = peer; SendZoneRegistration2(replacementProcessor, peer, managerId, "Zone_C2Commit", routingZoneId); });
        replacementProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ClientJoin2Packet exact = ClonePacket(packet);
            replacementJoins.Add(exact);
            SendZoneReady2(replacementProcessor, peer, exact);
        });
        replacementProcessor.SubscribeReusable<gatewayapp::ClientJoinPacket, NetPeer>((_, _) => { });
        replacementProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        replacementProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((packet, _) =>
        {
            if (packet.Accepted && !replacementRegistered)
                oldCommitCountAtReplacement = oldCommits.Count;
            replacementRegistered = packet.Accepted;
            replacementRegistrationReason = packet.Reason;
        });
        replacementListener.NetworkReceiveEvent += (peer, reader, _, _) => { replacementProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, "Zone_C2Commit", routingZoneId, zone.LocalPort);
        Production.GatewayRunHandle? host = null;
        var api = new GateableC2ProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        var collector = new PacketCollector();
        var client = new NetManager(collector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        NetManager? secondClient = null;
        try
        {
            Assert.True(replacement.Start(0));
            var zoneManager = new OrderedZoneManager(
                new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_C2Commit", Ip = "127.0.0.1", Port = zone.LocalPort },
                new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_C2Commit", Ip = "127.0.0.1", Port = replacement.LocalPort });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-c2-commit" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2,
                zoneManager,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Assert.True(client.Start());
            NetPeer clientPeer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => clientPeer.ConnectionState == ConnectionState.Connected, client, zone, host);
            var outbound = new NetPacketProcessor();
            var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet
            {
                ProtocolVersion = 2, UserId = "commit-user", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("commit-user", "Commit User", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret),
            });
            clientPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => api.PrepareCalls == 1, client, zone, host);
            api.AllowPrepare();
            await PumpUntil(() => api.ActivateCalls == 1, client, zone, host);
            api.AllowActivate();
            // The old peer does not acknowledge the first commit, so an exact retransmission must follow.
            await PumpUntil(() => collector.Accepted.Count == 1 && oldCommits.Count >= 2, client, zone, host);
            gatewayapp::ClientJoin2Packet acceptedJoin = Assert.IsType<gatewayapp::ClientJoin2Packet>(join);
            gatewayapp::ZoneAdmissionCommitted2Packet commit = oldCommits[0];
            frozenCommitSessionId = commit.SessionId;
            Assert.Equal(2, acceptedJoin.ProtocolVersion);
            Assert.Equal(acceptedJoin.ProtocolVersion, commit.ProtocolVersion);
            Assert.Equal((acceptedJoin.SessionId, acceptedJoin.UserId, acceptedJoin.AuthSessionId, acceptedJoin.SessionEpoch, acceptedJoin.ConsumerEpoch,
                    acceptedJoin.ConsumerClaimId, acceptedJoin.GatewayInstanceId, acceptedJoin.RoutingOwnerFencingToken, acceptedJoin.PlacementId,
                    acceptedJoin.ZoneId, acceptedJoin.ZoneName, acceptedJoin.ZoneGeneration, acceptedJoin.AdmissionAttemptId),
                (commit.SessionId, commit.UserId, commit.AuthSessionId, commit.SessionEpoch, commit.ConsumerEpoch, commit.ConsumerClaimId,
                    commit.GatewayInstanceId, commit.RoutingOwnerFencingToken, commit.PlacementId, commit.ZoneId, commit.ZoneName, commit.ZoneGeneration, commit.AdmissionAttemptId));
            Assert.Equal(1, host.PendingZoneAdmissionCommitCount);

            bool IsOriginalCommit(gatewayapp::ZoneAdmissionCommitted2Packet value) =>
                value.ProtocolVersion == commit.ProtocolVersion && value.SessionId == commit.SessionId && value.UserId == commit.UserId &&
                value.AuthSessionId == commit.AuthSessionId && value.SessionEpoch == commit.SessionEpoch && value.ConsumerEpoch == commit.ConsumerEpoch &&
                value.ConsumerClaimId == commit.ConsumerClaimId && value.GatewayInstanceId == commit.GatewayInstanceId &&
                value.RoutingOwnerFencingToken == commit.RoutingOwnerFencingToken && value.PlacementId == commit.PlacementId &&
                value.ZoneId == commit.ZoneId && value.ZoneName == commit.ZoneName && value.ZoneGeneration == commit.ZoneGeneration &&
                value.AdmissionAttemptId == commit.AdmissionAttemptId && value.AdmissionPurpose == commit.AdmissionPurpose &&
                value.TransferId == commit.TransferId;

            NetPeer oldZonePeer = Assert.IsType<NetPeer>(zonePeer);
            oldZonePeer.Disconnect();
            var secondCollector = new PacketCollector(); secondClient = new NetManager(secondCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 }; Assert.True(secondClient.Start());
            NetPeer secondPeer = Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 1500 && secondPeer.ConnectionState != ConnectionState.Connected; i++) { client.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); replacement.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(ConnectionState.Connected, secondPeer.ConnectionState);
            writer.Reset();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet
            {
                ProtocolVersion = 2, UserId = "commit-replacement-user", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("commit-replacement-user", "Commit Replacement", Guid.Parse("00000000-0000-0000-0000-000000000515"), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret),
            });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && (!replacementRegistered || !replacementJoins.Any(value => value.UserId == "commit-replacement-user") || secondCollector.Accepted.Count != 1 ||
                !replacementCommits.Any(value => value.UserId == "commit-replacement-user") || host.PendingZoneAdmissionCommitCount != 1 ||
                !replacementCommits.Any(IsOriginalCommit)); i++)
            { client.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); replacement.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(replacementRegistered, $"replacement Register2 was not accepted; reason={replacementRegistrationReason}");
            Assert.Contains(replacementJoins, value => value.UserId == "commit-replacement-user");
            Assert.Single(secondCollector.Accepted);
            Assert.Contains(replacementCommits, IsOriginalCommit);
            Assert.Equal(1, host.PendingZoneAdmissionCommitCount);

            void SendCurrentReceipt(gatewayapp::ZoneAdmissionCommitted2Packet value)
            {
                var receiptWriter = new NetDataWriter();
                replacementProcessor.Write(receiptWriter, new gatewayapp::ZoneAdmissionCommittedReceipt2Packet
                {
                    ProtocolVersion = value.ProtocolVersion, SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId,
                    SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId,
                    GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken,
                    PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration,
                    AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId,
                });
                Assert.IsType<NetPeer>(replacementPeer).Send(receiptWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            }

            SendCurrentReceipt(new gatewayapp::ZoneAdmissionCommitted2Packet
            {
                ProtocolVersion = commit.ProtocolVersion, SessionId = commit.SessionId, UserId = commit.UserId, AuthSessionId = commit.AuthSessionId,
                SessionEpoch = commit.SessionEpoch, ConsumerEpoch = commit.ConsumerEpoch, ConsumerClaimId = commit.ConsumerClaimId,
                GatewayInstanceId = commit.GatewayInstanceId, RoutingOwnerFencingToken = commit.RoutingOwnerFencingToken,
                PlacementId = "00000000-0000-0000-0000-000000000514", ZoneId = commit.ZoneId, ZoneName = commit.ZoneName,
                ZoneGeneration = commit.ZoneGeneration, AdmissionAttemptId = commit.AdmissionAttemptId, AdmissionPurpose = commit.AdmissionPurpose, TransferId = commit.TransferId,
            });
            for (int i = 0; i < 30; i++) { client.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); replacement.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(1, host.PendingZoneAdmissionCommitCount);
            SendCurrentReceipt(commit);
            for (int i = 0; i < 1500 && host.PendingZoneAdmissionCommitCount != 0; i++) { client.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); replacement.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(0, host.PendingZoneAdmissionCommitCount);
            Assert.Single(collector.Accepted);
            Assert.All(oldCommits, value => Assert.True(IsOriginalCommit(value)));
            Assert.Equal(oldCommitCountAtReplacement, oldCommits.Count);
        }
        finally { client.Stop(); secondClient?.Stop(); host?.Dispose(); zone.Stop(); replacement.Stop(); api.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2WaitsForPrepareActivateAndExactZoneReadyBeforeStatePresenceOrAccepted(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000499", managerId = "00000000-0000-0000-0000-000000000498";
        string prefix = "remote-c2-host-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        var commits = new List<gatewayapp::ZoneAdmissionCommitted2Packet>();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor, onCommitted: packet => commits.Add(ClonePacket(packet)));
        NetPeer? zonePeer = null; var joins = new List<gatewayapp::ClientJoin2Packet>(); int leaves = 0;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            zonePeer = peer; var writer = new NetDataWriter();
            zoneProcessor.Write(writer, new gatewayapp::ZoneRegister4Packet { ServerSecret = "test-server-secret", ZoneId = 71, ZoneManagerId = managerId, ZoneName = "Zone_C2", ZoneGeneration = 1, CoordinateProtocolVersion = 1, BootLifecycleId = Guid.Parse(managerId).ToString("N") });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, _) => joins.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => leaves++);
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, "Zone_C2", 71, zone.LocalPort);
        var presence = new RedisPlayerPresenceStore(redis, prefix);
        Production.GatewayRunHandle? host = null;
        var api = new GateableC2ProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        api.SetGuildOwnSnapshot("alice", new GuildResponse
        {
            Outcome = "Ok", GuildId = "alice-guild", GuildName = "Alice Guild", MasterUserId = "alice", Revision = 1,
            Members = [new Seamless.Progression.GuildMemberSnapshot { UserId = "alice", JoinOrder = 1 }],
        });
        var localGuildPublishes = new ConcurrentQueue<Production.GuildRealtimeEnvelope>();
        redis.GetSubscriber().Subscribe(RedisChannel.Literal(prefix + ":realtime:guild"), (_, raw) =>
        {
            try
            {
                Production.GuildRealtimeEnvelope? envelope = JsonSerializer.Deserialize<Production.GuildRealtimeEnvelope>((string)raw!);
                if (envelope?.SourceGatewayId == "gateway-c2") localGuildPublishes.Enqueue(envelope);
            }
            catch (JsonException) { }
        });
        CountingInviteStore? inviteStore = null;
        var collector = new PacketCollector();
        var client = new NetManager(collector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        NetManager? bobClient = null;
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-c2" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, api,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_C2", Ip = "127.0.0.1", Port = zone.LocalPort }),
                GuildInviteStoreWrapperForTesting: store => inviteStore = new CountingInviteStore(store),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 100 && peer.ConnectionState != ConnectionState.Connected; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter();
            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 300 && api.PrepareCalls == 0; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(1, api.PrepareCalls); Assert.Equal(0, api.ActivateCalls); Assert.Empty(joins); Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
            api.AllowPrepare();
            for (int i = 0; i < 300 && api.ActivateCalls == 0; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(1, api.ActivateCalls); Assert.Empty(joins);
            api.AllowActivate();
            for (int i = 0; i < 300 && joins.Count == 0; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            gatewayapp::ClientJoin2Packet exact = Assert.Single(joins);
            Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
            Assert.False(presence.TryGet("alice", DateTime.UtcNow, out _));
            // A remote consumer exists before Ready, but it is not an admitted guild session.  None of the
            // six v2 client entrances may reach HTTP/store/pubsub or produce guild UDP in this interval.
            void SendGuild<T>(T packet) where T : class, new()
            {
                writer.Reset(); outbound.Write(writer, packet); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            }
            SendGuild(new gatewayapp::GuildCreateRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = "00000000-0000-0000-0000-000000000490", Name = "Pending" });
            SendGuild(new gatewayapp::GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = "00000000-0000-0000-0000-000000000491", GuildId = "g", FromUserId = "m", InviteRevision = 1 });
            SendGuild(new gatewayapp::GuildLeaveRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = "00000000-0000-0000-0000-000000000492" });
            SendGuild(new gatewayapp::GuildKickRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = "00000000-0000-0000-0000-000000000493", TargetUserId = "bob" });
            SendGuild(new gatewayapp::GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "bob" });
            SendGuild(new gatewayapp::GuildDeclineInviteRequest2Packet { ProtocolVersion = 2, GuildId = "g", FromUserId = "m", InviteRevision = 1 });
            for (int i = 0; i < 30; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Empty(collector.GuildTerminals); Assert.Empty(collector.GuildBegins); Assert.Empty(collector.GuildInvites); Assert.Empty(collector.GuildCandidates);
            Assert.Empty(api.GuildRequestPaths);
            Assert.NotNull(inviteStore);
            Assert.Equal(0, inviteStore!.Calls);
            Assert.Empty(localGuildPublishes);

            // A valid Redis offer and valid external messages still cannot read the store, call Progress, or
            // deliver UDP to the staged Alice session.
            var offers = new RedisGuildInviteStore(redis, prefix);
            Assert.True(offers.TryIssue("alice", "alice-guild", "master", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow,
                out GuildInviteRecord offered, out _));
            inviteStore.Reset();
            redis.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:guild"), JsonSerializer.Serialize(
                new Production.GuildRealtimeEnvelope(Guid.NewGuid().ToString("N"), "external-gateway", Production.GuildRealtimeKind.Invite,
                    offered.GuildId, offered.Revision, "alice", offered.FromUserId, GuildName: "Alice Guild")));
            redis.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:guild"), JsonSerializer.Serialize(
                new Production.GuildRealtimeEnvelope(Guid.NewGuid().ToString("N"), "external-gateway", Production.GuildRealtimeKind.GuildChanged,
                    "alice-guild", 2)));
            for (int i = 0; i < 60; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Empty(api.GuildRequestPaths);
            Assert.Equal(0, inviteStore.Calls);
            Assert.Empty(collector.GuildInvites); Assert.Empty(collector.GuildBegins); Assert.Empty(collector.GuildCandidates);
            Assert.Empty(localGuildPublishes);

            void SendReady(gatewayapp::ClientJoin2Packet target, string readySessionId, string userId, long epoch, string placementId, string zoneId, long generation, string? purpose = null, string? transferId = null)
            {
                var readyWriter = new NetDataWriter(); zoneProcessor.Write(readyWriter, new gatewayapp::ZoneInitialAdmissionResult2Packet { Outcome = "Ready", SessionId = readySessionId, UserId = userId, AuthSessionId = target.AuthSessionId, SessionEpoch = epoch, ConsumerEpoch = target.ConsumerEpoch, ConsumerClaimId = target.ConsumerClaimId, GatewayInstanceId = target.GatewayInstanceId, RoutingOwnerFencingToken = target.RoutingOwnerFencingToken, PlacementId = placementId, ZoneId = zoneId, ZoneName = target.ZoneName, ZoneGeneration = generation, AdmissionAttemptId = target.AdmissionAttemptId, AdmissionPurpose = purpose ?? target.AdmissionPurpose, TransferId = transferId ?? target.TransferId }); zonePeer!.Send(readyWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            }
            void AssertStillUnready()
            {
                Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins); Assert.Equal(0, leaves);
            }

            // Bob is fully admitted while Alice remains staged. His real remote mutation must proceed, but its
            // candidate broadcast has no audience on Alice's not-yet-Ready peer.
            var bobCollector = new PacketCollector();
            bobClient = new NetManager(bobCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(bobClient.Start());
            NetPeer bobPeer = Assert.IsType<NetPeer>(bobClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 300 && bobPeer.ConnectionState != ConnectionState.Connected; i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(ConnectionState.Connected, bobPeer.ConnectionState);
            string bobSessionId = "00000000-0000-0000-0000-000000000494";
            var bobWriter = new NetDataWriter();
            outbound.Write(bobWriter, new gatewayapp::SessionHello2Packet
            {
                ProtocolVersion = 2, UserId = "bob", InitialZoneId = -1,
                AuthToken = Backend.Shared.AuthTokenCodec.IssueV3("bob", "Bob", Guid.Parse(bobSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret),
            });
            bobPeer.Send(bobWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 500 && joins.Count != 2; i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            gatewayapp::ClientJoin2Packet bobJoin = Assert.Single(joins, item => item.UserId == "bob");
            SendReady(bobJoin, bobJoin.SessionId, bobJoin.UserId, bobJoin.SessionEpoch, bobJoin.PlacementId, bobJoin.ZoneId, bobJoin.ZoneGeneration);
            for (int i = 0; i < 500 && bobCollector.Accepted.Count != 1; i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Single(bobCollector.Accepted);
            // Bob の admission commit は autoReceipt により Zone 側で即座に確認応答されるが、その確定 (PendingZoneAdmissionCommitCount
            // の減少) は非同期に届く。ここで確定を待たないと、後続で Alice の不正 Ready が commit 数に影響しないことを検証する際の
            // 「before」スナップショットが Bob の commit 確定待ちの状態を拾ってしまい、確定後の値と食い違って flake する。
            for (int i = 0; i < 500 && host.PendingZoneAdmissionCommitCount != 0; i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(0, host.PendingZoneAdmissionCommitCount);
            for (int i = 0; i < 500 && api.GuildRequestPaths.Count(path => path == "/api/guild/own-snapshot") != 1; i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Single(api.GuildRequestPaths, path => path == "/api/guild/own-snapshot");
            int aliceCandidatesBeforeBobMutation = collector.GuildCandidates.Count;
            const string bobFirstOperation = "00000000-0000-0000-0000-000000000488";
            bobWriter.Reset(); outbound.Write(bobWriter, new gatewayapp::GuildCreateRequest2Packet
            { ProtocolVersion = 2, CanonicalOperationId = bobFirstOperation, Name = "Bob Guild" });
            bobPeer.Send(bobWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 500 && !bobCollector.GuildTerminals.Any(item => item.OperationId == bobFirstOperation); i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Contains(bobCollector.GuildTerminals, item => item.OperationId == bobFirstOperation && item.Outcome == "Changed");
            Assert.Contains(bobCollector.GuildBegins, item => item.GuildId == "bob-guild");
            Assert.Equal(aliceCandidatesBeforeBobMutation, collector.GuildCandidates.Count);

            int aliceCommitsBeforeWrongReady = commits.Count(value => value.AdmissionAttemptId == exact.AdmissionAttemptId);
            int pendingCommitsBeforeWrongReady = host.PendingZoneAdmissionCommitCount;
            bool ObservedBobVitals() => host.TryGetSession(bobJoin.SessionId, out Production.GatewaySession? barrierSession) && barrierSession is not null && barrierSession.RemoteCurrentHealth == 77;
            SendReady(exact, exact.SessionId, exact.UserId, exact.SessionEpoch, exact.PlacementId, exact.ZoneId, exact.ZoneGeneration, "Transfer", "00000000-0000-0000-0000-0000000000ab");
            SendReady(exact, exact.SessionId, exact.UserId, exact.SessionEpoch, exact.PlacementId, exact.ZoneId, exact.ZoneGeneration, "Initial", "00000000-0000-0000-0000-0000000000ac");
            var barrierWriter = new NetDataWriter(); zoneProcessor.Write(barrierWriter, new gatewayapp::PlayerVitalsReportPacket { SessionId = bobJoin.SessionId, CurrentHealth = 77, MaxHealth = 101 });
            zonePeer!.Send(barrierWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 500 && !ObservedBobVitals(); i++) { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(ObservedBobVitals());
            AssertStillUnready(); Assert.Equal(aliceCommitsBeforeWrongReady, commits.Count(value => value.AdmissionAttemptId == exact.AdmissionAttemptId)); Assert.Equal(pendingCommitsBeforeWrongReady, host.PendingZoneAdmissionCommitCount);

            SendReady(exact, "00000000-0000-0000-0000-000000000497", exact.UserId, exact.SessionEpoch, exact.PlacementId, exact.ZoneId, exact.ZoneGeneration);
            SendReady(exact, exact.SessionId, "mallory", exact.SessionEpoch, exact.PlacementId, exact.ZoneId, exact.ZoneGeneration);
            SendReady(exact, exact.SessionId, exact.UserId, exact.SessionEpoch + 1, exact.PlacementId, exact.ZoneId, exact.ZoneGeneration);
            SendReady(exact, exact.SessionId, exact.UserId, exact.SessionEpoch, "00000000-0000-0000-0000-000000000496", exact.ZoneId, exact.ZoneGeneration);
            SendReady(exact, exact.SessionId, exact.UserId, exact.SessionEpoch, exact.PlacementId, "00000000-0000-0000-0000-000000000495", exact.ZoneGeneration);
            SendReady(exact, exact.SessionId, exact.UserId, exact.SessionEpoch, exact.PlacementId, exact.ZoneId, 2);
            for (int i = 0; i < 30; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            AssertStillUnready();
            // A control packet arriving on the client peer has the same scalar tuple but a different zone peer.
            writer.Reset(); outbound.Write(writer, new gatewayapp::ZoneInitialAdmissionResult2Packet { Outcome = "Ready", SessionId = exact.SessionId, UserId = exact.UserId, AuthSessionId = exact.AuthSessionId, SessionEpoch = exact.SessionEpoch, ConsumerEpoch = exact.ConsumerEpoch, ConsumerClaimId = exact.ConsumerClaimId, GatewayInstanceId = exact.GatewayInstanceId, RoutingOwnerFencingToken = exact.RoutingOwnerFencingToken, PlacementId = exact.PlacementId, ZoneId = exact.ZoneId, ZoneName = exact.ZoneName, ZoneGeneration = exact.ZoneGeneration, AdmissionAttemptId = exact.AdmissionAttemptId, AdmissionPurpose = exact.AdmissionPurpose, TransferId = exact.TransferId }); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 30; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            AssertStillUnready();
            SendReady(exact, exact.SessionId, exact.UserId, exact.SessionEpoch, exact.PlacementId, exact.ZoneId, 1);
            await PumpUntil(() => collector.Accepted.Count == 1 && collector.Begins.Count == 1, client, zone, host);
            gatewayapp::ZoneAdmissionCommitted2Packet aliceCommit = Assert.Single(commits, value => value.AdmissionAttemptId == exact.AdmissionAttemptId);
            Assert.Equal(("Initial", string.Empty), (aliceCommit.AdmissionPurpose, aliceCommit.TransferId));
            Assert.True(presence.TryGet("alice", DateTime.UtcNow, out PlayerPresence admittedPresence));
            Assert.Equal((managerId, "Zone_C2", 100, 100), (admittedPresence.ZoneManagerId, admittedPresence.ZoneName, admittedPresence.CurrentHealth, admittedPresence.MaxHealth));
            await PumpUntil(() => api.GuildRequestPaths.Count(path => path == "/api/guild/own-snapshot") >= 2, client, bobClient, zone, host);
            int aliceGuildReadsBeforeChanged = api.GuildRequestPaths.Count(path => path == "/api/guild/own-snapshot");
            int aliceGuildBatchesBeforeChanged = collector.GuildBegins.Count;
            redis.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:guild"), JsonSerializer.Serialize(
                new Production.GuildRealtimeEnvelope(Guid.NewGuid().ToString("N"), "external-gateway", Production.GuildRealtimeKind.GuildChanged,
                    "alice-guild", 3)));
            await PumpUntil(() => api.GuildRequestPaths.Count(path => path == "/api/guild/own-snapshot") == aliceGuildReadsBeforeChanged + 1 &&
                collector.GuildBegins.Count == aliceGuildBatchesBeforeChanged + 1, client, bobClient, zone, host);

            int aliceInvitesBefore = collector.GuildInvites.Count;
            inviteStore.Reset();
            redis.GetSubscriber().Publish(RedisChannel.Literal(prefix + ":realtime:guild"), JsonSerializer.Serialize(
                new Production.GuildRealtimeEnvelope(Guid.NewGuid().ToString("N"), "external-gateway", Production.GuildRealtimeKind.Invite,
                    offered.GuildId, offered.Revision, "alice", offered.FromUserId, GuildName: "Alice Guild")));
            await PumpUntil(() => collector.GuildInvites.Count == aliceInvitesBefore + 1 && inviteStore.Calls == 2, client, bobClient, zone, host);
            gatewayapp::GuildInviteDelivery2Packet delivered = collector.GuildInvites[^1];
            Assert.Equal(("alice-guild", "Alice Guild", "master", offered.Revision),
                (delivered.GuildId, delivered.GuildName, delivered.FromUserId, delivered.InviteRevision));

            int aliceCandidatesBeforeAcceptedBobMutation = collector.GuildCandidates.Count;
            const string bobSecondOperation = "00000000-0000-0000-0000-000000000487";
            // A terminal reaches UDP before its bridge completion is released. Observe that documented
            // handoff directly instead of relying on a fixed number of main-loop turns.
            for (int i = 0; i < 500 && (!host.TryGetSession(bobSessionId, out Production.GatewaySession? currentBob) || currentBob!.RemoteGuildPostCommand is not null); i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(host.TryGetSession(bobSessionId, out Production.GatewaySession? bobSession));
            Assert.Null(bobSession!.RemoteGuildPostCommand);
            bobWriter.Reset(); outbound.Write(bobWriter, new gatewayapp::GuildLeaveRequest2Packet
            { ProtocolVersion = 2, CanonicalOperationId = bobSecondOperation });
            bobPeer.Send(bobWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 500 && api.GuildCommands.Count != 2; i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(2, api.GuildCommands.Count);
            for (int i = 0; i < 500 && api.GuildOwnSnapshotReads.Count(read => read.UserId == "bob") != 3; i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(3, api.GuildOwnSnapshotReads.Count(read => read.UserId == "bob"));
            Assert.True(host.TryGetSession(bobSessionId, out _));
            for (int i = 0; i < 500 && (!bobCollector.GuildTerminals.Any(item => item.OperationId == bobSecondOperation) ||
                collector.GuildCandidates.Count != aliceCandidatesBeforeAcceptedBobMutation + 1); i++)
            { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(host.TryGetSession(bobSessionId, out _));
            Assert.Contains(bobCollector.GuildTerminals, item => item.OperationId == bobSecondOperation && item.Outcome == "Changed");
            gatewayapp::GuildCandidatePacket aliceCandidate = Assert.Single(collector.GuildCandidates.Skip(aliceCandidatesBeforeAcceptedBobMutation));
            Assert.Equal((0, 1, "bob", "Zone_C2"), (aliceCandidate.CandidateIndex, aliceCandidate.CandidateCount, aliceCandidate.UserId, aliceCandidate.ZoneName));

            SendReady(exact, exact.SessionId, exact.UserId, exact.SessionEpoch, exact.PlacementId, exact.ZoneId, 1);
            for (int i = 0; i < 30; i++) { client.PollEvents(); bobClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Single(collector.Accepted); Assert.Single(collector.Begins); Assert.Equal(2, joins.Count); Assert.Equal(0, leaves);
        }
        finally { client.Stop(); bobClient?.Stop(); host?.Dispose(); zone.Stop(); api.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2TimeoutCleanupReceiptThenFreshAdmissionUsesNewConsumerAndPlacement(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000417", managerId = "00000000-0000-0000-0000-000000000418";
        const string zoneName = "Zone_C2Cleanup";
        string prefix = "remote-c2-cleanup-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        var joins = new List<gatewayapp::ClientJoin2Packet>();
        var cancels = new List<gatewayapp::ZoneInitialAdmissionCancel2Packet>();
        var proofs = new List<gatewayapp::ZoneInitialAdmissionCleanupProof2Packet>();
        var acks = new List<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet>();
        NetPeer? zonePeer = null;
        int zoneRegistrations = 0;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            zonePeer = peer;
            zoneRegistrations++;
            SendZoneRegistration2(zoneProcessor, peer, managerId, zoneName, 71);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ClientJoin2Packet exact = ClonePacket(packet);
            joins.Add(exact);
            if (joins.Count == 2) SendZoneReady2(zoneProcessor, peer, exact);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ZoneInitialAdmissionCancel2Packet cancel = ClonePacket(packet);
            cancels.Add(cancel);
            var proof = new gatewayapp::ZoneInitialAdmissionCleanupProof2Packet
            {
                SessionId = cancel.SessionId, UserId = cancel.UserId, AuthSessionId = cancel.AuthSessionId,
                SessionEpoch = cancel.SessionEpoch, ConsumerEpoch = cancel.ConsumerEpoch, ConsumerClaimId = cancel.ConsumerClaimId,
                GatewayInstanceId = cancel.GatewayInstanceId, RoutingOwnerFencingToken = cancel.RoutingOwnerFencingToken,
                PlacementId = cancel.PlacementId, ZoneId = cancel.ZoneId, ZoneName = cancel.ZoneName,
                ZoneGeneration = cancel.ZoneGeneration, AdmissionAttemptId = cancel.AdmissionAttemptId, AdmissionPurpose = cancel.AdmissionPurpose, TransferId = cancel.TransferId,
                CreateNewSucceeded = true, EventPathNeverOpened = true, LocalSealCloseSucceeded = true,
                StorageUnknown = false, ExistingJournal = false, CleanupUnknown = false,
            };
            proofs.Add(ClonePacket(proof));
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet, NetPeer>((packet, _) => acks.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, zoneName, 71, zone.LocalPort);
        var firstCollector = new PacketCollector();
        var firstClient = new NetManager(firstCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        var secondCollector = new PacketCollector();
        var secondClient = new NetManager(secondCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        Production.GatewayRunHandle? host = null;
        var handler = new CleanupProofProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        DateTime utcNow = new(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-c2-cleanup" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = zoneName, Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(() => utcNow);
            Assert.True(firstClient.Start());
            NetPeer firstPeer = Assert.IsType<NetPeer>(firstClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => firstPeer.ConnectionState == ConnectionState.Connected, firstClient, zone, host);
            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            firstPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => joins.Count == 1, firstClient, zone, host);
            gatewayapp::ClientJoin2Packet origin = Assert.Single(joins);
            Assert.Empty(firstCollector.Accepted); Assert.Empty(firstCollector.Begins);

            utcNow = utcNow.AddSeconds(9);
            await PumpUntil(() => cancels.Count == 1 && proofs.Count == 1 && firstCollector.Rejected.Count == 1, firstClient, zone, host);
            gatewayapp::ZoneInitialAdmissionCancel2Packet cancel = Assert.Single(cancels);
            gatewayapp::ZoneInitialAdmissionCleanupProof2Packet proof = Assert.Single(proofs);
            Assert.Equal(("ReadyDeadline", origin.SessionId, origin.UserId, origin.AuthSessionId, origin.SessionEpoch, origin.ConsumerEpoch, origin.ConsumerClaimId,
                origin.GatewayInstanceId, origin.RoutingOwnerFencingToken, origin.PlacementId, origin.ZoneId, origin.ZoneName, origin.ZoneGeneration, origin.AdmissionAttemptId),
                (cancel.Reason, cancel.SessionId, cancel.UserId, cancel.AuthSessionId, cancel.SessionEpoch, cancel.ConsumerEpoch, cancel.ConsumerClaimId,
                cancel.GatewayInstanceId, cancel.RoutingOwnerFencingToken, cancel.PlacementId, cancel.ZoneId, cancel.ZoneName, cancel.ZoneGeneration, cancel.AdmissionAttemptId));
            Assert.Equal((true, true, true, false, false, false), (proof.CreateNewSucceeded, proof.EventPathNeverOpened, proof.LocalSealCloseSucceeded,
                proof.StorageUnknown, proof.ExistingJournal, proof.CleanupUnknown));
            Assert.Empty(handler.CloseRequests);
            var wrongGenerationProof = ClonePacket(proof); wrongGenerationProof.ZoneGeneration++;
            var proofWriter = new NetDataWriter(); zoneProcessor.Write(proofWriter, wrongGenerationProof); Assert.IsType<NetPeer>(zonePeer).Send(proofWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 50; i++) { firstClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Empty(handler.CloseRequests);
            proofWriter.Reset(); zoneProcessor.Write(proofWriter, proof); Assert.IsType<NetPeer>(zonePeer).Send(proofWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 50; i++) { firstClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }

            Assert.True(secondClient.Start());
            NetPeer secondPeer = Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 1500 && secondPeer.ConnectionState != ConnectionState.Connected; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(ConnectionState.Connected, secondPeer.ConnectionState);
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && (handler.RegisterRequests.Count < 2 || handler.CloseRequests.Count < 1); i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(2, handler.RegisterRequests.Count);
            Assert.True(host.TryGetSession(sessionId, out Production.GatewaySession? staged));
            Assert.NotNull(staged!.RemoteProgressConsumer);
            var freshConsumer = staged.RemoteProgressConsumer!.Value;
            Assert.NotEqual(handler.RegisterRequests[0].ConsumerClaimId, freshConsumer.ConsumerClaimId);
            ZonePlacementCloseRequest close = Assert.Single(handler.CloseRequests);
            Assert.Equal(0, close.FinalSequence);
            Assert.Equal(origin.PlacementId, close.Placement.PlacementId);
            Assert.Equal(freshConsumer.ConsumerClaimId, close.Placement.ConsumerClaimId);
            Assert.Empty(secondCollector.Accepted); Assert.Empty(secondCollector.Begins); Assert.Single(joins);

            for (int i = 0; i < 1500 && acks.Count < 1; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.NotEmpty(acks);
            gatewayapp::ZoneInitialAdmissionCleanupAck2Packet droppedAck = acks[^1];
            int acksAtStableClock = acks.Count;
            for (int i = 0; i < 100; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); }
            Assert.Equal(acksAtStableClock, acks.Count);
            Assert.Equal((origin.SessionId, origin.UserId, origin.AuthSessionId, origin.SessionEpoch, origin.ConsumerEpoch, origin.ConsumerClaimId,
                origin.GatewayInstanceId, origin.RoutingOwnerFencingToken, origin.PlacementId, origin.ZoneId, origin.ZoneName, origin.ZoneGeneration, origin.AdmissionAttemptId),
                (droppedAck.SessionId, droppedAck.UserId, droppedAck.AuthSessionId, droppedAck.SessionEpoch, droppedAck.ConsumerEpoch, droppedAck.ConsumerClaimId,
                droppedAck.GatewayInstanceId, droppedAck.RoutingOwnerFencingToken, droppedAck.PlacementId, droppedAck.ZoneId, droppedAck.ZoneName, droppedAck.ZoneGeneration, droppedAck.AdmissionAttemptId));
            int acksBeforeReconnect = acks.Count;
            Assert.IsType<NetPeer>(zonePeer).Disconnect();
            for (int i = 0; i < 1500 && zoneRegistrations < 2; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(zoneRegistrations >= 2, "same-generation Zone peer did not reconnect and re-register");
            for (int i = 0; i < 1500 && acks.Count <= acksBeforeReconnect; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            gatewayapp::ZoneInitialAdmissionCleanupAck2Packet retryAck = acks[^1];
            Assert.All(acks, observed =>
            {
                Assert.Equal(droppedAck.ReceiptId, observed.ReceiptId);
                Assert.Equal((origin.SessionId, origin.UserId, origin.AuthSessionId, origin.SessionEpoch, origin.ConsumerEpoch, origin.ConsumerClaimId,
                    origin.GatewayInstanceId, origin.RoutingOwnerFencingToken, origin.PlacementId, origin.ZoneId, origin.ZoneName, origin.ZoneGeneration, origin.AdmissionAttemptId),
                    (observed.SessionId, observed.UserId, observed.AuthSessionId, observed.SessionEpoch, observed.ConsumerEpoch, observed.ConsumerClaimId,
                    observed.GatewayInstanceId, observed.RoutingOwnerFencingToken, observed.PlacementId, observed.ZoneId, observed.ZoneName, observed.ZoneGeneration, observed.AdmissionAttemptId));
            });
            Assert.Single(handler.CloseRequests);
            var receipt = new gatewayapp::ZoneInitialAdmissionCleanupAckReceipt2Packet
            {
                ReceiptId = retryAck.ReceiptId, SessionId = retryAck.SessionId, UserId = retryAck.UserId, AuthSessionId = retryAck.AuthSessionId,
                SessionEpoch = retryAck.SessionEpoch, ConsumerEpoch = retryAck.ConsumerEpoch, ConsumerClaimId = retryAck.ConsumerClaimId,
                GatewayInstanceId = retryAck.GatewayInstanceId, RoutingOwnerFencingToken = retryAck.RoutingOwnerFencingToken,
                PlacementId = retryAck.PlacementId, ZoneId = retryAck.ZoneId, ZoneName = retryAck.ZoneName,
                ZoneGeneration = retryAck.ZoneGeneration, AdmissionAttemptId = retryAck.AdmissionAttemptId, AdmissionPurpose = retryAck.AdmissionPurpose, TransferId = retryAck.TransferId,
            };
            writer.Reset(); zoneProcessor.Write(writer, receipt); Assert.IsType<NetPeer>(zonePeer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && (joins.Count < 2 || secondCollector.Accepted.Count != 1 || secondCollector.Begins.Count != 1); i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            gatewayapp::ClientJoin2Packet fresh = joins[^1];
            Assert.NotEqual(origin.PlacementId, fresh.PlacementId);
            Assert.Equal(2, handler.PrepareRequests.Count); Assert.Equal(2, handler.ActivateRequests.Count); Assert.Single(handler.CloseRequests);
            Assert.Single(secondCollector.Accepted); Assert.Single(secondCollector.Begins); Assert.Single(secondCollector.Ends);
        }
        finally
        {
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(null);
            firstClient.Stop(); secondClient.Stop(); host?.Dispose(); zone.Stop(); handler.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2HeldCloseOwnerStealLateOkWaitsForFreshOwnerBeforeAckReceiptAndAdmission(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000420", managerId = "00000000-0000-0000-0000-000000000421";
        const string zoneName = "Zone_C2HeldCloseOwnerSteal", gatewayId = "gateway-c2-held-close-owner-steal";
        string prefix = "remote-c2-held-close-owner-steal-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        var joins = new List<gatewayapp::ClientJoin2Packet>();
        var cancels = new List<gatewayapp::ZoneInitialAdmissionCancel2Packet>();
        var proofs = new List<gatewayapp::ZoneInitialAdmissionCleanupProof2Packet>();
        var acks = new List<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet>();
        NetPeer? zonePeer = null;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) =>
        {
            zonePeer = peer;
            SendZoneRegistration2(zoneProcessor, peer, managerId, zoneName, 71);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ClientJoin2Packet exact = ClonePacket(packet);
            joins.Add(exact);
            if (joins.Count == 2) SendZoneReady2(zoneProcessor, peer, exact);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((packet, _) =>
        {
            gatewayapp::ZoneInitialAdmissionCancel2Packet cancel = ClonePacket(packet);
            cancels.Add(cancel);
            proofs.Add(new gatewayapp::ZoneInitialAdmissionCleanupProof2Packet
            {
                SessionId = cancel.SessionId, UserId = cancel.UserId, AuthSessionId = cancel.AuthSessionId,
                SessionEpoch = cancel.SessionEpoch, ConsumerEpoch = cancel.ConsumerEpoch, ConsumerClaimId = cancel.ConsumerClaimId,
                GatewayInstanceId = cancel.GatewayInstanceId, RoutingOwnerFencingToken = cancel.RoutingOwnerFencingToken,
                PlacementId = cancel.PlacementId, ZoneId = cancel.ZoneId, ZoneName = cancel.ZoneName,
                ZoneGeneration = cancel.ZoneGeneration, AdmissionAttemptId = cancel.AdmissionAttemptId, AdmissionPurpose = cancel.AdmissionPurpose, TransferId = cancel.TransferId,
                CreateNewSucceeded = true, EventPathNeverOpened = true, LocalSealCloseSucceeded = true,
                StorageUnknown = false, ExistingJournal = false, CleanupUnknown = false,
            });
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet, NetPeer>((packet, _) => acks.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, zoneName, 71, zone.LocalPort);
        var firstCollector = new PacketCollector();
        var secondCollector = new PacketCollector();
        var freshCollector = new PacketCollector();
        var receiptCollector = new PacketCollector();
        var firstClient = new NetManager(firstCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        var secondClient = new NetManager(secondCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        var freshClient = new NetManager(freshCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        var receiptClient = new NetManager(receiptCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        Production.GatewayRunHandle? host = null;
        var handler = new HeldCloseCleanupProofProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        DateTime utcNow = new(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? gatewayId : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = zoneName, Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(() => utcNow);
            Assert.True(firstClient.Start());
            NetPeer firstPeer = Assert.IsType<NetPeer>(firstClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => firstPeer.ConnectionState == ConnectionState.Connected, firstClient, zone, host);
            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            firstPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => joins.Count == 1, firstClient, zone, host);
            gatewayapp::ClientJoin2Packet origin = Assert.Single(joins);
            utcNow = utcNow.AddSeconds(9);
            await PumpUntil(() => cancels.Count == 1 && proofs.Count == 1 && firstCollector.Rejected.Count == 1, firstClient, zone, host);
            gatewayapp::ZoneInitialAdmissionCleanupProof2Packet proof = Assert.Single(proofs);
            writer.Reset(); zoneProcessor.Write(writer, proof); Assert.IsType<NetPeer>(zonePeer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);

            Assert.True(secondClient.Start());
            NetPeer secondPeer = Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 1500 && secondPeer.ConnectionState != ConnectionState.Connected; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(ConnectionState.Connected, secondPeer.ConnectionState);
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && !handler.CloseStarted.Task.IsCompleted; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            ZonePlacementCloseRequest heldClose = await handler.CloseStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal((origin.PlacementId, 0L), (heldClose.Placement.PlacementId, heldClose.FinalSequence));
            Assert.Equal(2, handler.RegisterRequests.Count);
            Assert.Empty(acks); Assert.Single(joins); Assert.Empty(secondCollector.Accepted); Assert.Empty(secondCollector.Begins);
            Assert.True(host.TryGetSession(sessionId, out Production.GatewaySession? stolenSession));
            var stolenConsumer = Assert.NotNull(stolenSession!.RemoteProgressConsumer);
            Assert.Equal((stolenConsumer.ConsumerEpoch, stolenConsumer.ConsumerClaimId),
                (heldClose.Placement.ConsumerEpoch, heldClose.Placement.ConsumerClaimId));

            var owners = new RedisSessionOwnershipStore(redis, prefix);
            Assert.True(owners.TryRelease(sessionId, gatewayId, stolenSession.OwnershipFencingToken));
            Assert.True(owners.TryAcquire(sessionId, "gateway-c2-owner-steal", -1, DateTime.UtcNow, TimeSpan.FromSeconds(30), out SessionOwnership stolenOwner));
            Type serverType = typeof(Production.GatewaySecurityOptions).Assembly.GetType("GatewayServer.GateWayServer", throwOnError: true)!;
            serverType.GetField("_nextSessionLeaseRenewUtc", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .SetValue(null, DateTime.MinValue);
            for (int i = 0; i < 300 && host.TryGetSession(sessionId, out _); i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.False(host.TryGetSession(sessionId, out _));

            handler.AllowClose();
            for (int i = 0; i < 300 && !handler.CloseCompleted.Task.IsCompleted; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            await handler.CloseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            for (int i = 0; i < 100; i++) { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Single(handler.CloseRequests); Assert.Empty(acks); Assert.Single(joins);
            Assert.Empty(secondCollector.Accepted); Assert.Empty(secondCollector.Begins);
            Assert.True(owners.TryRelease(sessionId, "gateway-c2-owner-steal", stolenOwner.FencingToken));

            Assert.True(freshClient.Start());
            NetPeer freshPeer = Assert.IsType<NetPeer>(freshClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 1500 && freshPeer.ConnectionState != ConnectionState.Connected; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); freshClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(ConnectionState.Connected, freshPeer.ConnectionState);
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            freshPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && (handler.RegisterRequests.Count < 3 || acks.Count == 0); i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); freshClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.NotEmpty(acks);
            gatewayapp::ZoneInitialAdmissionCleanupAck2Packet ack = acks[^1];
            Assert.True(host.TryGetSession(sessionId, out Production.GatewaySession? freshStaged));
            var freshConsumer = Assert.NotNull(freshStaged!.RemoteProgressConsumer);
            Assert.NotEqual((stolenConsumer.ConsumerEpoch, stolenConsumer.ConsumerClaimId), (freshConsumer.ConsumerEpoch, freshConsumer.ConsumerClaimId));
            Assert.Single(handler.CloseRequests);
            Assert.Equal((origin.SessionId, origin.UserId, origin.AuthSessionId, origin.SessionEpoch, origin.ConsumerEpoch, origin.ConsumerClaimId,
                origin.GatewayInstanceId, origin.RoutingOwnerFencingToken, origin.PlacementId, origin.ZoneId, origin.ZoneName, origin.ZoneGeneration, origin.AdmissionAttemptId),
                (ack.SessionId, ack.UserId, ack.AuthSessionId, ack.SessionEpoch, ack.ConsumerEpoch, ack.ConsumerClaimId,
                ack.GatewayInstanceId, ack.RoutingOwnerFencingToken, ack.PlacementId, ack.ZoneId, ack.ZoneName, ack.ZoneGeneration, ack.AdmissionAttemptId));
            var receipt = new gatewayapp::ZoneInitialAdmissionCleanupAckReceipt2Packet
            {
                ReceiptId = ack.ReceiptId, SessionId = ack.SessionId, UserId = ack.UserId, AuthSessionId = ack.AuthSessionId,
                SessionEpoch = ack.SessionEpoch, ConsumerEpoch = ack.ConsumerEpoch, ConsumerClaimId = ack.ConsumerClaimId,
                GatewayInstanceId = ack.GatewayInstanceId, RoutingOwnerFencingToken = ack.RoutingOwnerFencingToken,
                PlacementId = ack.PlacementId, ZoneId = ack.ZoneId, ZoneName = ack.ZoneName,
                ZoneGeneration = ack.ZoneGeneration, AdmissionAttemptId = ack.AdmissionAttemptId, AdmissionPurpose = ack.AdmissionPurpose, TransferId = ack.TransferId,
            };
            Assert.True(owners.TryRelease(sessionId, gatewayId, freshStaged.OwnershipFencingToken));
            Assert.True(owners.TryAcquire(sessionId, "gateway-c2-receipt-steal", -1, DateTime.UtcNow, TimeSpan.FromSeconds(30), out SessionOwnership receiptSteal));
            serverType.GetField("_nextSessionLeaseRenewUtc", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .SetValue(null, DateTime.MinValue);
            for (int i = 0; i < 300 && host.TryGetSession(sessionId, out _); i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); freshClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.False(host.TryGetSession(sessionId, out _));
            writer.Reset(); zoneProcessor.Write(writer, receipt); Assert.IsType<NetPeer>(zonePeer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 100; i++) { firstClient.PollEvents(); secondClient.PollEvents(); freshClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Single(joins); Assert.Empty(freshCollector.Accepted); Assert.Single(handler.CloseRequests);
            Assert.True(owners.TryRelease(sessionId, "gateway-c2-receipt-steal", receiptSteal.FencingToken));

            Assert.True(receiptClient.Start());
            NetPeer receiptPeer = Assert.IsType<NetPeer>(receiptClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 1500 && receiptPeer.ConnectionState != ConnectionState.Connected; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); freshClient.PollEvents(); receiptClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            receiptPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            int acksBeforeReceiptRetry = acks.Count;
            for (int i = 0; i < 1500 && (handler.RegisterRequests.Count < 4 || acks.Count <= acksBeforeReceiptRetry); i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); freshClient.PollEvents(); receiptClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            gatewayapp::ZoneInitialAdmissionCleanupAck2Packet retryAck = acks[^1];
            Assert.Equal(ack.ReceiptId, retryAck.ReceiptId);
            writer.Reset(); zoneProcessor.Write(writer, new gatewayapp::ZoneInitialAdmissionCleanupAckReceipt2Packet
            {
                ReceiptId = retryAck.ReceiptId, SessionId = retryAck.SessionId, UserId = retryAck.UserId, AuthSessionId = retryAck.AuthSessionId,
                SessionEpoch = retryAck.SessionEpoch, ConsumerEpoch = retryAck.ConsumerEpoch, ConsumerClaimId = retryAck.ConsumerClaimId,
                GatewayInstanceId = retryAck.GatewayInstanceId, RoutingOwnerFencingToken = retryAck.RoutingOwnerFencingToken,
                PlacementId = retryAck.PlacementId, ZoneId = retryAck.ZoneId, ZoneName = retryAck.ZoneName,
                ZoneGeneration = retryAck.ZoneGeneration, AdmissionAttemptId = retryAck.AdmissionAttemptId, AdmissionPurpose = retryAck.AdmissionPurpose, TransferId = retryAck.TransferId,
            });
            Assert.IsType<NetPeer>(zonePeer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && (joins.Count < 2 || receiptCollector.Accepted.Count != 1 || receiptCollector.Begins.Count != 1); i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); freshClient.PollEvents(); receiptClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.NotEqual(origin.PlacementId, joins[^1].PlacementId);
            Assert.Equal((2, 2, 1), (handler.PrepareRequests.Count, handler.ActivateRequests.Count, handler.CloseRequests.Count));
            Assert.Single(receiptCollector.Accepted); Assert.Single(receiptCollector.Begins); Assert.Empty(secondCollector.Accepted); Assert.Empty(freshCollector.Accepted);
        }
        finally
        {
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(null);
            firstClient.Stop(); secondClient.Stop(); freshClient.Stop(); receiptClient.Stop(); host?.Dispose(); zone.Stop();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2DisposeDuringHeldCloseLateOkHasNoUdpRetireOrReplacementHostEffects(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000422", managerId = "00000000-0000-0000-0000-000000000423";
        const string zoneName = "Zone_C2DisposeHeldClose", gatewayId = "gateway-c2-dispose-held-close";
        string prefix = "remote-c2-dispose-held-close-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        var joins = new List<gatewayapp::ClientJoin2Packet>();
        var cancels = new List<gatewayapp::ZoneInitialAdmissionCancel2Packet>();
        var proofs = new List<gatewayapp::ZoneInitialAdmissionCleanupProof2Packet>();
        var acks = new List<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet>();
        NetPeer? zonePeer = null;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => { zonePeer = peer; SendZoneRegistration2(zoneProcessor, peer, managerId, zoneName, 71); });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, _) => joins.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((packet, _) =>
        {
            gatewayapp::ZoneInitialAdmissionCancel2Packet cancel = ClonePacket(packet); cancels.Add(cancel);
            proofs.Add(new gatewayapp::ZoneInitialAdmissionCleanupProof2Packet
            {
                SessionId = cancel.SessionId, UserId = cancel.UserId, AuthSessionId = cancel.AuthSessionId,
                SessionEpoch = cancel.SessionEpoch, ConsumerEpoch = cancel.ConsumerEpoch, ConsumerClaimId = cancel.ConsumerClaimId,
                GatewayInstanceId = cancel.GatewayInstanceId, RoutingOwnerFencingToken = cancel.RoutingOwnerFencingToken,
                PlacementId = cancel.PlacementId, ZoneId = cancel.ZoneId, ZoneName = cancel.ZoneName, ZoneGeneration = cancel.ZoneGeneration,
                AdmissionAttemptId = cancel.AdmissionAttemptId, AdmissionPurpose = cancel.AdmissionPurpose, TransferId = cancel.TransferId, CreateNewSucceeded = true, EventPathNeverOpened = true,
                LocalSealCloseSucceeded = true, StorageUnknown = false, ExistingJournal = false, CleanupUnknown = false,
            });
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet, NetPeer>((packet, _) => acks.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, zoneName, 71, zone.LocalPort);
        var firstCollector = new PacketCollector(); var secondCollector = new PacketCollector();
        var firstClient = new NetManager(firstCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        var secondClient = new NetManager(secondCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        Production.GatewayRunHandle? host = null;
        var handler = new HeldCloseCleanupProofProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        DateTime utcNow = new(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? gatewayId : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = zoneName, Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(() => utcNow);
            Assert.True(firstClient.Start());
            NetPeer firstPeer = Assert.IsType<NetPeer>(firstClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntil(() => firstPeer.ConnectionState == ConnectionState.Connected, firstClient, zone, host);
            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter();
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            firstPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => joins.Count == 1, firstClient, zone, host);
            utcNow = utcNow.AddSeconds(9);
            await PumpUntil(() => cancels.Count == 1 && proofs.Count == 1 && firstCollector.Rejected.Count == 1, firstClient, zone, host);
            writer.Reset(); zoneProcessor.Write(writer, Assert.Single(proofs)); Assert.IsType<NetPeer>(zonePeer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            Assert.True(secondClient.Start());
            NetPeer secondPeer = Assert.IsType<NetPeer>(secondClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            for (int i = 0; i < 1500 && secondPeer.ConnectionState != ConnectionState.Connected; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            secondPeer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && !handler.CloseStarted.Task.IsCompleted; i++)
            { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            ZonePlacementCloseRequest heldClose = await handler.CloseStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal((Assert.Single(joins).PlacementId, 0L), (heldClose.Placement.PlacementId, heldClose.FinalSequence));
            Assert.Empty(acks); Assert.Empty(secondCollector.Accepted); Assert.Empty(secondCollector.Begins);

            host.Dispose();
            host = null;
            handler.AllowClose();
            await handler.CloseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            for (int i = 0; i < 100; i++) { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); await Task.Delay(2); }
            Assert.Single(handler.CloseRequests); Assert.Empty(acks); Assert.Single(joins);
            Assert.Empty(secondCollector.Accepted); Assert.Empty(secondCollector.Begins);

            var replacementHandler = new CleanupProofProgressHandler(() => (1, "catalog"));
            using Production.GatewayRunHandle replacement = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-c2-dispose-replacement" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, replacementHandler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = zoneName, Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            for (int i = 0; i < 100; i++) { firstClient.PollEvents(); secondClient.PollEvents(); zone.PollEvents(); replacement.Tick(); await Task.Delay(2); }
            Assert.Empty(acks); Assert.Empty(replacementHandler.RegisterRequests); Assert.Empty(replacementHandler.PrepareRequests);
            Assert.Empty(replacementHandler.ActivateRequests); Assert.Empty(replacementHandler.CloseRequests);
        }
        finally
        {
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(null);
            firstClient.Stop(); secondClient.Stop(); host?.Dispose(); zone.Stop();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2CleanupSlotsHoldAtThirtyTwoUntilExactReceipt(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string managerId = "00000000-0000-0000-0000-000000000419", zoneName = "Zone_C2CleanupSlots";
        const int slots = 32;
        string prefix = "remote-c2-cleanup-slots-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener(); var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        var commitsBySession = new Dictionary<string, int>(StringComparer.Ordinal);
        SubscribeGatewayE2aOutboundPackets(zoneProcessor, autoReceipt: true, packet =>
            commitsBySession[packet.SessionId] = commitsBySession.TryGetValue(packet.SessionId, out int count) ? count + 1 : 1);
        var joins = new List<gatewayapp::ClientJoin2Packet>();
        var cancels = new List<gatewayapp::ZoneInitialAdmissionCancel2Packet>();
        var proofs = new List<gatewayapp::ZoneInitialAdmissionCleanupProof2Packet>();
        var acksByAuth = new Dictionary<string, gatewayapp::ZoneInitialAdmissionCleanupAck2Packet>(StringComparer.Ordinal);
        NetPeer? zonePeer = null;
        string? releasedAuthSessionId = null;
        string? overflowAuthSessionId = null;
        var joinsBySession = new Dictionary<string, int>(StringComparer.Ordinal);
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => { zonePeer = peer; SendZoneRegistration2(zoneProcessor, peer, managerId, zoneName, 71); });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ClientJoin2Packet exact = ClonePacket(packet); joins.Add(exact);
            int count = joinsBySession.TryGetValue(exact.SessionId, out int prior) ? prior + 1 : 1;
            joinsBySession[exact.SessionId] = count;
            if ((exact.SessionId == releasedAuthSessionId && count == 2) || exact.SessionId == overflowAuthSessionId)
                SendZoneReady2(zoneProcessor, peer, exact);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ZoneInitialAdmissionCancel2Packet cancel = ClonePacket(packet); cancels.Add(cancel);
            var proof = new gatewayapp::ZoneInitialAdmissionCleanupProof2Packet
            {
                SessionId = cancel.SessionId, UserId = cancel.UserId, AuthSessionId = cancel.AuthSessionId,
                SessionEpoch = cancel.SessionEpoch, ConsumerEpoch = cancel.ConsumerEpoch, ConsumerClaimId = cancel.ConsumerClaimId,
                GatewayInstanceId = cancel.GatewayInstanceId, RoutingOwnerFencingToken = cancel.RoutingOwnerFencingToken,
                PlacementId = cancel.PlacementId, ZoneId = cancel.ZoneId, ZoneName = cancel.ZoneName, ZoneGeneration = cancel.ZoneGeneration,
                AdmissionAttemptId = cancel.AdmissionAttemptId, AdmissionPurpose = cancel.AdmissionPurpose, TransferId = cancel.TransferId, CreateNewSucceeded = true, EventPathNeverOpened = true,
                LocalSealCloseSucceeded = true, StorageUnknown = false, ExistingJournal = false, CleanupUnknown = false,
            };
            proofs.Add(ClonePacket(proof)); var writer = new NetDataWriter(); zoneProcessor.Write(writer, proof); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet, NetPeer>((packet, _) => acksByAuth[packet.AuthSessionId] = ClonePacket(packet));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, zoneName, 71, zone.LocalPort);
        var clientCollectors = new List<PacketCollector>();
        var clientManagers = new List<NetManager>();
        Production.GatewayRunHandle? host = null;
        var handler = new CleanupProofProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        DateTime utcNow = new(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-c2-cleanup-slots" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 64), 64,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = zoneName, Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(() => utcNow);
            var peers = new List<NetPeer>(); var tokens = new List<string>(); var outbound = new NetPacketProcessor();
            for (int i = 0; i < slots; i++)
            {
                var collector = new PacketCollector(); var client = new NetManager(collector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
                Assert.True(client.Start()); clientCollectors.Add(collector); clientManagers.Add(client);
                peers.Add(Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey)));
                string authSessionId = $"00000000-0000-0000-0000-{(500 + i):D12}";
                tokens.Add(Backend.Shared.AuthTokenCodec.IssueV3("cleanup-" + i, "Cleanup", Guid.Parse(authSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret));
            }
            for (int i = 0; i < 1500 && peers.Any(peer => peer.ConnectionState != ConnectionState.Connected); i++)
            { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.All(peers, peer => Assert.Equal(ConnectionState.Connected, peer.ConnectionState));
            for (int i = 0; i < slots; i++)
            {
                var writer = new NetDataWriter(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = tokens[i], UserId = "cleanup-" + i, InitialZoneId = -1 });
                peers[i].Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            }
            for (int i = 0; i < 3000 && joins.Count < slots; i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(slots, joins.Count);
            utcNow = utcNow.AddSeconds(9);
            for (int i = 0; i < 3000 && (cancels.Count < slots || proofs.Count < slots); i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(slots, cancels.Count); Assert.Equal(slots, proofs.Count);
            for (int i = 0; i < slots; i++)
            {
                var writer = new NetDataWriter(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = tokens[i], UserId = "cleanup-" + i, InitialZoneId = -1 });
                peers[i].Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            }
            for (int i = 0; i < 5000 && (handler.CloseRequests.Count < slots || acksByAuth.Count < slots); i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(slots, handler.CloseRequests.Count); Assert.Equal(slots, acksByAuth.Count); Assert.Equal(slots, joins.Count);
            Assert.All(handler.CloseRequests, close => Assert.Equal(0, close.FinalSequence));

            var overflowCollector = new PacketCollector(); var overflowClient = new NetManager(overflowCollector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
            Assert.True(overflowClient.Start()); clientCollectors.Add(overflowCollector); clientManagers.Add(overflowClient);
            NetPeer overflowPeer = Assert.IsType<NetPeer>(overflowClient.Connect("127.0.0.1", host.ClientPort, connectionKey));
            overflowAuthSessionId = "00000000-0000-0000-0000-000000000599";
            string overflowToken = Backend.Shared.AuthTokenCodec.IssueV3("overflow", "Overflow", Guid.Parse(overflowAuthSessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            for (int i = 0; i < 1500 && overflowPeer.ConnectionState != ConnectionState.Connected; i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            var overflowWriter = new NetDataWriter(); outbound.Write(overflowWriter, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = overflowToken, UserId = "overflow", InitialZoneId = -1 }); overflowPeer.Send(overflowWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 1500 && !overflowCollector.Rejected.Any(packet => packet.Reason == "ProgressUnavailable"); i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Contains(overflowCollector.Rejected, packet => packet.Reason == "ProgressUnavailable");
            Assert.Equal(slots, handler.CloseRequests.Count); Assert.Equal(slots, joins.Count);

            releasedAuthSessionId = joins[0].AuthSessionId;
            gatewayapp::ZoneInitialAdmissionCleanupAck2Packet ack = acksByAuth[releasedAuthSessionId];
            void SendReceipt(string receiptId)
            {
                var receipt = new gatewayapp::ZoneInitialAdmissionCleanupAckReceipt2Packet { ReceiptId = receiptId, SessionId = ack.SessionId, UserId = ack.UserId,
                    AuthSessionId = ack.AuthSessionId, SessionEpoch = ack.SessionEpoch, ConsumerEpoch = ack.ConsumerEpoch, ConsumerClaimId = ack.ConsumerClaimId,
                    GatewayInstanceId = ack.GatewayInstanceId, RoutingOwnerFencingToken = ack.RoutingOwnerFencingToken, PlacementId = ack.PlacementId,
                    ZoneId = ack.ZoneId, ZoneName = ack.ZoneName, ZoneGeneration = ack.ZoneGeneration, AdmissionAttemptId = ack.AdmissionAttemptId, AdmissionPurpose = ack.AdmissionPurpose, TransferId = ack.TransferId };
                var writer = new NetDataWriter(); zoneProcessor.Write(writer, receipt); Assert.IsType<NetPeer>(zonePeer).Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            }
            SendReceipt(Guid.NewGuid().ToString("D"));
            for (int i = 0; i < 100; i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(slots, handler.CloseRequests.Count); Assert.Equal(slots, joins.Count);
            SendReceipt(ack.ReceiptId);
            for (int i = 0; i < 3000 && (!joinsBySession.TryGetValue(releasedAuthSessionId, out int count) || count < 2); i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(2, joinsBySession[releasedAuthSessionId]); Assert.Equal(slots + 1, handler.PrepareRequests.Count); Assert.Equal(slots + 1, handler.ActivateRequests.Count);
            for (int i = 0; i < 3000 && !clientCollectors.Any(collector => collector.Accepted.Any(packet => packet.SessionId == releasedAuthSessionId)); i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Contains(clientCollectors.SelectMany(collector => collector.Accepted), packet => packet.SessionId == releasedAuthSessionId);
            for (int i = 0; i < 3000 && !commitsBySession.ContainsKey(releasedAuthSessionId); i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(commitsBySession.ContainsKey(releasedAuthSessionId));
            for (int i = 0; i < 3000 && host.PendingZoneAdmissionCommitCount != 0; i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(0, host.PendingZoneAdmissionCommitCount);

            overflowWriter.Reset(); outbound.Write(overflowWriter, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = overflowToken, UserId = "overflow", InitialZoneId = -1 }); overflowPeer.Send(overflowWriter, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 3000 && (!joinsBySession.TryGetValue(overflowAuthSessionId, out int count) || count < 1) && overflowCollector.Rejected.Count < 2; i++) { foreach (NetManager client in clientManagers) client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.True(joinsBySession.TryGetValue(overflowAuthSessionId, out _),
                $"overflow join absent; rejected={overflowCollector.Rejected.Count}; lastReason={overflowCollector.Rejected.LastOrDefault()?.Reason ?? "none"}");
            Assert.Equal(1, joinsBySession[overflowAuthSessionId]);
        }
        finally
        {
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(null);
            foreach (NetManager client in clientManagers) client.Stop(); host?.Dispose(); zone.Stop(); handler.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2StorageUnknownProofNeverClosesPlacement(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000600", managerId = "00000000-0000-0000-0000-000000000601", zoneName = "Zone_C2FalseProof";
        string prefix = "remote-c2-false-proof-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret", "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/", "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString, "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener(); var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var processor = new NetPacketProcessor(); gatewayapp::ClientJoin2Packet? join = null; int cancels = 0;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        processor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => SendZoneRegistration2(processor, peer, managerId, zoneName, 71));
        processor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, _) => join = ClonePacket(packet));
        processor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((packet, peer) =>
        {
            cancels++;
            var proof = new gatewayapp::ZoneInitialAdmissionCleanupProof2Packet { SessionId = packet.SessionId, UserId = packet.UserId, AuthSessionId = packet.AuthSessionId,
                SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch, ConsumerClaimId = packet.ConsumerClaimId, GatewayInstanceId = packet.GatewayInstanceId,
                RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken, PlacementId = packet.PlacementId, ZoneId = packet.ZoneId, ZoneName = packet.ZoneName,
                ZoneGeneration = packet.ZoneGeneration, AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId, CreateNewSucceeded = true, EventPathNeverOpened = true,
                LocalSealCloseSucceeded = true, StorageUnknown = true, ExistingJournal = false, CleanupUnknown = false };
            var writer = new NetDataWriter(); processor.Write(writer, proof); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        processor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { processor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0)); using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString); SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, zoneName, 71, zone.LocalPort);
        var collector = new PacketCollector(); var client = new NetManager(collector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        Production.GatewayRunHandle? host = null; var handler = new CleanupProofProgressHandler(() => host is null ? (1, "catalog") : (host.CatalogVersion, host.CatalogFingerprint));
        DateTime utcNow = new(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-c2-false-proof" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow, new Uri("http://127.0.0.1:1"),
                Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler, new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2), 2,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = zoneName, Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(() => utcNow); Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey)); await PumpUntil(() => peer.ConnectionState == ConnectionState.Connected, client, zone, host);
            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 }); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            await PumpUntil(() => join is not null, client, zone, host); utcNow = utcNow.AddSeconds(9); await PumpUntil(() => cancels == 1, client, zone, host);
            writer.Reset(); outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 }); peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 300; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Equal(2, handler.RegisterRequests.Count); Assert.Empty(handler.CloseRequests); Assert.NotNull(join); Assert.Empty(collector.Accepted);
        }
        finally { Production.GateWayServer.SetRemoteZoneReadyDeadlineUtcNowForTests(null); client.Stop(); host?.Dispose(); zone.Stop(); handler.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2ReadyTimeoutSendsExactCancelAndIgnoresLateReady(bool dockerCase)
    {
        Assert.True(dockerCase);
        const string authSecret = "test-auth-secret", connectionKey = "test-connection-key";
        const string sessionId = "00000000-0000-0000-0000-000000000415", managerId = "00000000-0000-0000-0000-000000000416";
        string prefix = "remote-c2-timeout-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development", "AUTH_TOKEN_SECRET" => authSecret, "GATEWAY_SERVER_SECRET" => "test-server-secret",
            "GATEWAY_CONNECTION_KEY" => connectionKey, "GATEWAY_PROGRESS_MODE" => "Remote", "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "test-progress-secret", "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "test-zone-validator-secret", "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=", "GATEWAY_REALTIME_STORE" => "redis", "GATEWAY_REDIS_CONNECTION_STRING" => _fixture.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix, _ => null,
        });
        var zoneListener = new EventBasedNetListener();
        var zone = new NetManager(zoneListener) { AutoRecycle = true, ChannelsCount = 3 };
        var zoneProcessor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(zoneProcessor);
        gatewayapp::ClientJoin2Packet? join = null;
        var cancels = new List<gatewayapp::ZoneInitialAdmissionCancel2Packet>();
        NetPeer? zonePeer = null;
        zoneListener.ConnectionRequestEvent += request => request.AcceptIfKey(connectionKey);
        zoneProcessor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => { zonePeer = peer; SendZoneRegistration2(zoneProcessor, peer, managerId, "Zone_Timeout", 71); });
        zoneProcessor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, _) => join = ClonePacket(packet));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((packet, _) => cancels.Add(ClonePacket(packet)));
        zoneProcessor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        zoneListener.NetworkReceiveEvent += (peer, reader, _, _) => { zoneProcessor.ReadAllPackets(reader, peer); reader.Recycle(); };
        Assert.True(zone.Start(0));
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, "Zone_Timeout", 71, zone.LocalPort);
        var presence = new RedisPlayerPresenceStore(redis, prefix);
        Production.GatewayRunHandle? host = null;
        var handler = new ProgressRegisterHandler(request =>
        {
            Assert.NotNull(host);
            return new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 1, NextSequence = 1,
                CatalogVersion = host!.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                Player = new PlayerSnapshot { UserId = request.UserId, CatalogVersion = host.CatalogVersion, CatalogFingerprint = host.CatalogFingerprint,
                    ProgressRevision = 0, Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
            };
        });
        var collector = new PacketCollector();
        var client = new NetManager(collector.Listener) { AutoRecycle = true, ChannelsCount = 3 };
        try
        {
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "gateway-c2-timeout" : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix), DateTime.UtcNow,
                new Uri("http://127.0.0.1:1"), Production.GatewayProgressStartupPath.Remote, 0, 0, 2, handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1), 1,
                new OrderedZoneManager(new gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo { ZoneId = managerId, ZoneName = "Zone_Timeout", Ip = "127.0.0.1", Port = zone.LocalPort }),
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            string token = Backend.Shared.AuthTokenCodec.IssueV3("alice", "Alice", Guid.Parse(sessionId), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), authSecret);
            var outbound = new NetPacketProcessor(); var writer = new NetDataWriter();
            for (int i = 0; i < 100 && peer.ConnectionState != ConnectionState.Connected; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            outbound.Write(writer, new gatewayapp::SessionHello2Packet { ProtocolVersion = 2, AuthToken = token, UserId = "alice", InitialZoneId = -1 });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            for (int i = 0; i < 500 && join is null; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            gatewayapp::ClientJoin2Packet exact = Assert.IsType<gatewayapp::ClientJoin2Packet>(join);
            Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
            // Ready's 8-second deadline is shorter than the production 10-second renew interval. Force its
            // scheduler due and exercise the real main-loop renewal path while the admission is still staged.
            Type serverType = typeof(Production.GatewaySecurityOptions).Assembly.GetType("GatewayServer.GateWayServer", throwOnError: true)!;
            serverType.GetField("_nextSessionLeaseRenewUtc", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .SetValue(null, DateTime.MinValue);
            await Task.Delay(20);
            host.Tick();
            Assert.False(presence.TryGet("alice", DateTime.UtcNow, out _));
            Assert.True(host.TryGetSession(sessionId, out Production.GatewaySession? staged));
            Assert.Equal((0L, -1, 0), (staged!.RemoteBatchSequence, staged.RemoteCurrentHealth, staged.RemoteMaximumHealth));
            Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
            if (_exerciseC2RegistryFlip)
            {
                redis.GetDatabase().HashSet(prefix + ":{zone-registry}:zones", managerId,
                    JsonSerializer.Serialize(new { id = managerId, z = 71, g = 2, n = "Zone_Timeout", ip = "127.0.0.1", p = zone.LocalPort, e = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds() }));
                SendZoneRegistration2(zoneProcessor, Assert.IsType<NetPeer>(zonePeer), managerId, "Zone_Timeout", 71, 2);
                for (int i = 0; i < 50; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                SendZoneReady2(zoneProcessor, Assert.IsType<NetPeer>(zonePeer), exact);
                for (int i = 0; i < 50; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.Equal((0L, -1, 0), (staged.RemoteBatchSequence, staged.RemoteCurrentHealth, staged.RemoteMaximumHealth));
                Assert.False(presence.TryGet("alice", DateTime.UtcNow, out _)); Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
            }
            if (_exerciseC2OwnerSteal)
            {
                var owners = new RedisSessionOwnershipStore(redis, prefix);
                Assert.True(owners.TryRelease(sessionId, "gateway-c2-timeout", staged.OwnershipFencingToken));
                Assert.True(owners.TryAcquire(sessionId, "gateway-owner-steal", -1, DateTime.UtcNow, TimeSpan.FromSeconds(30), out SessionOwnership replacement));
                serverType.GetField("_nextSessionLeaseRenewUtc", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .SetValue(null, DateTime.MinValue);
                await Task.Delay(20);
                host.Tick();
                for (int i = 0; i < 100 && cancels.Count == 0; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                gatewayapp::ZoneInitialAdmissionCancel2Packet stolenCancel = Assert.Single(cancels);
                Assert.Equal("ProgressUnavailable", stolenCancel.Reason);
                Assert.Equal((exact.SessionId, exact.UserId, exact.AuthSessionId, exact.SessionEpoch, exact.ConsumerEpoch, exact.ConsumerClaimId, exact.GatewayInstanceId, exact.RoutingOwnerFencingToken, exact.PlacementId, exact.ZoneId, exact.ZoneName, exact.ZoneGeneration, exact.AdmissionAttemptId),
                    (stolenCancel.SessionId, stolenCancel.UserId, stolenCancel.AuthSessionId, stolenCancel.SessionEpoch, stolenCancel.ConsumerEpoch, stolenCancel.ConsumerClaimId, stolenCancel.GatewayInstanceId, stolenCancel.RoutingOwnerFencingToken, stolenCancel.PlacementId, stolenCancel.ZoneId, stolenCancel.ZoneName, stolenCancel.ZoneGeneration, stolenCancel.AdmissionAttemptId));
                Assert.Equal(SessionOwnershipStatus.OwnedBySelf, owners.Lookup(sessionId, "gateway-owner-steal", DateTime.UtcNow).Status);
                Assert.Equal(replacement.FencingToken, owners.Lookup(sessionId, "gateway-owner-steal", DateTime.UtcNow).Ownership.FencingToken);
                Assert.False(presence.TryGet("alice", DateTime.UtcNow, out _)); Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
                SendZoneReady2(zoneProcessor, Assert.IsType<NetPeer>(zonePeer), exact);
                for (int i = 0; i < 50; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
                return;
            }
            if (_exerciseC2PresenceFailure)
            {
                var owners = new RedisSessionOwnershipStore(redis, prefix);
                Assert.True(owners.TryAcquire("presence-conflict", "gateway-presence-conflict", -1, DateTime.UtcNow, TimeSpan.FromSeconds(30), out SessionOwnership conflictOwner));
                Assert.True(presence.TryUpsert(new PlayerPresence("alice", "presence-conflict", "gateway-presence-conflict", conflictOwner.FencingToken,
                    "other-manager", "Other", 1, 1, 1, 1, CharacterClass.Adventurer, DateTime.UtcNow), DateTime.UtcNow, TimeSpan.FromSeconds(30)));
                SendZoneReady2(zoneProcessor, Assert.IsType<NetPeer>(zonePeer), exact);
                for (int i = 0; i < 100 && cancels.Count == 0; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                gatewayapp::ZoneInitialAdmissionCancel2Packet failedCancel = Assert.Single(cancels);
                Assert.Equal("ProgressUnavailable", failedCancel.Reason);
                Assert.Equal((exact.SessionId, exact.UserId, exact.AuthSessionId, exact.SessionEpoch, exact.ConsumerEpoch, exact.ConsumerClaimId, exact.GatewayInstanceId, exact.RoutingOwnerFencingToken, exact.PlacementId, exact.ZoneId, exact.ZoneName, exact.ZoneGeneration, exact.AdmissionAttemptId),
                    (failedCancel.SessionId, failedCancel.UserId, failedCancel.AuthSessionId, failedCancel.SessionEpoch, failedCancel.ConsumerEpoch, failedCancel.ConsumerClaimId, failedCancel.GatewayInstanceId, failedCancel.RoutingOwnerFencingToken, failedCancel.PlacementId, failedCancel.ZoneId, failedCancel.ZoneName, failedCancel.ZoneGeneration, failedCancel.AdmissionAttemptId));
                Assert.True(presence.TryGet("alice", DateTime.UtcNow, out PlayerPresence preserved));
                Assert.Equal("presence-conflict", preserved.SessionId);
                Assert.Equal((0L, -1, 0), (staged.RemoteBatchSequence, staged.RemoteCurrentHealth, staged.RemoteMaximumHealth));
                Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
                SendZoneReady2(zoneProcessor, Assert.IsType<NetPeer>(zonePeer), exact);
                for (int i = 0; i < 50; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
                Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
                return;
            }
            for (int i = 0; i < 5000 && cancels.Count == 0; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            gatewayapp::ZoneInitialAdmissionCancel2Packet cancel = Assert.Single(cancels);
            Assert.Equal(("ReadyDeadline", exact.SessionId, exact.UserId, exact.AuthSessionId, exact.SessionEpoch, exact.ConsumerEpoch, exact.ConsumerClaimId,
                exact.GatewayInstanceId, exact.RoutingOwnerFencingToken, exact.PlacementId, exact.ZoneId, exact.ZoneName, exact.ZoneGeneration, exact.AdmissionAttemptId),
                (cancel.Reason, cancel.SessionId, cancel.UserId, cancel.AuthSessionId, cancel.SessionEpoch, cancel.ConsumerEpoch, cancel.ConsumerClaimId,
                cancel.GatewayInstanceId, cancel.RoutingOwnerFencingToken, cancel.PlacementId, cancel.ZoneId, cancel.ZoneName, cancel.ZoneGeneration, cancel.AdmissionAttemptId));
            if (_exerciseC2RegistryFlip)
            {
                RedisValue registered = redis.GetDatabase().HashGet(prefix + ":{zone-registry}:zones", managerId);
                using JsonDocument entry = JsonDocument.Parse(registered.ToString());
                Assert.Equal(2, entry.RootElement.GetProperty("g").GetInt32());
            }
            Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
            SendZoneReady2(zoneProcessor, Assert.IsType<NetPeer>(zonePeer), exact);
            for (int i = 0; i < 50; i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
            Assert.Empty(collector.Accepted); Assert.Empty(collector.Begins);
        }
        finally { client.Stop(); host?.Dispose(); zone.Stop(); handler.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2OwnerStealSendsExactCancelWithoutStateOrPresence(bool dockerCase)
    {
        _exerciseC2OwnerSteal = true;
        await ExecutableHost_C2ReadyTimeoutSendsExactCancelAndIgnoresLateReady(dockerCase);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2RegistryGenerationFlipRejectsOldReadyAndCancelsOldAttempt(bool dockerCase)
    {
        _exerciseC2RegistryFlip = true;
        await ExecutableHost_C2ReadyTimeoutSendsExactCancelAndIgnoresLateReady(dockerCase);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_C2PresenceFailureSendsExactCancelWithoutState(bool dockerCase)
    {
        _exerciseC2PresenceFailure = true;
        await ExecutableHost_C2ReadyTimeoutSendsExactCancelAndIgnoresLateReady(dockerCase);
    }

    private static void ConfigureRemoteZone(EventBasedNetListener listener, string managerId, string zoneName, int zoneId,
        Action<gatewayapp::ClientJoin2Packet, NetPeer, NetPacketProcessor> onInitialJoin,
        Action<gatewayapp::ClientJoinPacket, NetPeer, NetPacketProcessor>? onTransferJoin = null,
        Action<gatewayapp::ZoneNormalCloseBegin2Packet>? onNormalCloseBegin = null,
        Action<gatewayapp::ZoneSourceRetire2Packet>? onSourceRetire = null,
        Action<gatewayapp::ZoneSourceRetireConfirm2Packet>? onSourceRetireConfirm = null,
        Action<gatewayapp::ZoneTransferSkillHandoff2Packet>? onTransferHandoff = null)
    {
        var processor = new NetPacketProcessor();
        SubscribeGatewayE2aOutboundPackets(processor, onNormalCloseBegin: onNormalCloseBegin,
            onSourceRetire: onSourceRetire, onSourceRetireConfirm: onSourceRetireConfirm);
        listener.ConnectionRequestEvent += request => request.AcceptIfKey("test-connection-key");
        processor.SubscribeReusable<gatewayapp::GatewayHelloPacket, NetPeer>((_, peer) => SendZoneRegistration2(processor, peer, managerId, zoneName, zoneId));
        processor.SubscribeReusable<gatewayapp::ClientJoin2Packet, NetPeer>((packet, peer) =>
        {
            gatewayapp::ClientJoin2Packet exact = ClonePacket(packet);
            SendZoneReady2(processor, peer, exact);
            onInitialJoin(exact, peer, processor);
        });
        processor.SubscribeReusable<gatewayapp::ClientJoinPacket, NetPeer>((packet, peer) => onTransferJoin?.Invoke(packet, peer, processor));
        processor.SubscribeReusable<gatewayapp::ZoneTransferSkillHandoff2Packet, NetPeer>((packet, _) => onTransferHandoff?.Invoke(ClonePacket(packet)));
        processor.SubscribeReusable<gatewayapp::ClientLeavePacket, NetPeer>((_, _) => { });
        processor.SubscribeReusable<gatewayapp::ZoneRegisterAckPacket, NetPeer>((_, _) => { });
        listener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            processor.ReadAllPackets(reader, peer);
            reader.Recycle();
        };
    }

    private static void SendZoneReady2(NetPacketProcessor processor, NetPeer peer, gatewayapp::ClientJoin2Packet join)
    {
        var writer = new NetDataWriter();
        processor.Write(writer, new gatewayapp::ZoneInitialAdmissionResult2Packet
        {
            Outcome = "Ready", SessionId = join.SessionId, UserId = join.UserId, AuthSessionId = join.AuthSessionId,
            SessionEpoch = join.SessionEpoch, ConsumerEpoch = join.ConsumerEpoch, ConsumerClaimId = join.ConsumerClaimId,
            GatewayInstanceId = join.GatewayInstanceId, RoutingOwnerFencingToken = join.RoutingOwnerFencingToken,
            PlacementId = join.PlacementId, ZoneId = join.ZoneId, ZoneName = join.ZoneName, ZoneGeneration = join.ZoneGeneration,
            AdmissionAttemptId = join.AdmissionAttemptId, AdmissionPurpose = join.AdmissionPurpose, TransferId = join.TransferId,
        });
        peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
    }

    private sealed class ProgressRegisterHandler(Func<NormalSessionRequest, NormalSessionResponse> response) : HttpMessageHandler
    {
        internal int RegisterCalls { get; private set; }
        internal int PlacementCloseCount { get; private set; }
        internal List<string> PlacementPaths { get; } = [];
        internal HashSet<string> PlacementIds { get; } = new(StringComparer.Ordinal);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/progress/invalidations/read")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Outcome\":\"Ok\",\"Events\":[]}", Encoding.UTF8, "application/json") };
            if (request.RequestUri.AbsolutePath is "/api/progress/placements/prepare" or "/api/progress/placements/activate")
            {
                ZonePlacementRequest placement = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                PlacementPaths.Add(request.RequestUri.AbsolutePath);
                PlacementIds.Add(placement.PlacementId);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement.PlacementId }), Encoding.UTF8, "application/json") };
            }
            if(request.RequestUri.AbsolutePath=="/api/progress/placements/close")
            {
                PlacementCloseCount++;
                ZonePlacementCloseRequest close=(await JsonSerializer.DeserializeAsync<ZonePlacementCloseRequest>(
                    await request.Content!.ReadAsStreamAsync(cancellationToken),cancellationToken:cancellationToken))!;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content=new StringContent(JsonSerializer.Serialize(
                    new ZonePlacementResponse { Outcome="Ok",PlacementId=close.Placement.PlacementId }),Encoding.UTF8,"application/json") };
            }
            Assert.Equal("/api/progress/normal/session", request.RequestUri!.AbsolutePath);
            NormalSessionRequest? body = JsonSerializer.Deserialize<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken));
            Assert.NotNull(body);
            RegisterCalls++;
            NormalSessionResponse result=response(body!);
            result.ConsumerEpoch=Math.Max(result.ConsumerEpoch,RegisterCalls);
            string json = JsonSerializer.Serialize(result);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class CleanupProofProgressHandler(Func<(int Version, string Fingerprint)> catalog) : HttpMessageHandler
    {
        internal List<NormalSessionRequest> RegisterRequests { get; } = [];
        internal List<ZonePlacementRequest> PrepareRequests { get; } = [];
        internal List<ZonePlacementRequest> ActivateRequests { get; } = [];
        internal List<ZonePlacementCloseRequest> CloseRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/progress/invalidations/read") return Json(new ProgressInvalidationResponse { Outcome = "Ok", Events = [] });
            if (path == "/api/progress/normal/session")
            {
                NormalSessionRequest body = (await JsonSerializer.DeserializeAsync<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                RegisterRequests.Add(body);
                (int version, string fingerprint) = catalog();
                return Json(new NormalSessionResponse
                {
                    Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 1, NextSequence = 1,
                    CatalogVersion = version, CatalogFingerprint = fingerprint,
                    Player = new PlayerSnapshot { UserId = body.UserId, CatalogVersion = version, CatalogFingerprint = fingerprint,
                        ProgressRevision = 0, Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
                });
            }
            if (path is "/api/progress/placements/prepare" or "/api/progress/placements/activate")
            {
                ZonePlacementRequest body = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                if (path.EndsWith("prepare", StringComparison.Ordinal)) PrepareRequests.Add(body); else ActivateRequests.Add(body);
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = body.PlacementId });
            }
            if (path == "/api/progress/placements/close")
            {
                ZonePlacementCloseRequest body = (await JsonSerializer.DeserializeAsync<ZonePlacementCloseRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                CloseRequests.Add(body);
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = body.Placement.PlacementId });
            }
            throw new Xunit.Sdk.XunitException("Unexpected cleanup HTTP path: " + path);
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    /// <summary>normal/session を常に PlacementDrainRequired で返す。admission 失敗時の拒否→遅延切断を検証する。</summary>
    private sealed class DrainingSessionProgressHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/progress/invalidations/read") return Task.FromResult(Json(new ProgressInvalidationResponse { Outcome = "Ok", Events = [] }));
            if (path == "/api/progress/normal/session") return Task.FromResult(Json(new NormalSessionResponse { Outcome = "PlacementDrainRequired" }));
            throw new Xunit.Sdk.XunitException("Unexpected draining-session HTTP path: " + path);
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    /// <summary>orphan-close 用の最小 Progress。session/prepare/activate は Ok、orphan/close を記録して Ok。</summary>
    private sealed class OrphanCloseProgressHandler(Func<(int Version, string Fingerprint)> catalog) : HttpMessageHandler
    {
        internal string PreparedPlacementId = string.Empty;
        internal List<OrphanPlacementCloseRequest> OrphanCloseRequests { get; } = [];
        internal List<ZonePlacementResponse> OrphanCloses { get; } = [];
        internal long OrphanEvidenceSec => OrphanCloseRequests.Count == 0 ? 0 : OrphanCloseRequests[^1].ZoneHeartbeatExpiredForSec;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/progress/invalidations/read") return Json(new ProgressInvalidationResponse { Outcome = "Ok", Events = [] });
            if (path == "/api/progress/normal/session")
            {
                NormalSessionRequest body = (await JsonSerializer.DeserializeAsync<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                (int version, string fingerprint) = catalog();
                return Json(new NormalSessionResponse
                {
                    Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 1, NextSequence = 1,
                    CatalogVersion = version, CatalogFingerprint = fingerprint,
                    Player = new PlayerSnapshot { UserId = body.UserId, CatalogVersion = version, CatalogFingerprint = fingerprint,
                        ProgressRevision = 0, Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
                });
            }
            if (path is "/api/progress/placements/prepare" or "/api/progress/placements/activate")
            {
                ZonePlacementRequest body = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                PreparedPlacementId = body.PlacementId;
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = body.PlacementId });
            }
            if (path == "/api/progress/placements/orphan/close")
            {
                OrphanPlacementCloseRequest body = (await JsonSerializer.DeserializeAsync<OrphanPlacementCloseRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                OrphanCloseRequests.Add(body);
                var response = new ZonePlacementResponse { Outcome = "Ok", PlacementId = body.PlacementId };
                OrphanCloses.Add(response);
                return Json(response);
            }
            throw new Xunit.Sdk.XunitException("Unexpected orphan-close HTTP path: " + path);
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    /// <summary>Holds only Close(0), so the executable-host tests can deliver a real late HTTP success.</summary>
    private sealed class HeldCloseCleanupProofProgressHandler(Func<(int Version, string Fingerprint)> catalog,
        bool advanceSessionEpoch=false) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _allowClose = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<NormalSessionRequest> RegisterRequests { get; } = [];
        internal List<ZonePlacementRequest> PrepareRequests { get; } = [];
        internal List<ZonePlacementRequest> ActivateRequests { get; } = [];
        internal List<ZonePlacementCloseRequest> CloseRequests { get; } = [];
        internal TaskCompletionSource<ZonePlacementCloseRequest> CloseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CloseCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void AllowClose() => _allowClose.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/progress/invalidations/read") return Json(new ProgressInvalidationResponse { Outcome = "Ok", Events = [] });
            if (path == "/api/progress/normal/session")
            {
                NormalSessionRequest body = (await JsonSerializer.DeserializeAsync<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                RegisterRequests.Add(body);
                (int version, string fingerprint) = catalog();
                return Json(new NormalSessionResponse
                {
                    Outcome = "Ok", SessionEpoch = advanceSessionEpoch ? RegisterRequests.Count + 1 : 2,
                    ConsumerEpoch = RegisterRequests.Count, CommandEpoch = 1, NextSequence = 1,
                    CatalogVersion = version, CatalogFingerprint = fingerprint,
                    Player = new PlayerSnapshot { UserId = body.UserId, CatalogVersion = version, CatalogFingerprint = fingerprint,
                        ProgressRevision = 0, Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [],
                        Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
                });
            }
            if (path is "/api/progress/placements/prepare" or "/api/progress/placements/activate")
            {
                ZonePlacementRequest body = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                if (path.EndsWith("prepare", StringComparison.Ordinal)) PrepareRequests.Add(body); else ActivateRequests.Add(body);
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = body.PlacementId });
            }
            if (path == "/api/progress/placements/close")
            {
                ZonePlacementCloseRequest body = (await JsonSerializer.DeserializeAsync<ZonePlacementCloseRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                CloseRequests.Add(body);
                CloseStarted.TrySetResult(body);
                try
                {
                    await _allowClose.Task.ConfigureAwait(false);
                    return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = body.Placement.PlacementId });
                }
                finally { CloseCompleted.TrySetResult(); }
            }
            throw new Xunit.Sdk.XunitException("Unexpected held cleanup HTTP path: " + path);
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    private sealed class GateableC2ProgressHandler(Func<(int Version, string Fingerprint)> catalog) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _prepare = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _activate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, GuildResponse> _guildSnapshots = new(StringComparer.Ordinal);
        internal int PrepareCalls { get; private set; }
        internal int ActivateCalls { get; private set; }
        internal List<string> GuildRequestPaths { get; } = [];
        internal List<GuildCommandRequest> GuildCommands { get; } = [];
        internal List<GuildReadRequest> GuildOwnSnapshotReads { get; } = [];
        internal void AllowPrepare() => _prepare.TrySetResult();
        internal void AllowActivate() => _activate.TrySetResult();
        internal void SetGuildOwnSnapshot(string userId, GuildResponse snapshot)
            => _guildSnapshots[userId] = GuildProgressClient.Clone(snapshot);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/api/guild/", StringComparison.Ordinal)) GuildRequestPaths.Add(path);
            if (path == "/api/guild/own-snapshot")
            {
                GuildReadRequest body = (await JsonSerializer.DeserializeAsync<GuildReadRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                GuildOwnSnapshotReads.Add(body);
                return Json(_guildSnapshots.TryGetValue(body.UserId, out GuildResponse? snapshot)
                    ? GuildProgressClient.Clone(snapshot)
                    : new GuildResponse { Outcome = "InvalidState" });
            }
            if (path is "/api/guild/create" or "/api/guild/accept-invite" or "/api/guild/leave" or "/api/guild/kick")
            {
                GuildCommandRequest command = (await JsonSerializer.DeserializeAsync<GuildCommandRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                GuildCommands.Add(command);
                if (command.Operation == "Leave")
                {
                    _guildSnapshots.Remove(command.UserId);
                    return Json(new GuildResponse
                    {
                        Outcome = "Changed", Recorded = true, OperationId = command.OperationId, GuildId = command.UserId + "-guild",
                        GuildName = command.UserId == "bob" ? "Bob Guild" : command.UserId + " Guild", Revision = 2, Members = [],
                    });
                }
                GuildResponse changed = new()
                {
                    Outcome = "Changed", Recorded = true, OperationId = command.OperationId, GuildId = command.UserId + "-guild",
                    GuildName = command.Name.Length == 0 ? command.UserId + " Guild" : command.Name, MasterUserId = command.UserId, Revision = 1,
                    Members = [new Seamless.Progression.GuildMemberSnapshot { UserId = command.UserId, JoinOrder = 1 }],
                };
                SetGuildOwnSnapshot(command.UserId, new GuildResponse
                {
                    Outcome = "Ok", GuildId = changed.GuildId, GuildName = changed.GuildName, MasterUserId = changed.MasterUserId,
                    Revision = changed.Revision, Members = changed.Members,
                });
                return Json(changed);
            }
            if (path == "/api/guild/invite-eligibility") return Json(new GuildResponse { Outcome = "InvalidState" });
            if (path == "/api/progress/normal/session")
            {
                NormalSessionRequest body = (await JsonSerializer.DeserializeAsync<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                (int version, string fingerprint) = catalog();
                return Json(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 1, NextSequence = 1,
                    CatalogVersion = version, CatalogFingerprint = fingerprint, Player = new PlayerSnapshot { UserId = body.UserId, CatalogVersion = version, CatalogFingerprint = fingerprint, ProgressRevision = 0,
                        Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] } });
            }
            ZonePlacementRequest placement = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
            if (path == "/api/progress/placements/prepare") { PrepareCalls++; await _prepare.Task.WaitAsync(cancellationToken); }
            else if (path == "/api/progress/placements/activate") { ActivateCalls++; await _activate.Task.WaitAsync(cancellationToken); }
            else throw new Xunit.Sdk.XunitException("Unexpected C2 HTTP path: " + path);
            return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement.PlacementId });
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    private sealed class CompletionOverrideInviteStore(Production.IGuildInviteStore inner, Func<Production.GuildInviteAcceptanceClaim, bool> complete) : Production.IGuildInviteStore
    {
        public bool TryGet(string userId, DateTime nowUtc, out Production.GuildInviteRecord invite) => inner.TryGet(userId, nowUtc, out invite);
        public bool TryIssue(string userId, string guildId, string fromUserId, DateTime expiresUtc, DateTime nowUtc, out Production.GuildInviteRecord issued, out Production.GuildInviteRecord? replaced) => inner.TryIssue(userId, guildId, fromUserId, expiresUtc, nowUtc, out issued, out replaced);
        public bool TryConsume(string userId, string expectedGuildId, long expectedRevision, DateTime nowUtc, out Production.GuildInviteRecord invite) => inner.TryConsume(userId, expectedGuildId, expectedRevision, nowUtc, out invite);
        public bool TryRemove(string userId, long expectedRevision) => inner.TryRemove(userId, expectedRevision);
        public bool TryRemoveExact(string userId, string expectedGuildId, string expectedFromUserId, long expectedRevision) => inner.TryRemoveExact(userId, expectedGuildId, expectedFromUserId, expectedRevision);
        public bool TryClaimAcceptance(string userId, string expectedGuildId, string expectedFromUserId, long expectedRevision, string authSessionId, string operationId, DateTime nowUtc, out Production.GuildInviteAcceptanceClaim claim) => inner.TryClaimAcceptance(userId, expectedGuildId, expectedFromUserId, expectedRevision, authSessionId, operationId, nowUtc, out claim);
        public bool TryCompleteAcceptance(Production.GuildInviteAcceptanceClaim claim) => complete(claim);
        public bool TryGetPendingAcceptance(string userId, string authSessionId, string operationId, out Production.GuildInviteAcceptanceClaim claim) => inner.TryGetPendingAcceptance(userId, authSessionId, operationId, out claim);
    }

    private sealed class CountingInviteStore(Production.IGuildInviteStore inner) : Production.IGuildInviteStore
    {
        internal int Calls { get; private set; }
        internal bool ThrowOnIssue { get; set; }
        internal bool ThrowOnRemoveExact { get; set; }
        internal void Reset() => Calls = 0;
        public bool TryGet(string userId, DateTime nowUtc, out Production.GuildInviteRecord invite) { Calls++; return inner.TryGet(userId, nowUtc, out invite); }
        public bool TryIssue(string userId, string guildId, string fromUserId, DateTime expiresUtc, DateTime nowUtc, out Production.GuildInviteRecord issued, out Production.GuildInviteRecord? replaced) { Calls++; if (ThrowOnIssue) throw new TimeoutException("issue timeout"); return inner.TryIssue(userId, guildId, fromUserId, expiresUtc, nowUtc, out issued, out replaced); }
        public bool TryConsume(string userId, string expectedGuildId, long expectedRevision, DateTime nowUtc, out Production.GuildInviteRecord invite) { Calls++; return inner.TryConsume(userId, expectedGuildId, expectedRevision, nowUtc, out invite); }
        public bool TryRemove(string userId, long expectedRevision) { Calls++; return inner.TryRemove(userId, expectedRevision); }
        public bool TryRemoveExact(string userId, string expectedGuildId, string expectedFromUserId, long expectedRevision) { Calls++; if (ThrowOnRemoveExact) throw new TimeoutException("remove timeout"); return inner.TryRemoveExact(userId, expectedGuildId, expectedFromUserId, expectedRevision); }
        public bool TryClaimAcceptance(string userId, string expectedGuildId, string expectedFromUserId, long expectedRevision, string authSessionId, string operationId, DateTime nowUtc, out Production.GuildInviteAcceptanceClaim claim) { Calls++; return inner.TryClaimAcceptance(userId, expectedGuildId, expectedFromUserId, expectedRevision, authSessionId, operationId, nowUtc, out claim); }
        public bool TryCompleteAcceptance(Production.GuildInviteAcceptanceClaim claim) { Calls++; return inner.TryCompleteAcceptance(claim); }
        public bool TryGetPendingAcceptance(string userId, string authSessionId, string operationId, out Production.GuildInviteAcceptanceClaim claim) { Calls++; return inner.TryGetPendingAcceptance(userId, authSessionId, operationId, out claim); }
    }

    private sealed class ProgressApiHandler(Func<(int Version, string Fingerprint)> catalog) : HttpMessageHandler
    {
        internal List<NormalSessionRequest> SessionRequests { get; } = [];
        internal List<NormalProgressCommandEnvelope> CommandRequests { get; } = [];
        internal List<ProgressInvalidationRequest> InvalidationReads { get; } = [];
        internal List<PlayerQueryRequest> Queries { get; } = [];
        internal List<ProgressInvalidationRequest> InvalidationAcks { get; } = [];
        internal List<GuildCommandRequest> GuildCommands { get; } = [];
        internal List<GuildCommandRequest> RecordedGuildLookups { get; } = [];
        internal List<GuildReadRequest> InviteEligibilityReads { get; } = [];
        internal List<string> GuildPaths { get; } = [];
        internal TaskCompletionSource<GuildReadRequest>? InviteEligibilityStarted { get; set; }
        internal TaskCompletionSource<GuildResponse>? InviteEligibilityRelease { get; set; }
        internal TaskCompletionSource<GuildCommandRequest>? CreateStarted { get; set; }
        internal TaskCompletionSource<GuildResponse>? CreateRelease { get; set; }
        internal GuildResponse? LastGuildResponse { get; private set; }
        internal bool ReturnAcceptUnknownOnce { get; set; }
        internal bool ReturnOwnSnapshotUnavailableOnce { get; set; }
        internal int RecordedAcceptMutationCount { get; private set; }
        private readonly Dictionary<string, GuildResponse> _recordedAccepts = new(StringComparer.Ordinal);
        private long _revision;
        private GuildResponse? _guildOwnSnapshot;
        private bool _externalGuildKick;
        private ProgressInvalidation? _pendingInvalidation;
        private PlayerSnapshot? _refreshSnapshot;
        private PlayerSnapshot? _nextRecordedReplay;
        internal TaskCompletionSource<ProgressInvalidationResponse>? AckGate { get; set; }
        private string _userId = string.Empty;

        internal void QueueInvalidation(long revision, int level)
        {
            (int version, string fingerprint) = catalog();
            _refreshSnapshot = Snapshot(_userId, version, fingerprint, revision, level);
            _pendingInvalidation = new ProgressInvalidation
            {
                OutboxId = Guid.NewGuid().ToString("D"), ProgressRevision = revision, EventKind = "RemoteTest",
            };
        }

        internal void QueueRecordedReplay(long revision, int level)
        {
            (int version, string fingerprint) = catalog();
            _nextRecordedReplay = Snapshot(_userId, version, fingerprint, revision, level);
        }

        internal GuildResponse? RecordedAccept(string operationId)
            => _recordedAccepts.TryGetValue(operationId, out GuildResponse? response) ? response : null;

        internal void ApplyExternalGuildKick() { _externalGuildKick = true; _guildOwnSnapshot = null; }
        internal void SetGuildOwnSnapshot(GuildResponse snapshot) => _guildOwnSnapshot = GuildProgressClient.Clone(snapshot);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/guild/", StringComparison.Ordinal))
                GuildPaths.Add(request.RequestUri.AbsolutePath);
            if (request.RequestUri!.AbsolutePath == "/api/guild/own-snapshot")
            {
                if (ReturnOwnSnapshotUnavailableOnce)
                {
                    ReturnOwnSnapshotUnavailableOnce = false;
                    return Json(new GuildResponse { Outcome = "Unavailable" });
                }
                return Json(_guildOwnSnapshot ?? new GuildResponse { Outcome = "InvalidState" });
            }
            if (request.RequestUri.AbsolutePath == "/api/guild/recorded-command")
            {
                GuildCommandRequest lookup = (await JsonSerializer.DeserializeAsync<GuildCommandRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                RecordedGuildLookups.Add(lookup);
                return Json(lookup.Operation == "AcceptInvite" && _recordedAccepts.TryGetValue(lookup.OperationId, out GuildResponse? recorded)
                    ? recorded
                    : new GuildResponse { Outcome = "NotRecorded", OperationId = lookup.OperationId });
            }
            if (request.RequestUri.AbsolutePath is "/api/guild/create" or "/api/guild/accept-invite" or "/api/guild/leave" or "/api/guild/kick")
            {
                GuildCommandRequest guildCommand = (await JsonSerializer.DeserializeAsync<GuildCommandRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                GuildCommands.Add(guildCommand);
                if (guildCommand.Operation == "Create" && CreateRelease is not null)
                {
                    CreateStarted?.TrySetResult(guildCommand);
                    return Json(await CreateRelease.Task.WaitAsync(cancellationToken));
                }
                if (guildCommand.Operation == "Leave")
                {
                    GuildResponse left = new()
                    {
                        Outcome = "Changed", Recorded = true, OperationId = guildCommand.OperationId, GuildId = "guild-a",
                        GuildName = "Guild A", Revision = 2,
                    };
                    LastGuildResponse = left;
                    _guildOwnSnapshot = null;
                    return Json(left);
                }
                if (guildCommand.Operation == "Kick")
                {
                    GuildResponse kicked = new()
                    {
                        Outcome = "Changed", Recorded = true, OperationId = guildCommand.OperationId, GuildId = "guild-a",
                        GuildName = "Guild B", MasterUserId = guildCommand.UserId, Revision = 2,
                        Members = [new Seamless.Progression.GuildMemberSnapshot { UserId = guildCommand.UserId, JoinOrder = 1 }],
                    };
                    LastGuildResponse = kicked;
                    _guildOwnSnapshot = new GuildResponse
                    {
                        Outcome = "Ok", GuildId = kicked.GuildId, GuildName = kicked.GuildName,
                        MasterUserId = kicked.MasterUserId, Revision = kicked.Revision,
                        Members = kicked.Members.Select(member => new Seamless.Progression.GuildMemberSnapshot
                        { UserId = member.UserId, JoinOrder = member.JoinOrder }).ToArray(),
                    };
                    return Json(kicked);
                }
                if (guildCommand.Operation == "AcceptInvite")
                {
                    if (!_recordedAccepts.TryGetValue(guildCommand.OperationId, out GuildResponse? accepted))
                    {
                        accepted = new GuildResponse
                        {
                            Outcome = "Changed", Recorded = true, OperationId = guildCommand.OperationId, GuildId = "guild-a",
                            GuildName = "Guild B", MasterUserId = "master", Revision = 3,
                            Members =
                            [
                                new Seamless.Progression.GuildMemberSnapshot { UserId = "master", JoinOrder = 1 },
                                new Seamless.Progression.GuildMemberSnapshot { UserId = guildCommand.UserId, JoinOrder = 2 },
                            ],
                        };
                        _recordedAccepts.Add(guildCommand.OperationId, accepted);
                        RecordedAcceptMutationCount++;
                    }
                    LastGuildResponse = accepted;
                    if (!_externalGuildKick)
                        _guildOwnSnapshot = new GuildResponse
                        {
                            Outcome = "Ok", GuildId = accepted.GuildId, GuildName = accepted.GuildName,
                            MasterUserId = accepted.MasterUserId, Revision = accepted.Revision,
                            Members = accepted.Members.Select(member => new Seamless.Progression.GuildMemberSnapshot
                            { UserId = member.UserId, JoinOrder = member.JoinOrder }).ToArray(),
                        };
                    if (ReturnAcceptUnknownOnce)
                    {
                        ReturnAcceptUnknownOnce = false;
                        return Json(new GuildResponse { Outcome = "Unavailable", OperationId = guildCommand.OperationId });
                    }
                    return Json(accepted);
                }
                if (guildCommand.Operation != "Create")
                    return Json(new GuildResponse { Outcome = "InvalidState", Recorded = true, OperationId = guildCommand.OperationId });
                GuildResponse changed = new()
                {
                    Outcome = "Changed", Recorded = true, OperationId = guildCommand.OperationId, GuildId = "guild-a",
                    GuildName = guildCommand.Name, MasterUserId = guildCommand.UserId, Revision = 1,
                    Members = [new Seamless.Progression.GuildMemberSnapshot { UserId = guildCommand.UserId, JoinOrder = 1 }],
                };
                LastGuildResponse = changed;
                _guildOwnSnapshot = new GuildResponse
                {
                    Outcome = "Ok", GuildId = changed.GuildId, GuildName = changed.GuildName,
                    MasterUserId = changed.MasterUserId, Revision = changed.Revision,
                    Members = changed.Members.Select(member => new Seamless.Progression.GuildMemberSnapshot
                    { UserId = member.UserId, JoinOrder = member.JoinOrder }).ToArray(),
                };
                return Json(changed);
            }
            if (request.RequestUri.AbsolutePath == "/api/guild/invite-eligibility")
            {
                GuildReadRequest read = (await JsonSerializer.DeserializeAsync<GuildReadRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                InviteEligibilityReads.Add(read);
                InviteEligibilityStarted?.TrySetResult(read);
                if (InviteEligibilityRelease is not null)
                    return Json(await InviteEligibilityRelease.Task.WaitAsync(cancellationToken));
                return Json(new GuildResponse { Outcome = "InvalidState" });
            }
            if (request.RequestUri.AbsolutePath is "/api/progress/placements/prepare" or "/api/progress/placements/activate")
            {
                ZonePlacementRequest placement = (await JsonSerializer.DeserializeAsync<ZonePlacementRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement.PlacementId });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/placements/close")
            {
                ZonePlacementCloseRequest placement = (await JsonSerializer.DeserializeAsync<ZonePlacementCloseRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                return Json(new ZonePlacementResponse { Outcome = "Ok", PlacementId = placement.Placement.PlacementId });
            }
            if (request.RequestUri!.AbsolutePath == "/api/progress/normal/session")
            {
                NormalSessionRequest body = (await JsonSerializer.DeserializeAsync<NormalSessionRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                SessionRequests.Add(body);
                (int sessionVersion, string sessionFingerprint) = catalog();
                PlayerSnapshot admitted = body.UserId==_userId && _refreshSnapshot is not null
                    ? ClonePacket(_refreshSnapshot)
                    : Snapshot(body.UserId, sessionVersion, sessionFingerprint, 0, level: 3);
                if (_userId.Length == 0)
                {
                    _userId = body.UserId;
                    _refreshSnapshot = admitted;
                }
                return Json(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3 + SessionRequests.Count, CommandEpoch = 3, NextSequence = 9,
                    CatalogVersion = sessionVersion, CatalogFingerprint = sessionFingerprint, Player = ClonePacket(admitted) });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/invalidations/read")
            {
                ProgressInvalidationRequest body = (await JsonSerializer.DeserializeAsync<ProgressInvalidationRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                InvalidationReads.Add(body);
                return Json(new ProgressInvalidationResponse { Outcome = "Ok", Events = _pendingInvalidation is null ? [] : [ClonePacket(_pendingInvalidation)] });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/normal/query")
            {
                PlayerQueryRequest body = (await JsonSerializer.DeserializeAsync<PlayerQueryRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                Queries.Add(body);
                PlayerSnapshot snapshot = Assert.IsType<PlayerSnapshot>(_refreshSnapshot);
                return Json(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = snapshot.CatalogVersion, CatalogFingerprint = snapshot.CatalogFingerprint, Player = ClonePacket(snapshot) });
            }
            if (request.RequestUri.AbsolutePath == "/api/progress/invalidations/ack")
            {
                ProgressInvalidationRequest body = (await JsonSerializer.DeserializeAsync<ProgressInvalidationRequest>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
                InvalidationAcks.Add(body);
                if (AckGate is not null)
                    return Json(await AckGate.Task.WaitAsync(cancellationToken));
                if (_pendingInvalidation is not null && body.AckThroughRevision >= _pendingInvalidation.ProgressRevision)
                    _pendingInvalidation = null;
                return Json(new ProgressInvalidationResponse { Outcome = "Ok" });
            }
            Assert.Equal("/api/progress/normal/command", request.RequestUri.AbsolutePath);
            NormalProgressCommandEnvelope command = (await JsonSerializer.DeserializeAsync<NormalProgressCommandEnvelope>(await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken))!;
            CommandRequests.Add(command);
            (int commandVersion, string commandFingerprint) = catalog();
            PlayerSnapshot? replay = _nextRecordedReplay;
            _nextRecordedReplay = null;
            long revision = replay?.ProgressRevision ?? Interlocked.Increment(ref _revision);
            if (replay is null)
                _refreshSnapshot = Snapshot(command.UserId, commandVersion, commandFingerprint, revision, command.Command.Operation == "SetCharacterClass" ? 4 : 3);
            else if (_refreshSnapshot is null || replay.ProgressRevision > _refreshSnapshot.ProgressRevision)
                _refreshSnapshot = ClonePacket(replay);
            return Json(new NormalProgressResponse { Outcome = "Ok", Recorded = true, CommandEpoch = command.Command.CommandEpoch,
                NextSequence = command.Command.Sequence + 1, ProgressRevision = revision, ChangedDomains = Domains(command.Command.Operation),
                Player = ClonePacket(replay ?? _refreshSnapshot) });
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
        private static string[] Domains(string operation) => operation switch
        {
            "UseItem" or "DiscardItem" => ["Inventory"], "Craft" => ["Inventory"], "Gather" => ["Compendium", "Inventory"],
            "Equip" or "Unequip" => ["Equipment", "Inventory"], "Buy" or "Sell" => ["Inventory", "Wallet"],
            "SetCharacterClass" => ["Status"], "AcceptQuest" or "AbandonQuest" => ["Quest"], "ClaimQuestReward" => ["Quest", "Status"],
            "UnlockSkill" => ["Skill", "Status"], "AssignSkillLoadout" => ["Skill"], _ => throw new Xunit.Sdk.XunitException("Unexpected operation"),
        };
        private static PlayerSnapshot Snapshot(string user, int version, string fingerprint, long revision, int level) => new()
        {
            UserId = user, CatalogVersion = version, CatalogFingerprint = fingerprint, ProgressRevision = revision, Gold = (long)int.MaxValue + 1,
            Status = new() { Level = level, Experience = (long)int.MaxValue + 1, UnspentSkillPoints = 3, CharacterClass = 1 },
            Inventory = Enumerable.Range(0, 24).Select(slot => new ProgressInventoryStack { StackId = Guid.NewGuid().ToString("D"), Slot = slot, ItemId = "potion_small", DefinitionVersion = 1, Quantity = (long)int.MaxValue + 1 }).ToArray(),
            Equipment = [new() { EquipmentSlot = 0, StackId = Guid.NewGuid().ToString("D"), ItemId = "sword_basic", DefinitionVersion = 1 }, new() { EquipmentSlot = 1, StackId = Guid.NewGuid().ToString("D"), ItemId = "helmet_basic", DefinitionVersion = 1 }, new() { EquipmentSlot = 2, StackId = Guid.NewGuid().ToString("D"), ItemId = "armor_basic", DefinitionVersion = 1 }],
            DiscoveredItems = [new() { ItemId = "potion_small", DefinitionVersion = 1 }],
            Quests = [new() { QuestId = "q_slime_hunt", Status = 1, ObjectiveCounts = [2] }, new() { QuestId = "q_archer_hunt", Status = 0, ObjectiveCounts = [0] }, new() { QuestId = "q_border_patrol", Status = 2, ObjectiveCounts = [1, 1] }],
            LearnedSkillIds = ["skill_power_strike"], SkillLoadout = ["skill_power_strike", "", "", "", "", ""], EnemyKills = [new() { EnemyId = "enemy01", Count = (long)int.MaxValue + 1 }],
        };
    }

    private sealed class PacketCollector
    {
        internal EventBasedNetListener Listener { get; } = new();
        internal List<Type> Order { get; } = [];
        internal List<SessionAcceptedPacket> Accepted { get; } = [];
        internal List<SessionRejectedPacket> Rejected { get; } = [];
        internal List<ProgressTerminalPacket> Terminals { get; } = [];
        internal List<ProgressStateBatchBeginPacket> Begins { get; } = [];
        internal List<ProgressStateBatchEndPacket> Ends { get; } = [];
        internal List<InventorySlotStatePacket> Inventory { get; } = [];
        internal List<EquipmentSlotStatePacket> Equipment { get; } = [];
        internal List<CurrencyStatePacket> Currency { get; } = [];
        internal List<StatusStatePacket> Status { get; } = [];
        internal List<QuestStatePacket> Quests { get; } = [];
        internal List<QuestObjectiveStatePacket> Objectives { get; } = [];
        internal List<SkillStatePacket> Skills { get; } = [];
        internal List<SkillLoadoutStatePacket> Loadout { get; } = [];
        internal List<CompendiumEntryStatePacket> Compendium { get; } = [];
        internal List<ShopCatalogEntryPacket> ShopCatalog { get; } = [];
        internal List<RecipeStatePacket> Recipes { get; } = [];
        internal List<gatewayapp::GuildTerminal2Packet> GuildTerminals { get; } = [];
        internal List<gatewayapp::GuildInviteDelivery2Packet> GuildInvites { get; } = [];
        internal List<gatewayapp::GuildState2BeginPacket> GuildBegins { get; } = [];
        internal List<gatewayapp::GuildState2MemberPacket> GuildMembers { get; } = [];
        internal List<gatewayapp::GuildState2EndPacket> GuildEnds { get; } = [];
        internal List<gatewayapp::GuildCandidatePacket> GuildCandidates { get; } = [];
        internal List<ChatMessagePacket> ChatMessages { get; } = [];
        internal List<gatewayapp::AdventureOperationPermitPacket> AdventurePermits { get; } = [];
        internal List<gatewayapp::AdventureOperationResultPacket> AdventureResults { get; } = [];
        internal List<object> GuildWireOrder { get; } = [];
        internal PacketCollector()
        {
            var processor = new NetPacketProcessor();
            var frameProcessor = new NetPacketProcessor();
            string? activeBindingNonce = null;
            Subscribe<SessionAcceptedPacket>(processor, Accepted); Subscribe<SessionRejectedPacket>(processor, Rejected); Subscribe<ProgressTerminalPacket>(processor, Terminals);
            Subscribe<ProgressStateBatchBeginPacket>(processor, Begins); Subscribe<ProgressStateBatchEndPacket>(processor, Ends);
            Subscribe<InventorySlotStatePacket>(processor, Inventory); Subscribe<EquipmentSlotStatePacket>(processor, Equipment);
            Subscribe<CurrencyStatePacket>(processor, Currency); Subscribe<StatusStatePacket>(processor, Status);
            Subscribe<QuestStatePacket>(processor, Quests); Subscribe<QuestObjectiveStatePacket>(processor, Objectives);
            Subscribe<SkillStatePacket>(processor, Skills); Subscribe<SkillLoadoutStatePacket>(processor, Loadout);
            Subscribe<CompendiumEntryStatePacket>(processor, Compendium); Subscribe<ShopCatalogEntryPacket>(processor, ShopCatalog);
            Subscribe<RecipeStatePacket>(processor, Recipes); Ignore<RecipeIngredientStatePacket>(processor);
            // The max-sequence boundary deliberately retires the authenticated session after the terminal.
            // Its normal disconnect cleanup can emit membership/activity packets which this command matrix
            // does not inspect; register them so they do not mask the batch/terminal ordering assertion.
            Ignore<PartyStatePacket>(processor); Ignore<PartyMemberStatePacket>(processor);
            Ignore<GuildStatePacket>(processor); Ignore<GuildMemberStatePacket>(processor);
            Ignore<ActivityLogPacket>(processor);
            Subscribe<gatewayapp::GuildTerminal2Packet>(processor, GuildTerminals); Subscribe<gatewayapp::GuildState2BeginPacket>(processor, GuildBegins);
            Subscribe<gatewayapp::GuildState2MemberPacket>(processor, GuildMembers); Subscribe<gatewayapp::GuildState2EndPacket>(processor, GuildEnds);
            Subscribe<gatewayapp::GuildInviteDelivery2Packet>(processor, GuildInvites);
            Subscribe<gatewayapp::GuildCandidatePacket>(processor, GuildCandidates);
            Subscribe<ChatMessagePacket>(processor, ChatMessages);
            Subscribe<gatewayapp::AdventureOperationPermitPacket>(processor, AdventurePermits);
            Subscribe<gatewayapp::AdventureOperationResultPacket>(processor, AdventureResults);

            // Admission now establishes an explicit client/Zone binding before Zone-framed
            // payloads can flow. Keep this shared fixture on the real wire contract instead
            // of treating the binding packet as one of the progress packets under test.
            processor.SubscribeReusable<gatewayapp::NetworkPackets.Zone.ZoneTransferredPacket, NetPeer>((binding, peer) =>
            {
                activeBindingNonce = binding.BindingNonce;
                var writer = new NetDataWriter();
                processor.Write(writer, new gatewayapp::NetworkPackets.Zone.ZoneBindingAcknowledgedPacket
                {
                    ZoneId = binding.ZoneId,
                    BootLifecycleId = binding.BootLifecycleId,
                    BindingNonce = binding.BindingNonce,
                });
                peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            });
            frameProcessor.SubscribeReusable<gatewayapp::NetworkPackets.Zone.ZoneFramePayloadPacket, NetPeer>((frame, peer) =>
            {
                if (!string.IsNullOrWhiteSpace(activeBindingNonce) &&
                    string.Equals(frame.BindingNonce, activeBindingNonce, StringComparison.Ordinal) &&
                    frame.Payload is { Length: > 0 })
                    processor.ReadAllPackets(new NetDataReader(frame.Payload), peer);
            });

            Listener.NetworkReceiveEvent += (peer, reader, channel, _) =>
            {
                try
                {
                    if (channel == NetChannels.Control)
                        processor.ReadAllPackets(reader, peer);
                    else if (channel is NetChannels.Gameplay or NetChannels.MovementSnapshot)
                        frameProcessor.ReadAllPackets(reader, peer);
                }
                finally
                {
                    reader.Recycle();
                }
            };
        }
        private void Subscribe<T>(NetPacketProcessor processor, List<T> list) where T : class, new()
            => processor.SubscribeReusable<T, NetPeer>((packet, _) =>
            {
                T copy = ClonePacket(packet);
                Order.Add(typeof(T));
                list.Add(copy);
                if (copy is gatewayapp::GuildTerminal2Packet or gatewayapp::GuildState2BeginPacket or gatewayapp::GuildState2MemberPacket or gatewayapp::GuildState2EndPacket)
                    GuildWireOrder.Add(copy);
            });
        private static void Ignore<T>(NetPacketProcessor processor) where T : class, new()
            => processor.SubscribeReusable<T, NetPeer>((_, _) => { });
    }

    private static T ClonePacket<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    private static (int Inventory, int Equipment, int Currency, int Status, int Quest, int Objective, int Skill, int Loadout, int Compendium, int Shop, int Recipe, int Ingredient) BatchCounts(ProgressStateBatchBeginPacket packet) =>
        (packet.InventorySlotCount, packet.EquipmentSlotCount, packet.CurrencyCount, packet.StatusCount, packet.QuestCount, packet.QuestObjectiveCount, packet.SkillCount, packet.SkillLoadoutCount, packet.CompendiumCount, packet.ShopCatalogCount, packet.RecipeCount, packet.RecipeIngredientCount);
    private static (int Protocol, long BatchSequence, int Kind, string Operation, long Epoch, long Sequence, long Revision, int Mask, int Inventory, int Equipment, int Currency, int Status, int Quest, int Objective, int Skill, int Loadout, int Compendium, int Shop, int Recipe, int Ingredient) BatchFields(ProgressStateBatchBeginPacket packet) =>
        (packet.ProtocolVersion, packet.BatchSequence, packet.Kind, packet.Operation, packet.CommandEpoch, packet.RequestedSequence, packet.ProgressRevision, packet.ChangedDomainMask, packet.InventorySlotCount, packet.EquipmentSlotCount, packet.CurrencyCount, packet.StatusCount, packet.QuestCount, packet.QuestObjectiveCount, packet.SkillCount, packet.SkillLoadoutCount, packet.CompendiumCount, packet.ShopCatalogCount, packet.RecipeCount, packet.RecipeIngredientCount);
    private static (int Protocol, long BatchSequence, int Kind, string Operation, long Epoch, long Sequence, long Revision, int Mask, int Inventory, int Equipment, int Currency, int Status, int Quest, int Objective, int Skill, int Loadout, int Compendium, int Shop, int Recipe, int Ingredient) BatchFields(ProgressStateBatchEndPacket packet) =>
        (packet.ProtocolVersion, packet.BatchSequence, packet.Kind, packet.Operation, packet.CommandEpoch, packet.RequestedSequence, packet.ProgressRevision, packet.ChangedDomainMask, packet.InventorySlotCount, packet.EquipmentSlotCount, packet.CurrencyCount, packet.StatusCount, packet.QuestCount, packet.QuestObjectiveCount, packet.SkillCount, packet.SkillLoadoutCount, packet.CompendiumCount, packet.ShopCatalogCount, packet.RecipeCount, packet.RecipeIngredientCount);
    private static int CommandDomainMask(string operation) => operation switch
    {
        "UseItem" or "DiscardItem" or "Craft" => 1,
        "Gather" => 65,
        "Equip" or "Unequip" => 3,
        "Buy" or "Sell" => 5,
        "SetCharacterClass" => 8,
        "AcceptQuest" or "AbandonQuest" => 16,
        "ClaimQuestReward" => 24,
        "UnlockSkill" => 40,
        "AssignSkillLoadout" => 32,
        _ => throw new Xunit.Sdk.XunitException("Unexpected operation"),
    };
    private static void SetMetadata<T>(T packet, long epoch, long sequence, long revision) where T : class
    {
        Type type = packet.GetType();
        type.GetProperty("ProtocolVersion")!.SetValue(packet, 2);
        type.GetProperty("CommandEpoch")!.SetValue(packet, epoch);
        type.GetProperty("Sequence")!.SetValue(packet, sequence);
        type.GetProperty("ExpectedProgressRevision")!.SetValue(packet, revision);
    }
    private static async Task PumpUntil(Func<bool> condition, NetManager client, NetManager zone, Production.GatewayRunHandle host)
    {
        for (int i = 0; i < 1500 && !condition(); i++) { client.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
        Assert.True(condition(), "Timed out waiting for the actual host boundary: " + (host.LastRemoteAdmissionOutcome ?? "no-admission-outcome"));
    }
    private static async Task PumpUntil(Func<bool> condition, NetManager client, NetManager secondaryClient, NetManager zone, Production.GatewayRunHandle host)
    {
        for (int i = 0; i < 1500 && !condition(); i++) { client.PollEvents(); secondaryClient.PollEvents(); zone.PollEvents(); host.Tick(); await Task.Delay(2); }
        Assert.True(condition(), "Timed out waiting for the actual host boundary: " + (host.LastRemoteAdmissionOutcome ?? "no-admission-outcome"));
    }

    private sealed class DelayedCancellationRegisterHandler : HttpMessageHandler
    {
        internal TaskCompletionSource RegisterStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/progress/normal/session", request.RequestUri!.AbsolutePath);
            RegisterStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally { CancellationObserved.TrySetResult(); }
            throw new Xunit.Sdk.XunitException("Delayed Register unexpectedly completed without cancellation.");
        }
    }

    private sealed class NoZoneThenPendingZoneManager : Production.IZoneManagerGatewayClient
    {
        private readonly TaskCompletionSource<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> _secondQuery =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int GetZoneCalls { get; private set; }
        internal gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo? FirstZone { get; set; }

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> GetZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.GetZoneRequest request,
            Grpc.Core.Metadata headers,
            DateTime deadline)
        {
            GetZoneCalls++;
            return GetZoneCalls == 1
                ? Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply { Found = FirstZone is not null, Zone = FirstZone })
                : _secondQuery.Task;
        }

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyRequest request,
            DateTime deadline)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply());

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneRequest request,
            Grpc.Core.Metadata headers)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply());
    }

    private sealed class BlockingDisposeZoneManager : Production.IZoneManagerGatewayClient, IDisposable
    {
        internal TaskCompletionSource DisposeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowDispose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> GetZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.GetZoneRequest request, Grpc.Core.Metadata headers, DateTime deadline)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply());
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply());
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneRequest request, Grpc.Core.Metadata headers)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply());
        public void Dispose()
        {
            DisposeStarted.TrySetResult();
            AllowDispose.Task.GetAwaiter().GetResult();
        }
    }

    private sealed class DelayedThenZoneManager(gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo zone) : Production.IZoneManagerGatewayClient
    {
        private readonly TaskCompletionSource<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> _oldQuery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int GetZoneCalls { get; private set; }

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> GetZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.GetZoneRequest request, Grpc.Core.Metadata headers, DateTime deadline)
        {
            GetZoneCalls++;
            return GetZoneCalls == 1
                ? _oldQuery.Task
                : Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply { Found = true, Zone = zone });
        }

        internal void CompleteOldQuery() => _oldQuery.TrySetResult(new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply { Found = true, Zone = zone });

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply());

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneRequest request, Grpc.Core.Metadata headers)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply());
    }

    private sealed class OrderedZoneManager(params gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo[] zones) : Production.IZoneManagerGatewayClient
    {
        internal int GetZoneCalls { get; private set; }

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> GetZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.GetZoneRequest request, Grpc.Core.Metadata headers, DateTime deadline)
        {
            gatewayapp::GatewayServer.ZoneManager.V1.ZoneInfo zone = zones[Math.Min(GetZoneCalls++, zones.Length - 1)];
            return Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply { Found = true, Zone = zone });
        }

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply());

        public Task<gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneRequest request, Grpc.Core.Metadata headers)
            => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply());
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void PartyAndPresence_AreSharedAtomicAndFenced(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-party-it-" + Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        using ConnectionMultiplexer aConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer bConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        var partiesA = new RedisPartyStore(aConnection, prefix);
        var partiesB = new RedisPartyStore(bConnection, prefix);
        var serviceA = new PartyService(partiesA, new GatewayEntityIdGenerator("gateway-a", now));
        var serviceB = new PartyService(partiesB, new GatewayEntityIdGenerator("gateway-b", now));

        Assert.Equal(PartyCommandResult.Changed, serviceA.Invite("leader", "member", now, out string partyId, out _));
        // 片方の Gateway で invite を読んだあと、もう片方から新招待を差し込める余地は
        // revision が塞ぐ。通常の応答は共有 store から 1 回だけ参加させる。
        Assert.Equal(PartyCommandResult.Changed, serviceB.RespondToInvite("member", partyId, true, now, out _, out _));
        Assert.Equal(partyId, serviceA.GetPartyId("member"));
        Assert.Equal(PartyCommandResult.InviteExpired, serviceA.RespondToInvite("member", partyId, true, now, out _, out _));

        var owners = new RedisSessionOwnershipStore(aConnection, prefix);
        var presenceA = new RedisPlayerPresenceStore(aConnection, prefix);
        var presenceB = new RedisPlayerPresenceStore(bConnection, prefix);
        TimeSpan lease = TimeSpan.FromSeconds(30);
        Assert.True(owners.TryAcquire("s-old", "gateway-a", 1, now, lease, out SessionOwnership oldOwner));
        var old = new PlayerPresence("same-user", "s-old", "gateway-a", oldOwner.FencingToken, "zone-manager-a", "field", 20, 100, 10, 50, CharacterClass.Adventurer, now + lease);
        Assert.True(presenceA.TryUpsert(old, now, lease));

        DateTime afterLease = now + lease + TimeSpan.FromMilliseconds(1);
        Assert.True(owners.TryAcquire("s-new", "gateway-b", 2, afterLease, lease, out SessionOwnership newOwner));
        var replacement = new PlayerPresence("same-user", "s-new", "gateway-b", newOwner.FencingToken, "zone-manager-b", "town", 80, 100, 40, 50, CharacterClass.Mage, afterLease + lease);
        Assert.True(presenceB.TryUpsert(replacement, afterLease, lease));
        Assert.False(presenceA.TryUpsert(old, afterLease, lease));
        Assert.False(presenceA.TryRemove("same-user", "s-old", "gateway-a", oldOwner.FencingToken));
        Assert.True(presenceB.TryGet("same-user", afterLease, out PlayerPresence current));
        Assert.Equal("s-new", current.SessionId);
        Assert.Equal("zone-manager-b", current.ZoneManagerId);
        Assert.Equal(CharacterClass.Mage, current.Class);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void GatewayCompositions_UseProductionDispatcherForRemotePartyLifecycle(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-party-dispatch-it-" + Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        var options = new RedisRealtimeOptions(RealtimeStoreKind.Redis, _fixture.ConnectionString, prefix);
        using GatewayComposition gatewayA = GatewayComposition.Create(IdentityOf("gateway-a"), now, options);
        using GatewayComposition gatewayB = GatewayComposition.Create(IdentityOf("gateway-b"), now, options);
        var leader = new PartyTestClient("leader");
        var member = new PartyTestClient("member");

        Assert.Equal(PartyCommandResult.Changed,
            gatewayA.Parties.Invite("leader", "member", now, out string partyId, out _));
        Assert.True(gatewayA.Parties.TryGetInvite("member", out PartyInviteData invite));
        gatewayA.PartyRealtime.Publish(PartyRealtimeKind.Invite, partyId, "member", "leader", invite.Revision);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            DrainParty(gatewayB, [member]);
            return member.Invites.Count == 1;
        }, TimeSpan.FromSeconds(3)));
        Assert.Equal(partyId, member.Invites[0].PartyId);

        Assert.Equal(PartyCommandResult.Changed,
            gatewayB.Parties.RespondToInvite("member", partyId, true, now, out _, out _));
        Assert.True(gatewayB.Parties.TryGetParty(partyId, out PartyData? accepted));
        gatewayB.PartyRealtime.Publish(PartyRealtimeKind.PartyChanged, partyId,
            revision: accepted!.Revision, affected: ["leader", "member"]);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            DrainParty(gatewayA, [leader]);
            return leader.States.Any(x => x.MemberCount == 2) && leader.Members.Count == 2;
        }, TimeSpan.FromSeconds(3)));

        gatewayA.PartyRealtime.Publish(PartyRealtimeKind.PartyChat, partyId, userId: "leader", text: "hello remote");
        Assert.True(SpinWait.SpinUntil(() =>
        {
            DrainParty(gatewayB, [member]);
            return member.Chat.Count == 1;
        }, TimeSpan.FromSeconds(3)));
        Assert.Equal("hello remote", member.Chat[0].Text);

        Assert.Equal(PartyCommandResult.Changed,
            gatewayB.Parties.Leave("member", _ => true, out _, out bool disbanded, out IReadOnlyList<string> affected));
        Assert.True(disbanded);
        gatewayB.PartyRealtime.Publish(PartyRealtimeKind.PartyRemoved, partyId, affected: affected);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            DrainParty(gatewayA, [leader]);
            return leader.States.Any(x => x.PartyId == partyId && x.MemberCount == 0);
        }, TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void PartyInviteRacesAndExpiredPresenceCleanup_DoNotDeleteFreshRedisState(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-party-race-it-" + Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        using ConnectionMultiplexer firstConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        var first = new RedisPartyStore(firstConnection, prefix);
        var second = new RedisPartyStore(secondConnection, prefix);

        Assert.True(first.TryCreateParty("party-a", "leader-a").Committed);
        Assert.True(second.TryCreateParty("party-b", "leader-b").Committed);
        Assert.True(first.TryGetParty("party-a", out PartyData? partyA));
        Assert.True(second.TryGetParty("party-b", out PartyData? partyB));
        Assert.True(first.TrySaveInvite("target", new PartyInviteData("party-a", "leader-a", now.AddMinutes(1)), partyA!.Revision, now, out _));
        Assert.True(first.TryGetInvite("target", out PartyInviteData staleInvite));
        Assert.True(second.TrySaveInvite("target", new PartyInviteData("party-b", "leader-b", now.AddMinutes(1)), partyB!.Revision, now, out PartyInviteData? replaced));
        Assert.Equal("party-a", replaced!.Value.PartyId);
        Assert.False(first.TryConsumeInvite("target", staleInvite.PartyId, staleInvite.Revision, now, out _));
        Assert.True(first.TryGetInvite("target", out PartyInviteData currentInvite));
        Assert.Equal("party-b", currentInvite.PartyId);
        Assert.True(first.TryConsumeInvite("target", currentInvite.PartyId, currentInvite.Revision, now, out _));
        Assert.False(second.TryConsumeInvite("target", currentInvite.PartyId, currentInvite.Revision, now, out _));

        Assert.True(first.TryCreateParty("capacity", "leader-capacity").Committed);
        Assert.True(first.TryGetParty("capacity", out PartyData? capacity));
        Assert.True(first.TryAddMember("capacity", capacity!.Revision, "m2", PartyService.MaxMembers).Committed);
        Assert.True(first.TryGetParty("capacity", out capacity));
        Assert.True(first.TryAddMember("capacity", capacity!.Revision, "m3", PartyService.MaxMembers).Committed);
        Assert.True(first.TryGetParty("capacity", out PartyData? seenByFirst));
        Assert.True(second.TryGetParty("capacity", out PartyData? seenBySecond));
        Assert.True(first.TryAddMember("capacity", seenByFirst!.Revision, "m4", PartyService.MaxMembers).Committed);
        Assert.True(second.TryAddMember("capacity", seenBySecond!.Revision, "m5", PartyService.MaxMembers).ShouldReloadAndRetry);
        Assert.True(second.TryGetParty("capacity", out PartyData? full));
        Assert.Equal(PartyWriteRejection.PartyFull, second.TryAddMember("capacity", full!.Revision, "m5", PartyService.MaxMembers).Rejection);

        Assert.True(first.TryCreateParty("orphan", "orphan-leader").Committed);
        Assert.True(first.TryGetParty("orphan", out PartyData? orphan));
        Assert.True(first.TrySaveInvite("orphan-target", new PartyInviteData("orphan", "orphan-leader", now.AddMinutes(1)), orphan!.Revision, now, out _));
        Assert.False(second.TryDisbandAbandonedParty("orphan", orphan.Revision, now));
        Assert.True(second.TryGetInvite("orphan-target", out PartyInviteData orphanInvite));
        Assert.True(second.TryConsumeInvite("orphan-target", "orphan", orphanInvite.Revision, now, out _));
        Assert.True(first.TryDisbandAbandonedParty("orphan", orphan.Revision, now));

        // invite hash と index に物理 TTL を置くと Gateway 再起動中に期限切れ掃除ができない。
        Assert.True(first.TryCreateParty("restart", "restart-leader").Committed);
        Assert.True(first.TryGetParty("restart", out PartyData? restartParty));
        DateTime restartExpiry = now.AddSeconds(1);
        Assert.True(first.TrySaveInvite("restart-target", new PartyInviteData("restart", "restart-leader", restartExpiry), restartParty!.Revision, now, out _));
        IDatabase database = firstConnection.GetDatabase();
        RedisKey inviteIndex = prefix + ":{gateway-realtime}:party:invites";
        Assert.Null(database.KeyTimeToLive(inviteIndex));
        var restarted = new PartyService(new RedisPartyStore(secondConnection, prefix), new GatewayEntityIdGenerator("after-restart", now));
        Assert.Equal(["restart-target"], restarted.SweepExpiredInvites(restartExpiry.AddMilliseconds(1)));
        Assert.False(first.TryGetParty("restart", out _));

        // hash が欠けた stale index を掃除する直前に、別 Gateway が新 invite / score を置いた場合も
        // 条件付き cleanup は新しい entry を消さない。
        Assert.True(first.TryCreateParty("index-party", "index-leader").Committed);
        Assert.True(first.TryGetParty("index-party", out PartyData? indexParty));
        string indexKey = prefix + ":{gateway-realtime}:party:invites";
        database.SortedSetAdd(indexKey, "missing-invite", new DateTimeOffset(now.AddMinutes(-2)).ToUnixTimeMilliseconds());
        database.SortedSetAdd(indexKey, "changed-score", new DateTimeOffset(now.AddMinutes(-2)).ToUnixTimeMilliseconds());
        bool wroteFreshInvite = false;
        bool changedScore = false;
        var indexReader = new RedisPartyStore(firstConnection, prefix, userId =>
        {
            if (userId == "missing-invite" && !wroteFreshInvite)
            {
                wroteFreshInvite = true;
                Assert.True(second.TrySaveInvite("missing-invite", new PartyInviteData("index-party", "index-leader", now.AddMinutes(1)), indexParty!.Revision, now, out _));
            }
            if (userId == "changed-score" && !changedScore)
            {
                changedScore = true;
                database.SortedSetAdd(indexKey, "changed-score", new DateTimeOffset(now.AddMinutes(2)).ToUnixTimeMilliseconds());
            }
        });
        _ = indexReader.GetAllInvites().ToArray();
        Assert.True(wroteFreshInvite);
        Assert.True(indexReader.TryGetInvite("missing-invite", out _));
        Assert.Equal(new DateTimeOffset(now.AddMinutes(2)).ToUnixTimeMilliseconds(), (long)database.SortedSetScore(indexKey, "changed-score")!);

        var owners = new RedisSessionOwnershipStore(firstConnection, prefix);
        TimeSpan lease = TimeSpan.FromSeconds(30);
        Assert.True(owners.TryAcquire("presence-old-session", "gateway-a", 1, now, lease, out SessionOwnership oldOwner));
        var oldPresence = new PlayerPresence("presence-user", "presence-old-session", "gateway-a", oldOwner.FencingToken, "old-zone-manager", "old-zone", 10, 100, 5, 50, CharacterClass.Adventurer, now + lease);
        var oldPresenceStore = new RedisPlayerPresenceStore(firstConnection, prefix);
        Assert.True(oldPresenceStore.TryUpsert(oldPresence, now, lease));
        DateTime afterLease = now + lease + TimeSpan.FromMilliseconds(1);
        Assert.True(owners.TryAcquire("presence-new-session", "gateway-b", 2, afterLease, lease, out SessionOwnership newOwner));
        var newPresence = new PlayerPresence("presence-user", "presence-new-session", "gateway-b", newOwner.FencingToken, "new-zone-manager", "new-zone", 80, 100, 40, 50, CharacterClass.Mage, afterLease + lease);
        var newPresenceStore = new RedisPlayerPresenceStore(secondConnection, prefix);
        bool freshWriteRan = false;
        var raceReader = new RedisPlayerPresenceStore(firstConnection, prefix, () =>
        {
            freshWriteRan = true;
            Assert.True(newPresenceStore.TryUpsert(newPresence, afterLease, lease));
        });
        Assert.False(raceReader.TryGet("presence-user", afterLease, out _));
        Assert.True(freshWriteRan);
        Assert.True(newPresenceStore.TryGet("presence-user", afterLease, out PlayerPresence survivingPresence));
        Assert.Equal("presence-new-session", survivingPresence.SessionId);
        Assert.Equal(newOwner.FencingToken, survivingPresence.FencingToken);
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public void PresenceUpsert_PrunesOnlyScoresExpiredBeforeTheSameLogicalTime(bool dockerCase)
    {
        Assert.True(dockerCase);
        string prefix = "redis-presence-prune-it-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        var owners = new RedisSessionOwnershipStore(connection, prefix);
        var presence = new RedisPlayerPresenceStore(connection, prefix);
        DateTime now = DateTime.UtcNow;
        TimeSpan ttl = TimeSpan.FromSeconds(30);
        long nowMilliseconds = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        IDatabase database = connection.GetDatabase();
        RedisKey index = prefix + ":{gateway-realtime}:presence:index";

        // 同じ明示論理時刻で、失効済みは消し、expiry == now の境界値は残す。
        // 旧 Lua は ZSET を掃除しないので expired-dummy が残り、この試験で必ず落ちる。
        database.SortedSetAdd(index, "expired-dummy", nowMilliseconds - 1);
        database.SortedSetAdd(index, "boundary-dummy", nowMilliseconds);
        Assert.True(owners.TryAcquire("active-session", "gateway-a", 1, now, ttl, out SessionOwnership activeOwner));
        Assert.True(presence.TryUpsert(new PlayerPresence("active-user", "active-session", "gateway-a", activeOwner.FencingToken, "manager-a", "zone-a", 1, 1, 1, 1, CharacterClass.Adventurer, now + ttl), now, ttl));

        RedisValue[] indexedUsers = database.SortedSetRangeByRank(index);
        Assert.DoesNotContain((RedisValue)"expired-dummy", indexedUsers);
        Assert.Contains((RedisValue)"boundary-dummy", indexedUsers);
        Assert.Contains((RedisValue)"active-user", indexedUsers);
    }

    private static GatewayIdentity IdentityOf(string gatewayId)
        => GatewayIdentity.FromEnvironment(
            name => name == GatewayIdentity.GatewayIdVariable ? gatewayId : null,
            machineName: null);

    // Remote hosts now emit these control packets after an exact C2 admission. Normal fixture Zones return
    // the exact current-peer receipt; targeted receipt-loss tests opt out explicitly.
    private static void SubscribeGatewayE2aOutboundPackets(NetPacketProcessor processor, bool autoReceipt = true,
        Action<gatewayapp::ZoneAdmissionCommitted2Packet>? onCommitted = null,
        Func<gatewayapp::ZoneAdmissionCommitted2Packet, bool>? shouldAutoReceipt = null,
        bool autoNormalReplacement = true,
        Action<gatewayapp::ZoneNormalCloseBegin2Packet>? onNormalCloseBegin = null,
        Action<gatewayapp::ZoneSourceRetire2Packet>? onSourceRetire = null,
        Action<gatewayapp::ZoneSourceRetireConfirm2Packet>? onSourceRetireConfirm = null)
    {
        processor.SubscribeReusable<gatewayapp::ZoneAdmissionCommitted2Packet, NetPeer>((packet, peer) =>
        {
            onCommitted?.Invoke(ClonePacket(packet));
            if (!autoReceipt || shouldAutoReceipt is not null && !shouldAutoReceipt(packet)) return;
            var writer = new NetDataWriter();
            processor.Write(writer, new gatewayapp::ZoneAdmissionCommittedReceipt2Packet
            {
                ProtocolVersion = packet.ProtocolVersion, SessionId = packet.SessionId, UserId = packet.UserId,
                AuthSessionId = packet.AuthSessionId, SessionEpoch = packet.SessionEpoch, ConsumerEpoch = packet.ConsumerEpoch,
                ConsumerClaimId = packet.ConsumerClaimId, GatewayInstanceId = packet.GatewayInstanceId,
                RoutingOwnerFencingToken = packet.RoutingOwnerFencingToken, PlacementId = packet.PlacementId,
                ZoneId = packet.ZoneId, ZoneName = packet.ZoneName, ZoneGeneration = packet.ZoneGeneration,
                AdmissionAttemptId = packet.AdmissionAttemptId, AdmissionPurpose = packet.AdmissionPurpose, TransferId = packet.TransferId,
            });
            peer.Send(writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
        });
        processor.SubscribeReusable<gatewayapp::ZoneProgressEventTerminal2Packet, NetPeer>((_, _) => { });
        processor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCancel2Packet, NetPeer>((_, _) => { });
        processor.SubscribeReusable<gatewayapp::ZoneInitialAdmissionCleanupAck2Packet, NetPeer>((_, _) => { });
        if(autoNormalReplacement)
        {
            var normalAppliedByRetirement = new Dictionary<string, gatewayapp::ZoneNormalRetirementApplied2Packet>(StringComparer.Ordinal);
            processor.SubscribeReusable<gatewayapp::ZoneNormalCloseBegin2Packet,NetPeer>((packet,peer)=>
            {
                onNormalCloseBegin?.Invoke(ClonePacket(packet));
                var writer=new NetDataWriter();
                processor.Write(writer,new gatewayapp::ZoneNormalCloseReady2Packet
                {
                    ProtocolVersion=packet.ProtocolVersion,SessionId=packet.SessionId,UserId=packet.UserId,
                    AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,ConsumerEpoch=packet.ConsumerEpoch,
                    ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
                    RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,
                    ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,
                    AdmissionAttemptId=packet.AdmissionAttemptId,AdmissionPurpose=packet.AdmissionPurpose,
                    TransferId=packet.TransferId,RetirementId=packet.RetirementId,FinalEventSequence=0,
                });
                peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
            });
            processor.SubscribeReusable<gatewayapp::ZoneSourceRetire2Packet,NetPeer>((packet,peer)=>
            {
                onSourceRetire?.Invoke(ClonePacket(packet));
                var writer=new NetDataWriter();
                processor.Write(writer,new gatewayapp::ZoneSourceRetireReceipt2Packet
                {
                    ProtocolVersion=packet.ProtocolVersion,SessionId=packet.SessionId,UserId=packet.UserId,
                    AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,ConsumerEpoch=packet.ConsumerEpoch,
                    ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
                    RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,
                    ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,
                    AdmissionAttemptId=packet.AdmissionAttemptId,AdmissionPurpose=packet.AdmissionPurpose,
                    TransferId=packet.TransferId,RetirementId=packet.RetirementId,RetirementReason=packet.RetirementReason,
                    FinalEventSequence=packet.FinalEventSequence,ReceiptId="00000000-0000-0000-0000-0000000006c0",
                });
                peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
            });
            processor.SubscribeReusable<gatewayapp::ZoneSourceRetireConfirm2Packet,NetPeer>((packet,peer)=>
            {
                onSourceRetireConfirm?.Invoke(ClonePacket(packet));
                if(packet.RetirementReason!="Close")return;
                if(!normalAppliedByRetirement.TryGetValue(packet.RetirementId,out gatewayapp::ZoneNormalRetirementApplied2Packet? applied))
                {
                    applied=new gatewayapp::ZoneNormalRetirementApplied2Packet
                    {
                        ProtocolVersion=packet.ProtocolVersion,SessionId=packet.SessionId,UserId=packet.UserId,
                        AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,ConsumerEpoch=packet.ConsumerEpoch,
                        ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
                        RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,
                        ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,
                        AdmissionAttemptId=packet.AdmissionAttemptId,AdmissionPurpose=packet.AdmissionPurpose,
                        TransferId=packet.TransferId,RetirementId=packet.RetirementId,RetirementReason=packet.RetirementReason,
                        FinalEventSequence=packet.FinalEventSequence,SourceRetireReceiptId=packet.ReceiptId,
                        AppliedId=Guid.NewGuid().ToString("D"),
                    };
                    normalAppliedByRetirement.Add(packet.RetirementId,applied);
                }
                var writer=new NetDataWriter();
                processor.Write(writer,ClonePacket(applied));
                peer.Send(writer,NetChannels.Control,DeliveryMethod.ReliableOrdered);
            });
            processor.SubscribeReusable<gatewayapp::ZoneNormalRetirementAppliedReceipt2Packet,NetPeer>((_,_)=>{ });
        }
    }

    private sealed class RemoteLifecycleTransport : IRemoteProgressTransport
    {
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken) => Task.FromResult(new NormalSessionResponse
        {
            Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9,
            CatalogVersion = 1, CatalogFingerprint = "catalog", Player = new PlayerSnapshot
            {
                UserId = request.UserId, ProgressRevision = 4, CatalogVersion = 1, CatalogFingerprint = "catalog",
                Status = new ProgressStatusSnapshot { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [],
                Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = []
            }
        });
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => Task.FromResult(new PlayerQueryResponse { Outcome = "Unavailable" });
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken) => Task.FromResult(new NormalProgressResponse { Outcome = "Unavailable" });
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Unavailable" });
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Unavailable" });
    }

    private static int DrainToClients(GatewayComposition gateway, IReadOnlyList<TestChatClient> clients)
        => RealtimeChatDispatcher.Drain(
            gateway.RealtimeChat,
            32,
            clients,
            static client => client.ZoneId,
            static client => client.ZoneManagerId,
            static (client, message) => client.Received.Add(message));

    private static int DrainParty(GatewayComposition gateway, IReadOnlyList<PartyTestClient> clients)
        => PartyRealtimeDispatcher.Drain(
            gateway.PartyRealtime,
            32,
            gateway.Parties,
            DateTime.UtcNow,
            clients,
            static client => client.UserId,
            partyId => gateway.Parties.TryGetParty(partyId, out PartyData? party) && party is not null
                ? new PartyRealtimeState(
                    gateway.Parties.GetSnapshot(
                        partyId,
                        _ => string.Empty,
                        _ => true,
                        _ => (new VitalsSnapshot(100, 100, 50, 50), CharacterClass.Adventurer))!,
                    "test-fingerprint-" + party.Revision)
                : null,
            _ => string.Empty,
            static (client, invite) => client.Invites.Add(new PartyInvitePacket
            {
                PartyId = invite.PartyId,
                FromUserId = invite.FromUserId,
                ExpiresInSec = Math.Max(0, (int)Math.Ceiling((invite.ExpiresUtc - DateTime.UtcNow).TotalSeconds)),
            }),
            static (client, state) =>
            {
                PartySnapshot snapshot = state.Snapshot;
                client.States.Add(new PartyStatePacket
                {
                    PartyId = snapshot.PartyId,
                    LeaderUserId = snapshot.LeaderUserId,
                    MemberCount = snapshot.Members.Count,
                });
                foreach (PartyMemberSnapshot member in snapshot.Members)
                    client.Members.Add(new PartyMemberStatePacket
                    {
                        PartyId = snapshot.PartyId,
                        MemberIndex = member.Index,
                        UserId = member.UserId,
                        ZoneName = member.ZoneName,
                        IsLeader = member.IsLeader,
                        IsOnline = member.IsOnline,
                        CurrentHealth = member.CurrentHealth,
                        MaxHealth = member.MaxHealth,
                        CurrentMana = member.CurrentMana,
                        MaxMana = member.MaxMana,
                        Class = (int)member.Class,
                    });
            },
            static (client, message) => client.Chat.Add(message));

    private static int DispatchToClients(RealtimeChatEnvelope envelope, IReadOnlyList<TestChatClient> clients)
        => RealtimeChatDispatcher.Dispatch(
            envelope,
            clients,
            static client => client.ZoneId,
            static client => client.ZoneManagerId,
            static (client, message) => client.Received.Add(message));
}
