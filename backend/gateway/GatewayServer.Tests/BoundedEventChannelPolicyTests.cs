using System.Diagnostics;
using GatewayServer;
using LiteNetLib;
using Seamless.Networking;

namespace GatewayServer.Tests;

public sealed class BoundedEventChannelPolicyTests
{
    private const string Key = "bounded-event-policy-test";

    [Fact]
    public void CapacityUsesCheckedPerPeerAndAggregateReservations()
    {
        var capacity = new BoundedEventChannelCapacity(2, 3);

        Assert.Equal(6, capacity.MaximumAssemblies);
        Assert.Equal(6L * BoundedEventChannelCapacity.AssemblyReservationBytes, capacity.MaximumAssemblyBytes);
        Assert.Equal(3L * BoundedEventChannelCapacity.ReorderWindowReservationBytes, capacity.MaximumReorderBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedEventChannelCapacity(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedEventChannelCapacity(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedEventChannelCapacity(int.MaxValue, int.MaxValue));
    }

    [Fact]
    public void PrepareActivatePublishAndReplacementKeepOneCurrentWindow()
    {
        ulong hash = BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>();
        var policy = new BoundedEventChannelPolicy(new BoundedEventChannelCapacity(2, 1), hash);
        using var network = new PeerNetwork(policy);
        (NetPeer first, NetPeer second) = network.ConnectTwo();

        Assert.True(policy.Prepare(first));
        Assert.False(policy.IsCurrent(first));
        Assert.True(network.Server.ActivateChannelThree(first));
        Assert.Equal(BoundedEventChannelCapacity.ReorderWindowReservationBytes, policy.CurrentReorderBytes);
        Assert.True(policy.PublishPreparedCurrent(first));
        Assert.True(policy.IsCurrent(first));
        Assert.False(policy.Prepare(second));

        policy.Invalidate(first);
        network.Server.PurgeChannelThreeFragments(first);
        Assert.Equal(0, policy.CurrentPeerCount);
        Assert.Equal(0, policy.CurrentReorderBytes);
        Assert.True(policy.Prepare(second));
        Assert.True(network.Server.ActivateChannelThree(second));
        Assert.True(policy.PublishPreparedCurrent(second));
        Assert.True(policy.IsCurrent(second));
        Assert.False(policy.IsCurrent(first));
        Assert.True(policy.RejectCount >= 1);
    }

    [Fact]
    public void AssemblyLimitsBytesExpiryAndReleaseAreExact()
    {
        long now = 0;
        ulong hash = BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>();
        var policy = new BoundedEventChannelPolicy(new BoundedEventChannelCapacity(2, 1), hash, TimeSpan.FromSeconds(5), () => now);
        using var network = new PeerNetwork(policy);
        NetPeer peer = network.ConnectOne();
        Assert.True(policy.Prepare(peer));
        Assert.True(network.Server.ActivateChannelThree(peer));
        Assert.True(policy.PublishPreparedCurrent(peer));
        Assert.True(policy.CanReceive(peer, DeliveryMethod.ReliableOrdered));
        Assert.False(policy.CanReceive(peer, DeliveryMethod.Unreliable));

        byte[] header = BitConverter.GetBytes(hash);
        IChannelThreeFragmentReservation first = Assert.IsAssignableFrom<IChannelThreeFragmentReservation>(
            policy.TryBegin(peer, 1, BoundedEventChannelCapacity.MaximumFragments, header, 0, header.Length));
        IChannelThreeFragmentReservation second = Assert.IsAssignableFrom<IChannelThreeFragmentReservation>(
            policy.TryBegin(peer, 2, BoundedEventChannelCapacity.MaximumFragments, header, 0, header.Length));
        Assert.Null(policy.TryBegin(peer, 3, 1, header, 0, header.Length));
        Assert.Equal(2, policy.CurrentAssemblies);
        Assert.Equal(2L * BoundedEventChannelCapacity.AssemblyReservationBytes, policy.CurrentAssemblyBytes);

        Assert.True(policy.TryRetain(first, 0, BoundedEventChannelCapacity.MaximumSerializedBytes));
        Assert.False(policy.TryRetain(first, 1, 1));
        Assert.True(policy.TryAllocateCompleted(first, BoundedEventChannelCapacity.MaximumSerializedBytes));
        Assert.False(policy.TryAllocateCompleted(second, BoundedEventChannelCapacity.MaximumSerializedBytes + 1));
        Assert.Null(policy.TryBegin(peer, 4, BoundedEventChannelCapacity.MaximumFragments + 1, header, 0, header.Length));
        byte[] wrong = new byte[sizeof(ulong)];
        Assert.Null(policy.TryBegin(peer, 5, 1, wrong, 0, wrong.Length));

        now = 5L * Stopwatch.Frequency - 1;
        Assert.False(policy.IsExpired(second));
        now++;
        Assert.True(policy.IsExpired(second));
        policy.Release(second, ChannelThreeFragmentReleaseReason.Expired);
        policy.Release(second, ChannelThreeFragmentReleaseReason.Expired);
        Assert.Equal(1, policy.CurrentAssemblies);
        Assert.Equal(1, policy.ExpiryCount);
        policy.Release(first, ChannelThreeFragmentReleaseReason.Completed);
        Assert.Equal(0, policy.CurrentAssemblies);
        Assert.Equal(0, policy.CurrentAssemblyBytes);
        Assert.Equal(2, policy.PeakAssemblies);
    }

    [Fact]
    public void InvalidateFencesRetainAndCompletionBeforePurgeReleasesTheLedger()
    {
        ulong hash = BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>();
        var policy = new BoundedEventChannelPolicy(new BoundedEventChannelCapacity(1, 1), hash);
        using var network = new PeerNetwork(policy);
        NetPeer peer = network.ConnectOne();
        Assert.True(policy.Prepare(peer));
        Assert.True(network.Server.ActivateChannelThree(peer));
        Assert.True(policy.PublishPreparedCurrent(peer));
        IChannelThreeFragmentReservation reservation = Assert.IsAssignableFrom<IChannelThreeFragmentReservation>(
            policy.TryBegin(peer, 1, 1, BitConverter.GetBytes(hash), 0, sizeof(ulong)));

        policy.Invalidate(peer);

        Assert.False(policy.TryRetain(reservation, 0, sizeof(ulong)));
        Assert.False(policy.TryAllocateCompleted(reservation, sizeof(ulong)));
        policy.Release(reservation, ChannelThreeFragmentReleaseReason.PeerInvalidated);
        network.Server.PurgeChannelThreeFragments(peer);
        Assert.Equal(0, policy.CurrentAssemblies);
        Assert.Equal(0, policy.CurrentAssemblyBytes);
        Assert.Equal(0, policy.CurrentReorderBytes);
    }

    private sealed class PeerNetwork : IDisposable
    {
        private readonly EventBasedNetListener _serverListener = new();
        private readonly List<NetManager> _clients = [];
        private readonly List<NetPeer> _serverPeers = [];

        internal PeerNetwork(IChannelThreeFragmentPolicy policy)
        {
            Server = new NetManager(_serverListener)
            {
                ChannelsCount = NetChannels.ZonePeerCount,
                MtuDiscovery = false,
                MtuOverride = 0,
            };
            Server.ConfigureChannelThreeFragmentPolicy(policy);
            _serverListener.ConnectionRequestEvent += request => request.AcceptIfKey(Key);
            _serverListener.PeerConnectedEvent += peer => _serverPeers.Add(peer);
            Assert.True(Server.Start(0));
        }

        internal NetManager Server { get; }
        internal NetPeer ConnectOne()
        {
            var client = new NetManager(new EventBasedNetListener())
            {
                ChannelsCount = NetChannels.ZonePeerCount,
                MtuDiscovery = false,
                MtuOverride = 0,
            };
            Assert.True(client.Start());
            _clients.Add(client);
            client.Connect("127.0.0.1", Server.LocalPort, Key);
            int expected = _serverPeers.Count + 1;
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Server.PollEvents();
                client.PollEvents();
                return _serverPeers.Count == expected;
            }, TimeSpan.FromSeconds(3)));
            NetPeer peer = _serverPeers[^1];
            Assert.Equal(BoundedEventChannelCapacity.FixedMtu, peer.Mtu);
            return peer;
        }

        internal (NetPeer First, NetPeer Second) ConnectTwo() => (ConnectOne(), ConnectOne());

        public void Dispose()
        {
            foreach (NetManager client in _clients) client.Stop();
            Server.Stop();
        }
    }
}
