using System;
using System.Collections.Generic;
using LiteNetLib;

namespace Seamless.ZoneProgress
{
    /// <summary>GatewayConnector-only bridge for the neutral sender. It owns no durable state.</summary>
    internal sealed class GatewayZoneEventTransportAdapter : IZoneOutboxEventTransport
    {
        private readonly Server _server;
        private readonly Func<NetPeer, bool> _isCurrent;
        private readonly Dictionary<ZoneOutboxTransportConnectionContext, NetPeer> _peers = new Dictionary<ZoneOutboxTransportConnectionContext, NetPeer>();
        internal GatewayZoneEventTransportAdapter(Server server, Func<NetPeer, bool> isCurrent) { _server = server; _isCurrent = isCurrent; }
        internal ZoneOutboxTransportConnectionContext Attach(NetPeer peer)
        {
            if (peer == null || _server == null || _isCurrent == null || !_isCurrent(peer)) return null;
            object identity = new object();
            var context = new ZoneOutboxTransportConnectionContext(identity, (value, join) => ReferenceEquals(value, identity) && _isCurrent(peer));
            _peers.Add(context, peer);
            return context;
        }
        internal void Detach(NetPeer peer)
        {
            if (peer == null) return;
            var remove = new List<ZoneOutboxTransportConnectionContext>(); foreach (var pair in _peers) if (pair.Value == peer) remove.Add(pair.Key);
            foreach (var context in remove) _peers.Remove(context);
        }
        public bool CanQueue(ZoneOutboxTransportConnectionContext context)
        {
            if (!_peers.TryGetValue(context, out NetPeer peer) || !_isCurrent(peer)) return false;
            try { return peer.ConnectionState == ConnectionState.Connected && peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ZoneEventChannel, true) < 64; }
            catch { return false; }
        }
        public bool TryEnqueue(ZoneOutboxTransportConnectionContext context, ZoneProgressEventRequest2Packet request)
        {
            if (!CanQueue(context) || !ZoneEventTransportPacketValidation.IsValid(request) || !_peers.TryGetValue(context, out NetPeer peer)) return false;
            // Check immediately before the actual ReliableOrdered enqueue as queue state can change during packet construction.
            if (!CanQueue(context)) return false;
            try { return _server.TrySendZoneEvent(peer, request); }
            catch { return false; }
        }
    }
}
