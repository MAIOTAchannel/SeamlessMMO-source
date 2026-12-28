namespace Seamless.Progression;

public sealed class FriendCommandRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string OperationId { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string TargetUserId { get; set; } = string.Empty;
    public long ExpectedPairRevision { get; set; }
}

public sealed class FriendReadRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
}

public sealed class FriendResponse
{
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public string OperationId { get; set; } = string.Empty;
    public FriendPairSnapshot? Pair { get; set; }
    public FriendSnapshot? Snapshot { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class FriendPairSnapshot
{
    public string UserId { get; set; } = string.Empty;
    public string OtherUserId { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string RequesterUserId { get; set; } = string.Empty;
    public long Revision { get; set; }
}

public sealed class FriendSnapshot
{
    public long Revision { get; set; }
    public FriendPairSnapshot[] Friends { get; set; } = [];
    public FriendPairSnapshot[] Incoming { get; set; } = [];
    public FriendPairSnapshot[] Outgoing { get; set; } = [];
}
