namespace GatewayServer;

internal enum GhostRouteResult { Rejected = 0, Buffered = 1, Applied = 2, Retry = 3, Control = 4, Desynchronized = 5 }

internal sealed record GhostRecoveryIdentity(int SourceZoneId, string SourceZoneManagerId, long SourceZoneGeneration,
    long SourceRelayFence, int TargetZoneId, string TargetZoneManagerId, long TargetZoneGeneration,
    long TargetDeliveryFence, ulong StreamGeneration);

internal sealed class GhostRelayRouter
{
    private readonly record struct RouteKey(int SourceZoneId, int TargetZoneId);
    private readonly record struct StreamKey(RouteKey Route, string SourceManagerId, long SourceGeneration,
        long RelayFence, string TargetManagerId, long TargetGeneration, long DeliveryFence, ulong StreamGeneration);
    private sealed class PendingSnapshot(StreamKey identity, ulong sequence, DateTime expiresUtc)
    {
        public StreamKey Identity { get; } = identity;
        public ulong BeginSequence { get; } = sequence;
        public ulong LastSequence { get; set; } = sequence;
        public DateTime ExpiresUtc { get; set; } = expiresUtc;
        public List<GhostBusEnvelope> Items { get; } = [];
    }
    private sealed class Watermark(ulong sequence, bool removed)
    { public ulong Sequence { get; set; }=sequence; public bool Removed { get; set; }=removed; }

    private readonly string _localGatewayId;
    private readonly int _maxPayloadBytes;
    private readonly Dictionary<string,DateTime> _seen=new(StringComparer.Ordinal);
    private readonly Dictionary<RouteKey,PendingSnapshot> _pending=new();
    private readonly HashSet<RouteKey> _desynchronized=[];
    private readonly Dictionary<RouteKey,ulong> _latestGeneration=new();
    private readonly Dictionary<RouteKey,StreamKey> _activeIdentity=new();
    private readonly Dictionary<StreamKey,Watermark> _watermarks=new();

    public GhostRelayRouter(string localGatewayId,int maxPayloadBytes=64*1024)
    { if(!GhostEnvelopeValidator.Canonical(localGatewayId,128))throw new ArgumentException("Invalid gateway ID.",nameof(localGatewayId)); if(maxPayloadBytes<=0)throw new ArgumentOutOfRangeException(nameof(maxPayloadBytes)); _localGatewayId=localGatewayId; _maxPayloadBytes=maxPayloadBytes; }

    public GhostRouteResult Route(GhostBusEnvelope e,GhostTopologyLease sourceLease,
        GhostTopologyLease deliveryLease,DateTime nowUtc,Func<IReadOnlyList<GhostBusEnvelope>,bool> applyAtomically,
        Func<GhostBusEnvelope,bool>? control=null)
    {
        ArgumentNullException.ThrowIfNull(e); ArgumentNullException.ThrowIfNull(applyAtomically); Sweep(nowUtc);
        if(!GhostEnvelopeValidator.IsValid(e,nowUtc,_maxPayloadBytes)||_seen.ContainsKey(e.MessageId)||
           !Matches(e,sourceLease,deliveryLease,nowUtc))return GhostRouteResult.Rejected;
        var route=new RouteKey(e.SourceZoneId,e.TargetZoneId); StreamKey stream=Identity(route,e);
        if(e.Kind==GhostEnvelopeKind.SnapshotRequest)
        { if(control is null||!control(e))return GhostRouteResult.Retry; Seen(e); return GhostRouteResult.Control; }
        if(e.Kind==GhostEnvelopeKind.SnapshotBegin)
        {
            if(_activeIdentity.TryGetValue(route,out StreamKey previousIdentity)&&!SameLeaseIdentity(previousIdentity,stream))
            {
                _pending.Remove(route);
                _latestGeneration.Remove(route);
                _desynchronized.Add(route);
            }
            if(_pending.TryGetValue(route,out PendingSnapshot? currentPending))
            {
                if(e.StreamGeneration==currentPending.Identity.StreamGeneration)
                {
                    if(!Newer(e.StreamSequence,currentPending.BeginSequence))return GhostRouteResult.Rejected;
                }
                else if(!Newer(e.StreamGeneration,currentPending.Identity.StreamGeneration))return GhostRouteResult.Rejected;
            }
            if(_latestGeneration.TryGetValue(route,out ulong latest)&&e.StreamGeneration!=latest&&!Newer(e.StreamGeneration,latest))return GhostRouteResult.Rejected;
            if(_latestGeneration.TryGetValue(route,out latest)&&e.StreamGeneration==latest&&_watermarks.TryGetValue(stream,out Watermark? mark)&&!Newer(e.StreamSequence,mark.Sequence))return GhostRouteResult.Rejected;
            _pending[route]=new PendingSnapshot(stream,e.StreamSequence,e.ExpiresUtc); _desynchronized.Remove(route); _latestGeneration[route]=e.StreamGeneration; _activeIdentity[route]=stream; Seen(e); return GhostRouteResult.Buffered;
        }
        if(_pending.TryGetValue(route,out PendingSnapshot? pending))
        {
            if(pending.Identity!=stream){_pending.Remove(route);_activeIdentity[route]=stream;_desynchronized.Add(route);return GhostRouteResult.Desynchronized;}
            if(e.Kind is not(GhostEnvelopeKind.Update or GhostEnvelopeKind.Remove or GhostEnvelopeKind.SnapshotEnd))return GhostRouteResult.Rejected;
            if(e.StreamSequence!=Next(pending.LastSequence))
            {_pending.Remove(route);_desynchronized.Add(route);return GhostRouteResult.Desynchronized;}
            if(e.Kind==GhostEnvelopeKind.SnapshotEnd)
            { if(!applyAtomically(pending.Items))return GhostRouteResult.Retry; _pending.Remove(route);_watermarks[stream]=new Watermark(e.StreamSequence,false);Seen(e);return GhostRouteResult.Applied; }
            pending.LastSequence=e.StreamSequence;pending.ExpiresUtc=e.ExpiresUtc;pending.Items.Add(e);Seen(e);return GhostRouteResult.Buffered;
        }
        if(_activeIdentity.TryGetValue(route,out StreamKey active)&&active!=stream)
        {_activeIdentity[route]=stream;_desynchronized.Add(route);return GhostRouteResult.Desynchronized;}
        if(_desynchronized.Contains(route)||e.Kind==GhostEnvelopeKind.SnapshotEnd)return GhostRouteResult.Desynchronized;
        if(_latestGeneration.TryGetValue(route,out ulong current)&&e.StreamGeneration!=current)
        {if(!Newer(e.StreamGeneration,current))return GhostRouteResult.Rejected;_latestGeneration[route]=e.StreamGeneration;}
        else _latestGeneration.TryAdd(route,e.StreamGeneration);
        _activeIdentity.TryAdd(route,stream);
        if(_watermarks.TryGetValue(stream,out Watermark? watermark))
        {
            if(watermark.Removed&&e.Kind==GhostEnvelopeKind.Update)return GhostRouteResult.Rejected;
            if(!Newer(e.StreamSequence,watermark.Sequence))return GhostRouteResult.Rejected;
            if(e.StreamSequence!=Next(watermark.Sequence)){_desynchronized.Add(route);return GhostRouteResult.Desynchronized;}
        }
        if(!applyAtomically([e]))return GhostRouteResult.Retry;
        _watermarks[stream]=new Watermark(e.StreamSequence,e.Kind==GhostEnvelopeKind.Remove);Seen(e);return GhostRouteResult.Applied;
    }

    private bool Matches(GhostBusEnvelope e,GhostTopologyLease s,GhostTopologyLease d,DateTime now)=>
        s.Role==GhostLeaseRole.Relay&&s.GatewayId==e.SourceGatewayId&&s.FencingToken==e.SourceRelayFence&&s.Zone.ZoneId==e.SourceZoneId&&s.Zone.ZoneManagerId==e.SourceZoneManagerId&&s.Zone.Generation==e.SourceZoneGeneration&&s.ExpiresUtc>now&&
        d.Role==GhostLeaseRole.Delivery&&d.GatewayId==_localGatewayId&&d.FencingToken==e.TargetDeliveryFence&&d.Zone.ZoneId==e.TargetZoneId&&d.Zone.ZoneManagerId==e.TargetZoneManagerId&&d.Zone.Generation==e.TargetZoneGeneration&&d.ExpiresUtc>now;
    private static StreamKey Identity(RouteKey r,GhostBusEnvelope e)=>new(r,e.SourceZoneManagerId,e.SourceZoneGeneration,e.SourceRelayFence,e.TargetZoneManagerId,e.TargetZoneGeneration,e.TargetDeliveryFence,e.StreamGeneration);
    private static bool SameLeaseIdentity(StreamKey left,StreamKey right)=>
        left.Route==right.Route&&left.SourceManagerId==right.SourceManagerId&&left.SourceGeneration==right.SourceGeneration&&
        left.RelayFence==right.RelayFence&&left.TargetManagerId==right.TargetManagerId&&
        left.TargetGeneration==right.TargetGeneration&&left.DeliveryFence==right.DeliveryFence;
    private void Seen(GhostBusEnvelope e)=>_seen[e.MessageId]=e.ExpiresUtc;
    private void Sweep(DateTime now){foreach(string id in _seen.Where(x=>x.Value<=now).Select(x=>x.Key).ToArray())_seen.Remove(id);foreach(RouteKey route in _pending.Where(x=>x.Value.ExpiresUtc<=now).Select(x=>x.Key).ToArray()){_pending.Remove(route);_desynchronized.Add(route);}}
    internal IReadOnlyList<GhostRecoveryIdentity> GetRecoveryRequests(DateTime nowUtc)
    {
        Sweep(nowUtc);
        return _desynchronized.Where(_activeIdentity.ContainsKey).Select(route =>
        {
            StreamKey stream = _activeIdentity[route];
            return new GhostRecoveryIdentity(route.SourceZoneId, stream.SourceManagerId, stream.SourceGeneration,
                stream.RelayFence, route.TargetZoneId, stream.TargetManagerId, stream.TargetGeneration,
                stream.DeliveryFence, stream.StreamGeneration);
        }).ToArray();
    }
    internal bool IsSnapshotPending(int sourceZoneId,int targetZoneId)=>
        _pending.ContainsKey(new RouteKey(sourceZoneId,targetZoneId));
    internal void ForgetZone(int zoneId)
    {
        RouteKey[] routes=_activeIdentity.Keys.Concat(_pending.Keys).Concat(_desynchronized).Concat(_latestGeneration.Keys)
            .Where(route=>route.SourceZoneId==zoneId||route.TargetZoneId==zoneId).Distinct().ToArray();
        foreach(RouteKey route in routes)
        {
            _activeIdentity.Remove(route);_pending.Remove(route);_desynchronized.Remove(route);_latestGeneration.Remove(route);
        }
        foreach(StreamKey stream in _watermarks.Keys.Where(stream=>stream.Route.SourceZoneId==zoneId||stream.Route.TargetZoneId==zoneId).ToArray())
            _watermarks.Remove(stream);
    }
    private static ulong Next(ulong current)=>current==ulong.MaxValue?1:current+1;
    internal static bool Newer(ulong candidate,ulong current)=>candidate!=current&&unchecked(candidate-current)<(1UL<<63);
}
