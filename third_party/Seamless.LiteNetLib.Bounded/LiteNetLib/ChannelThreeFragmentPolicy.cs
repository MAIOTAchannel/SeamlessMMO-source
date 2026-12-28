using System;

namespace LiteNetLib
{
    /// <summary>
    /// Opaque reservation held by the channel-3 fragment policy for one reassembly.
    /// </summary>
    public interface IChannelThreeFragmentReservation
    {
    }

    /// <summary>
    /// Opaque reservation for one current peer's fixed channel-3 ReliableOrdered reorder window.
    /// </summary>
    public interface IChannelThreeReorderWindowReservation
    {
    }

    /// <summary>
    /// Cause for releasing a channel-3 fragment reservation.
    /// </summary>
    public enum ChannelThreeFragmentReleaseReason
    {
        Completed,
        Rejected,
        MetadataMismatch,
        Expired,
        PeerInvalidated,
        PeerDisconnected,
        ManagerStopped,
        PolicyFault
    }

    /// <summary>
    /// Start-time policy for the dedicated channel-3 ReliableOrdered fragment path.
    /// </summary>
    public interface IChannelThreeFragmentPolicy
    {
        /// <summary>
        /// Returns whether this peer is the current authenticated channel-3 endpoint.
        /// </summary>
        bool CanReceive(NetPeer peer, DeliveryMethod deliveryMethod);

        /// <summary>
        /// Reserves the fixed 64-slot ReliableOrdered reorder-window budget before that channel is created.
        /// </summary>
        IChannelThreeReorderWindowReservation TryReserveReorderWindow(NetPeer peer);

        /// <summary>
        /// Validates part zero before a held fragment array is allocated.
        /// Returns an opaque reservation when the assembly is admitted.
        /// </summary>
        IChannelThreeFragmentReservation TryBegin(
            NetPeer peer,
            ushort fragmentId,
            ushort fragmentsTotal,
            byte[] payload,
            int payloadOffset,
            int payloadLength);

        /// <summary>
        /// Reserves a unique fragment payload before LiteNetLib stores the packet.
        /// </summary>
        bool TryRetain(IChannelThreeFragmentReservation reservation, ushort fragmentPart, int payloadLength);

        /// <summary>
        /// Reserves the completed reassembly buffer before LiteNetLib allocates it.
        /// </summary>
        bool TryAllocateCompleted(IChannelThreeFragmentReservation reservation, int completedPayloadLength);

        /// <summary>
        /// Returns true when the monotonic policy deadline has expired.
        /// </summary>
        bool IsExpired(IChannelThreeFragmentReservation reservation);

        /// <summary>
        /// Releases a reservation exactly once after LiteNetLib recycles its held packets.
        /// </summary>
        void Release(IChannelThreeFragmentReservation reservation, ChannelThreeFragmentReleaseReason reason);

        /// <summary>
        /// Releases the peer's fixed reorder-window budget exactly once after the channel is purged.
        /// </summary>
        void ReleaseReorderWindow(IChannelThreeReorderWindowReservation reservation, ChannelThreeFragmentReleaseReason reason);
    }
}
