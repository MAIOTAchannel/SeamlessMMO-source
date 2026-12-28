/// <summary>
/// クライアントが Gateway へセッション開始を要求するために送信します。
/// </summary>
public sealed class SessionHelloPacket
{
    public string AuthToken   { get; set; } = string.Empty;
    public string UserId      { get; set; } = string.Empty;

    /// <summary>希望する初期ゾーン ID。負数の場合は Gateway が選択します。</summary>
    public int InitialZoneId  { get; set; } = -1;

    /// <summary>希望する初期ゾーン名。指定時はIDより優先します。</summary>
    public string InitialZoneName { get; set; } = string.Empty;
}

/// <summary>Progress protocol v2 のセッション開始要求。5E-C で handler を接続するまで送信しません。</summary>
public sealed class SessionHello2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string AuthToken { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public int InitialZoneId { get; set; } = -1;
    public string InitialZoneName { get; set; } = string.Empty;
}

/// <summary>
/// セッションが受理されたときに Gateway からクライアントへ送信します。
/// </summary>
public sealed class SessionAcceptedPacket
{
    public string SessionId { get; set; } = string.Empty;
    public int    ZoneId    { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long NextSequence { get; set; }
    public long ProgressRevision { get; set; }
    public bool IsAdventureMode { get; set; }
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long AdventurePermitEpoch { get; set; }
    public long AdventurePermitExpiresAtUnixMilliseconds { get; set; }
    public int TransferGeneration { get; set; }
    public string ZoneInstanceId { get; set; } = string.Empty;
}

/// <summary>Progress command の永続化済み終端結果。Gateway handler 接続は 5E-C で行います。</summary>
public sealed class ProgressTerminalPacket
{
    public int ProtocolVersion { get; set; }
    public string Operation { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public long CommandEpoch { get; set; }
    public long RequestedSequence { get; set; }
    public long NextSequence { get; set; }
    public long ProgressRevision { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>Canonical state batch の開始境界。state packet は matching End まで live UI へ反映しない。</summary>
public sealed class ProgressStateBatchBeginPacket
{
    public int ProtocolVersion { get; set; }
    public long BatchSequence { get; set; }
    public int Kind { get; set; }
    public string Operation { get; set; } = string.Empty;
    public long CommandEpoch { get; set; }
    public long RequestedSequence { get; set; }
    public long ProgressRevision { get; set; }
    public int ChangedDomainMask { get; set; }
    public int InventorySlotCount { get; set; }
    public int EquipmentSlotCount { get; set; }
    public int CurrencyCount { get; set; }
    public int StatusCount { get; set; }
    public int QuestCount { get; set; }
    public int QuestObjectiveCount { get; set; }
    public int SkillCount { get; set; }
    public int SkillLoadoutCount { get; set; }
    public int CompendiumCount { get; set; }
    public int ShopCatalogCount { get; set; }
    public int RecipeCount { get; set; }
    public int RecipeIngredientCount { get; set; }
}

/// <summary>Canonical state batch の commit 境界。Begin とすべての identity/count が一致しなければ無効。</summary>
public sealed class ProgressStateBatchEndPacket
{
    public int ProtocolVersion { get; set; }
    public long BatchSequence { get; set; }
    public int Kind { get; set; }
    public string Operation { get; set; } = string.Empty;
    public long CommandEpoch { get; set; }
    public long RequestedSequence { get; set; }
    public long ProgressRevision { get; set; }
    public int ChangedDomainMask { get; set; }
    public int InventorySlotCount { get; set; }
    public int EquipmentSlotCount { get; set; }
    public int CurrencyCount { get; set; }
    public int StatusCount { get; set; }
    public int QuestCount { get; set; }
    public int QuestObjectiveCount { get; set; }
    public int SkillCount { get; set; }
    public int SkillLoadoutCount { get; set; }
    public int CompendiumCount { get; set; }
    public int ShopCatalogCount { get; set; }
    public int RecipeCount { get; set; }
    public int RecipeIngredientCount { get; set; }
}

public sealed class AdventureOperationPermitPacket
{
    public bool IsAdventureMode { get; set; }
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long AdventurePermitEpoch { get; set; }
    public long ExpiresAtUnixMilliseconds { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public int ZoneId { get; set; }
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

public sealed class AdventureOperationPermitRefreshRequestPacket
{
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

public sealed class AdventureInteractionRequestPacket : IClientProgressCommandPacket
{
    public string NodeId { get; set; } = string.Empty;
    public int InteractionKind { get; set; }
    public string InteractionExecutionId { get; set; } = string.Empty;
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
    /// <summary>remote progress では canonical command として実行する。Client が宣言する operation と v2 command metadata。Legacy では未使用（0 / 空）。</summary>
    public string Operation { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

public sealed class AdventureOperationResultPacket
{
    public string InteractionExecutionId { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public bool Succeeded { get; set; }
    public string ResultCode { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool SequenceConsumed { get; set; }
    public bool Retryable { get; set; }
}

/// <summary>
/// セッション要求が拒否されたときに Gateway からクライアントへ送信します。
/// </summary>
public sealed class SessionRejectedPacket
{
    public string Reason { get; set; } = string.Empty;
}

/// <summary>VS-00 Development client が Gateway へ送る型付き要求。SessionId は送れません。</summary>
public sealed class DevelopmentScenarioCommandRequestPacket
{
    public int EntityId { get; set; }
    public int Command { get; set; }
}
