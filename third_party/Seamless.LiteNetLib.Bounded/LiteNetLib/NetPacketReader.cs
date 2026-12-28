using LiteNetLib.Utils;
using System.Threading;

namespace LiteNetLib
{
    public sealed class NetPacketReader : NetDataReader
    {
        private NetPacket _packet;
        private readonly LiteNetManager _manager;
        private readonly NetEvent _evt;

        internal NetPacketReader(LiteNetManager manager, NetEvent evt)
        {
            _manager = manager;
            _evt = evt;
        }

        internal void SetSource(NetPacket packet, int headerSize)
        {
            _evt.RecycleStarted = 0;
            if (packet == null)
                return;
            _packet = packet;
            _data = packet.RawData;
            _position = headerSize;
            _offset = headerSize;
            _dataSize = packet.Size;
        }

        internal void RecycleInternal()
        {
            if (Interlocked.Exchange(ref _evt.RecycleStarted, 1) != 0)
                return;
            Clear();
            NetPacket packet = _packet;
            _packet = null;
            try
            {
                if (packet != null)
                {
                    LiteNetPeer completionPeer = packet.ChannelThreeCompletionPeer;
                    if (_manager is NetManager manager && !manager.ReleaseChannelThreeCompletion(packet))
                    {
                        if (completionPeer is NetPeer netPeer)
                            Interlocked.Exchange(ref netPeer.ChannelThreeReceiveFailed, 1);
                        try
                        {
                            manager.DisconnectPeerForce(completionPeer, DisconnectReason.InvalidProtocol, 0, null);
                        }
                        catch
                        {
                            // A channel-3 release fault must still return its packet and event to the pool.
                        }
                    }
                }
            }
            finally
            {
                if (packet != null)
                    _manager.PoolRecycle(packet);
                _manager.RecycleEvent(_evt);
            }
        }

        public void Recycle()
        {
            if (_manager.AutoRecycle)
                return;
            RecycleInternal();
        }
    }
}
