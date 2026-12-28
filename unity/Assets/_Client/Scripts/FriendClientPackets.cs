// Gateway 側の FriendClientPackets.cs と property の順序・型・既定値を一致させる。

public sealed class FriendRequestPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public string OperationId { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string TargetUserId { get; set; } = string.Empty;
    public long ExpectedPairRevision { get; set; }
}

public sealed class FriendSnapshotRequestPacket
{
    public int ProtocolVersion { get; set; } = 1;
}

public sealed class FriendCandidateRequestPacket
{
    public int ProtocolVersion { get; set; } = 1;
}

public sealed class FriendSnapshotBeginPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public long Revision { get; set; }
    public int FriendCount { get; set; }
    public int IncomingCount { get; set; }
    public int OutgoingCount { get; set; }
}

public sealed class FriendSnapshotEntryPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public long Revision { get; set; }
    public int Bucket { get; set; }
    public int EntryIndex { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string RequesterUserId { get; set; } = string.Empty;
    public long PairRevision { get; set; }
    public string ZoneName { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
}

public sealed class FriendSnapshotEndPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public long Revision { get; set; }
    public int FriendCount { get; set; }
    public int IncomingCount { get; set; }
    public int OutgoingCount { get; set; }
}

public sealed class FriendOperationResultPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public string OperationId { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public long PairRevision { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class FriendCandidateBeginPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public int CandidateCount { get; set; }
}

public sealed class FriendCandidatePacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public int CandidateIndex { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
}

public sealed class FriendCandidateEndPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public int CandidateCount { get; set; }
}
