using System.Net;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using LiteNetLib;
using Xunit;

namespace LiteNetLib.Bounded.Tests;

public sealed class BoundedForkContractTests
{
    [Fact]
    public void ThreeChannelPeerStopDoesNotAccessTheAbsentChannelThreeSlot()
    {
        var manager = new NetManager(new EventBasedNetListener()) { ChannelsCount = 3 };
        Assert.True(manager.Start());
        manager.Connect("127.0.0.1", 65534, "unused");

        Exception? error = Record.Exception(() => manager.Stop());

        Assert.Null(error);
    }

    [Fact]
    public void ThreeChannelInboundConnectionRejectionDoesNotTouchAnUninitializedChannelThreeSlot()
    {
        var serverListener = new EventBasedNetListener();
        serverListener.ConnectionRequestEvent += request => request.Reject();
        var server = new NetManager(serverListener) { ChannelsCount = 3 };
        var clientListener = new EventBasedNetListener();
        DisconnectReason? reason = null;
        clientListener.PeerDisconnectedEvent += (_, info) => reason = info.Reason;
        var client = new NetManager(clientListener) { ChannelsCount = 3 };

        try
        {
            Assert.True(server.Start(0));
            Assert.True(client.Start(0));
            client.Connect("127.0.0.1", server.LocalPort, "rejected");
            PumpUntil(server, client, () => reason.HasValue, "three-channel rejection");

            Assert.Equal(DisconnectReason.ConnectionRejected, reason);
        }
        finally
        {
            client.Stop();
            server.Stop();
        }
    }

    [Fact]
    public void AcceptedPeerIsRegisteredBeforeConnectAcceptIsSent()
    {
        // ConnectAccept を受けたクライアントは即座に送信できる。送信時点でサーバーが peer を
        // 登録していないと、受信スレッドは未知の endpoint として PeerNotFound を返し、
        // 負荷が高いとクライアントが接続直後に切断される。
        var layer = new ConnectAcceptProbeLayer();
        var serverListener = new EventBasedNetListener();
        serverListener.ConnectionRequestEvent += request => request.AcceptIfKey("accept-order");
        var server = new NetManager(serverListener, layer);
        layer.Server = server;
        var clientListener = new EventBasedNetListener();
        bool connected = false;
        clientListener.PeerConnectedEvent += _ => connected = true;
        var client = new NetManager(clientListener);

        try
        {
            Assert.True(server.Start(0));
            Assert.True(client.Start(0));
            client.Connect("127.0.0.1", server.LocalPort, "accept-order");
            PumpUntil(server, client, () => connected, "accepted connection");

            Assert.NotEmpty(layer.RegisteredPeersAtConnectAccept);
            Assert.All(layer.RegisteredPeersAtConnectAccept, count => Assert.Equal(1, count));
            Assert.All(layer.ConnectedPeersCountAtConnectAccept, count => Assert.Equal(1, count));
        }
        finally
        {
            client.Stop();
            server.Stop();
        }
    }

    [Fact]
    public void Activation_ReservesWBeforeFirstChannelThreeSend_AndPurgeReleasesOnce()
    {
        var policy = new Policy();
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        Assert.Equal(1, policy.WReserved);
        peer.Send(new byte[] { 1 }, 3, DeliveryMethod.ReliableOrdered);
        manager.PurgeChannelThreeFragments(peer);
        manager.PurgeChannelThreeFragments(peer);

        Assert.Equal(1, policy.WReleased);
    }

    [Fact]
    public void PurgedPeer_CanReserveANewWindowForANewAuthenticatedRegistration()
    {
        var policy = new Policy();
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        manager.PurgeChannelThreeFragments(peer);
        Assert.True(manager.ActivateChannelThree(peer));

        Assert.Equal(2, policy.WReserved);
        Assert.Equal(1, policy.WReleased);
    }

    [Fact]
    public void PreauthChannelThreePacket_FailsBeforeChannelAllocationOrWReservation()
    {
        var policy = new Policy { Current = true };
        var manager = Manager(policy); manager.AutoRecycle = true; var peer = Peer(manager);

        peer.ProcessChanneled(Packet());

        Assert.Equal(0, policy.WReserved);
        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void R_ThirtyFiveFragments_Total34816_Completes()
    {
        var policy = new Policy { MaxFragments = 35, MaxBytes = 34816 };
        var manager = Manager(policy); manager.AutoRecycle = true; var peer = Peer(manager);

        for (ushort part = 0; part < 35; part++)
            peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(part, 35, part == 34 ? 948 : 992));

        Assert.Equal(34816, policy.Retained);
        Assert.Equal(1, policy.Completed);
        Assert.Equal(0, policy.Released);
        Assert.Equal(34816, policy.ActiveBytes);
        manager.PollEvents();
        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
    }

    [Fact]
    public void R_ThirtySixFragments_RejectsBeforeHeldArray()
    {
        var policy = new Policy { MaxFragments = 35, MaxBytes = 34816 };
        var manager = Manager(policy); manager.AutoRecycle = true; var peer = Peer(manager);

        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 36, 1));

        Assert.Equal(0, policy.Retained);
        Assert.Equal(0, policy.Completed);
        Assert.Equal(0, policy.Released);
        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void R_ThirtyFiveFragments_34817Bytes_Rejects()
    {
        var policy = new Policy { MaxFragments = 35, MaxBytes = 34816 };
        var manager = Manager(policy); manager.AutoRecycle = true; var peer = Peer(manager);

        for (ushort part = 0; part < 35 && peer.ConnectionState == ConnectionState.Connected; part++)
            peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(part, 35, part == 34 ? 949 : 992));

        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(0, policy.Completed);
        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void R_DuplicateFragment_DoesNotIncreaseLedger()
    {
        var policy = new Policy { MaxFragments = 35, MaxBytes = 34816 };
        var manager = Manager(policy); manager.AutoRecycle = true; var peer = Peer(manager);

        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        int retained = policy.Retained;
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));

        Assert.Equal(retained, policy.Retained);
        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void PhysicalReorder_IsDeliveredToAddReliableInSequenceOrder()
    {
        var policy = new Policy();
        var manager = Manager(policy); manager.AutoRecycle = true;
        var peer = Peer(manager);

        Assert.False(policy.Current);
        Assert.True(manager.ActivateChannelThree(peer));
        Assert.Equal(1, policy.WReserved);
        policy.Current = true;
        peer.ProcessChanneled(Fragment(1, 2, 10, sequence: 1));
        Assert.Equal(0, policy.Retained);
        peer.ProcessChanneled(Fragment(0, 2, 10, sequence: 0));

        Assert.Equal(1, policy.Completed);
        Assert.Equal(0, policy.Released);
        manager.PollEvents();
        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(ConnectionState.Connected, peer.ConnectionState);
    }

    [Fact]
    public void ExpectedSequenceStartingAtNonzeroFragment_FailsClosedAndReleasesWindow()
    {
        var policy = new Policy();
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        policy.Current = true;
        peer.ProcessChanneled(Fragment(1, 2, 10, sequence: 0));

        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(0, policy.Retained);
        Assert.Equal(0, policy.Released);
        Assert.Equal(1, policy.WReleased);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void Expiry_TickReleasesPartialAssembly_AndSameIdStartsNewGeneration()
    {
        var policy = new Policy { MaxFragments = 35, MaxBytes = 34816 };
        var manager = Manager(policy); manager.AutoRecycle = true; var peer = Peer(manager);

        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        Assert.Equal(14, policy.Retained);
        Assert.Equal(1, HeldCount(peer));
        policy.ElapsedSeconds = 5;
        peer.Update(0.1f);

        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));

        Assert.Equal(2, policy.Begins);
        Assert.Equal(28, policy.Retained);
        Assert.Equal(1, HeldCount(peer));
        Assert.Equal(ConnectionState.Connected, peer.ConnectionState);
    }

    [Fact]
    public void Invalidate_PurgeReleasesAssemblyAndWindow_AndOldPeerCannotAllocate()
    {
        var policy = new Policy { Current = true };
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        policy.Current = false;
        manager.PurgeChannelThreeFragments(peer);
        peer.ProcessChanneled(Packet());

        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(1, policy.WReleased);
        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));
        Assert.Equal(1, policy.WReserved);
    }

    [Fact]
    public void PolicyException_FailClosesWithoutLeakingReservation()
    {
        var policy = new Policy { ThrowRetain = true };
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));

        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(1, policy.ReleaseAttempts);
        Assert.Equal(1, policy.WReleaseAttempts);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void BeginPolicyException_FailClosesBeforeAssemblyAllocationAndReleasesW()
    {
        var policy = new Policy { ThrowBegin = true };
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));

        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(0, policy.ReleaseAttempts);
        Assert.Equal(1, policy.WReleaseAttempts);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void CompletedAllocationPolicyException_RecyclesAssemblyAndReleasesExactlyOnce()
    {
        var policy = new Policy { ThrowAllocateCompleted = true };
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));

        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(1, policy.ReleaseAttempts);
        Assert.Equal(1, policy.WReleaseAttempts);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void ReleasePolicyException_RecyclesHeldAssemblyAndContinuesWithWRelease()
    {
        var policy = new Policy { ThrowRelease = true };
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        manager.PurgeChannelThreeFragments(peer);

        Assert.Equal(1, policy.ReleaseAttempts);
        Assert.Equal(1, policy.WReleaseAttempts);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));
    }

    [Fact]
    public void ChannelThreeListenerException_FailClosesAndRecyclesCompletion()
    {
        var listener = new EventBasedNetListener();
        int deliveries = 0;
        int disconnectCallbacks = 0;
        var readers = new List<NetPacketReader>();
        listener.NetworkReceiveEvent += (receivedPeer, reader, _, _) =>
        {
            readers.Add(reader);
            deliveries++;
            if (receivedPeer.Id == 1)
                throw new InvalidOperationException();
        };
        listener.PeerDisconnectedEvent += (_, _) =>
        {
            disconnectCallbacks++;
            throw new InvalidOperationException();
        };
        var policy = new Policy();
        var manager = Manager(policy, listener);
        manager.UnsyncedEvents = true;
        manager.AutoRecycle = true;
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));

        Assert.Equal(1, deliveries);
        Assert.Equal(1, disconnectCallbacks);
        Assert.Equal(1, policy.ReleaseAttempts);
        Assert.Equal(1, policy.WReleaseAttempts);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));
        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);

        var replacementPeer = Peer(manager, 2);
        Assert.True(manager.ActivateChannelThree(replacementPeer));
        replacementPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        replacementPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));

        Assert.Equal(2, deliveries);
        Assert.Same(readers[0], readers[1]);
        Assert.Equal(2, policy.ReleaseAttempts);
        Assert.Equal(2, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
    }

    [Fact]
    public void ChannelThreeListenerException_DropsOnlySamePeerChannelThreeEventsInTheCurrentPollBatch()
    {
        var listener = new EventBasedNetListener();
        var deliveries = new List<(int PeerId, byte Channel)>();
        listener.NetworkReceiveEvent += (peer, _, channel, _) =>
        {
            deliveries.Add((peer.Id, channel));
            if (peer.Id == 1 && channel == 3)
                throw new InvalidOperationException();
        };
        var policy = new Policy();
        var manager = Manager(policy, listener); manager.AutoRecycle = true;
        var firstPeer = Peer(manager, 1);
        var secondPeer = Peer(manager, 2);

        Assert.True(manager.ActivateChannelThree(firstPeer));
        firstPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        firstPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));
        firstPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        firstPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));
        manager.CreateReceiveEvent(Packet(), DeliveryMethod.ReliableOrdered, 0, 0, firstPeer);
        Assert.True(manager.ActivateChannelThree(secondPeer));
        secondPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        secondPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));

        manager.PollEvents();

        Assert.Equal(new[] { (1, (byte)3), (1, (byte)0), (2, (byte)3) }, deliveries);
        Assert.Equal(3, policy.ReleaseAttempts);
        Assert.Equal(3, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(ConnectionState.Disconnected, firstPeer.ConnectionState);
        Assert.Equal(ConnectionState.Connected, secondPeer.ConnectionState);
    }

    [Fact]
    public void CompletedReleaseFailure_AfterDeliveryFailClosesAndRecyclesReader()
    {
        var listener = new EventBasedNetListener();
        int deliveries = 0;
        int disconnectCallbacks = 0;
        var readers = new List<NetPacketReader>();
        listener.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            deliveries++;
            readers.Add(reader);
        };
        listener.PeerDisconnectedEvent += (_, _) =>
        {
            disconnectCallbacks++;
            throw new InvalidOperationException();
        };
        var policy = new Policy { ThrowRelease = true };
        var manager = Manager(policy, listener);
        manager.UnsyncedEvents = true;
        manager.AutoRecycle = true;
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        Assert.Equal(ConnectionState.Connected, peer.ConnectionState);
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));

        Assert.Equal(1, deliveries);
        Assert.Equal(1, disconnectCallbacks);
        Assert.Equal(ConnectionState.Disconnected, peer.ConnectionState);
        Assert.Equal(1, policy.ReleaseAttempts);
        Assert.Equal(1, policy.WReleaseAttempts);
        Assert.Equal(0, policy.ActiveBytes);
        Assert.Equal(0, HeldCount(peer));

        policy.ThrowRelease = false;
        var replacementPeer = Peer(manager, 2);
        Assert.True(manager.ActivateChannelThree(replacementPeer));
        replacementPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        replacementPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));

        Assert.Equal(2, deliveries);
        Assert.Same(readers[0], readers[1]);
        Assert.Equal(2, policy.ReleaseAttempts);
        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
    }

    [Fact]
    public void AutoRecycleFalse_HoldsCompletedReservationUntilApplicationRecyclesExactlyOnce()
    {
        var listener = new EventBasedNetListener();
        NetPacketReader? heldReader = null;
        listener.NetworkReceiveEvent += (_, reader, _, _) => heldReader = reader;
        var policy = new Policy();
        var manager = Manager(policy, listener);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));

        Assert.Equal(0, policy.ReleaseAttempts);
        Assert.Equal(28, policy.ActiveBytes);
        manager.PollEvents();
        Assert.NotNull(heldReader);
        Assert.Equal(0, policy.ReleaseAttempts);
        Assert.Equal(28, policy.ActiveBytes);

        heldReader!.Recycle();
        heldReader.Recycle();
        Assert.Equal(1, policy.ReleaseAttempts);
        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
    }

    [Fact]
    public void PooledReceiveEvent_ResetsRecycleGuardForTheNextCompletedReservation()
    {
        var listener = new EventBasedNetListener();
        var readers = new List<NetPacketReader>();
        listener.NetworkReceiveEvent += (_, reader, _, _) => readers.Add(reader);
        var policy = new Policy();
        var manager = Manager(policy, listener);
        var peer = Peer(manager);

        Assert.True(manager.ActivateChannelThree(peer));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));
        manager.PollEvents();
        readers[0].Recycle();
        readers[0].Recycle();

        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));
        manager.PollEvents();
        Assert.Equal(2, readers.Count);
        Assert.Same(readers[0], readers[1]);
        Assert.Equal(1, policy.ReleaseAttempts);

        readers[1].Recycle();
        readers[1].Recycle();
        Assert.Equal(2, policy.ReleaseAttempts);
        Assert.Equal(2, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
    }

    [Fact]
    public void PurgePendingChannelThree_RecyclesOnlyMatchingPeerAndPreservesOtherQueueOrder()
    {
        var listener = new EventBasedNetListener();
        var delivered = new List<(int PeerId, byte Channel)>();
        listener.NetworkReceiveEvent += (peer, _, channel, _) => delivered.Add((peer.Id, channel));
        var policy = new Policy();
        var manager = Manager(policy, listener); manager.AutoRecycle = true;
        var firstPeer = Peer(manager, 1);
        var secondPeer = Peer(manager, 2);

        manager.CreateReceiveEvent(Packet(), DeliveryMethod.ReliableOrdered, 0, 0, firstPeer);
        Assert.True(manager.ActivateChannelThree(firstPeer));
        firstPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
        firstPeer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));
        manager.CreateReceiveEvent(Packet(), DeliveryMethod.ReliableOrdered, 0, 0, secondPeer);

        manager.PurgeChannelThreeFragments(firstPeer);
        Assert.Equal(1, policy.ReleaseAttempts);
        manager.PollEvents();

        Assert.Equal(new[] { (1, (byte)0), (2, (byte)0) }, delivered);
        Assert.Equal(1, policy.Released);
        Assert.Equal(0, policy.ActiveBytes);
    }

    [Fact]
    public void Stop_RecyclesQueuedCompletedChannelThreeReservation()
    {
        var policy = new Policy();
        var manager = Manager(policy);
        var peer = Peer(manager);

        Assert.True(manager.Start(0));
        try
        {
            Assert.True(manager.ActivateChannelThree(peer));
            peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
            peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));
            Assert.Equal(0, policy.ReleaseAttempts);

            manager.Stop(false);
            Assert.Equal(1, policy.ReleaseAttempts);
            Assert.Equal(1, policy.Released);
            Assert.Equal(0, policy.ActiveBytes);
        }
        finally
        {
            if (manager.IsRunning)
                manager.Stop(false);
        }
    }

    [Fact]
    public void Stop_DoesNotRecycleCompletedReaderOwnedByTheApplication()
    {
        var listener = new EventBasedNetListener();
        NetPacketReader? heldReader = null;
        listener.NetworkReceiveEvent += (_, reader, _, _) => heldReader = reader;
        var policy = new Policy();
        var manager = Manager(policy, listener);
        var peer = Peer(manager);

        Assert.True(manager.Start(0));
        try
        {
            Assert.True(manager.ActivateChannelThree(peer));
            peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(0, 2, 10));
            peer.AddReliablePacket(DeliveryMethod.ReliableOrdered, Fragment(1, 2, 10));
            manager.PollEvents();
            Assert.NotNull(heldReader);
            Assert.Equal(0, policy.ReleaseAttempts);

            manager.Stop(false);
            Assert.Equal(0, policy.ReleaseAttempts);

            heldReader!.Recycle();
            Assert.Equal(1, policy.ReleaseAttempts);
            Assert.Equal(1, policy.Released);
            Assert.Equal(0, policy.ActiveBytes);
        }
        finally
        {
            if (manager.IsRunning)
                manager.Stop(false);
        }
    }

    [Fact]
    public void V1ChannelsZeroThroughTwo_LoopbackLargeFragmentedPayloadBypassesChannelThreePolicy()
    {
        var serverListener = new EventBasedNetListener();
        var policy = new Policy();
        var received = new Dictionary<byte, (byte[] Payload, DeliveryMethod Delivery)>();
        serverListener.ConnectionRequestEvent += request => request.AcceptIfKey("bounded-v1");
        serverListener.NetworkReceiveEvent += (_, reader, channel, delivery) =>
            received[channel] = (reader.GetRemainingBytes(), delivery);
        var server = new NetManager(serverListener)
        {
            AutoRecycle = true,
            ChannelsCount = 4,
            MtuDiscovery = false,
            MtuOverride = 1024,
        };
        server.ConfigureChannelThreeFragmentPolicy(policy);
        var clientListener = new EventBasedNetListener();
        NetPeer? clientPeer = null;
        clientListener.PeerConnectedEvent += peer => clientPeer = peer;
        var client = new NetManager(clientListener)
        {
            AutoRecycle = true,
            ChannelsCount = 4,
            MtuDiscovery = false,
            MtuOverride = 1024,
        };

        try
        {
            Assert.True(server.Start(0));
            Assert.True(client.Start(0));
            client.Connect("127.0.0.1", server.LocalPort, "bounded-v1");
            PumpUntil(server, client, () => clientPeer?.ConnectionState == ConnectionState.Connected, "loopback connect");

            byte[] large = new byte[34817];
            for (int index = 0; index < large.Length; index++)
                large[index] = (byte)(index % 251);
            clientPeer!.Send(new byte[] { 0x10 }, 0, DeliveryMethod.ReliableOrdered);
            clientPeer.Send(new byte[] { 0x11 }, 1, DeliveryMethod.ReliableOrdered);
            clientPeer.Send(large, 2, DeliveryMethod.ReliableOrdered);
            PumpUntil(server, client, () => received.Count == 3, "V1 deliveries");

            Assert.Equal(new byte[] { 0x10 }, received[0].Payload);
            Assert.Equal(new byte[] { 0x11 }, received[1].Payload);
            Assert.Equal(large, received[2].Payload);
            Assert.All(received.Values, value => Assert.Equal(DeliveryMethod.ReliableOrdered, value.Delivery));
            Assert.Equal(0, policy.CanReceiveCalls);
            Assert.Equal(0, policy.WReserved);
            Assert.Equal(0, policy.Begins);
            Assert.Equal(0, policy.Retained);
        }
        finally
        {
            client.Stop();
            server.Stop();
        }
    }

    [Fact]
    public void PublicPolicyContract_ContainsActivationAndExactLifecycleHooks()
    {
        var policyType = typeof(IChannelThreeFragmentPolicy);
        Assert.NotNull(typeof(NetManager).GetMethod(nameof(NetManager.ActivateChannelThree)));
        Assert.NotNull(policyType.GetMethod(nameof(IChannelThreeFragmentPolicy.TryReserveReorderWindow)));
        Assert.NotNull(policyType.GetMethod(nameof(IChannelThreeFragmentPolicy.TryBegin)));
        Assert.NotNull(policyType.GetMethod(nameof(IChannelThreeFragmentPolicy.Release)));
    }

    static NetManager Manager(Policy policy, EventBasedNetListener? listener = null)
    {
        var manager = new NetManager(listener ?? new EventBasedNetListener()) { ChannelsCount = 4 };
        manager.ConfigureChannelThreeFragmentPolicy(policy);
        return manager;
    }

    static NetPeer Peer(NetManager manager, int id = 1)
    {
        var peer = new NetPeer(manager, new IPEndPoint(IPAddress.Loopback, id), id);
        typeof(NetPeer).GetField("_channels", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(peer, new BaseChannel[16]);
        return peer;
    }

    static int HeldCount(NetPeer peer)
    {
        var held = typeof(LiteNetPeer).GetField("_holdedFragments", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(peer)!;
        return (int)held.GetType().GetProperty("Count")!.GetValue(held)!;
    }

    static NetPacket Packet()
    {
        var packet = new NetPacket(PacketProperty.Channeled, 4) { ChannelId = 14 };
        return packet;
    }

    static NetPacket Fragment(ushort part, ushort total, int bytes, ushort sequence = 0)
    {
        var packet = new NetPacket(PacketProperty.Channeled, 10 + bytes)
        {
            ChannelId = 14,
            FragmentId = 9,
            FragmentPart = part,
            FragmentsTotal = total,
            Sequence = sequence,
        };
        packet.MarkFragmented();
        return packet;
    }

    static void PumpUntil(NetManager server, NetManager client, Func<bool> predicate, string stage)
    {
        var timeout = Stopwatch.StartNew();
        while (!predicate())
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException(stage);
            server.PollEvents();
            client.PollEvents();
            Thread.Sleep(1);
        }
    }

    sealed class ConnectAcceptProbeLayer() : LiteNetLib.Layers.PacketLayerBase(0)
    {
        // PacketProperty は internal なので、先頭バイト下位 5 bit の値で ConnectAccept を識別する。
        const byte ConnectAcceptProperty = 7;

        public NetManager? Server { get; set; }
        public List<int> RegisteredPeersAtConnectAccept { get; } = [];
        public List<int> ConnectedPeersCountAtConnectAccept { get; } = [];

        public override void ProcessInboundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int length) { }

        public override void ProcessOutBoundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int offset, ref int length)
        {
            if (Server is null || length == 0 || (data[offset] & 0x1F) != ConnectAcceptProperty)
                return;
            RegisteredPeersAtConnectAccept.Add(Server.GetPeersCount(ConnectionState.Connected));
            ConnectedPeersCountAtConnectAccept.Add(Server.ConnectedPeersCount);
        }
    }

    sealed class ReorderReservation : IChannelThreeReorderWindowReservation { }

    sealed class AssemblyReservation : IChannelThreeFragmentReservation
    {
        public int Bytes;
        public bool Released;
    }

    sealed class Policy : IChannelThreeFragmentPolicy
    {
        public bool Current;
        public bool ThrowAllocateCompleted;
        public bool ThrowBegin;
        public bool ThrowRelease;
        public bool ThrowRetain;
        public int ActiveBytes;
        public int Begins;
        public int CanReceiveCalls;
        public int Completed;
        public int ElapsedSeconds;
        public int MaxBytes = 34816;
        public int MaxFragments = 35;
        public int Released;
        public int ReleaseAttempts;
        public int Retained;
        public int WReleased;
        public int WReleaseAttempts;
        public int WReserved;

        public bool CanReceive(NetPeer peer, DeliveryMethod method)
        {
            CanReceiveCalls++;
            return Current;
        }

        public IChannelThreeReorderWindowReservation TryReserveReorderWindow(NetPeer peer)
        {
            WReserved++;
            return new ReorderReservation();
        }

        public IChannelThreeFragmentReservation TryBegin(NetPeer peer, ushort fragmentId, ushort fragmentsTotal, byte[] rawData, int payloadOffset, int payloadLength)
        {
            if (ThrowBegin)
                throw new InvalidOperationException();
            if (fragmentsTotal > MaxFragments)
                return null!;
            Begins++;
            return new AssemblyReservation();
        }

        public bool TryRetain(IChannelThreeFragmentReservation reservation, ushort fragmentPart, int payloadBytes)
        {
            if (ThrowRetain)
                throw new InvalidOperationException();
            if (ActiveBytes + payloadBytes > MaxBytes)
                return false;
            var assembly = (AssemblyReservation)reservation;
            assembly.Bytes += payloadBytes;
            ActiveBytes += payloadBytes;
            Retained += payloadBytes;
            return true;
        }

        public bool TryAllocateCompleted(IChannelThreeFragmentReservation reservation, int completedBytes)
        {
            if (ThrowAllocateCompleted)
                throw new InvalidOperationException();
            if (completedBytes > MaxBytes)
                return false;
            Completed++;
            return true;
        }

        public bool IsExpired(IChannelThreeFragmentReservation reservation) => ElapsedSeconds >= 5;

        public void Release(IChannelThreeFragmentReservation reservation, ChannelThreeFragmentReleaseReason reason)
        {
            var assembly = (AssemblyReservation)reservation;
            if (assembly.Released)
                throw new InvalidOperationException("reservation released twice");
            assembly.Released = true;
            ActiveBytes -= assembly.Bytes;
            ReleaseAttempts++;
            if (ThrowRelease)
                throw new InvalidOperationException();
            Released++;
        }

        public void ReleaseReorderWindow(IChannelThreeReorderWindowReservation reservation, ChannelThreeFragmentReleaseReason reason)
        {
            WReleaseAttempts++;
            WReleased++;
        }
    }
}
