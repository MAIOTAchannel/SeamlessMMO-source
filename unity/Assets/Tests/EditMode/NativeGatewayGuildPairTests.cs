using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// This test is selected by the Gateway integration host.  A normal EditMode run deliberately has no
/// externally-owned Gateway, so it reports an explicit skip instead of manufacturing a loopback pass.
/// </summary>
[TestFixture]
public sealed class NativeGatewayGuildPairTests
{
    private const string PortVariable = "SEAMLESS_NATIVE_GUILD_GATEWAY_PORT";
    private const string KeyVariable = "SEAMLESS_NATIVE_GUILD_CONNECTION_KEY";
    private const string TokenVariable = "SEAMLESS_NATIVE_GUILD_AUTH_TOKEN";
    private const string UserVariable = "SEAMLESS_NATIVE_GUILD_USER_ID";
    private readonly List<GameObject> _created = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject gameObject in _created)
            if (gameObject != null)
                UnityEngine.Object.DestroyImmediate(gameObject);
        _created.Clear();
    }

    [Test]
    public void ProductionGateway_CreateReconnectsWithFrozenPayloadAndCommitsCanonicalSnapshot()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(PortVariable), out int port) || port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyVariable)) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TokenVariable)) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UserVariable)))
            Assert.Ignore("Requires the GatewayServer native-pair host; select this test through GatewayServer.Tests.");

        GameObject owner = new("Native Gateway guild client");
        _created.Add(owner);
        Client client = owner.AddComponent<Client>();
        InvokeLifecycle(client, "Awake");
        SetPrivateField(client, "gatewayHost", "127.0.0.1");
        SetPrivateField(client, "gatewayPort", port);
        SetPrivateField(client, "_userId", Environment.GetEnvironmentVariable(UserVariable));
        SetPrivateField(client, "_authToken", Environment.GetEnvironmentVariable(TokenVariable));
        NativePairWireObserver packets = InstallWireObserver(client);
        Ensure<ClientEntitySystem>(owner);
        ClientGuildSystem guild = Ensure<ClientGuildSystem>(owner);
        Ensure<ClientInventorySystem>(owner);
        Ensure<ClientStatusSystem>(owner);
        Ensure<ClientQuestSystem>(owner);
        Ensure<ClientSkillSystem>(owner);
        InvokeLifecycle(guild, "Start");

        Assert.IsTrue(client.BeginProgressReconnect(out string initialError), initialError);
        Pump(client, packets, "initial protocol-2 admission", () => guild.Protocol2Active && client.CurrentSessionState == Client.SessionState.Connected);
        Assert.AreEqual(0, packets.TerminalRejectionCount, "the first admission has no previous session to retire.");

        guild.RequestCreate();
        Pump(client, packets, "frozen create", () => client.PendingGuildCommand != null);
        ClientGuildPendingCommand frozen = client.PendingGuildCommand;
        Assert.AreEqual("Create", frozen.Operation);
        Assert.IsNotEmpty(frozen.OperationId);
        byte[] bytes = frozen.SerializedBytes;

        Pump(client, packets, "Gateway fail-closed disconnect", () => !client.IsConnected && GetPrivateField(client, "serverPeer") == null);
        Assert.IsNotNull(client.PendingGuildCommand, "disconnect retains the exact durable command.");
        packets.AwaitingReconnect = true;
        Assert.IsTrue(client.BeginProgressReconnect(out string reconnectError), reconnectError);
        Pump(client, packets, "recorded replay canonical state", () => client.PendingGuildCommand == null && guild.Protocol2Snapshot.IsKnown);

        Assert.AreEqual("guild-native", guild.Protocol2Snapshot.GuildId);
        Assert.AreEqual(frozen.OperationId, guild.Protocol2Snapshot.SourceOperationId);
        Assert.IsTrue(packets.HasCommittedGuildState(frozen.OperationId),
            "the matching canonical guild Begin must arrive before its End for the frozen operation.");
        Assert.GreaterOrEqual(packets.AcceptedCount, 2, "Gateway must send accepted on the initial connection and the reconnect.");
        Assert.GreaterOrEqual(packets.NormalBeginCount, 2, "Gateway must send a full normal snapshot for both admissions.");
        Assert.AreEqual(packets.NormalBeginCount, packets.NormalEndCount, "every observed normal snapshot Begin must commit with End.");
        Assert.GreaterOrEqual(packets.GuildBeginCount, 1, "Gateway must send canonical guild state after the recorded replay.");
        Assert.AreEqual(packets.GuildBeginCount, packets.GuildEndCount, "every observed guild Begin must commit with End.");
        Assert.AreEqual(0, packets.TerminalRejectionCount, "the native pair must not accept a rejected admission as success.");
        Assert.AreEqual("committed", packets.CanonicalBoundary(client));
        Assert.AreEqual("Create", frozen.Operation);
        CollectionAssert.AreEqual(bytes, frozen.SerializedBytes, "the client must retain the original frozen payload until completion.");
    }

    private static T Ensure<T>(GameObject owner) where T : MonoBehaviour
    {
        T component = owner.GetComponent<T>() ?? owner.AddComponent<T>();
        InvokeLifecycle(component, "Awake");
        return component;
    }

    private static void Pump(Client client, NativePairWireObserver packets, string phase, Func<bool> complete)
    {
        Stopwatch timeout = Stopwatch.StartNew();
        while (!complete())
        {
            // Advance the production retry timer as well as the transport in EditMode.
            InvokeLifecycle(client, "Update");
            Thread.Sleep(2);
            if (timeout.Elapsed > TimeSpan.FromSeconds(20))
                Assert.Fail("Timed out waiting for native Gateway pair: " + phase +
                    "; sessionState=" + client.CurrentSessionState +
                    "; recovery=" + client.RecoveryRequired +
                    "; sessionSet=" + !string.IsNullOrEmpty(client.SessionId) +
                    "; peer=" + (GetPrivateField(client, "serverPeer") != null) +
                    "; gatewayOutboundAccepted=" + packets.AcceptedCount +
                    "; normalBegin=" + packets.NormalBeginCount +
                    "; normalEnd=" + packets.NormalEndCount +
                    "; guildBegin=" + packets.GuildBeginCount +
                    "; guildEnd=" + packets.GuildEndCount +
                    "; sessionRetiring=" + packets.SessionRetiringCount +
                    "; terminalRejected=" + packets.TerminalRejectionCount +
                    "; canonicalBoundary=" + packets.CanonicalBoundary(client));
        }
    }

    private static NativePairWireObserver InstallWireObserver(Client client)
    {
        var observer = new NativePairWireObserver();
        EventBasedNetListener.OnNetworkReceive existing = (EventBasedNetListener.OnNetworkReceive)typeof(EventBasedNetListener)
            .GetField("NetworkReceiveEvent", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(client.NetListener);
        Assert.IsNotNull(existing, "the native client must retain its production receive delegate.");
        EventBasedNetListener.OnNetworkReceive copyBeforeProduction = (peer, reader, channel, _) =>
        {
            if (channel == NetworkManagerBase.ControlChannel)
            {
                int position = reader.Position;
                observer.ReadCopy(reader.GetRemainingBytes(), peer);
                reader.SetPosition(position);
            }
        };
        typeof(EventBasedNetListener)
            .GetField("NetworkReceiveEvent", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(client.NetListener, (EventBasedNetListener.OnNetworkReceive)Delegate.Combine(copyBeforeProduction, existing));
        return observer;
    }

    /// <summary>Copies raw control bytes before the production listener consumes them; it never subscribes into Client.Processor.</summary>
    private sealed class NativePairWireObserver
    {
        private readonly NetPacketProcessor _processor = new();
        private readonly NetPacketProcessor _framedProcessor = new();
        private readonly List<byte[]> _outerPacketHeaders = new();
        private readonly List<byte[]> _framedPacketHeaders = new();
        private readonly List<GuildFrame> _guildFrames = new();
        private string _bindingNonce = string.Empty;
        public bool AwaitingReconnect { private get; set; }
        public int AcceptedCount { get; private set; }
        public int SessionRetiringCount { get; private set; }
        public int TerminalRejectionCount { get; private set; }
        public int NormalBeginCount { get; private set; }
        public int NormalEndCount { get; private set; }
        public int GuildBeginCount { get; private set; }
        public int GuildEndCount { get; private set; }

        public NativePairWireObserver()
        {
            SubscribeObserved<SessionAcceptedPacket>((_, _) =>
            {
                AcceptedCount++;
                AwaitingReconnect = false;
            });
            SubscribeObserved<SessionRejectedPacket>((packet, _) =>
            {
                if (AwaitingReconnect && packet.Reason == "SessionRetiring")
                    SessionRetiringCount++;
                else
                    TerminalRejectionCount++;
            });
            SubscribeObserved<ProgressStateBatchBeginPacket>((packet, _) =>
            {
                if (packet.Kind == 1)
                    NormalBeginCount++;
            });
            SubscribeObserved<ProgressStateBatchEndPacket>((packet, _) =>
            {
                if (packet.Kind == 1)
                    NormalEndCount++;
            });
            SubscribeObserved<GuildState2BeginPacket>((packet, _) =>
            {
                GuildBeginCount++;
                _guildFrames.Add(new GuildFrame(true, packet.SourceOperationId));
            });
            SubscribeObserved<GuildState2EndPacket>((packet, _) =>
            {
                GuildEndCount++;
                _guildFrames.Add(new GuildFrame(false, packet.SourceOperationId));
            });
            Ignore<InventorySlotStatePacket>();
            Ignore<EquipmentSlotStatePacket>();
            Ignore<CurrencyStatePacket>();
            Ignore<StatusStatePacket>();
            Ignore<QuestStatePacket>();
            Ignore<QuestObjectiveStatePacket>();
            Ignore<SkillStatePacket>();
            Ignore<SkillLoadoutStatePacket>();
            Ignore<CompendiumEntryStatePacket>();
            Ignore<ShopCatalogEntryPacket>();
            Ignore<RecipeStatePacket>();
            Ignore<RecipeIngredientStatePacket>();
            Ignore<PartyStatePacket>();
            Ignore<PartyMemberStatePacket>();
            Ignore<GuildStatePacket>();
            Ignore<GuildMemberStatePacket>();
            Ignore<ActivityLogPacket>();
            Ignore<GuildState2MemberPacket>();
            Ignore<GuildInviteDelivery2Packet>();
            Ignore<GuildTerminal2Packet>();
            Ignore<GuildCandidatePacket>();
            Ignore<ChatMessagePacket>();
            // The test assembly also references server-side namesakes; derive the client wire types from its handlers.
            Type bindingType = typeof(Client).GetMethod(nameof(Client.AcknowledgeZoneBinding))
                ?.GetParameters()[0].ParameterType;
            Type frameType = typeof(Client).GetMethod("OnZoneFramePayload", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetParameters()[0].ParameterType;
            Assert.IsNotNull(bindingType);
            Assert.IsNotNull(frameType);
            PropertyInfo bindingNonce = bindingType.GetProperty("BindingNonce");
            PropertyInfo frameNonce = frameType.GetProperty("BindingNonce");
            PropertyInfo framePayload = frameType.GetProperty("Payload");
            Assert.IsNotNull(bindingNonce);
            Assert.IsNotNull(frameNonce);
            Assert.IsNotNull(framePayload);
            SubscribeOuter(bindingType, (packet, _) =>
                _bindingNonce = (string)bindingNonce.GetValue(packet) ?? string.Empty);
            SubscribeOuter(frameType, (packet, peer) =>
            {
                byte[] payload = (byte[])framePayload.GetValue(packet);
                if (string.IsNullOrWhiteSpace(_bindingNonce) || payload == null || payload.Length is 0 or > 1024 * 1024 ||
                    !string.Equals((string)frameNonce.GetValue(packet), _bindingNonce, StringComparison.Ordinal))
                    return;
                ReadKnown(_framedProcessor, _framedPacketHeaders, payload, peer);
            });
        }

        public void ReadCopy(byte[] bytes, NetPeer peer)
            => ReadKnown(_processor, _outerPacketHeaders, bytes, peer);

        private void Ignore<T>() where T : class, new()
            => SubscribeObserved<T>((_, _) => { });

        private void SubscribeObserved<T>(Action<T, NetPeer> callback) where T : class, new()
        {
            _processor.SubscribeReusable<T, NetPeer>(callback);
            _framedProcessor.SubscribeReusable<T, NetPeer>(callback);
            _outerPacketHeaders.Add(PacketHeader<T>.Value);
            _framedPacketHeaders.Add(PacketHeader<T>.Value);
        }

        private void SubscribeOuter<T>(Action<T, NetPeer> callback) where T : class, new()
        {
            _processor.SubscribeReusable<T, NetPeer>(callback);
            _outerPacketHeaders.Add(PacketHeader<T>.Value);
        }

        private void SubscribeOuter(Type packetType, Action<object, NetPeer> callback)
        {
            MethodInfo method = typeof(NativePairWireObserver).GetMethod(
                nameof(SubscribeOuterRuntime), BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method);
            method.MakeGenericMethod(packetType).Invoke(this, new object[] { callback });
        }

        private void SubscribeOuterRuntime<T>(Action<object, NetPeer> callback) where T : class, new()
            => SubscribeOuter<T>((packet, peer) => callback(packet, peer));

        private static void ReadKnown(NetPacketProcessor processor, List<byte[]> headers, byte[] bytes, NetPeer peer)
        {
            if (bytes == null)
                return;
            foreach (byte[] header in headers)
            {
                if (!bytes.AsSpan().StartsWith(header))
                    continue;
                processor.ReadAllPackets(new NetDataReader(bytes), peer);
                return;
            }
        }

        private static class PacketHeader<T> where T : class, new()
        {
            internal static readonly byte[] Value = Create();

            private static byte[] Create()
            {
                var writer = new NetDataWriter();
                new NetPacketProcessor().Write(writer, new T());
                byte[] packet = writer.CopyData();
                byte[] header = new byte[sizeof(ulong)];
                Array.Copy(packet, header, header.Length);
                return header;
            }
        }

        public bool HasCommittedGuildState(string sourceOperationId)
        {
            int begin = _guildFrames.FindIndex(frame => frame.IsBegin && frame.SourceOperationId == sourceOperationId);
            return begin >= 0 && _guildFrames.FindIndex(begin + 1,
                frame => !frame.IsBegin && frame.SourceOperationId == sourceOperationId) >= 0;
        }

        public string CanonicalBoundary(Client client)
        {
            if (TerminalRejectionCount != 0)
                return "session-rejected";
            if (NormalBeginCount == 0)
                return "no-normal-begin";
            if (NormalEndCount < NormalBeginCount)
                return "normal-end-missing";
            if (AcceptedCount == 0)
                return "accepted-missing";
            if (client.RecoveryRequired)
                return "client-canonical-recovery";
            if (client.CurrentSessionState != Client.SessionState.Connected)
                return "accepted-not-committed";
            return "committed";
        }

        private sealed class GuildFrame
        {
            public GuildFrame(bool isBegin, string sourceOperationId)
            {
                IsBegin = isBegin;
                SourceOperationId = sourceOperationId;
            }

            public bool IsBegin { get; }
            public string SourceOperationId { get; }
        }
    }

    private static object GetPrivateField(object instance, string name)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance);

    private static void SetPrivateField(object instance, string name, object value)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(instance, value);

    private static void InvokeLifecycle(object instance, string method)
        => instance.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(instance, null);
}
