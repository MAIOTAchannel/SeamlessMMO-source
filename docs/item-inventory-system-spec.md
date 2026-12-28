# アイテム / インベントリ / 装備 / ショップ システム仕様

最終確認: 2026-12-04（develop 6876b29f）

> Item・Inventory・Status・Menu・Equipment・Skill・Shop・Guild・Quest管理画面のうち、
> 第1弾として実装する「Item/Inventory を、Equipment（装備）と Shop（売買）を含むフル構成」の成果物。
>
> 初版の最終更新: 2026-08-11（以下の現行確認と区別する）

---

## 1. 目的とスコープ

- **ゴール**: プレイヤーが「アイテムを所持する → 使う/装備する/捨てる → ショップで売買する」を
  ゾーンを跨いでも破綻しない形で一巡できる最小のインベントリシステムを用意する。
- **前提**: 以下は**着手前の記録**であり、現在のコードではない。
  - `InventoryPackets.cs`（当時 `_Shared/Scripts/Packets/`）は自動生成の空クラスのみで、実装は一切ない。
    実装は別ファイルへ書かれ、この空クラスは 2026-09-06 に削除済み。
  - `docs/quest-system-spec.md` が既にクエスト報酬を「アイテム報酬（インベントリ未実装）」としてスコープ外にしていた。
    本仕様の実装後もクエスト報酬とインベントリは接続しない（クエスト仕様の変更を伴わないようにするため）。
  - Status は現在実装済み。初期の未実装前提は解消している。
- **スコープ外**:
  - 装備品のステータス反映（現行のGateway投影式は装備補正を含まない）。
  - NPC ショップ・会話は現行画面に存在する。実機での全導線は未確認。
  - フィールドへのアイテムドロップ・拾得（敵撃破の直接付与は normal_event.cpp に実装済み）。
  - トレード（プレイヤー間取引）。「ショップ」は Gateway が持つ静的カタログとの売買のみを指す。

---

## 2. 配置の判断: なぜ Gateway に置くのか

インベントリ・装備・所持金は**プレイヤーに紐づく状態**で、ゾーンを跨いでも連続していなければならない。
判断基準は `docs/quest-system-spec.md` 第2章と同じで、同じ結論に至る。

| 置き場所 | 利点 | 欠点 | 判断 |
|---------|------|------|------|
| ゾーンサーバー | なし（インベントリはゾーンの事象に依存しない） | ゾーン移動のたびに引き継ぎが必要 | ✗ |
| **Progress + Gateway** | Progressの共有DBで保存、Gatewayがセッションと配信を担当 | consumer所有者と世代の照合が必要 | **✓ 現行** |
| AuthServer | 永続化が自然 | プロトタイプには重い | 認証を担当。現行の資産保存先ではない |

**決定**: 永続資産はProgressが持ち、Gatewayが要求と配信を仲介する。Zoneの撃破イベントも資産付与に接続する。

---

## 3. 用語とモデル

| 用語 | 意味 |
|------|------|
| **アイテム定義** | アイテム 1 種の静的データ（名前・分類・価格・`maxStack` 等）。Progress と配信側が JSON カタログを照合する。 |
| **インベントリスロット** | プレイヤーごと固定 24 枠。各枠は `(ItemId, Count)`。空枠は `ItemId = ""`。 |
| **装備スロット** | `Weapon` / `Head` / `Body` の 3 枠固定。装備するとインベントリスロットから取り除かれる。 |
| **所持金（Gold）** | プレイヤーごとの整数値。ショップ売買等の資産操作に使い、walletに保存する。 |

- アイテム分類（`category`）: `consumable`（消費）/ `equipment`（装備）/ `material`（素材、使用不可）。
- `equipment` のみ `equipSlot`（`weapon` / `head` / `body`）を持つ。
- スタック上限 `maxStack` を超えては積めない。積みきれない購入・入手は新しい空きスロットへ入れる。
  空きスロットも無ければ通常コマンドは SlotFull とし、部分変更を確定しない。

---

## 4. カタログとバックエンド

### 4.1 カタログ

Progress が PROGRESS_ITEM_CATALOG_PATH（既定 items.json）で読む。原本は backend/gateway/GatewayServer/items.json。下は形式例であり、現在の配布全件や初期資産は原本・DB初期化と照合する。

```json
{
  "startingGold": 100,
  "startingItems": [
    { "itemId": "potion_small", "count": 3 }
  ],
  "items": [
    {
      "id": "potion_small",
      "name": "小さな薬草",
      "category": "consumable",
      "maxStack": 10,
      "buyPrice": 10,
      "sellPrice": 3
    },
    {
      "id": "sword_basic",
      "name": "訓練用の剣",
      "category": "equipment",
      "equipSlot": "weapon",
      "maxStack": 1,
      "buyPrice": 50,
      "sellPrice": 15
    }
  ]
}
```

### 4.2 状態の保持

- キーは **UserId**（Quest と同じ理由。SessionId ではない）。
- C++ Progress の PostgreSQL に保存し、Gateway は取得した確定スナップショットを保持・配信する。
  **プロセス再起動後もセッション確立時に復元される**（詳細は docs/progress-persistence-spec.md）。
- ユーザーの初回アクセス時（インベントリが未作成のとき）に限り、`startingGold` / `startingItems` を付与する。
- セッション確立（`SessionAcceptedPacket` 送出）直後に、そのユーザーの全スロット・装備・所持金・
  ショップカタログを配信する。

### 4.3 操作と結果

C++ Progress の normal_domain.hpp / normal_mutation.cpp が以下に対応する通常コマンドを処理する。比較元C# InventoryService は残るが現行保存先ではない。旧戻り値の
すべて `InventoryCommandResult`（`Changed` / `UnknownItem` / `InvalidState` / `SlotFull` /
`NotEnoughGold` / `NotEnoughItems`）を返す。楽観更新はしない（Quest と同じ原則）。

- `Use(userId, slotIndex)` — `consumable` のみ 1 個消費する。現行 normal_domain.hpp のUseItemは消費を処理する。HP/MPへの実機効果は（未確認: 全使用経路を実行していない）。
- `Discard(userId, slotIndex, count)` — 指定数を破棄する。
- `Equip(userId, slotIndex)` — インベントリの装備品を対応する装備スロットへ移す。既に装備中なら、
  外した物をインベントリへ戻してから入れ替える（インベントリに空きが無ければ拒否）。
- `Unequip(userId, equipSlot)` — 装備をインベントリへ戻す（空きが無ければ拒否）。
- `Buy(userId, itemId, count)` — Gold を消費してインベントリへ加える（Gold 不足・スロット満杯は拒否）。
- `Sell(userId, slotIndex, count)` — インベントリから取り除き Gold を加える。

---

## 5. フロント

- **UI は Frost の UI Toolkit とコードで構築する**（FrostBagPageとUI Toolkitを参照）。
- `ClientInventorySystem`: パケットを受信して**サーバーが送ってきた値をそのまま保持**する。判定はしない。
- 統合メニューのバッグは、同一 `ItemId` の複数物理スロットを 1 行へ集約する。行には合計数、`maxStack`、使用中スタック数を表示し、空きスロットは表示しない。
- バッグの分類は「すべて / 消耗品 / 装備 / 素材」、並び替えは「名前 / 個数 / カテゴリ」。クリックは集約行の最小スロット番号へ主操作を送り、`Shift` + クリックは同スロットを 1 個破棄する。
- ショップおよび装備画面は、売却・装備の対象を特定できるよう従来どおり物理スロットを扱う。
- クライアントは要求を送るだけで、成否は必ずサーバーからの状態配信で確定させる。

---

## 6. パケット一覧

以下の表は主要フィールドの抜粋。完全な現行定義は server-cpp/netpacket/generated/packets.hpp と Unity の定義を照合する。

すべて **制御チャンネル**・グローバル名前空間。Unity 側（`_Client/Scripts/InventoryClientPackets.cs`）と
`backend/gateway/GatewayServer/GatewayControlPackets.cs` の定義は**必ず同時に変更する**。配列型は使わず、
明細は 1 件ずつ別パケットで送る。

| パケット | 方向 | 用途 |
|---------|------|------|
| `InventoryUseRequestPacket` | C→GW | 消費要求（SlotIndex） |
| `InventoryDiscardRequestPacket` | C→GW | 破棄要求（SlotIndex, Count） |
| `EquipmentEquipRequestPacket` | C→GW | 装備要求（SlotIndex） |
| `EquipmentUnequipRequestPacket` | C→GW | 装備解除要求（EquipSlot） |
| `ShopBuyRequestPacket` | C→GW | 購入要求（ItemId, Count） |
| `ShopSellRequestPacket` | C→GW | 売却要求（SlotIndex, Count） |
| `InventorySlotStatePacket` | GW→C | 1 スロットの状態（SlotIndex, ItemId, Count） |
| `EquipmentSlotStatePacket` | GW→C | 1 装備スロットの状態（EquipSlot, ItemId） |
| `CurrencyStatePacket` | GW→C | 所持金（Gold） |
| `ShopCatalogEntryPacket` | GW→C | カタログ 1 件（ItemId, Name, Category, EquipSlot, BuyPrice, SellPrice, MaxStack）。
セッション確立直後に全件配信 |

---

## 7. 検証項目

自動テスト（backend 単体 / Unity EditMode）で固定するもの:

1. スタック上限を超えて積めない。超過分は新しい空きスロットへ入る。
2. 空きスロットが無い購入・入手は失敗する。
3. `consumable` の使用でスロットの個数が 1 減り、0 になったら空きスロットへ戻る。
4. 装備すると対象アイテムがインベントリから消え、装備スロットへ入る。
5. 装備中に別の装備品を装備すると、外れた装備がインベントリへ戻る（空きが無ければ拒否）。
6. 装備解除でインベントリへ戻る（空きが無ければ拒否）。
7. 購入は Gold 不足で拒否され、Gold は変化しない。
8. 売却でスロットの個数が減り、Gold が `sellPrice × count` だけ増える。
9. 初回アクセス時のみ `startingGold` / `startingItems` が付与され、以降は付与されない。
10. パケットが往復変換で欠落しない（`ShopCatalogEntryPacket.MaxStack` を含む）。
11. バッグの集約表示は同一 ItemId の個数・使用スタック数を合算し、主操作対象に最小スロットを使う。

比較元C#・クライアント側に残る自動テスト（本更新では未実行。C++本番経路の実行証拠とは区別する）:

| 対象 | 置き場所 | 実行方法 |
|------|---------|---------|
| 上記 1〜9 | `backend/gateway/GatewayServer.Tests/InventoryServiceTests.cs` | `dotnet test backend/gateway/GatewayServer.Tests` |
| 配布カタログの整合 | `backend/gateway/GatewayServer.Tests/ItemCatalogFileTests.cs` | 同上 |
| クライアント状態とパケット往復（10） | `unity/Assets/Tests/EditMode/ClientInventorySystemTests.cs` | Unity EditMode |

### 実機での確認手順（本セッションでは未実施）

1. PostgreSQL・Redis・Auth・Progress の前提を整え、ZoneManager → Gateway → ゾーン → クライアントの順に起動する。
2. Frost統合メニューのバッグを開き、`potion_small` × 3 と Gold 100 が表示されることを確認する（初回起動時）。
3. ショップ画面を開き、`sword_basic` を購入して Gold が減ること、インベントリに追加されることを確認する。
4. バッグで `sword_basic` を選択して装備操作を行い、装備欄に表示されることを確認する。
5. 装備解除でインベントリへ戻ることを確認する。
6. ショップ画面の売却操作で売却し、Gold が増えることを確認する。
7. クライアントを再接続し、状態が保持されていること（同一 Gateway プロセス内）を確認する。

---

## 8. 未決事項

- **永続化**: 対応済み（C++ Progress の PostgreSQL）。カタログ整合が読取時に検査されるため、
  配布済みアイテムを items.json から外すときは移行を用意すること。
- **アイテム入手経路**: 購入・採集・クラフト・敵撃破に接続済み。クエスト報酬の任意アイテム付与は別途確認する。
- **装備のステータス反映**: 現行の戦闘全体での補正反映は（未確認: 実機未実施）。
- **NPC ショップ・トレード**: ショップ画面・別の取引APIが存在する。取引をBuy/Sellと混同しない。


## 現行実装の補足と照合根拠（2026-12-04）

## 所有状態と責務

通常ゲームの資産は C++ Progress と PostgreSQL が権威を持つ。Gateway は要求を通常コマンドにし、確定したスナップショットをクライアントに投影する。Status・インベントリ・NPC画面・敵ドロップが未実装だった着手前の記録は現行仕様として扱わない。

所持品は24スロット（0〜23）。各スタックに StackId、ItemId、DefinitionVersion、Quantity を保持する。装備は3枠。通貨は wallet に保存し、読み込み時は0〜1,000,000,000を検査する。

## 通常コマンド

| 操作 | 主な処理 |
| --- | --- |
| UseItem / DiscardItem | 所持スロットと個数の検査、消費・破棄 |
| Equip / Unequip | 所持品と装備を交換、空き不足は SlotFull |
| Buy / Sell | カタログ価格、購入可否、所持金・個数を検査 |
| Gather | 採集点から素材を付与、2秒の保存済みクールダウン |
| Craft | レシピ素材を検査・消費し成果物を付与 |

スタック追加は既存の同IDスタックを最大数まで埋め、空き枠を使う。変更はDBトランザクション内で確定し、失敗した部分変更を公開しない。採集・クラフト・装備は対応するクエスト目的にも接続する。StarterTown有効時は採集点と Active placement の所有ゾーン・セッション世代を照合する。

敵撃破イベントは Progress の normal_event.cpp で報酬・経験値・図鑑・ドロップを処理する。クエスト報酬受取は現行 normal_domain.hpp では経験値であり、任意のアイテム報酬まで実装済みとはしない。取引は別 API であり、ショップの Buy / Sell と混同しない。

## カタログとUI

原本は backend/gateway/GatewayServer/items.json。PROGRESS_ITEM_CATALOG_PATH（既定 items.json）で読み、CMake が原本を配布する。定義版とカタログの整合を検証する。

現行画面は FrostBagPage と FrostCharacterPage。装備枠のクリックは選択であり、クリックだけで自動装備・解除しない。旧キー一覧を現行UIの操作契約として残さない。売買・クラフトは各画面からサーバーへ要求し、結果は配信値で確定する。

## 根拠・検証範囲

- server-cpp/progress/src/normal_domain.hpp、normal_mutation.cpp、normal_event.cpp、normal_snapshot.cpp
- server-cpp/gateway/src/progress_projection.cpp
- unity/Assets/_Client/Scripts/FrostUI/Menu/FrostBagPage.cs、FrostCharacterPage.cs
- backend/gateway/GatewayServer/items.json

保存・再送は [永続化仕様](progress-persistence-spec.md) を参照。装備による全戦闘補正、アイテム使用のHP/MP効果の実機結果は（未確認: この更新では戦闘・UIを起動していない）。テスト未実行。

パケット照合先: server-cpp/netpacket/generated/packets.hpp と packet_catalog.inc。本文のC#テスト・型名は比較元として残す。未確認の実機手順は実施済みの証拠ではない。
