using Seamless.Admin;

// NetPacketProcessor は FullName を packet hash に使うため、Gateway と Unity 両方で global namespace に置く。
public sealed class AdminRequestPacket
{
    public string RequestId { get; set; } = string.Empty;
    public string AdminUserId { get; set; } = string.Empty;
    public AdminOperation Operation { get; set; }
    public string TargetZoneName { get; set; } = string.Empty;
    public string TargetZoneInstanceId { get; set; } = string.Empty;
    public string TargetZoneBootLifecycleId { get; set; } = string.Empty;
    public long ExpectedRevision { get; set; } = -1;
    public string PayloadJson { get; set; } = string.Empty;
}

public sealed class ZoneAdminCommandPacket
{
    public string RequestId { get; set; } = string.Empty;
    public string AdminUserId { get; set; } = string.Empty;
    public AdminOperation Operation { get; set; }
    public string TargetZoneName { get; set; } = string.Empty;
    public string TargetZoneInstanceId { get; set; } = string.Empty;
    public string TargetZoneBootLifecycleId { get; set; } = string.Empty;
    public long ExpectedRevision { get; set; } = -1;
    public string PayloadJson { get; set; } = string.Empty;
    public string CommandNonce { get; set; } = string.Empty;
}

public sealed class AdminResultPacket
{
    public string RequestId { get; set; } = string.Empty;
    public bool Succeeded { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public long WorldRevision { get; set; } = -1;
    public string PayloadJson { get; set; } = string.Empty;
}

public sealed class ZoneAdminResultPacket
{
    public string RequestId { get; set; } = string.Empty;
    public bool Succeeded { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public long WorldRevision { get; set; } = -1;
    public string PayloadJson { get; set; } = string.Empty;
    public string CommandNonce { get; set; } = string.Empty;
}

/// <summary>Zone 権威の配置状態を Gateway が同一 Zone の通常クライアントへ中継するための packet です。</summary>
public sealed class AdminObjectStatePacket
{
    public int EntityId { get; set; }
    public string ObjectId { get; set; } = string.Empty;
    public string PrefabId { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float RotX { get; set; }
    public float RotY { get; set; }
    public float RotZ { get; set; }
    public float RotW { get; set; } = 1f;
    public float ScaleX { get; set; } = 1f;
    public float ScaleY { get; set; } = 1f;
    public float ScaleZ { get; set; } = 1f;
    public long WorldRevision { get; set; }
}
