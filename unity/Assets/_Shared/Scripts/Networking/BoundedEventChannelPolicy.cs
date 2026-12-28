using System;
using System.Collections.Generic;
using System.Diagnostics;
using LiteNetLib;

#nullable enable

namespace Seamless.Networking
{
    public sealed class BoundedEventChannelCapacity
    {
        public const int MaximumSerializedBytes = 34816;
        public const int MaximumFragments = 35;
        public const int FixedMtu = 1024;
        public const int ReorderWindowSlots = 64;
        public const int AssemblyReservationBytes = MaximumFragments * FixedMtu + MaximumFragments * 8 + MaximumSerializedBytes + 256;
        public const int ReorderWindowReservationBytes = ReorderWindowSlots * (FixedMtu + 64);

        public BoundedEventChannelCapacity(int maximumActivePlacements, int maximumCurrentPeers)
        {
            if (maximumActivePlacements <= 0) throw new ArgumentOutOfRangeException(nameof(maximumActivePlacements));
            if (maximumCurrentPeers <= 0) throw new ArgumentOutOfRangeException(nameof(maximumCurrentPeers));
            MaximumActivePlacements = maximumActivePlacements;
            MaximumCurrentPeers = maximumCurrentPeers;
            try
            {
                MaximumAssemblies = checked(maximumActivePlacements * maximumCurrentPeers);
                MaximumAssemblyBytes = checked((long)MaximumAssemblies * AssemblyReservationBytes);
                MaximumReorderBytes = checked((long)maximumCurrentPeers * ReorderWindowReservationBytes);
            }
            catch (OverflowException)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumCurrentPeers), "Event channel capacity overflows its checked aggregate budget.");
            }
        }

        public int MaximumActivePlacements { get; }
        public int MaximumCurrentPeers { get; }
        public int MaximumAssemblies { get; }
        public long MaximumAssemblyBytes { get; }
        public long MaximumReorderBytes { get; }
    }

    /// <summary>
    /// Thread-safe authority and accounting for the dedicated channel-3 receive hook. Network threads inspect
    /// only this immutable-capacity policy; registration maps remain owned by their application main loops.
    /// </summary>
    public sealed class BoundedEventChannelPolicy : IChannelThreeFragmentPolicy
    {
        private sealed class ReferenceComparer : IEqualityComparer<NetPeer>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(NetPeer? left, NetPeer? right) => ReferenceEquals(left, right);
            public int GetHashCode(NetPeer value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        private sealed class Assembly : IChannelThreeFragmentReservation
        {
            internal Assembly(NetPeer peer, long started) { Peer = peer; Started = started; }
            internal readonly NetPeer Peer;
            internal readonly long Started;
            internal int RetainedBytes;
            internal bool Completed;
            internal bool Released;
        }

        private sealed class Window : IChannelThreeReorderWindowReservation
        {
            internal Window(NetPeer peer) { Peer = peer; }
            internal readonly NetPeer Peer;
            internal bool Released;
        }

        private readonly object _gate = new object();
        private readonly BoundedEventChannelCapacity _capacity;
        private readonly ulong _allowedPacketHash;
        private readonly Func<long> _timestamp;
        private readonly long _expiryTicks;
        private readonly HashSet<NetPeer> _prepared = new HashSet<NetPeer>(ReferenceComparer.Instance);
        private readonly HashSet<NetPeer> _current = new HashSet<NetPeer>(ReferenceComparer.Instance);
        private readonly Dictionary<NetPeer, int> _assembliesByPeer = new Dictionary<NetPeer, int>(ReferenceComparer.Instance);
        private readonly HashSet<NetPeer> _windows = new HashSet<NetPeer>(ReferenceComparer.Instance);
        private int _assemblies;
        private long _assemblyBytes;
        private long _reorderBytes;
        private int _peakAssemblies;
        private long _peakAssemblyBytes;
        private long _peakReorderBytes;
        private long _rejects;
        private long _expiries;

        public BoundedEventChannelPolicy(BoundedEventChannelCapacity capacity, ulong allowedPacketHash, TimeSpan? expiry = null, Func<long>? timestamp = null)
        {
            _capacity = capacity ?? throw new ArgumentNullException(nameof(capacity));
            if (allowedPacketHash == 0) throw new ArgumentOutOfRangeException(nameof(allowedPacketHash));
            _allowedPacketHash = allowedPacketHash;
            _timestamp = timestamp ?? Stopwatch.GetTimestamp;
            TimeSpan configured = expiry ?? TimeSpan.FromSeconds(5);
            if (configured <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(expiry));
            _expiryTicks = checked((long)(configured.TotalSeconds * Stopwatch.Frequency));
        }

        public BoundedEventChannelCapacity Capacity => _capacity;
        public int CurrentAssemblies { get { lock (_gate) return _assemblies; } }
        public long CurrentAssemblyBytes { get { lock (_gate) return _assemblyBytes; } }
        public long CurrentReorderBytes { get { lock (_gate) return _reorderBytes; } }
        public int PeakAssemblies { get { lock (_gate) return _peakAssemblies; } }
        public long PeakAssemblyBytes { get { lock (_gate) return _peakAssemblyBytes; } }
        public long PeakReorderBytes { get { lock (_gate) return _peakReorderBytes; } }
        public long RejectCount { get { lock (_gate) return _rejects; } }
        public long ExpiryCount { get { lock (_gate) return _expiries; } }
        public int CurrentPeerCount { get { lock (_gate) return _current.Count; } }
        public int PreparedPeerCount { get { lock (_gate) return _prepared.Count; } }

        public static ulong PacketHash<T>()
        {
            ulong hash = 14695981039346656037UL;
            string name = typeof(T).ToString();
            for (int i = 0; i < name.Length; i++) { hash ^= name[i]; hash *= 1099511628211UL; }
            return hash;
        }

        public bool Prepare(NetPeer peer)
        {
            if (peer == null) return false;
            lock (_gate)
            {
                if (_prepared.Contains(peer)) return true;
                if (_current.Contains(peer) || _prepared.Count + _current.Count >= _capacity.MaximumCurrentPeers) { _rejects++; return false; }
                return _prepared.Add(peer);
            }
        }

        public bool PublishPreparedCurrent(NetPeer peer)
        {
            if (peer == null) return false;
            lock (_gate)
            {
                if (!_prepared.Contains(peer) || !_windows.Contains(peer)) { _rejects++; return false; }
                _prepared.Remove(peer);
                return _current.Add(peer);
            }
        }

        public void Invalidate(NetPeer peer)
        {
            if (peer == null) return;
            lock (_gate) { _prepared.Remove(peer); _current.Remove(peer); }
        }
        public bool IsCurrent(NetPeer peer) { if (peer == null) return false; lock (_gate) return _current.Contains(peer); }
        public bool CanReceive(NetPeer peer, DeliveryMethod deliveryMethod) => deliveryMethod == DeliveryMethod.ReliableOrdered && IsCurrent(peer);

        public IChannelThreeReorderWindowReservation TryReserveReorderWindow(NetPeer peer)
        {
            lock (_gate)
            {
                if (peer == null || !_prepared.Contains(peer) || _windows.Contains(peer)) { _rejects++; return null!; }
                long after;
                try { after = checked(_reorderBytes + BoundedEventChannelCapacity.ReorderWindowReservationBytes); }
                catch (OverflowException) { _rejects++; return null!; }
                if (after > _capacity.MaximumReorderBytes) { _rejects++; return null!; }
                _windows.Add(peer);
                _reorderBytes = after;
                if (after > _peakReorderBytes) _peakReorderBytes = after;
                return new Window(peer);
            }
        }

        public IChannelThreeFragmentReservation TryBegin(NetPeer peer, ushort fragmentId, ushort total, byte[] payload, int offset, int length)
        {
            lock (_gate)
            {
                if (peer == null || !_current.Contains(peer) || total == 0 || total > BoundedEventChannelCapacity.MaximumFragments ||
                    payload == null || offset < 0 || length < sizeof(ulong) || offset > payload.Length - length || ReadUInt64(payload, offset) != _allowedPacketHash)
                { _rejects++; return null!; }

                _assembliesByPeer.TryGetValue(peer, out int peerCount);
                if (peerCount >= _capacity.MaximumActivePlacements || _assemblies >= _capacity.MaximumAssemblies ||
                    _assemblyBytes > _capacity.MaximumAssemblyBytes - BoundedEventChannelCapacity.AssemblyReservationBytes)
                { _rejects++; return null!; }

                _assembliesByPeer[peer] = peerCount + 1;
                _assemblies++;
                _assemblyBytes += BoundedEventChannelCapacity.AssemblyReservationBytes;
                if (_assemblies > _peakAssemblies) _peakAssemblies = _assemblies;
                if (_assemblyBytes > _peakAssemblyBytes) _peakAssemblyBytes = _assemblyBytes;
                return new Assembly(peer, _timestamp());
            }
        }

        public bool TryRetain(IChannelThreeFragmentReservation reservation, ushort part, int length)
        {
            lock (_gate)
            {
                if (!(reservation is Assembly value) || value.Released || !_current.Contains(value.Peer) ||
                    part >= BoundedEventChannelCapacity.MaximumFragments || length < 0 ||
                    value.RetainedBytes > BoundedEventChannelCapacity.MaximumSerializedBytes - length)
                { _rejects++; return false; }
                value.RetainedBytes += length;
                return true;
            }
        }

        public bool TryAllocateCompleted(IChannelThreeFragmentReservation reservation, int length)
        {
            lock (_gate)
            {
                if (!(reservation is Assembly value) || value.Released || !_current.Contains(value.Peer) ||
                    value.Completed || length < 0 || length > BoundedEventChannelCapacity.MaximumSerializedBytes)
                { _rejects++; return false; }
                value.Completed = true;
                return true;
            }
        }

        public bool IsExpired(IChannelThreeFragmentReservation reservation)
        {
            lock (_gate) return reservation is Assembly value && !value.Released && _timestamp() - value.Started >= _expiryTicks;
        }

        public void Release(IChannelThreeFragmentReservation reservation, ChannelThreeFragmentReleaseReason reason)
        {
            lock (_gate)
            {
                if (!(reservation is Assembly value) || value.Released) return;
                value.Released = true;
                if (_assembliesByPeer.TryGetValue(value.Peer, out int peerCount))
                {
                    if (peerCount <= 1) _assembliesByPeer.Remove(value.Peer);
                    else _assembliesByPeer[value.Peer] = peerCount - 1;
                }
                _assemblies--;
                _assemblyBytes -= BoundedEventChannelCapacity.AssemblyReservationBytes;
                if (reason == ChannelThreeFragmentReleaseReason.Expired) _expiries++;
            }
        }

        public void ReleaseReorderWindow(IChannelThreeReorderWindowReservation reservation, ChannelThreeFragmentReleaseReason reason)
        {
            lock (_gate)
            {
                if (!(reservation is Window value) || value.Released) return;
                value.Released = true;
                if (_windows.Remove(value.Peer)) _reorderBytes -= BoundedEventChannelCapacity.ReorderWindowReservationBytes;
            }
        }

        private static ulong ReadUInt64(byte[] payload, int offset)
        {
            return (ulong)payload[offset] | ((ulong)payload[offset + 1] << 8) | ((ulong)payload[offset + 2] << 16) |
                   ((ulong)payload[offset + 3] << 24) | ((ulong)payload[offset + 4] << 32) | ((ulong)payload[offset + 5] << 40) |
                   ((ulong)payload[offset + 6] << 48) | ((ulong)payload[offset + 7] << 56);
        }
    }
}
