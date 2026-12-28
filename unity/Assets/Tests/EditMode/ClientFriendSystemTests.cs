using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

public sealed class ClientFriendSystemTests
{
    private GameObject _owner;
    private Client _client;
    private ClientFriendSystem _system;
    private NetManager _remote;
    private NetManager _local;
    private NetPacketProcessor _remoteProcessor;
    private NetPeer _remotePeer;
    private readonly List<FriendRequestPacket> _requests = new();
    private int _reads;
    private int _candidates;

    [SetUp]
    public void SetUp()
    {
        _requests.Clear(); _reads = 0; _candidates = 0;
        var remoteListener = new EventBasedNetListener();
        var localListener = new EventBasedNetListener();
        _remote = new NetManager(remoteListener) { ChannelsCount = 3, AutoRecycle = true };
        _local = new NetManager(localListener) { ChannelsCount = 3, AutoRecycle = true };
        _remoteProcessor = new NetPacketProcessor();
        var localProcessor = new NetPacketProcessor();
        remoteListener.ConnectionRequestEvent += request => request.AcceptIfKey("friend-test");
        remoteListener.PeerConnectedEvent += peer => _remotePeer = peer;
        remoteListener.NetworkReceiveEvent += (peer, reader, channel, method) => _remoteProcessor.ReadAllPackets(reader, peer);
        localListener.NetworkReceiveEvent += (peer, reader, channel, method) => localProcessor.ReadAllPackets(reader, peer);
        _remoteProcessor.SubscribeReusable<FriendRequestPacket, NetPeer>((packet, peer) => _requests.Add(new FriendRequestPacket
        {
            OperationId = packet.OperationId, Operation = packet.Operation, TargetUserId = packet.TargetUserId,
            ExpectedPairRevision = packet.ExpectedPairRevision,
        }));
        _remoteProcessor.SubscribeReusable<FriendSnapshotRequestPacket, NetPeer>((packet, peer) => _reads++);
        _remoteProcessor.SubscribeReusable<FriendCandidateRequestPacket, NetPeer>((packet, peer) => _candidates++);
        Assert.True(_remote.Start()); Assert.True(_local.Start());
        NetPeer localPeer = _local.Connect("127.0.0.1", _remote.LocalPort, "friend-test");
        PumpUntil(() => localPeer.ConnectionState == ConnectionState.Connected && _remotePeer != null);

        _owner = new GameObject("Friend client acceptance");
        _client = _owner.AddComponent<Client>();
        var existing = GetField(typeof(NetworkManagerBase), "netManager").GetValue(_client) as NetManager;
        existing?.Stop();
        GetField(typeof(NetworkManagerBase), "netManager").SetValue(_client, _local);
        GetField(typeof(NetworkManagerBase), "processor").SetValue(_client, localProcessor);
        GetField(typeof(NetworkManagerBase), "writer").SetValue(_client, new NetDataWriter());
        GetField(typeof(Client), "serverPeer").SetValue(_client, localPeer);
        GetField(typeof(Client), "_userId").SetValue(_client, "alice");
        typeof(Client).GetProperty("CurrentSessionState").GetSetMethod(true).Invoke(_client, new object[] { Client.SessionState.Connected });
        _system = _owner.GetComponent<ClientFriendSystem>() ?? _owner.AddComponent<ClientFriendSystem>();
        _system.RegisterPacketHandlers(localProcessor);
        typeof(ClientFriendSystem).GetMethod("ActivateConnection", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(_system, new object[] { _client, localPeer, 1 });
    }

    [TearDown]
    public void TearDown()
    {
        if (_owner != null) UnityEngine.Object.DestroyImmediate(_owner);
        _local?.Stop(); _remote?.Stop(); _remotePeer = null;
    }

    [Test]
    public void MissingTerminal_RetriesSameCommandAndMatchingReplyClearsPending()
    {
        Assert.True(_system.RequestOperation("Request", "bob", 0));
        Assert.False(_system.RequestOperation("Request", "charlie", 0));
        PumpUntil(() => _requests.Count == 1);
        GetField(typeof(ClientFriendSystem), "_nextOperationRetryAt").SetValue(_system, -1f);
        Tick();
        PumpUntil(() => _requests.Count == 2);
        Assert.AreEqual(_requests[0].OperationId, _requests[1].OperationId);
        Assert.AreEqual(_requests[0].TargetUserId, _requests[1].TargetUserId);
        Assert.AreEqual(_requests[0].ExpectedPairRevision, _requests[1].ExpectedPairRevision);
        Send(new FriendOperationResultPacket { OperationId = _requests[0].OperationId, Operation = "Request", Outcome = "Changed", Recorded = true, PairRevision = 1 });
        PumpUntil(() => !_system.HasPendingOperation && _reads > 0 && _candidates > 0);
        StringAssert.Contains("更新", _system.LastMessage);
    }

    [Test]
    public void HiddenPage_StopsPollingAndReadFailureRemainsRecoverable()
    {
        _system.SetPageVisible(true);
        PumpUntil(() => _reads > 0 && _candidates > 0);
        int before = _reads;
        _system.SetPageVisible(false);
        GetField(typeof(ClientFriendSystem), "_nextPollAt").SetValue(_system, -1f);
        Tick();
        PumpFor(100);
        Assert.AreEqual(before, _reads);
        Send(new FriendOperationResultPacket { Operation = "OwnSnapshot", Outcome = "Unavailable" });
        PumpUntil(() => _system.LastMessage.Contains("取得できません"));
        Assert.True(_system.State.IsAvailable);
        Assert.False(_system.State.HasCompleteSnapshot);
        _system.SetPageVisible(true);
        PumpUntil(() => _reads > before);
    }

    [TestCase("Friends", "Primary", "Remove", "bob", 11)]
    [TestCase("Incoming", "Primary", "Accept", "charlie", 12)]
    [TestCase("Incoming", "Secondary", "Reject", "charlie", 12)]
    [TestCase("Outgoing", "Secondary", "Cancel", "dana", 13)]
    public void MenuButton_SendsSelectedRelationshipAndRevision(string mode, string buttonName, string operation, string target, long revision)
    {
        _system.State.ApplySnapshotBegin(1, new FriendSnapshotBeginPacket { BatchSequence = 1, Revision = 20, FriendCount = 1, IncomingCount = 1, OutgoingCount = 1 });
        for (int index = 0; index < 3; index++)
            _system.State.ApplySnapshotEntry(1, new FriendSnapshotEntryPacket
            {
                BatchSequence = 1, Revision = 20, Bucket = index, EntryIndex = 0,
                UserId = new[] { "bob", "charlie", "dana" }[index], State = index == 0 ? "Friends" : "Pending",
                RequesterUserId = index == 1 ? "charlie" : "alice", PairRevision = 11 + index,
            });
        Assert.True(_system.State.ApplySnapshotEnd(1, new FriendSnapshotEndPacket { BatchSequence = 1, Revision = 20, FriendCount = 1, IncomingCount = 1, OutgoingCount = 1 }));
        FrostFriendPage page = _owner.GetComponent<FrostFriendPage>() ?? _owner.AddComponent<FrostFriendPage>();
        UnityEngine.UIElements.VisualElement root = page.BuildView();
        typeof(FrostFriendPage).GetMethod("Bind", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(page, new object[] { _system });
        FieldInfo modeField = GetField(typeof(FrostFriendPage), "_mode");
        modeField.SetValue(page, Enum.Parse(modeField.FieldType, mode));
        page.Refresh();
        string actionName = buttonName == "Primary" ? "friend-primary" : "friend-secondary";
        UnityEngine.UIElements.VisualElement action = root.Q<UnityEngine.UIElements.VisualElement>(actionName);
        Assert.NotNull(action);
        Assert.False(action.ClassListContains("frost-page__action--disabled"));
        Assert.IsInstanceOf<Action>(action.userData);
        ((Action)action.userData).Invoke();
        PumpUntil(() => _requests.Count == 1);
        Assert.AreEqual(operation, _requests[0].Operation);
        Assert.AreEqual(target, _requests[0].TargetUserId);
        Assert.AreEqual(revision, _requests[0].ExpectedPairRevision);
    }

    private void Send<T>(T packet) where T : class, new()
    {
        var writer = new NetDataWriter();
        _remoteProcessor.Write(writer, packet);
        _remotePeer.Send(writer, NetworkManagerBase.ControlChannel, DeliveryMethod.ReliableOrdered);
    }

    private void Tick() => typeof(ClientFriendSystem).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(_system, null);
    private static FieldInfo GetField(Type type, string name) => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
    private void PumpUntil(Func<bool> completed)
    {
        var timer = Stopwatch.StartNew();
        while (!completed() && timer.ElapsedMilliseconds < 3000) { _local.PollEvents(); _remote.PollEvents(); Thread.Sleep(2); }
        Assert.True(completed(), "Friend loopback exchange did not finish.");
    }
    private void PumpFor(int milliseconds)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < milliseconds) { _local.PollEvents(); _remote.PollEvents(); Thread.Sleep(2); }
    }
}
