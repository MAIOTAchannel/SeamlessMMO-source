namespace GatewayServer
{
    /// <summary>インベントリ・装備・ショップ操作の結果。</summary>
    internal enum InventoryCommandResult
    {
        /// <summary>状態が変化した。</summary>
        Changed = 0,
        /// <summary>アイテム ID がカタログに無い。</summary>
        UnknownItem = 1,
        /// <summary>現在の状態では実行できない操作（スロットが空・分類が合わない等）。</summary>
        InvalidState = 2,
        /// <summary>空きスロットが無い。</summary>
        SlotFull = 3,
        /// <summary>所持金が足りない。</summary>
        NotEnoughGold = 4,
        /// <summary>スロットの個数が足りない。</summary>
        NotEnoughItems = 5,
        UnknownRecipe = 6,
    }

    /// <summary>クライアントへ配信する 1 インベントリスロット分の状態。</summary>
    internal readonly record struct InventorySlotSnapshot(int SlotIndex, string ItemId, int Count, Guid StackId = default);

    /// <summary>クライアントへ配信する 1 装備スロット分の状態。</summary>
    internal readonly record struct EquipmentSlotSnapshot(EquipmentSlot Slot, string ItemId);
    internal readonly record struct RecipeSnapshot(string RecipeId, string Name, IReadOnlyList<RecipeIngredient> Ingredients, string ResultItemId, int ResultCount);

    /// <summary>
    /// インベントリ・装備・所持金を保持し、使用・破棄・装備・売買を処理するサービス。
    ///
    /// ゾーンサーバーは一切関与しない（アイテム入手経路がまだショップ購入しか無いため）。
    /// ネットワークには一切触れないため、そのまま単体テストできる。
    /// 仕様は docs/item-inventory-system-spec.md 第 4 章に対応する。
    /// </summary>
    internal sealed class InventoryService
    {
        /// <summary>インベントリの固定スロット数。</summary>
        public const int SlotCount = 24;

        private readonly ItemCatalog _catalog;

        /// <summary>UserId → 状態。</summary>
        private readonly Dictionary<string, InventoryState> _stateByUserId = new(StringComparer.Ordinal);

        public InventoryService(ItemCatalog catalog)
        {
            _catalog = catalog;
        }

        /// <summary>カタログにアイテムが 1 件も無い場合、インベントリ機能は無効とみなす。</summary>
        public bool IsEnabled => _catalog.Items.Count > 0;

        /// <summary>ショップカタログ（購入可能なものだけをカタログ記載順で返す）。</summary>
        public IReadOnlyList<ItemDefinition> ShopCatalog => _catalog.Items.Where(item => item.CanPurchase).ToArray();

        /// <summary>図鑑など、購入可否に関係なく定義全件を必要とする用途向けのカタログ。</summary>
        public IReadOnlyList<ItemDefinition> CatalogItems => _catalog.Items;
        public bool TryGetItem(string itemId, out ItemDefinition definition) => _catalog.TryGet(itemId, out definition!);
        public bool TryGetRecipe(string recipeId, out RecipeDefinition definition) => _catalog.TryGetRecipe(recipeId, out definition!);
        public IReadOnlyList<RecipeSnapshot> GetRecipes() => _catalog.Recipes.Select(recipe => new RecipeSnapshot(recipe.Id, recipe.Name, recipe.Ingredients, recipe.ResultItemId, recipe.ResultCount)).ToArray();

        /// <summary>撃破報酬などのサーバー発アイテム付与です。入らない場合は状態を変えません。</summary>
        public InventoryCommandResult Grant(string userId, string itemId, int count)
        {
            if (count <= 0) return InventoryCommandResult.InvalidState;
            if (!_catalog.TryGet(itemId, out _)) return InventoryCommandResult.UnknownItem;
            InventoryState state = GetOrCreateUser(userId);
            InventoryState trial = state.Clone();
            if (!TryAddToInventory(trial, itemId, count, out int added) || added != count) return InventoryCommandResult.SlotFull;
            state.CopyFrom(trial);
            return InventoryCommandResult.Changed;
        }

        /// <summary>素材の消費と結果の追加を複製状態で検証してから一括反映します。</summary>
        public InventoryCommandResult Craft(string userId, string recipeId)
        {
            if (!_catalog.TryGetRecipe(recipeId, out RecipeDefinition recipe)) return InventoryCommandResult.UnknownRecipe;
            InventoryState state = GetOrCreateUser(userId);
            foreach (IGrouping<string, RecipeIngredient> group in recipe.Ingredients.GroupBy(ingredient => ingredient.ItemId, StringComparer.Ordinal))
                if (CountItem(state, group.Key) < group.Sum(ingredient => ingredient.Count)) return InventoryCommandResult.NotEnoughItems;

            InventoryState trial = state.Clone();
            foreach (RecipeIngredient ingredient in recipe.Ingredients) RemoveItem(trial, ingredient.ItemId, ingredient.Count);
            if (!TryAddToInventory(trial, recipe.ResultItemId, recipe.ResultCount, out int added) || added != recipe.ResultCount) return InventoryCommandResult.SlotFull;
            state.CopyFrom(trial);
            return InventoryCommandResult.Changed;
        }

        /// <summary>指定ユーザーの全スロット状態（空きスロットを含む）をスロット順で返します。</summary>
        public IReadOnlyList<InventorySlotSnapshot> GetSlotSnapshots(string userId)
        {
            InventoryState state = GetOrCreateUser(userId);
            var snapshots = new List<InventorySlotSnapshot>(SlotCount);
            for (int i = 0; i < SlotCount; i++)
                snapshots.Add(new InventorySlotSnapshot(i, state.Slots[i].ItemId, state.Slots[i].Count, state.Slots[i].StackId));

            return snapshots;
        }

        /// <summary>復旧判定用の所持数。呼び出し側へ mutable inventory state は公開しない。</summary>
        public int GetItemCount(string userId, string itemId)
            => string.IsNullOrWhiteSpace(itemId) ? 0 : CountItem(GetOrCreateUser(userId), itemId);

        /// <summary>指定ユーザーの全装備スロット状態を返します。</summary>
        public IReadOnlyList<EquipmentSlotSnapshot> GetEquipmentSnapshots(string userId)
        {
            InventoryState state = GetOrCreateUser(userId);
            var snapshots = new List<EquipmentSlotSnapshot>(3);
            foreach (EquipmentSlot slot in EquippableSlots)
                snapshots.Add(new EquipmentSlotSnapshot(slot, state.Equipment.TryGetValue(slot, out EquipmentItem item) ? item.ItemId : string.Empty));

            return snapshots;
        }

        /// <summary>
        /// 現在 body スロットに装備されているアイテムの静的防御値を返します。
        /// クライアント申告値ではなく、Gateway が保持するカタログと装備状態だけから導出します。
        /// </summary>
        public int GetEquippedBodyFlatDefense(string userId)
        {
            InventoryState state = GetOrCreateUser(userId);
            string itemId = state.Equipment.TryGetValue(EquipmentSlot.Body, out EquipmentItem bodyItem) ? bodyItem.ItemId : string.Empty;
            return ResolveBodyFlatDefense(itemId);
        }

        /// <summary>保存済みインベントリから、実行時状態を変更せず body の静的防御値を解決します。</summary>
        public int GetBodyFlatDefense(Persistence.InventoryStateDto inventory)
        {
            string itemId = inventory?.Equipment
                .FirstOrDefault(entry => entry.Slot == (int)EquipmentSlot.Body)?.ItemId ?? string.Empty;
            return ResolveBodyFlatDefense(itemId);
        }

        private int ResolveBodyFlatDefense(string itemId)
        {
            return _catalog.TryGet(itemId, out ItemDefinition definition) &&
                   definition.Category == ItemCategory.Equipment &&
                   definition.EquipSlot == EquipmentSlot.Body
                ? definition.FlatDefense
                : 0;
        }

        /// <summary>指定ユーザーの所持金。</summary>
        public int GetGold(string userId) => GetOrCreateUser(userId).Gold;

        /// <summary>
        /// 消費アイテムを 1 個使用します。効果は将来の Status システムへ委譲するプレースホルダで、
        /// 消費以外は何も起きません。
        /// </summary>
        public InventoryCommandResult Use(string userId, int slotIndex)
        {
            InventoryState state = GetOrCreateUser(userId);
            if (!TryGetOccupiedSlot(state, slotIndex, out InventorySlot slot))
                return InventoryCommandResult.InvalidState;

            if (!_catalog.TryGet(slot.ItemId, out ItemDefinition definition) || definition.Category != ItemCategory.Consumable)
                return InventoryCommandResult.InvalidState;

            RemoveFromSlot(state, slotIndex, 1);
            return InventoryCommandResult.Changed;
        }

        /// <summary>指定数を破棄します。</summary>
        public InventoryCommandResult Discard(string userId, int slotIndex, int count)
        {
            if (count <= 0)
                return InventoryCommandResult.InvalidState;

            InventoryState state = GetOrCreateUser(userId);
            if (!TryGetOccupiedSlot(state, slotIndex, out InventorySlot slot))
                return InventoryCommandResult.InvalidState;

            if (slot.Count < count)
                return InventoryCommandResult.NotEnoughItems;

            RemoveFromSlot(state, slotIndex, count);
            return InventoryCommandResult.Changed;
        }

        /// <summary>
        /// インベントリの装備品を対応する装備スロットへ移します。既に装備中の物は
        /// インベントリへ戻してから入れ替えます（空きが無ければ拒否）。
        /// </summary>
        public InventoryCommandResult Equip(string userId, int slotIndex)
        {
            InventoryState state = GetOrCreateUser(userId);
            if (!TryGetOccupiedSlot(state, slotIndex, out InventorySlot slot))
                return InventoryCommandResult.InvalidState;

            if (!_catalog.TryGet(slot.ItemId, out ItemDefinition definition) ||
                definition.Category != ItemCategory.Equipment ||
                definition.EquipSlot is not { } equipSlot)
            {
                return InventoryCommandResult.InvalidState;
            }

            state.Equipment.TryGetValue(equipSlot, out EquipmentItem previous);

            // 装備品は maxStack=1 前提。装備対象を先に取り除いてから、外れた物を戻す余地を作る。
            RemoveFromSlot(state, slotIndex, 1);

            if (!string.IsNullOrEmpty(previous.ItemId))
            {
                if (!TryAddToInventory(state, previous.ItemId, 1, out _, previous.StackId))
                {
                    // 戻せない場合はロールバックして拒否する。
                    state.Slots[slotIndex] = new InventorySlot(slot.ItemId, slot.Count, slot.StackId);
                    return InventoryCommandResult.SlotFull;
                }
            }

            state.Equipment[equipSlot] = new EquipmentItem(definition.Id, slot.StackId);
            return InventoryCommandResult.Changed;
        }

        /// <summary>装備を解除してインベントリへ戻します。空きが無ければ拒否します。</summary>
        public InventoryCommandResult Unequip(string userId, EquipmentSlot equipSlot)
        {
            InventoryState state = GetOrCreateUser(userId);
            if (!state.Equipment.TryGetValue(equipSlot, out EquipmentItem equipped))
                return InventoryCommandResult.InvalidState;

            if (!TryAddToInventory(state, equipped.ItemId, 1, out _, equipped.StackId))
                return InventoryCommandResult.SlotFull;

            state.Equipment.Remove(equipSlot);
            return InventoryCommandResult.Changed;
        }

        /// <summary>ショップからアイテムを購入します。Gold 不足・空きスロット不足は拒否します。</summary>
        public InventoryCommandResult Buy(string userId, string itemId, int count)
        {
            if (count <= 0)
                return InventoryCommandResult.InvalidState;

            if (!_catalog.TryGet(itemId, out ItemDefinition definition))
                return InventoryCommandResult.UnknownItem;

            // クライアントがショップ一覧に無い ID を直接指定しても購入させない。
            if (!definition.CanPurchase)
                return InventoryCommandResult.InvalidState;

            InventoryState state = GetOrCreateUser(userId);
            int totalPrice = definition.BuyPrice * count;
            if (state.Gold < totalPrice)
                return InventoryCommandResult.NotEnoughGold;

            if (!TryAddToInventory(state, itemId, count, out int added) || added < count)
            {
                // 一部でも入らなければ全体を拒否する（部分購入で Gold だけ減る事故を避ける）。
                if (added > 0)
                    RemoveItem(state, itemId, added);

                return InventoryCommandResult.SlotFull;
            }

            state.Gold -= totalPrice;
            return InventoryCommandResult.Changed;
        }

        /// <summary>インベントリのアイテムをショップへ売却します。</summary>
        public InventoryCommandResult Sell(string userId, int slotIndex, int count)
        {
            if (count <= 0)
                return InventoryCommandResult.InvalidState;

            InventoryState state = GetOrCreateUser(userId);
            if (!TryGetOccupiedSlot(state, slotIndex, out InventorySlot slot))
                return InventoryCommandResult.InvalidState;

            if (slot.Count < count)
                return InventoryCommandResult.NotEnoughItems;

            if (!_catalog.TryGet(slot.ItemId, out ItemDefinition definition))
                return InventoryCommandResult.UnknownItem;

            RemoveFromSlot(state, slotIndex, count);
            state.Gold += definition.SellPrice * count;
            return InventoryCommandResult.Changed;
        }

        // -------------------------------------------------------------------------
        // 永続化（docs/system-gap-analysis.md 4.5）
        // -------------------------------------------------------------------------

        /// <summary>永続化用に現在の所持品・装備・所持金を書き出します。</summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <returns>保存用 DTO。</returns>
        public Persistence.InventoryStateDto ExportState(string userId)
        {
            InventoryState state = GetOrCreateUser(userId);
            var slots = new List<Persistence.InventorySlotDto>();
            for (int index = 0; index < SlotCount; index++)
            {
                InventorySlot slot = state.Slots[index];
                if (string.IsNullOrEmpty(slot.ItemId) || slot.Count <= 0)
                    continue;

                slots.Add(new Persistence.InventorySlotDto
                {
                    SlotIndex = index,
                    ItemId = slot.ItemId,
                    Count = slot.Count,
                    StackId = slot.StackId.ToString(),
                });
            }

            var equipment = state.Equipment
                .OrderBy(pair => (int)pair.Key)
                .Select(pair => new Persistence.EquipmentSlotDto { Slot = (int)pair.Key, ItemId = pair.Value.ItemId, StackId = pair.Value.StackId.ToString() })
                .ToArray();

            return new Persistence.InventoryStateDto
            {
                Slots = slots,
                Equipment = equipment,
                Gold = state.Gold,
                IsInitialized = true,
            };
        }

        /// <summary>
        /// 保存済みの所持品を読み込み、メモリ上の状態を置き換えます。
        /// カタログに無いアイテムと範囲外のスロットは捨てます（カタログ変更で読めなくならないようにする）。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="dto">保存されていた DTO。</param>
        public void ImportState(string userId, Persistence.InventoryStateDto dto)
        {
            InventoryState state = GetOrCreateUser(userId);
            Array.Fill(state.Slots, InventorySlot.Empty);
            state.Equipment.Clear();
            state.Gold = Math.Max(0, dto.Gold);

            foreach (Persistence.InventorySlotDto slot in dto.Slots)
            {
                if (slot.SlotIndex < 0 || slot.SlotIndex >= SlotCount) continue;
                if (slot.Count <= 0 || string.IsNullOrEmpty(slot.ItemId)) continue;
                if (!_catalog.TryGet(slot.ItemId, out _)) continue;

                state.Slots[slot.SlotIndex] = new InventorySlot(slot.ItemId, slot.Count, Guid.TryParse(slot.StackId, out Guid stackId) ? stackId : Guid.NewGuid());
            }

            foreach (Persistence.EquipmentSlotDto equipped in dto.Equipment)
            {
                if (!Enum.IsDefined(typeof(EquipmentSlot), equipped.Slot)) continue;
                if (string.IsNullOrEmpty(equipped.ItemId)) continue;
                if (!_catalog.TryGet(equipped.ItemId, out _)) continue;

                state.Equipment[(EquipmentSlot)equipped.Slot] = new EquipmentItem(equipped.ItemId, Guid.TryParse(equipped.StackId, out Guid stackId) ? stackId : Guid.NewGuid());
            }
        }

        /// <summary>ログアウト等でメモリ上の状態を捨てます。保存済みデータには触れません。</summary>
        /// <param name="userId">対象ユーザー。</param>
        public void Forget(string userId) => _stateByUserId.Remove(userId);

        // -------------------------------------------------------------------------
        // 内部実装
        // -------------------------------------------------------------------------

        private static readonly EquipmentSlot[] EquippableSlots =
        {
            EquipmentSlot.Weapon, EquipmentSlot.Head, EquipmentSlot.Body,
        };

        private InventoryState GetOrCreateUser(string userId)
        {
            if (_stateByUserId.TryGetValue(userId, out InventoryState? state))
                return state;

            state = new InventoryState();
            _stateByUserId[userId] = state;
            GrantStartingLoadout(state);
            return state;
        }

        private void GrantStartingLoadout(InventoryState state)
        {
            state.Gold = _catalog.StartingGold;
            foreach (StartingItem starting in _catalog.StartingItems)
                TryAddToInventory(state, starting.ItemId, starting.Count, out _);
        }

        private static bool TryGetOccupiedSlot(InventoryState state, int slotIndex, out InventorySlot slot)
        {
            slot = default;
            if (slotIndex < 0 || slotIndex >= SlotCount)
                return false;

            slot = state.Slots[slotIndex];
            return !string.IsNullOrEmpty(slot.ItemId);
        }

        private void RemoveFromSlot(InventoryState state, int slotIndex, int count)
        {
            InventorySlot slot = state.Slots[slotIndex];
            int remaining = slot.Count - count;
            state.Slots[slotIndex] = remaining > 0
                ? new InventorySlot(slot.ItemId, remaining, slot.StackId)
                : InventorySlot.Empty;
        }

        private void RemoveItem(InventoryState state, string itemId, int count)
        {
            int remaining = count;
            for (int i = 0; i < SlotCount && remaining > 0; i++)
            {
                InventorySlot slot = state.Slots[i];
                if (!string.Equals(slot.ItemId, itemId, StringComparison.Ordinal))
                    continue;

                int take = Math.Min(slot.Count, remaining);
                RemoveFromSlot(state, i, take);
                remaining -= take;
            }
        }

        private static int CountItem(InventoryState state, string itemId)
            => state.Slots.Where(slot => string.Equals(slot.ItemId, itemId, StringComparison.Ordinal)).Sum(slot => slot.Count);

        /// <summary>
        /// スタック優先で空きスロットへ加えます。全量入りきらない場合、入った分だけ反映して false を返します。
        /// </summary>
        /// <param name="state">対象の状態。</param>
        /// <param name="itemId">アイテム ID。</param>
        /// <param name="count">加える数。</param>
        /// <param name="added">実際に加わった数。</param>
        /// <returns>要求した数を全量加えられた場合は <c>true</c>。</returns>
        private bool TryAddToInventory(InventoryState state, string itemId, int count, out int added, Guid? firstStackId = null)
        {
            added = 0;
            if (!_catalog.TryGet(itemId, out ItemDefinition definition))
                return false;

            int remaining = count;

            // 1) 既存スタックへ積む。
            for (int i = 0; i < SlotCount && remaining > 0; i++)
            {
                InventorySlot slot = state.Slots[i];
                if (!string.Equals(slot.ItemId, itemId, StringComparison.Ordinal))
                    continue;

                int space = definition.MaxStack - slot.Count;
                if (space <= 0)
                    continue;

                int take = Math.Min(space, remaining);
                state.Slots[i] = new InventorySlot(itemId, slot.Count + take, slot.StackId);
                remaining -= take;
                added += take;
            }

            // 2) 残りを新しい空きスロットへ。
            for (int i = 0; i < SlotCount && remaining > 0; i++)
            {
                if (!string.IsNullOrEmpty(state.Slots[i].ItemId))
                    continue;

                int take = Math.Min(definition.MaxStack, remaining);
                state.Slots[i] = new InventorySlot(itemId, take, firstStackId ?? Guid.NewGuid());
                firstStackId = null;
                remaining -= take;
                added += take;
            }

            return remaining == 0;
        }

        /// <summary>1 ユーザー分のインベントリ・装備・所持金。</summary>
        private sealed class InventoryState
        {
            public readonly InventorySlot[] Slots = CreateEmptySlots();
            public readonly Dictionary<EquipmentSlot, EquipmentItem> Equipment = new();
            public int Gold;

            public InventoryState Clone()
            {
                var clone = new InventoryState { Gold = Gold };
                Array.Copy(Slots, clone.Slots, SlotCount);
                foreach (var pair in Equipment) clone.Equipment[pair.Key] = pair.Value;
                return clone;
            }

            public void CopyFrom(InventoryState source)
            {
                Array.Copy(source.Slots, Slots, SlotCount);
                Equipment.Clear();
                foreach (var pair in source.Equipment) Equipment[pair.Key] = pair.Value;
                Gold = source.Gold;
            }

            private static InventorySlot[] CreateEmptySlots()
            {
                var slots = new InventorySlot[SlotCount];
                Array.Fill(slots, InventorySlot.Empty);
                return slots;
            }
        }

        private readonly record struct EquipmentItem(string ItemId, Guid StackId);
        private readonly record struct InventorySlot(string ItemId, int Count, Guid StackId)
        {
            public static readonly InventorySlot Empty = new(string.Empty, 0, Guid.Empty);
        }
    }
}
