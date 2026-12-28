namespace Seamless.Trading;

/// <summary>Gateway と Progress Service 間でだけ使う取引実証の JSON 契約。</summary>
public sealed class TradeRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string Operation { get; set; } = string.Empty;
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public string TradeId { get; set; } = string.Empty;
    public string PeerUserId { get; set; } = string.Empty;
    public long OfferVersion { get; set; }
    public string OfferHash { get; set; } = string.Empty;
    public long Gold { get; set; }
    public TradeLine[] Lines { get; set; } = [];
    public string EventId { get; set; } = string.Empty;
}

public sealed class TradeLine
{
    public string StackId { get; set; } = string.Empty;
    public long Quantity { get; set; }
}

public sealed class TradeResponse
{
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public long CommandEpoch { get; set; }
    public long NextSequence { get; set; }
    public TradeView? Trade { get; set; }
    public TradePlayer? Player { get; set; }
    public string Message { get; set; } = string.Empty;
    public string NotificationEventId { get; set; } = string.Empty;
}

public sealed class TradePlayer
{
    public string UserId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public long Gold { get; set; }
    public TradeStack[] Stacks { get; set; } = [];
}

public sealed class TradeStack
{
    public string StackId { get; set; } = string.Empty;
    public int Slot { get; set; }
    public string ItemId { get; set; } = string.Empty;
    public int DefinitionVersion { get; set; }
    public long Quantity { get; set; }
    public long MaxStack { get; set; }
    public bool Tradable { get; set; }
}

public sealed class TradeView
{
    public string TradeId { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public long Revision { get; set; }
    public long OfferVersion { get; set; }
    public string OfferHash { get; set; } = string.Empty;
    public string UserA { get; set; } = string.Empty;
    public string UserB { get; set; } = string.Empty;
    public long GoldA { get; set; }
    public long GoldB { get; set; }
    public TradeLine[] LinesA { get; set; } = [];
    public TradeLine[] LinesB { get; set; } = [];
    public bool AcceptedA { get; set; }
    public bool AcceptedB { get; set; }
    public long ExpiresAtUnixMs { get; set; }
}

public sealed class SessionRegistrationRequest
{
    public string UserId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
}

public sealed class SessionRegistrationResponse
{
    public long SessionEpoch { get; set; }
    public TradeResponse Response { get; set; } = new();
}

public sealed class ProgressCommandRequest
{
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public TradeRequest Command { get; set; } = new();
}
