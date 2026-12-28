using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>アイテムの分類。Gateway 側の ItemCategory と数値を一致させること。</summary>
public enum ClientItemCategory
{
    Consumable = 0,
    Equipment = 1,
    Material = 2,
}

/// <summary>装備スロットの種別。Gateway 側の EquipmentSlot と数値を一致させること。</summary>
public enum ClientEquipmentSlot
{
    Weapon = 0,
    Head = 1,
    Body = 2,
}

/// <summary>クライアントが表示に使う、インベントリ 1 スロット分の状態。すべてサーバーから配信された値。</summary>
public sealed class ClientInventorySlotView
{
    public int SlotIndex;
    public string ItemId = string.Empty;
    public long Count;

    public bool IsEmpty => string.IsNullOrEmpty(ItemId);
}

/// <summary>クライアントが表示に使う、ショップカタログ 1 件分の情報。</summary>
public sealed class ClientShopEntryView
{
    public string ItemId = string.Empty;
    public string Name = string.Empty;
    public ClientItemCategory Category;
    public ClientEquipmentSlot? EquipSlot;
    public int BuyPrice;
    public int SellPrice;
    public int MaxStack;
    public int FlatDefense;
    /// <summary>ショップで購入できるか。非売品は表示カタログのためだけに配られる。</summary>
    public bool CanPurchase = true;
}

/// <summary>ショップに並ばない報酬・素材・合成装備も含む、Gateway 配信済みの表示定義。</summary>
public sealed class ClientItemDisplayView
{
    public string ItemId = string.Empty;
    public string Name = string.Empty;
    public ClientItemCategory Category;
    public ClientEquipmentSlot? EquipSlot;
    public int MaxStack;
    public int FlatDefense;
}

public sealed class ClientRecipeIngredientView { public int Index; public string ItemId = string.Empty; public int Count; }
public sealed class ClientRecipeView
{
    public string RecipeId = string.Empty;
    public string Name = string.Empty;
    public string ResultItemId = string.Empty;
    public int ResultCount;
    public int IngredientCount;
    public readonly List<ClientRecipeIngredientView> Ingredients = new();
}
public sealed class ClientCompendiumEntryView
{
    public string EntryId = string.Empty;
    public bool IsEnemy;
    public string Name = string.Empty;
    public bool IsDiscovered;
    public long KillCount;
}

/// <summary>採取要求に対してGatewayが返した確定結果です。</summary>
public sealed class ClientGatherResultView
{
    public string MaterialId = string.Empty;
    public int Result;
    public long GrantedCount;
    public float RemainingCooldownSeconds;
    /// <summary>v2 canonical terminal からの結果か。legacy GatherResult とは表示契約が異なる。</summary>
    public bool IsCanonicalV2;
    /// <summary>canonical terminal が永続化済み結果を示すか。</summary>
    public bool Recorded;
    /// <summary>canonical terminal の outcome。v2 では material や数量を補完しない。</summary>
    public string Outcome = string.Empty;
    /// <summary>数量が protocol で明示されたか。v2 Gather terminal では常に false。</summary>
    public bool QuantityKnown;
    /// <summary>表示要求との相関用。canonical terminal の検証済み識別値であり、通信形式は変更しない。</summary>
    public long CommandEpoch;
    public long RequestedSequence;
    public bool IsGranted => IsCanonicalV2
        ? Recorded && string.Equals(Outcome, "Ok", StringComparison.Ordinal)
        : Result == 0;
}

/// <summary>
/// インベントリ・装備・所持金・ショップカタログの状態をサーバーから受け取って保持し、
/// 使用・破棄・装備・売買の要求を送るクライアント側システム。
///
/// **判定を自前で行わない**のが原則。表示するのはサーバーが配信した値だけで、
/// 要求の成否も必ずサーバーからの状態配信で確定させる（楽観更新はしない）。
/// 仕様は docs/item-inventory-system-spec.md 第 5 章に対応する。
/// </summary>
public class ClientInventorySystem : MonoBehaviour, INetworkPacketHandler, IClientProgressStateStage
{
    /// <summary>Gateway 側の InventoryService.SlotCount と一致させること。</summary>
    public const int SlotCount = 24;

    private ClientInventorySlotView[] _slots = CreateEmptySlots();
    private Dictionary<ClientEquipmentSlot, string> _equipment = new();
    private Dictionary<string, ClientShopEntryView> _shopByItemId = new();
    private List<ClientShopEntryView> _shopOrder = new();
    private readonly Dictionary<string, ClientItemDisplayView> _displayByItemId = new();
    private readonly List<ClientItemDisplayView> _displayOrder = new();
    private Dictionary<string, ClientRecipeView> _recipesById = new();
    private List<ClientRecipeView> _recipeOrder = new();
    private Dictionary<string, ClientCompendiumEntryView> _compendiumById = new();
    private List<ClientCompendiumEntryView> _compendiumOrder = new();
    private Client _client;
    private Client _commandClient;
    private NetPeer _stagePeer;
    private bool _stageFull, _stageFailed, _stageInventory, _stageEquipment, _stageWallet, _stageCompendium;
    private ClientInventorySlotView[] _stagedSlots;
    private readonly Dictionary<ClientEquipmentSlot, string> _stagedEquipment = new();
    private readonly HashSet<int> _stagedSlotIndices = new();
    private bool _stagedCurrency;
    private long _stagedGold;
    private ClientGatherResultView _stagedGather;
    private readonly Dictionary<string, ClientShopEntryView> _stagedShopByItemId = new();
    private readonly List<ClientShopEntryView> _stagedShopOrder = new();
    private readonly Dictionary<string, ClientRecipeView> _stagedRecipesById = new();
    private readonly List<ClientRecipeView> _stagedRecipeOrder = new();
    private readonly Dictionary<string, ClientCompendiumEntryView> _stagedCompendiumById = new();
    private readonly List<ClientCompendiumEntryView> _stagedCompendiumOrder = new();
    internal sealed class ProgressReplacement
    {
        internal ClientInventorySystem Target;
        internal ClientInventorySlotView[] Slots;
        internal Dictionary<ClientEquipmentSlot, string> Equipment;
        internal Dictionary<string, ClientShopEntryView> ShopByItemId;
        internal List<ClientShopEntryView> ShopOrder;
        internal Dictionary<string, ClientRecipeView> RecipesById;
        internal List<ClientRecipeView> RecipeOrder;
        internal Dictionary<string, ClientCompendiumEntryView> CompendiumById;
        internal List<ClientCompendiumEntryView> CompendiumOrder;
        internal long Gold;
        internal bool PublishInventoryChanged;
    }

    public long Gold { get; private set; }

    /// <summary>インベントリ・装備・所持金・ショップのいずれかが変化したときに発火します。HUD の再描画に使います。</summary>
    public event Action InventoryChanged;

    /// <summary>採取の成否がサーバーから通知されたときに発火します。</summary>
    public event Action<ClientGatherResultView> GatherCompleted;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientInventorySystem>() != null)
            return;

        client.gameObject.AddComponent<ClientInventorySystem>();
    }

    private void Awake() => RegisterWithNetworkManager();

    private void Start() => RegisterWithNetworkManager();

    private void RegisterWithNetworkManager()
    {
        // Runtime systems live beside Client. Prefer the owner so additive scenes and EditMode
        // fixtures cannot bind this UI adapter to an unrelated Client found first.
        Client client = GetComponent<Client>();
        if (client == null)
            client = FindFirstObjectByType<Client>();

        if (!ReferenceEquals(_commandClient, client))
        {
            if (!ReferenceEquals(_commandClient, null))
                _commandClient.ProgressCommandCompleted -= OnProgressCommandCompleted;
            _commandClient = client;
            if (!ReferenceEquals(_commandClient, null))
                _commandClient.ProgressCommandCompleted += OnProgressCommandCompleted;
        }

        _client = client;
        _client?.AddPacketHandler(this);
    }

    private void OnDestroy()
    {
        if (!ReferenceEquals(_commandClient, null))
            _commandClient.ProgressCommandCompleted -= OnProgressCommandCompleted;
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<InventorySlotStatePacket, NetPeer>(OnInventorySlotStateFromPeer);
        processor.SubscribeReusable<EquipmentSlotStatePacket, NetPeer>(OnEquipmentSlotStateFromPeer);
        processor.SubscribeReusable<CurrencyStatePacket, NetPeer>(OnCurrencyStateFromPeer);
        processor.SubscribeReusable<ShopCatalogEntryPacket, NetPeer>(OnShopCatalogEntryFromPeer);
        processor.SubscribeReusable<ItemDisplayEntryPacket>(OnItemDisplayEntry);
        processor.SubscribeReusable<RecipeStatePacket, NetPeer>(OnRecipeStateFromPeer);
        processor.SubscribeReusable<RecipeIngredientStatePacket, NetPeer>(OnRecipeIngredientStateFromPeer);
        processor.SubscribeReusable<CompendiumEntryStatePacket, NetPeer>(OnCompendiumEntryStateFromPeer);
        processor.SubscribeReusable<GatherResultPacket, NetPeer>(OnGatherResultFromPeer);
    }

    /// <summary>全 24 スロットの状態（空スロットを含む）。</summary>
    public IReadOnlyList<ClientInventorySlotView> GetSlots() => _slots;

    /// <summary>指定した装備スロットのアイテム ID。未装備は空文字。</summary>
    public string GetEquipped(ClientEquipmentSlot slot)
        => _equipment.TryGetValue(slot, out string itemId) ? itemId : string.Empty;

    /// <summary>
    /// 指定装備枠について Gateway の確定状態を少なくとも一度受信済みかどうか。
    /// 空文字の未装備状態と、接続直後でまだ状態を受信していない状態を区別する。
    /// </summary>
    public bool HasAuthoritativeEquipmentState(ClientEquipmentSlot slot) => _equipment.ContainsKey(slot);

    /// <summary>カタログ順に並んだショップの全アイテム。</summary>
    /// <summary>ショップ UI 向けの購入可能品。remote の全件カタログから非売品を除く。</summary>
    public IReadOnlyList<ClientShopEntryView> GetShopEntries()
    {
        var purchasable = new List<ClientShopEntryView>(_shopOrder.Count);
        foreach (ClientShopEntryView entry in _shopOrder)
            if (entry.CanPurchase)
                purchasable.Add(entry);
        return purchasable;
    }
    public IReadOnlyList<ClientItemDisplayView> GetItemDisplayEntries() => _displayOrder;
    public IReadOnlyList<ClientRecipeView> GetRecipes() => _recipeOrder;
    public IReadOnlyList<ClientCompendiumEntryView> GetCompendiumEntries() => _compendiumOrder;

    // -------------------------------------------------------------------------
    // 受信
    // -------------------------------------------------------------------------

    private void OnInventorySlotState(InventorySlotStatePacket packet) { if (packet != null && packet.SlotIndex >= 0 && packet.SlotIndex < SlotCount) { _slots[packet.SlotIndex].ItemId = packet.ItemId; _slots[packet.SlotIndex].Count = packet.Count; InventoryChanged?.Invoke(); } }
    private void OnInventorySlotStateFromPeer(InventorySlotStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || packet.SlotIndex < 0 || packet.SlotIndex >= SlotCount || !_stagedSlotIndices.Add(packet.SlotIndex)) { _stageFailed = true; return; }
        ClientInventorySlotView slot = _stagedSlots[packet.SlotIndex];
        slot.ItemId = packet.ItemId;
        slot.Count = packet.Count;
        _stageInventory = true;
    }

    private void OnEquipmentSlotState(EquipmentSlotStatePacket packet) { if (packet != null) { _equipment[(ClientEquipmentSlot)packet.EquipSlot] = packet.ItemId; InventoryChanged?.Invoke(); } }
    private void OnEquipmentSlotStateFromPeer(EquipmentSlotStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || packet.EquipSlot < 0 || packet.EquipSlot > 2 || _stagedEquipment.ContainsKey((ClientEquipmentSlot)packet.EquipSlot)) { _stageFailed = true; return; }
        _stagedEquipment[(ClientEquipmentSlot)packet.EquipSlot] = packet.ItemId ?? string.Empty; _stageEquipment = true;
    }

    private void OnCurrencyState(CurrencyStatePacket packet) { if (packet != null) { Gold = packet.Gold; InventoryChanged?.Invoke(); } }
    private void OnCurrencyStateFromPeer(CurrencyStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || _stagedCurrency) { _stageFailed = true; return; }
        _stagedCurrency = true; _stagedGold = packet.Gold; _stageWallet = true;
    }

    private void OnShopCatalogEntry(ShopCatalogEntryPacket packet) => ApplyShop(packet);
    private void OnShopCatalogEntryFromPeer(ShopCatalogEntryPacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        // Shop/recipe catalog は full snapshot の静的補助情報。重複だけを failure latch にする。
        if (packet == null || string.IsNullOrWhiteSpace(packet.ItemId) || _stagedShopByItemId.ContainsKey(packet.ItemId)) { _stageFailed = true; return; }
        var entry = new ClientShopEntryView { ItemId = packet.ItemId, Name = packet.Name, Category = (ClientItemCategory)packet.Category, EquipSlot = packet.EquipSlot >= 0 ? (ClientEquipmentSlot)packet.EquipSlot : null, BuyPrice = packet.BuyPrice, SellPrice = packet.SellPrice, MaxStack = packet.MaxStack, FlatDefense = packet.FlatDefense, CanPurchase = packet.CanPurchase };
        _stagedShopByItemId.Add(packet.ItemId, entry); _stagedShopOrder.Add(entry);
    }

    private void OnItemDisplayEntry(ItemDisplayEntryPacket packet)
    {
        if (string.IsNullOrEmpty(packet.ItemId))
            return;

        if (!_displayByItemId.TryGetValue(packet.ItemId, out ClientItemDisplayView entry))
        {
            entry = new ClientItemDisplayView { ItemId = packet.ItemId };
            _displayByItemId.Add(packet.ItemId, entry);
            _displayOrder.Add(entry);
        }

        entry.Name = packet.Name;
        entry.Category = (ClientItemCategory)packet.Category;
        entry.EquipSlot = packet.EquipSlot >= 0 ? (ClientEquipmentSlot)packet.EquipSlot : null;
        entry.MaxStack = packet.MaxStack;
        entry.FlatDefense = packet.FlatDefense;
        InventoryChanged?.Invoke();
    }

    public bool TryGetItemDisplay(string itemId, out ClientItemDisplayView entry)
        => _displayByItemId.TryGetValue(itemId ?? string.Empty, out entry);

    public int GetItemCount(string itemId)
    {
        int count = 0;
        foreach (ClientInventorySlotView slot in _slots)
            if (string.Equals(slot.ItemId, itemId, StringComparison.Ordinal))
                count += (int)slot.Count;
        return count;
    }

    public int GetEquippedFlatDefense(ClientEquipmentSlot slot)
    {
        string itemId = GetEquipped(slot);
        return TryGetItemDisplay(itemId, out ClientItemDisplayView entry) ? entry.FlatDefense : 0;
    }

    private void OnRecipeState(RecipeStatePacket packet) => ApplyRecipe(packet);
    private void OnRecipeStateFromPeer(RecipeStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || string.IsNullOrWhiteSpace(packet.RecipeId) || _stagedRecipesById.ContainsKey(packet.RecipeId) || packet.IngredientCount is < 0 or > 10) { _stageFailed = true; return; }
        if (!_stagedRecipesById.TryGetValue(packet.RecipeId, out ClientRecipeView recipe))
        {
            recipe = new ClientRecipeView { RecipeId = packet.RecipeId };
            _stagedRecipesById.Add(packet.RecipeId, recipe); _stagedRecipeOrder.Add(recipe);
        }
        recipe.Name = packet.Name; recipe.ResultItemId = packet.ResultItemId; recipe.ResultCount = packet.ResultCount; recipe.IngredientCount = packet.IngredientCount;
        while (recipe.Ingredients.Count < recipe.IngredientCount) recipe.Ingredients.Add(new ClientRecipeIngredientView { Index = recipe.Ingredients.Count });
    }

    private void OnRecipeIngredientState(RecipeIngredientStatePacket packet) => ApplyIngredient(packet);
    private void OnRecipeIngredientStateFromPeer(RecipeIngredientStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || !_stagedRecipesById.TryGetValue(packet.RecipeId, out ClientRecipeView recipe) || packet.IngredientIndex < 0 || packet.IngredientIndex >= recipe.IngredientCount || !string.IsNullOrEmpty(recipe.Ingredients[packet.IngredientIndex].ItemId)) { _stageFailed = true; return; }
        ClientRecipeIngredientView ingredient = recipe.Ingredients[packet.IngredientIndex];
        ingredient.ItemId = packet.ItemId; ingredient.Count = packet.Count;
    }

    private void OnCompendiumEntryState(CompendiumEntryStatePacket packet) => ApplyCompendium(packet);
    private void OnCompendiumEntryStateFromPeer(CompendiumEntryStatePacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        if (!AcceptProgressPacket(peer, packet)) { _stageFailed = true; return; }
        if (packet == null || string.IsNullOrWhiteSpace(packet.EntryId)) { _stageFailed = true; return; }
        string key = (packet.IsEnemy ? "enemy:" : "item:") + packet.EntryId;
        if (_stagedCompendiumById.ContainsKey(key)) { _stageFailed = true; return; }
        if (!_stagedCompendiumById.TryGetValue(key, out ClientCompendiumEntryView entry))
        {
            entry = new ClientCompendiumEntryView { EntryId = packet.EntryId, IsEnemy = packet.IsEnemy };
            _stagedCompendiumById.Add(key, entry); _stagedCompendiumOrder.Add(entry);
        }
        entry.Name = packet.Name; entry.IsDiscovered = packet.IsDiscovered; entry.KillCount = packet.KillCount;
        _stageCompendium = true;
    }

    private void OnGatherResult(GatherResultPacket packet) { if (packet != null) GatherCompleted?.Invoke(new ClientGatherResultView { MaterialId=packet.MaterialId, Result=packet.Result, GrantedCount=packet.GrantedCount, RemainingCooldownSeconds=packet.RemainingCooldownSeconds, QuantityKnown=true }); }
    private void OnGatherResultFromPeer(GatherResultPacket packet, NetPeer peer)
    {
        if (_stagePeer != peer) { RejectUnexpectedProgressPacket(peer); return; }
        RejectUnexpectedProgressPacket(peer);
        _stageFailed = true;
    }

    /// <summary>
    /// Client が current peer/session/epoch/sequence/revision を検証し canonical state を commit した後にだけ
    /// 呼ぶ。ここでは再照合や inventory 差分からの採取量推測を行わず、表示用の最小情報だけを渡す。
    /// </summary>
    private void OnProgressCommandCompleted(ClientProgressPendingCommand completed, ProgressTerminalPacket terminal)
    {
        if (completed == null || terminal == null || !string.Equals(completed.Operation, "Gather", StringComparison.Ordinal))
            return;

        GatherCompleted?.Invoke(new ClientGatherResultView
        {
            IsCanonicalV2 = true,
            CommandEpoch = completed.Metadata.CommandEpoch,
            RequestedSequence = completed.Metadata.Sequence,
            Recorded = terminal.Recorded,
            Outcome = terminal.Outcome ?? string.Empty,
            QuantityKnown = false,
        });
    }

    private void ApplyShop(ShopCatalogEntryPacket packet)
    {
        if (packet == null) return; if (!_shopByItemId.TryGetValue(packet.ItemId, out ClientShopEntryView entry)) { entry = new ClientShopEntryView { ItemId = packet.ItemId }; _shopByItemId.Add(packet.ItemId, entry); _shopOrder.Add(entry); }
        entry.Name=packet.Name; entry.Category=(ClientItemCategory)packet.Category; entry.EquipSlot=packet.EquipSlot >= 0 ? (ClientEquipmentSlot)packet.EquipSlot : null; entry.BuyPrice=packet.BuyPrice; entry.SellPrice=packet.SellPrice; entry.MaxStack=packet.MaxStack; entry.FlatDefense=packet.FlatDefense; entry.CanPurchase=packet.CanPurchase; InventoryChanged?.Invoke();
    }
    private void ApplyRecipe(RecipeStatePacket packet)
    {
        if (packet == null) return; if (!_recipesById.TryGetValue(packet.RecipeId, out ClientRecipeView recipe)) { recipe=new ClientRecipeView { RecipeId=packet.RecipeId }; _recipesById.Add(packet.RecipeId,recipe); _recipeOrder.Add(recipe); }
        recipe.Name=packet.Name; recipe.ResultItemId=packet.ResultItemId; recipe.ResultCount=packet.ResultCount; recipe.IngredientCount=packet.IngredientCount; while(recipe.Ingredients.Count<recipe.IngredientCount) recipe.Ingredients.Add(new ClientRecipeIngredientView { Index=recipe.Ingredients.Count }); InventoryChanged?.Invoke();
    }
    private void ApplyIngredient(RecipeIngredientStatePacket packet)
    {
        if (packet == null || !_recipesById.TryGetValue(packet.RecipeId,out ClientRecipeView recipe) || packet.IngredientIndex < 0) return; while(recipe.Ingredients.Count<=packet.IngredientIndex) recipe.Ingredients.Add(new ClientRecipeIngredientView { Index=recipe.Ingredients.Count }); var item=recipe.Ingredients[packet.IngredientIndex]; item.ItemId=packet.ItemId; item.Count=packet.Count; InventoryChanged?.Invoke();
    }
    private void ApplyCompendium(CompendiumEntryStatePacket packet)
    {
        if (packet == null) return; string key=(packet.IsEnemy?"enemy:":"item:")+packet.EntryId; if(!_compendiumById.TryGetValue(key,out ClientCompendiumEntryView entry)){entry=new ClientCompendiumEntryView { EntryId=packet.EntryId,IsEnemy=packet.IsEnemy};_compendiumById.Add(key,entry);_compendiumOrder.Add(entry);} entry.Name=packet.Name;entry.IsDiscovered=packet.IsDiscovered;entry.KillCount=packet.KillCount; InventoryChanged?.Invoke();
    }

    public void BeginProgressStage(NetPeer peer, int generation, bool fullSnapshot)
    {
        _stagePeer = peer; _stageFull = fullSnapshot; _stageFailed = _stageInventory = _stageEquipment = _stageWallet = _stageCompendium = false;
        _stagedSlots = CreateEmptySlots(); _stagedSlotIndices.Clear(); _stagedEquipment.Clear(); _stagedCurrency = false; _stagedGather = null;
        _stagedShopByItemId.Clear(); _stagedShopOrder.Clear(); _stagedRecipesById.Clear(); _stagedRecipeOrder.Clear(); _stagedCompendiumById.Clear(); _stagedCompendiumOrder.Clear();
    }
    public void DiscardProgressStage()
    {
        _stagePeer = null; _stagedSlots = null; _stagedSlotIndices.Clear(); _stagedEquipment.Clear(); _stagedGather = null;
        _stagedShopByItemId.Clear(); _stagedShopOrder.Clear(); _stagedRecipesById.Clear(); _stagedRecipeOrder.Clear(); _stagedCompendiumById.Clear(); _stagedCompendiumOrder.Clear();
    }
    public bool ValidateProgressStage(bool fullSnapshot, out string error)
    {
        error = string.Empty;
        if (_stageFailed || (fullSnapshot && (_stagedSlotIndices.Count != SlotCount || _stagedEquipment.Count != 3 || !_stagedCurrency))) { error = "Inventory state が不完全または重複しています。"; return false; }
        foreach (ClientRecipeView recipe in _stagedRecipesById.Values) if (recipe.Ingredients.Count != recipe.IngredientCount || recipe.Ingredients.Exists(x => string.IsNullOrEmpty(x.ItemId))) { error = "Recipe ingredient が不完全です。"; return false; }
        return true;
    }
    public bool HasStagedDomain(string domain) => domain switch
    {
        "Inventory" => _stageInventory,
        "Equipment" => _stageEquipment,
        "Wallet" => _stageWallet,
        "Compendium" => _stageCompendium,
        _ => false,
    };
    public int GetStagedCount(string packetKind) => packetKind switch
    {
        "Inventory" => _stagedSlotIndices.Count,
        "Equipment" => _stagedEquipment.Count,
        "Wallet" => _stagedCurrency ? 1 : 0,
        "Compendium" => _stagedCompendiumOrder.Count,
        "Catalog" => _stagedShopOrder.Count,
        "Recipe" => _stagedRecipeOrder.Count,
        "RecipeIngredient" => CountRecipeIngredients(),
        _ => 0,
    };
    private int CountRecipeIngredients()
    {
        int count = 0;
        foreach (ClientRecipeView recipe in _stagedRecipesById.Values)
            count += recipe.Ingredients.Count;
        return count;
    }
    internal bool TryPrepareProgressReplacement(out ProgressReplacement replacement, out string error)
    {
        replacement = null;
        if (!ValidateProgressStage(_stageFull, out error))
            return false;

        List<ClientShopEntryView> shopOrder = CloneShopOrder(_stagedShopOrder.Count > 0 ? _stagedShopOrder : _shopOrder);
        List<ClientRecipeView> recipeOrder = CloneRecipeOrder(_stagedRecipeOrder.Count > 0 ? _stagedRecipeOrder : _recipeOrder);
        List<ClientCompendiumEntryView> compendiumOrder = CloneCompendiumOrder(_stageCompendium ? _stagedCompendiumOrder : _compendiumOrder);
        replacement = new ProgressReplacement
        {
            Target = this,
            Slots = CloneSlots(_stageInventory ? _stagedSlots : _slots),
            Equipment = CloneEquipment(_stageEquipment ? _stagedEquipment : _equipment),
            ShopOrder = shopOrder,
            ShopByItemId = IndexShop(shopOrder),
            RecipeOrder = recipeOrder,
            RecipesById = IndexRecipes(recipeOrder),
            CompendiumOrder = compendiumOrder,
            CompendiumById = IndexCompendium(compendiumOrder),
            Gold = _stageWallet ? _stagedGold : Gold,
            PublishInventoryChanged = _stageInventory || _stageEquipment || _stageWallet || _stageCompendium,
        };
        error = string.Empty;
        return true;
    }

    // The Client calls this concrete, non-virtual method only after all four replacements exist.
    // Keep this body to assignments: it is the atomic live-state swap boundary.
    internal void CommitPreparedProgressReplacement(ProgressReplacement replacement)
    {
        _slots = replacement.Slots;
        _equipment = replacement.Equipment;
        _shopByItemId = replacement.ShopByItemId;
        _shopOrder = replacement.ShopOrder;
        // remote の full snapshot は ItemDisplayEntry を持たないため、全件の shop catalog から表示カタログを作る。
        foreach (ClientShopEntryView entry in _shopOrder)
        {
            if (!_displayByItemId.TryGetValue(entry.ItemId, out ClientItemDisplayView display))
            {
                display = new ClientItemDisplayView { ItemId = entry.ItemId };
                _displayByItemId.Add(entry.ItemId, display);
                _displayOrder.Add(display);
            }
            display.Name = entry.Name; display.Category = entry.Category; display.EquipSlot = entry.EquipSlot;
            display.MaxStack = entry.MaxStack; display.FlatDefense = entry.FlatDefense;
        }
        _recipesById = replacement.RecipesById;
        _recipeOrder = replacement.RecipeOrder;
        _compendiumById = replacement.CompendiumById;
        _compendiumOrder = replacement.CompendiumOrder;
        Gold = replacement.Gold;
    }

    internal void PublishPreparedProgressReplacement(ProgressReplacement replacement)
    {
        if (replacement.PublishInventoryChanged)
            InventoryChanged?.Invoke();
    }

    private static ClientInventorySlotView[] CloneSlots(IReadOnlyList<ClientInventorySlotView> source)
    {
        var result = new ClientInventorySlotView[SlotCount];
        for (int i = 0; i < SlotCount; i++)
        {
            ClientInventorySlotView value = source[i];
            result[i] = new ClientInventorySlotView { SlotIndex = value.SlotIndex, ItemId = value.ItemId, Count = value.Count };
        }
        return result;
    }

    private static Dictionary<ClientEquipmentSlot, string> CloneEquipment(IReadOnlyDictionary<ClientEquipmentSlot, string> source)
    {
        var result = new Dictionary<ClientEquipmentSlot, string>(source.Count);
        foreach (var pair in source)
            result.Add(pair.Key, pair.Value);
        return result;
    }

    private static List<ClientShopEntryView> CloneShopOrder(IReadOnlyList<ClientShopEntryView> source)
    {
        var result = new List<ClientShopEntryView>(source.Count);
        foreach (ClientShopEntryView value in source)
            result.Add(new ClientShopEntryView { ItemId = value.ItemId, Name = value.Name, Category = value.Category, EquipSlot = value.EquipSlot, BuyPrice = value.BuyPrice, SellPrice = value.SellPrice, MaxStack = value.MaxStack });
        return result;
    }

    private static Dictionary<string, ClientShopEntryView> IndexShop(IEnumerable<ClientShopEntryView> source)
    {
        var result = new Dictionary<string, ClientShopEntryView>();
        foreach (ClientShopEntryView value in source)
            result.Add(value.ItemId, value);
        return result;
    }

    private static List<ClientRecipeView> CloneRecipeOrder(IReadOnlyList<ClientRecipeView> source)
    {
        var result = new List<ClientRecipeView>(source.Count);
        foreach (ClientRecipeView value in source)
        {
            var copy = new ClientRecipeView { RecipeId = value.RecipeId, Name = value.Name, ResultItemId = value.ResultItemId, ResultCount = value.ResultCount, IngredientCount = value.IngredientCount };
            foreach (ClientRecipeIngredientView ingredient in value.Ingredients)
                copy.Ingredients.Add(new ClientRecipeIngredientView { Index = ingredient.Index, ItemId = ingredient.ItemId, Count = ingredient.Count });
            result.Add(copy);
        }
        return result;
    }

    private static Dictionary<string, ClientRecipeView> IndexRecipes(IEnumerable<ClientRecipeView> source)
    {
        var result = new Dictionary<string, ClientRecipeView>();
        foreach (ClientRecipeView value in source)
            result.Add(value.RecipeId, value);
        return result;
    }

    private static List<ClientCompendiumEntryView> CloneCompendiumOrder(IReadOnlyList<ClientCompendiumEntryView> source)
    {
        var result = new List<ClientCompendiumEntryView>(source.Count);
        foreach (ClientCompendiumEntryView value in source)
            result.Add(new ClientCompendiumEntryView { EntryId = value.EntryId, IsEnemy = value.IsEnemy, Name = value.Name, IsDiscovered = value.IsDiscovered, KillCount = value.KillCount });
        return result;
    }

    private static Dictionary<string, ClientCompendiumEntryView> IndexCompendium(IEnumerable<ClientCompendiumEntryView> source)
    {
        var result = new Dictionary<string, ClientCompendiumEntryView>();
        foreach (ClientCompendiumEntryView value in source)
            result.Add((value.IsEnemy ? "enemy:" : "item:") + value.EntryId, value);
        return result;
    }

    private static bool AcceptProgressPacket(NetPeer peer, IClientProgressStatePacket packet)
    {
        Client client = FindFirstObjectByType<Client>();
        return client == null || client.TryAcceptProgressStatePacket(peer, packet);
    }

    private static void RejectUnexpectedProgressPacket(NetPeer peer)
    {
        FindFirstObjectByType<Client>()?.RejectUnexpectedProgressStatePacket(peer);
    }

    // -------------------------------------------------------------------------
    // 送信
    // -------------------------------------------------------------------------

    /// <summary>指定スロットの消費アイテムの使用を要求します。</summary>
    public void RequestUse(int slotIndex)
        => SendRequest("UseItem", new InventoryUseRequestPacket { SlotIndex = slotIndex });

    /// <summary>指定スロットの破棄を要求します。</summary>
    public void RequestDiscard(int slotIndex, long count = 1)
        => SendRequest("DiscardItem", new InventoryDiscardRequestPacket { SlotIndex = slotIndex, Count = count });

    /// <summary>指定スロットの装備を要求します。</summary>
    public void RequestEquip(int slotIndex)
    {
        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.IsAdventureOperationMode)
        {
            // 冒険中は permit/sequence のない legacy packet を絶対に送らない。NotReady など
            // sequence 未消費の応答後は、同じバッグ UI 操作から同じ要求だけを再送する。
            if (client.TrySendAdventureEquip(slotIndex) || client.TryRetryAdventureEquip(slotIndex))
                return;
            return;
        }

        SendRequest("Equip", new EquipmentEquipRequestPacket { SlotIndex = slotIndex });
    }

    /// <summary>指定装備スロットの解除を要求します。</summary>
    public void RequestUnequip(ClientEquipmentSlot slot)
    {
        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.IsAdventureOperationMode && client.TrySendAdventureUnequip((int)slot))
            return;

        SendRequest("Unequip", new EquipmentUnequipRequestPacket { EquipSlot = (int)slot });
    }

    /// <summary>ショップでの購入を要求します。</summary>
    public void RequestBuy(string itemId, long count = 1)
        => SendRequest("Buy", new ShopBuyRequestPacket { ItemId = itemId, Count = count });

    /// <summary>指定スロットの売却を要求します。</summary>
    public void RequestSell(int slotIndex, long count = 1)
        => SendRequest("Sell", new ShopSellRequestPacket { SlotIndex = slotIndex, Count = count });

    public void RequestCraft(string recipeId)
        => SendRequest("Craft", new CraftRequestPacket { RecipeId = recipeId ?? string.Empty });

    /// <summary>ワールド上の採取 node を Gateway へ要求します。</summary>
    public void RequestGather(string gatherNodeId)
        => SendRequest("Gather", new GatherRequestPacket { GatherNodeId = gatherNodeId ?? string.Empty });

    /// <summary>
    /// インベントリスロットの内容に応じた主操作（装備品なら装備 / consumable なら使用）を要求します。
    /// HUD のキー操作から使います。
    /// </summary>
    public void RequestPrimaryAction(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= SlotCount)
            return;

        ClientInventorySlotView slot = _slots[slotIndex];
        if (slot.IsEmpty)
            return;

        // 装備可否は shop catalog ではなく、Gateway が全アイテムへ配信する display catalog
        // から判定する。Adventure の合成報酬 armor_trail は shop に置かれない。
        if (TryGetItemDisplay(slot.ItemId, out ClientItemDisplayView entry) && IsEquipableDisplay(entry))
        {
            RequestEquip(slotIndex);
        }
        else
        {
            RequestUse(slotIndex);
        }
    }

    internal static bool IsEquipableDisplay(ClientItemDisplayView entry)
        => entry != null && entry.Category == ClientItemCategory.Equipment && entry.EquipSlot.HasValue;

    private void SendRequest<T>(string operation, T packet) where T : class, IClientProgressCommandPacket, new()
    {
        Client client = FindFirstObjectByType<Client>();
        NetPeer gatewayPeer = ResolveGatewayPeer(client);
        if (client == null || gatewayPeer == null)
        {
            Debug.LogWarning("[ClientInventorySystem] Gateway へ未接続のため、インベントリ要求を送れません。");
            return;
        }

        if (!client.TrySendProgressCommand(operation, packet))
            Debug.LogWarning("[ClientInventorySystem] 先行する進行要求の確定待ち、または v2 セッション未確立のため要求を送れません。");
    }

    /// <summary>
    /// Gateway の peer を解決します。設計上クライアントの接続は Gateway への 1 本だけなので
    /// （docs/seamless-gateway-design.md 第 2 章）、最初の peer をそのまま使います。
    /// </summary>
    private static NetPeer ResolveGatewayPeer(Client client)
        => client != null ? client.NetManager?.FirstPeer : null;

    private static ClientInventorySlotView[] CreateEmptySlots()
    {
        var slots = new ClientInventorySlotView[SlotCount];
        for (int i = 0; i < SlotCount; i++)
            slots[i] = new ClientInventorySlotView { SlotIndex = i };

        return slots;
    }
}
