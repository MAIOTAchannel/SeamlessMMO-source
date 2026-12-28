extern alias gatewayapp;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiteNetLib;
using Xunit;
using P = gatewayapp::GatewayServer;
using Prog = gatewayapp::Seamless.Progression;

namespace GatewayServer.Tests;

[CollectionDefinition("GatewayPlayerIntentHook", DisableParallelization = true)]
public sealed class GatewayPlayerIntentHookCollection { }

[Collection("GatewayPlayerIntentHook")]
public sealed class GatewayPlayerIntentHookTests
{
    [Fact]
    public void RecordZoneJoinEvent_EmitsSingleLineSeamlessV1JsonAndNeverThrows()
    {
        var lines = new List<string>();
        P.GateWayServer.RecordZoneJoinEvent(
            userId: "player-1\r\ninjected",
            sessionId: "11111111-1111-4111-8111-111111111111",
            zoneId: 1,
            zoneName: "starter\ntown",
            zoneGeneration: 7,
            sink: lines.Add);

        var line = Assert.Single(lines);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);

        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("seamlessEvent").GetBoolean());
        Assert.Equal("seamless.v1", root.GetProperty("eventSchema").GetString());
        Assert.True(Guid.TryParseExact(root.GetProperty("eventId").GetString(), "D", out _));
        Assert.Matches(new Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z$"), root.GetProperty("ts").GetString()!);
        Assert.Equal("normal", root.GetProperty("level").GetString());
        Assert.Equal("gateway", root.GetProperty("source").GetString());
        Assert.Equal("Zone.Join", root.GetProperty("event").GetString());
        Assert.Equal("accepted", root.GetProperty("outcome").GetString());
        Assert.Equal("player-1  injected", root.GetProperty("playerId").GetString());
        Assert.Equal("11111111-1111-4111-8111-111111111111", root.GetProperty("sessionId").GetString());
        Assert.Equal("1", root.GetProperty("zoneId").GetString());
        Assert.Equal("starter town", root.GetProperty("zoneName").GetString());
        Assert.Equal(7, root.GetProperty("zoneGeneration").GetInt64());
        Assert.True(Guid.TryParseExact(root.GetProperty("operationId").GetString(), "D", out _));

        // Throwing sink must be swallowed without propagating to zone admission.
        P.GateWayServer.RecordZoneJoinEvent("player-1", "11111111-1111-4111-8111-111111111111", 1, "starter", 7, _ => throw new IOException("broken pipe"));
    }

    [Fact]
    public async Task FinalizeRemoteJoin_DispatchesImmediatelyWithoutBlockingOnAudit()
    {
        var (prepareCalls, joinLines) = await RunFinalizeRemoteJoinAsync(withSnapshot: true);
        Assert.Equal(1, prepareCalls);
        // Prepare is only requested here; the join is not accepted yet, so nothing is recorded.
        Assert.Empty(joinLines);
    }

    [Fact]
    public async Task FinalizeRemoteJoin_RejectedAdmissionDoesNotRecordZoneJoin()
    {
        // No progress snapshot: DispatchRemoteInitialPlacement rejects with ProgressUnavailable before Prepare.
        var (prepareCalls, joinLines) = await RunFinalizeRemoteJoinAsync(withSnapshot: false);
        Assert.Equal(0, prepareCalls);
        Assert.Empty(joinLines);
    }

    [Fact]
    public async Task FinalizeRemoteJoin_FailedPrepareDoesNotRecordZoneJoin()
    {
        // FakePlacement answers Prepare with Unavailable, so the admission can never be accepted.
        var (prepareCalls, joinLines) = await RunFinalizeRemoteJoinAsync(withSnapshot: true, settle: TimeSpan.FromMilliseconds(300));
        Assert.Equal(1, prepareCalls);
        Assert.Empty(joinLines);
    }

    private static async Task<(int PrepareCalls, List<string> JoinLines)> RunFinalizeRemoteJoinAsync(bool withSnapshot, TimeSpan settle = default)
    {
        var gt = typeof(P.GateWayServer);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo F(string name) => gt.GetField(name, flags)!;
        MethodInfo M(string name) => gt.GetMethod(name, flags)!;

        var serverListener = new EventBasedNetListener();
        var clientListener = new EventBasedNetListener();
        NetPeer? accepted = null;
        serverListener.ConnectionRequestEvent += r => r.AcceptIfKey("fixture");
        serverListener.PeerConnectedEvent += p => accepted = p;

        using var sockets = new SocketPair(serverListener, clientListener);
        var server = sockets.Server;
        var client = sockets.Client;
        Assert.True(server.Start(0));
        Assert.True(client.Start(0));
        client.Connect("127.0.0.1", server.LocalPort, "fixture");

        var until = DateTime.UtcNow.AddSeconds(5);
        while (accepted is null && DateTime.UtcNow < until)
        {
            server.PollEvents();
            client.PollEvents();
            await Task.Delay(2);
        }
        Assert.NotNull(accepted);
        NetPeer peer = accepted!;

        string sessionId = Guid.NewGuid().ToString("D");
        var identity = P.GatewayIdentity.FromEnvironment(
            n => n == P.GatewayIdentity.GatewayIdVariable ? "fixture-gateway" : null,
            "fixture-host");
        using var composition = P.GatewayComposition.Create(identity, DateTime.UtcNow);
        Assert.True(composition.SessionOwners.TryAcquire(sessionId, identity.Id, -1, DateTime.UtcNow, TimeSpan.FromMinutes(10), out var ownership));

        var consumer = new P.RemoteProgressConsumer("fixture-player", sessionId, 1, 1, Guid.NewGuid().ToString("D"), identity.Id, ownership.FencingToken);
        var session = new P.GatewaySession
        {
            SessionId = sessionId,
            UserId = consumer.UserId,
            ClientPeer = peer,
            CurrentZoneId = -1,
            OwnershipFencingToken = ownership.FencingToken,
            RemoteProgressConsumer = consumer,
            RemoteProgressSnapshot = withSnapshot ? new Prog.PlayerSnapshot() : null,
            RemoteAttemptGeneration = 1,
        };
        var zone = new P.ZoneConnection
        {
            ZoneId = 1,
            ZoneManagerId = Guid.NewGuid().ToString("D"),
            ZoneName = "fixture-zone",
            ZoneGeneration = 1,
            Peer = peer,
            ConnectionAttempt = 1,
            RegistrationReference = Guid.NewGuid(),
            HostGeneration = 1,
        };

        var transport = new FakePlacement();
        using var bridge = new P.RemoteZonePlacementAdmissionBridge(transport, 2);
        var byClient = (Dictionary<NetPeer, P.GatewaySession>)F("SessionsByClient").GetValue(null)!;
        var byPeer = (Dictionary<NetPeer, P.ZoneConnection>)F("ZonesByPeer").GetValue(null)!;
        var byId = (Dictionary<int, P.ZoneConnection>)F("ZonesById").GetValue(null)!;
        var byManager = (Dictionary<string, P.ZoneConnection>)F("ZonesByManagerId").GetValue(null)!;

        F("_composition").SetValue(null, composition);
        F("_activeHostGeneration").SetValue(null, 1L);
        F("_remotePlacementAdmissions").SetValue(null, bridge);
        byClient[peer] = session;
        byPeer[peer] = zone;
        byId[zone.ZoneId] = zone;
        byManager[zone.ZoneManagerId] = zone;

        // Only lines for this fixture's session count; other in-process hosts may log their own joins.
        var joinLines = new List<string>();
        P.GateWayServer.ZoneJoinEventTestSink = line =>
        {
            if (line.Contains(sessionId, StringComparison.Ordinal))
                lock (joinLines) joinLines.Add(line);
        };
        try
        {
            M("FinalizeRemoteJoin").Invoke(null, [session, zone]);
            if (settle > TimeSpan.Zero)
            {
                var settleUntil = DateTime.UtcNow + settle;
                while (DateTime.UtcNow < settleUntil)
                {
                    server.PollEvents();
                    client.PollEvents();
                    await Task.Delay(5);
                }
            }
            lock (joinLines) return (transport.PrepareCalls, joinLines.ToList());
        }
        finally
        {
            P.GateWayServer.ZoneJoinEventTestSink = null;
            ((System.Collections.IDictionary)F("PendingRemoteZoneAdmissions").GetValue(null)!).Remove(sessionId);
            byClient.Remove(peer);
            byPeer.Remove(peer);
            byId.Remove(zone.ZoneId);
            byManager.Remove(zone.ZoneManagerId);
            F("_remotePlacementAdmissions").SetValue(null, null);
            F("_composition").SetValue(null, null);
            F("_activeHostGeneration").SetValue(null, 0L);
            client.Stop();
            server.Stop();
        }
    }

    private sealed class SocketPair(EventBasedNetListener serverListener, EventBasedNetListener clientListener) : IDisposable
    {
        public NetManager Server { get; } = new(serverListener);
        public NetManager Client { get; } = new(clientListener);
        public void Dispose() { Client.Stop(); Server.Stop(); }
    }

    private sealed class FakePlacement : P.IRemoteZonePlacementTransport
    {
        private int _calls;
        public int PrepareCalls => Volatile.Read(ref _calls);
        public Task<Prog.ZonePlacementResponse> PrepareAsync(Prog.ZonePlacementRequest r, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new Prog.ZonePlacementResponse { Outcome = "Unavailable", PlacementId = r.PlacementId });
        }
        public Task<Prog.ZonePlacementResponse> ActivateAsync(Prog.ZonePlacementRequest r, CancellationToken ct) =>
            Task.FromResult(new Prog.ZonePlacementResponse { Outcome = "Unavailable" });
        public Task<Prog.ZonePlacementResponse> CancelPreparedAsync(Prog.PreparedPlacementCancelRequest r, CancellationToken ct) =>
            Task.FromResult(new Prog.ZonePlacementResponse { Outcome = "Unavailable" });
        public Task<Prog.ZonePlacementResponse> CloseAsync(Prog.ZonePlacementCloseRequest r, CancellationToken ct) =>
            Task.FromResult(new Prog.ZonePlacementResponse { Outcome = "Unavailable" });
    }
}
