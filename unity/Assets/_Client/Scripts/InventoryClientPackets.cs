// クライアント ↔ Gateway のインベントリ/装備/ショップ制御パケット（docs/item-inventory-system-spec.md 第 6 章）。
//
// NetPacketProcessor のハッシュは型の FullName ベースのため、backend 側と同じくグローバル名前空間へ置く。
// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更すること。

/// <summary>クライアントが消費アイテムの使用を要求します。</summary>
public sealed class InventoryUseRequestPacket : IClientProgressCommandPacket
{
    public int SlotIndex { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントがアイテムの破棄を要求します。</summary>
public sealed class InventoryDiscardRequestPacket : IClientProgressCommandPacket
{
    public int SlotIndex { get; set; }
    public long Count { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントが装備を要求します。</summary>
public sealed class EquipmentEquipRequestPacket : IClientProgressCommandPacket
{
    public int SlotIndex { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public string InteractionExecutionId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

/// <summary>クライアントが装備解除を要求します。</summary>
public sealed class EquipmentUnequipRequestPacket : IClientProgressCommandPacket
{
    /// <summary>ClientEquipmentSlot の数値（0=Weapon, 1=Head, 2=Body）。</summary>
    public int EquipSlot { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public string InteractionExecutionId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

/// <summary>クライアントがショップでの購入を要求します。</summary>
public sealed class ShopBuyRequestPacket : IClientProgressCommandPacket
{
    public string ItemId { get; set; } = string.Empty;
    public long Count { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントがショップへの売却を要求します。</summary>
public sealed class ShopSellRequestPacket : IClientProgressCommandPacket
{
    public int SlotIndex { get; set; }
    public long Count { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway がインベントリ 1 スロット分の状態をクライアントへ配信します。</summary>
public sealed class InventorySlotStatePacket : IClientInventoryProgressStatePacket
{
    public int SlotIndex { get; set; }

    /// <summary>空スロットは空文字。</summary>
    public string ItemId { get; set; } = string.Empty;

    public long Count { get; set; }
}

/// <summary>Gateway が装備 1 スロット分の状態をクライアントへ配信します。</summary>
public sealed class EquipmentSlotStatePacket : IClientInventoryProgressStatePacket
{
    /// <summary>ClientEquipmentSlot の数値（0=Weapon, 1=Head, 2=Body）。</summary>
    public int EquipSlot { get; set; }

    /// <summary>未装備は空文字。</summary>
    public string ItemId { get; set; } = string.Empty;
}

/// <summary>Gateway が所持金をクライアントへ配信します。</summary>
public sealed class CurrencyStatePacket : IClientInventoryProgressStatePacket
{
    public long Gold { get; set; }
}

/// <summary>
/// Gateway がショップカタログ 1 件をクライアントへ配信します。
/// セッション確立直後に全件配信されます（カタログは全ユーザー共通の静的データ）。
/// </summary>
public sealed class ShopCatalogEntryPacket : IClientInventoryProgressStatePacket
{
    public string ItemId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>ClientItemCategory の数値（0=Consumable, 1=Equipment, 2=Material）。</summary>
    public int Category { get; set; }

    /// <summary>装備の場合のみ ClientEquipmentSlot の数値。装備以外は -1。</summary>
    public int EquipSlot { get; set; } = -1;

    public int BuyPrice { get; set; }
    public int SellPrice { get; set; }

    /// <summary>このアイテムを 1 スロットへ積める上限数。</summary>
    public int MaxStack { get; set; }

    /// <summary>body 装備の静的防御値。remote では表示カタログをこの一覧から作るため、shop 以外の用途にも載せる。</summary>
    public int FlatDefense { get; set; }

    /// <summary>ショップで購入できるか。非売品（合成報酬など）は表示のためだけに配られる。</summary>
    public bool CanPurchase { get; set; } = true;
}

/// <summary>ショップ一覧と独立した、全所持品を名前・分類・装備性能へ解決する表示カタログ。</summary>
public sealed class ItemDisplayEntryPacket
{
    public string ItemId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Category { get; set; }
    public int EquipSlot { get; set; } = -1;
    public int MaxStack { get; set; }
    public int FlatDefense { get; set; }
}

public sealed class CraftRequestPacket : IClientProgressCommandPacket
{
    public string RecipeId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}
public sealed class GatherRequestPacket : IClientProgressCommandPacket
{
    public string GatherNodeId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}
public sealed class GatherResultPacket
{
    public string MaterialId { get; set; } = string.Empty;
    public int Result { get; set; }
    public long GrantedCount { get; set; }
    public float RemainingCooldownSeconds { get; set; }
}
public sealed class RecipeStatePacket : IClientInventoryProgressStatePacket
{
    public string RecipeId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ResultItemId { get; set; } = string.Empty;
    public int ResultCount { get; set; }
    public int IngredientCount { get; set; }
}
public sealed class RecipeIngredientStatePacket : IClientInventoryProgressStatePacket
{
    public string RecipeId { get; set; } = string.Empty;
    public int IngredientIndex { get; set; }
    public string ItemId { get; set; } = string.Empty;
    public int Count { get; set; }
}
public sealed class CompendiumEntryStatePacket : IClientInventoryProgressStatePacket
{
    public string EntryId { get; set; } = string.Empty;
    public bool IsEnemy { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsDiscovered { get; set; }
    public long KillCount { get; set; }
}

/// <summary>VS-00 Development harness が、認証済み Gateway の進行権威snapshotを要求します。</summary>
public sealed class DevelopmentProgressProbeRequestPacket { }

/// <summary>Gateway と Client で同じcanonical digestを比較するDevelopment-only観測値です。</summary>
public sealed class DevelopmentProgressProbePacket
{
    public string InventoryDigest { get; set; } = string.Empty;
    public string QuestDigest { get; set; } = string.Empty;
    public bool HasNonEmptyInventory { get; set; }
    public bool HasQuestProgress { get; set; }
}
