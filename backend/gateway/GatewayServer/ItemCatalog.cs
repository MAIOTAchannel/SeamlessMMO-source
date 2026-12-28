using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace GatewayServer
{
    /// <summary>アイテムの分類。</summary>
    internal enum ItemCategory
    {
        /// <summary>使用すると消費される。</summary>
        Consumable = 0,

        /// <summary>装備スロットへ装備できる。</summary>
        Equipment = 1,

        /// <summary>使用不可。素材扱い。</summary>
        Material = 2,
    }

    /// <summary>装備スロットの種別。</summary>
    internal enum EquipmentSlot
    {
        Weapon = 0,
        Head = 1,
        Body = 2,
    }

    /// <summary>アイテム 1 種の静的定義。</summary>
    internal sealed class ItemDefinition
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required ItemCategory Category { get; init; }

        /// <summary>永続 stack が参照する不変の定義版。</summary>
        public required int DefinitionVersion { get; init; }

        /// <summary>取引へ提示できるか。通常の売買可否とは別の契約。</summary>
        public required bool Tradable { get; init; }

        /// <summary><see cref="Category"/> が <see cref="ItemCategory.Equipment"/> のときのみ有効。</summary>
        public EquipmentSlot? EquipSlot { get; init; }

        public required int MaxStack { get; init; }
        /// <summary>ショップから購入できるかどうか。素材や進行報酬は明示的に除外する。</summary>
        public bool CanPurchase { get; init; } = true;
        /// <summary>body 装備から導出する固定防御値。未指定の既存装備は 0。</summary>
        public int FlatDefense { get; init; }
        public int BuyPrice { get; init; }
        public int SellPrice { get; init; }
    }

    /// <summary>アイテムを初期所持数つきで指定する定義。</summary>
    internal readonly record struct StartingItem(string ItemId, int Count);
    internal readonly record struct RecipeIngredient(string ItemId, int Count);
    internal sealed class RecipeDefinition
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required IReadOnlyList<RecipeIngredient> Ingredients { get; init; }
        public required string ResultItemId { get; init; }
        public required int ResultCount { get; init; }
    }

    /// <summary>
    /// 全アイテム定義の集合。Gateway だけが保持する。
    /// 仕様は docs/item-inventory-system-spec.md 第 4 章に対応する。
    /// </summary>
    internal sealed class ItemCatalog
    {
        /// <summary>カタログの既定ファイル名。環境変数 ITEM_CATALOG_PATH で上書きできる。</summary>
        public const string DefaultFileName = "items.json";

        private readonly Dictionary<string, ItemDefinition> _byId;

        private ItemCatalog(
            int catalogVersion,
            int startingGold,
            IReadOnlyList<StartingItem> startingItems,
            IReadOnlyList<ItemDefinition> items,
            IReadOnlyList<RecipeDefinition> recipes)
        {
            CatalogVersion = catalogVersion;
            StartingGold = startingGold;
            StartingItems = startingItems;
            Items = items;
            Recipes = recipes;
            _byId = items.ToDictionary(item => item.Id, StringComparer.Ordinal);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Text(string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); Number(bytes.Length); hash.AppendData(bytes); }
            void Number(long value) { byte[] bytes = new byte[8]; System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, value); hash.AppendData(bytes); }
            Text("item-catalog-v1"); Number(catalogVersion); Number(startingGold); Number(startingItems.Count);
            foreach (StartingItem item in startingItems) { Text(item.ItemId); Number(item.Count); }
            Number(items.Count); foreach (ItemDefinition item in items.OrderBy(x => x.Id, StringComparer.Ordinal)) { Text(item.Id); Text(item.Name); Number((int)item.Category); Number(item.DefinitionVersion); Text(item.EquipSlot?.ToString() ?? ""); Number(item.MaxStack); Number(item.BuyPrice); Number(item.SellPrice); Number(item.Tradable ? 1 : 0); }
            Number(recipes.Count); foreach (RecipeDefinition recipe in recipes.OrderBy(x => x.Id, StringComparer.Ordinal)) { Text(recipe.Id); Text(recipe.Name); Text(recipe.ResultItemId); Number(recipe.ResultCount); Number(recipe.Ingredients.Count); foreach (RecipeIngredient ingredient in recipe.Ingredients.OrderBy(x => x.ItemId, StringComparer.Ordinal).ThenBy(x => x.Count)) { Text(ingredient.ItemId); Number(ingredient.Count); } }
            Fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        }

        /// <summary>初回アクセス時に付与する所持金。</summary>
        public int StartingGold { get; }
        public int CatalogVersion { get; }

        /// <summary>初回アクセス時に付与するアイテム。</summary>
        public IReadOnlyList<StartingItem> StartingItems { get; }

        /// <summary>定義済みアイテムの一覧（カタログ記載順）。</summary>
        public IReadOnlyList<ItemDefinition> Items { get; }
        public IReadOnlyList<RecipeDefinition> Recipes { get; }

        public string Fingerprint { get; }

        /// <summary>空のカタログ。読み込みに失敗したときのフォールバックとして使う。</summary>
        public static ItemCatalog Empty { get; } = new(0, 0, Array.Empty<StartingItem>(), Array.Empty<ItemDefinition>(), Array.Empty<RecipeDefinition>());

        /// <summary>
        /// アイテム ID から定義を引きます。
        /// </summary>
        /// <param name="itemId">アイテム ID。</param>
        /// <param name="definition">見つかった定義。</param>
        /// <returns>見つかった場合は <c>true</c>。</returns>
        public bool TryGet(string itemId, out ItemDefinition definition)
            => _byId.TryGetValue(itemId ?? string.Empty, out definition!);

        public bool TryGetRecipe(string recipeId, out RecipeDefinition definition)
        {
            RecipeDefinition? recipe = Recipes.FirstOrDefault(value => string.Equals(value.Id, recipeId, StringComparison.Ordinal));
            if (recipe != null)
            {
                definition = recipe;
                return true;
            }

            definition = null!;
            return false;
        }

        /// <summary>
        /// JSON 文字列からカタログを構築します。1 件でも不正な定義があればエラーとして扱い、
        /// 部分的に壊れたカタログで起動しないようにします。
        /// </summary>
        /// <param name="json">カタログの JSON。</param>
        /// <param name="catalog">構築したカタログ。失敗時は <see cref="Empty"/>。</param>
        /// <param name="error">失敗理由。成功時は空文字。</param>
        /// <returns>構築に成功した場合は <c>true</c>。</returns>
        public static bool TryParse(string json, out ItemCatalog catalog, out string error)
        {
            catalog = Empty;
            error = string.Empty;

            CatalogDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<CatalogDto>(json, SerializerOptions);
            }
            catch (JsonException ex)
            {
                error = $"JSON の解析に失敗しました: {ex.Message}";
                return false;
            }

            if (dto?.Items == null)
            {
                error = "items 配列がありません。";
                return false;
            }

            var items = new List<ItemDefinition>(dto.Items.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (ItemDto itemDto in dto.Items)
            {
                if (string.IsNullOrWhiteSpace(itemDto.Id))
                {
                    error = "id が空のアイテムがあります。";
                    return false;
                }

                if (!seenIds.Add(itemDto.Id))
                {
                    error = $"アイテム ID が重複しています: {itemDto.Id}";
                    return false;
                }

                if (!TryParseCategory(itemDto.Category, out ItemCategory category))
                {
                    error = $"未知の分類です: {itemDto.Id} / {itemDto.Category}";
                    return false;
                }

                EquipmentSlot? equipSlot = null;
                if (category == ItemCategory.Equipment)
                {
                    if (!TryParseEquipSlot(itemDto.EquipSlot, out EquipmentSlot parsedSlot))
                    {
                        error = $"equipment には有効な equipSlot が必要です: {itemDto.Id} / {itemDto.EquipSlot}";
                        return false;
                    }

                    equipSlot = parsedSlot;
                }
                else if (!string.IsNullOrWhiteSpace(itemDto.EquipSlot))
                {
                    error = $"equipment 以外に equipSlot は指定できません: {itemDto.Id}";
                    return false;
                }

                if (itemDto.MaxStack <= 0)
                {
                    error = $"maxStack が 0 以下のアイテムがあります: {itemDto.Id}";
                    return false;
                }

                if (itemDto.DefinitionVersion is not null and <= 0)
                {
                    error = $"definitionVersion が 1 以上ではありません: {itemDto.Id}";
                    return false;
                }

                // 装備の入れ替え（InventoryService.Equip）は「1 個取り除いて 1 個戻す」前提のため、
                // 装備品は必ず maxStack=1 でなければならない。
                if (category == ItemCategory.Equipment && itemDto.MaxStack != 1)
                {
                    error = $"equipment の maxStack は 1 でなければなりません: {itemDto.Id}";
                    return false;
                }

                // 冒険導線の旅人の胴当ては指定レシピからだけ入手させる。
                if (string.Equals(itemDto.Id, "armor_trail", StringComparison.Ordinal) &&
                    (category != ItemCategory.Equipment || equipSlot != EquipmentSlot.Body))
                {
                    error = "armor_trail は body 装備でなければなりません。";
                    return false;
                }

                items.Add(new ItemDefinition
                {
                    Id = itemDto.Id,
                    Name = string.IsNullOrWhiteSpace(itemDto.Name) ? itemDto.Id : itemDto.Name,
                    Category = category,
                    EquipSlot = equipSlot,
                    // 既存保存を読む parser 互換は保つ。出荷 catalog は全定義を明示し、
                    // Progress の起動時にはその fingerprint を固定する。
                    DefinitionVersion = itemDto.DefinitionVersion ?? 1,
                    Tradable = itemDto.Tradable ?? false,
                    MaxStack = itemDto.MaxStack,
                    CanPurchase = itemDto.CanPurchase,
                    FlatDefense = Math.Max(0, itemDto.FlatDefense),
                    BuyPrice = Math.Max(0, itemDto.BuyPrice),
                    SellPrice = Math.Max(0, itemDto.SellPrice),
                });
            }

            var startingItems = new List<StartingItem>((dto.StartingItems ?? new List<StartingItemDto>()).Count);
            foreach (StartingItemDto startingDto in dto.StartingItems ?? new List<StartingItemDto>())
            {
                if (string.IsNullOrWhiteSpace(startingDto.ItemId) || !seenIds.Contains(startingDto.ItemId))
                {
                    error = $"startingItems が未知のアイテムを参照しています: {startingDto.ItemId}";
                    return false;
                }

                if (startingDto.Count <= 0)
                {
                    error = $"startingItems の count が 0 以下です: {startingDto.ItemId}";
                    return false;
                }

                startingItems.Add(new StartingItem(startingDto.ItemId, startingDto.Count));
            }

            var recipes = new List<RecipeDefinition>();
            var seenRecipeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (RecipeDto recipeDto in dto.Recipes ?? new List<RecipeDto>())
            {
                if (string.IsNullOrWhiteSpace(recipeDto.Id) || !seenRecipeIds.Add(recipeDto.Id)) { error = "recipe の id が空または重複しています。"; return false; }
                if (string.IsNullOrWhiteSpace(recipeDto.ResultItemId) || !seenIds.Contains(recipeDto.ResultItemId) || recipeDto.ResultCount <= 0) { error = $"recipe の結果が不正です: {recipeDto.Id}"; return false; }
                if (recipeDto.Ingredients == null || recipeDto.Ingredients.Count == 0) { error = $"recipe に素材がありません: {recipeDto.Id}"; return false; }
                var ingredients = new List<RecipeIngredient>();
                foreach (RecipeIngredientDto ingredient in recipeDto.Ingredients)
                {
                    if (string.IsNullOrWhiteSpace(ingredient.ItemId) || !seenIds.Contains(ingredient.ItemId) || ingredient.Count <= 0) { error = $"recipe の素材が不正です: {recipeDto.Id}"; return false; }
                    ingredients.Add(new RecipeIngredient(ingredient.ItemId, ingredient.Count));
                }
                recipes.Add(new RecipeDefinition { Id = recipeDto.Id, Name = string.IsNullOrWhiteSpace(recipeDto.Name) ? recipeDto.Id : recipeDto.Name, Ingredients = ingredients, ResultItemId = recipeDto.ResultItemId, ResultCount = recipeDto.ResultCount });
            }
            if (dto.CatalogVersion is not null and <= 0) { error = "catalogVersion が 1 以上ではありません。"; return false; }
            catalog = new ItemCatalog(dto.CatalogVersion ?? 1, Math.Max(0, dto.StartingGold), startingItems, items, recipes);
            return true;
        }

        /// <summary>
        /// ファイルからカタログを読み込みます。ファイルが無い場合も失敗として扱いますが、
        /// 呼び出し側はインベントリ機能だけを無効化し、Gateway 全体は起動を続けます。
        /// </summary>
        /// <param name="path">カタログファイルのパス。</param>
        /// <param name="catalog">構築したカタログ。失敗時は <see cref="Empty"/>。</param>
        /// <param name="error">失敗理由。成功時は空文字。</param>
        /// <returns>読み込みに成功した場合は <c>true</c>。</returns>
        public static bool TryLoad(string path, out ItemCatalog catalog, out string error)
        {
            catalog = Empty;

            if (!File.Exists(path))
            {
                error = $"カタログが見つかりません: {path}";
                return false;
            }

            string json;
            try
            {
                json = File.ReadAllText(path);
            }
            catch (IOException ex)
            {
                error = $"カタログを読めません: {ex.Message}";
                return false;
            }

            return TryParse(json, out catalog, out error);
        }

        private static bool TryParseCategory(string? category, out ItemCategory parsed)
            => Enum.TryParse(category, ignoreCase: true, out parsed);

        private static bool TryParseEquipSlot(string? slot, out EquipmentSlot parsed)
            => Enum.TryParse(slot, ignoreCase: true, out parsed);

        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private sealed class CatalogDto
        {
            [JsonPropertyName("catalogVersion")]
            public int? CatalogVersion { get; set; }
            [JsonPropertyName("startingGold")]
            public int StartingGold { get; set; }

            [JsonPropertyName("startingItems")]
            public List<StartingItemDto>? StartingItems { get; set; }

            [JsonPropertyName("items")]
            public List<ItemDto>? Items { get; set; }
            [JsonPropertyName("recipes")]
            public List<RecipeDto>? Recipes { get; set; }
        }

        private sealed class StartingItemDto
        {
            public string? ItemId { get; set; }
            public int Count { get; set; }
        }

        private sealed class ItemDto
        {
            public string? Id { get; set; }
            public string? Name { get; set; }
            public string? Category { get; set; }
            public string? EquipSlot { get; set; }
            public int MaxStack { get; set; }
            public int? DefinitionVersion { get; set; }
            public bool? Tradable { get; set; }
            public bool CanPurchase { get; set; } = true;
            public int FlatDefense { get; set; }
            public int BuyPrice { get; set; }
            public int SellPrice { get; set; }
        }
        private sealed class RecipeDto { public string? Id { get; set; } public string? Name { get; set; } public List<RecipeIngredientDto>? Ingredients { get; set; } public string? ResultItemId { get; set; } public int ResultCount { get; set; } }
        private sealed class RecipeIngredientDto { public string? ItemId { get; set; } public int Count { get; set; } }
    }
}
