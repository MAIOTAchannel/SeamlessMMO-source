/// <summary>
/// 取引実証の制御要求を JSON 文字列として Gateway へ渡す封筒です。
/// 実証モード専用であり、既存の進行制御パケットとは混在させません。
/// </summary>
public sealed class TradeEnvelopeRequestPacket
{
    public string Json { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
}

/// <summary>取引実証の Gateway 応答を JSON 文字列として受け取る封筒です。</summary>
public sealed class TradeEnvelopeResponsePacket
{
    public string Json { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
}

/// <summary>
/// Progress Service とクライアント間で送る取引操作です。
/// JsonUtility は public field を対象にするため、契約の名前をそのまま field として保持します。
/// </summary>
[System.Serializable]
public sealed class TradeRequest
{
    public int ProtocolVersion = 1;
    public string Operation = string.Empty;
    public long CommandEpoch;
    public long Sequence;
    public string TradeId = string.Empty;
    public string PeerUserId = string.Empty;
    public long OfferVersion;
    public string OfferHash = string.Empty;
    public long Gold;
    public TradeLine[] Lines = System.Array.Empty<TradeLine>();
    public string EventId = string.Empty;
}

/// <summary>取引提示のスタック明細です。</summary>
[System.Serializable]
public sealed class TradeLine
{
    public string StackId = string.Empty;
    public long Quantity;
}

/// <summary>取引操作の確定済みまたは一時的な応答です。</summary>
[System.Serializable]
public sealed class TradeResponse
{
    public string Outcome = string.Empty;
    public bool Recorded;
    public long CommandEpoch;
    public long NextSequence;
    public TradeView Trade;
    public TradePlayer Player;
    public string Message = string.Empty;
    public string NotificationEventId = string.Empty;
}

/// <summary>取引実証用の本人資産スナップショットです。</summary>
[System.Serializable]
public sealed class TradePlayer
{
    public string UserId = string.Empty;
    public long Revision;
    public long Gold;
    public TradeStack[] Stacks = System.Array.Empty<TradeStack>();
}

/// <summary>取引実証用の長整数スタック状態です。</summary>
[System.Serializable]
public sealed class TradeStack
{
    public string StackId = string.Empty;
    public int Slot;
    public string ItemId = string.Empty;
    public int DefinitionVersion;
    public long Quantity;
    public long MaxStack;
    public bool Tradable;
}

/// <summary>取引の正本表示状態です。</summary>
[System.Serializable]
public sealed class TradeView
{
    public string TradeId = string.Empty;
    public string State = string.Empty;
    public long Revision;
    public long OfferVersion;
    public string OfferHash = string.Empty;
    public string UserA = string.Empty;
    public string UserB = string.Empty;
    public long GoldA;
    public long GoldB;
    public TradeLine[] LinesA = System.Array.Empty<TradeLine>();
    public TradeLine[] LinesB = System.Array.Empty<TradeLine>();
    public bool AcceptedA;
    public bool AcceptedB;
    public long ExpiresAtUnixMs;
}
