using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using LiteNetLib;
using Seamless.Networking;

static class PolicyVectors
{
    internal static object Stateful()
    {
        ulong hash = BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>();
        byte[] header = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(header, hash);
        long now = 0;
        var policy = new BoundedEventChannelPolicy(new(2, 1), hash, TimeSpan.FromSeconds(5), () => now);
        NetPeer first = (NetPeer)RuntimeHelpers.GetUninitializedObject(typeof(NetPeer));
        NetPeer second = (NetPeer)RuntimeHelpers.GetUninitializedObject(typeof(NetPeer));
        var rows = new List<object>();
        void Add(string operation, int peer, bool accepted, string reason = "", int slot = 0, int part = 0,
            int length = 0, int total = 0, long elapsedNs = 0) {
            rows.Add(new { Operation = operation, Peer = peer, Accepted = accepted, Reason = accepted ? "" : reason,
                Slot = slot, Part = part, Length = length, Total = total, ElapsedNs = elapsedNs,
                policy.CurrentAssemblies, policy.CurrentAssemblyBytes, policy.CurrentReorderBytes,
                policy.PeakAssemblies, policy.PeakAssemblyBytes, policy.PeakReorderBytes, policy.RejectCount,
                policy.ExpiryCount, policy.CurrentPeerCount, policy.PreparedPeerCount });
        }
        Add("prepare", 1, policy.Prepare(first));
        Add("prepare", 1, policy.Prepare(first));
        Add("publish", 1, policy.PublishPreparedCurrent(first), "window_missing");
        Add("receive", 1, policy.CanReceive(first, DeliveryMethod.ReliableOrdered));
        var window = policy.TryReserveReorderWindow(first);
        Add("window", 1, window is not null);
        Add("window", 1, policy.TryReserveReorderWindow(first) is not null, "window_already_reserved");
        Add("publish", 1, policy.PublishPreparedCurrent(first));
        Add("prepare", 1, policy.Prepare(first), "current_peer");
        Add("prepare", 2, policy.Prepare(second), "peer_limit");
        Add("receive", 1, policy.CanReceive(first, DeliveryMethod.ReliableOrdered));
        Add("unreliable", 1, policy.CanReceive(first, DeliveryMethod.Unreliable));
        Add("begin", 1, policy.TryBegin(first, 1, 36, header, 0, header.Length) is not null, "invalid_fragment", total: 36);
        Add("wrongHash", 1, policy.TryBegin(first, 1, 1, new byte[8], 0, 8) is not null, "invalid_fragment", total: 1);
        var a = policy.TryBegin(first, 1, 35, header, 0, header.Length);
        Add("begin", 1, a is not null, slot: 1, total: 35);
        var b = policy.TryBegin(first, 2, 1, header, 0, header.Length);
        Add("begin", 1, b is not null, slot: 2, total: 1);
        Add("begin", 1, policy.TryBegin(first, 3, 1, header, 0, header.Length) is not null, "assembly_budget", total: 1);
        Add("retain", 1, policy.TryRetain(a!, 0, 34816), slot: 1, length: 34816);
        Add("retain", 1, policy.TryRetain(a!, 1, 1), "invalid_length", slot: 1, part: 1, length: 1);
        Add("complete", 1, policy.TryAllocateCompleted(a!, 34816), slot: 1, length: 34816);
        Add("complete", 1, policy.TryAllocateCompleted(a!, 1), "already_completed", slot: 1, length: 1);
        Add("complete", 1, policy.TryAllocateCompleted(b!, 34817), "invalid_length", slot: 2, length: 34817);
        now = 5 * Stopwatch.Frequency - 1;
        Add("expired", 1, policy.IsExpired(b!), slot: 2, elapsedNs: 4_999_999_999);
        now++;
        Add("expired", 1, policy.IsExpired(b!), slot: 2, elapsedNs: 5_000_000_000);
        policy.Release(b!, ChannelThreeFragmentReleaseReason.Expired);
        Add("expireRelease", 1, true, slot: 2);
        policy.Release(b!, ChannelThreeFragmentReleaseReason.Expired);
        Add("expireRelease", 1, true, slot: 2);
        policy.Invalidate(first);
        Add("invalidate", 1, true);
        Add("retain", 1, policy.TryRetain(a!, 0, 0), "not_current", slot: 1);
        Add("complete", 1, policy.TryAllocateCompleted(a!, 1), "not_current", slot: 1, length: 1);
        Add("prepare", 2, policy.Prepare(second));
        Add("window", 2, policy.TryReserveReorderWindow(second) is not null, "window_budget");
        policy.Release(a!, ChannelThreeFragmentReleaseReason.PeerInvalidated);
        Add("release", 1, true, slot: 1);
        policy.ReleaseReorderWindow(window!, ChannelThreeFragmentReleaseReason.PeerInvalidated);
        Add("purge", 1, true);
        var replacement = policy.TryReserveReorderWindow(second);
        Add("window", 2, replacement is not null);
        Add("publish", 2, policy.PublishPreparedCurrent(second));
        Add("receive", 1, policy.CanReceive(first, DeliveryMethod.ReliableOrdered));
        Add("receive", 2, policy.CanReceive(second, DeliveryMethod.ReliableOrdered));
        return new { Hash = hash, Rows = rows };
    }

    // Connect and purge through the linked LiteNetLib implementation, as the Gateway tests do.
    internal static object Activation()
    {
        const string connectKey = "gameshared-vector-loopback";
        ulong hash = BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>();
        var policy = new BoundedEventChannelPolicy(new(2, 1), hash);
        var listener = new EventBasedNetListener();
        NetPeer? peer = null;
        listener.ConnectionRequestEvent += request => request.AcceptIfKey(connectKey);
        listener.PeerConnectedEvent += connected => peer = connected;
        var server = new NetManager(listener) { ChannelsCount = 4, MtuDiscovery = false, MtuOverride = 0 };
        var client = new NetManager(new EventBasedNetListener()) { ChannelsCount = 4, MtuDiscovery = false, MtuOverride = 0 };
        server.ConfigureChannelThreeFragmentPolicy(policy);
        try {
            if (!server.Start(0) || !client.Start()) throw new InvalidOperationException("Loopback fixture could not start.");
            client.Connect("127.0.0.1", server.LocalPort, connectKey);
            if (!SpinWait.SpinUntil(() => {
                server.PollEvents();
                client.PollEvents();
                return peer is not null;
            }, TimeSpan.FromSeconds(3))) throw new TimeoutException("Loopback fixture could not connect.");
            bool prepared = policy.Prepare(peer!);
            bool activated = server.ActivateChannelThree(peer!);
            long reserved = policy.CurrentReorderBytes;
            bool published = policy.PublishPreparedCurrent(peer!);
            policy.Invalidate(peer!);
            server.PurgeChannelThreeFragments(peer!);
            return new { Hash = hash, Prepared = prepared, Activated = activated, Published = published,
                Reserved = reserved, After = policy.CurrentReorderBytes, Current = policy.CurrentPeerCount };
        } finally { client.Stop(); server.Stop(); }
    }

}
