# クエストシステム仕様

最終確認: 2026-12-04（develop 6876b29f）

> ガントチャート 45 番「クエストシステムの定義」の成果物。
> 46〜49 番（フロント / バックエンド / 検証用クエスト / 検証）の実装は本書を正とする。
>
> 最終更新: 2026-08-02

---

## 1. 目的とスコープ

- **ゴール**: プレイヤーが「受注 → 進行 → 達成 → 報酬受取」を一巡できる最小のクエストシステムを、
  **ゾーンを跨いでも破綻しない**形で用意する。
- **前提（45 番着手時点）**:
  - `QuestPackets.cs` は自動生成の空クラスのみで、実装は一切ない。
  - エネミーの撃破はサーバー権威で成立している（ガント 34〜40 番、docs/enemy-system-spec.md）。
  - Gateway はセッションの現在ゾーン（`GatewaySession.CurrentZoneId` / `CurrentZoneName`）を常に把握している。
- **スコープ**: NPC対話と prerequisiteQuestId による前提クエストを扱う。任意アイテム報酬と日次リセットは（未確認: 通常報酬処理の全拡張を検査していない）。

### 対象ガント番号

| 番号 | タスク | 本書の対応章 |
|------|--------|--------------|
| 45 | クエストシステムの定義 | 本書全体 |
| 46 | クエストシステムのフロントの実装 | 6 章 |
| 47 | クエストシステムのバックエンドの実装 | 4 / 5 章 |
| 48 | 検証用クエストの追加 | 7 章 |
| 49 | クエストの検証 | 8 章 |

---

## 2. 配置の判断: なぜ Gateway に置くのか

クエスト進行は**プレイヤーに紐づく状態**で、ゾーンを跨いでも連続していなければならない。
候補は 3 つあった。

| 置き場所 | 利点 | 欠点 | 判断 |
|---------|------|------|------|
| ゾーンサーバー | 撃破イベントが手元にある | ゾーン移動のたびに引き継ぎが必要。境界で二重計上や取りこぼしが起きる | ✗ |
| **Gateway** | セッションの生存期間＝接続の生存期間。ゾーン移動で切れない。現在ゾーンも把握済み | Gateway が複数ある構成では Gateway をまたげない | **✓ 採用** |
| AuthServer | SQLite があり永続化が自然 | 進行イベントのたびに gRPC 往復が必要。プロトタイプには重い | 認証を担当、現行進行はProgressへ分離 |

**決定**: 進行状態は C++ Progress が保存し、Gateway が要求と配信を仲介する。ゾーンは「何が起きたか」だけを報告し、判定はしない。

```
[Zone] エネミー撃破
   │  QuestKillEventPacket { SessionId, EnemyId }（制御チャンネル）
   ▼
[Progress] normal_quest_event … 受注中クエストの目的に照合して進行を加算
   │  QuestStatePacket / QuestObjectiveStatePacket（制御チャンネル）
   ▼
[Client] ClientQuestSystem … 受信した値をそのまま保持し、FrostQuestHudPresenter が表示
```

- **クライアントは進行を自前で数えない**。表示するのはサーバーが配信した値だけ。
- **ゾーンは目的を知らない**。エネミーの種別 ID を報告するだけなので、クエストを追加しても
  ゾーンサーバーの変更は不要。

---

## 3. 用語と状態遷移

| 用語 | 意味 |
|------|------|
| **クエスト定義** | 目的と報酬の静的データ。Progress と配信側が JSON カタログを照合する。 |
| **目的（Objective）** | 1 クエストに 1 つ以上。種別・対象・必要数を持つ。 |
| **進行（Progress）** | プレイヤーごと・目的ごとの現在数。 |
| **カタログ** | 全クエスト定義の集合。Progressと配信側で整合させる。 |

```
                受注                 全目的達成              報酬受取
  ┌───────────┐ ────> ┌──────────┐ ────────> ┌───────────┐ ────> ┌──────────┐
  │ Available │       │ Active   │           │ Completed │       │ Claimed  │
  └───────────┘ <──── └──────────┘           └───────────┘       └──────────┘
                放棄
```

| 状態 | 値 | 意味 |
|------|----|------|
| `Available` | 0 | 受注可能。カタログにあり、まだ受けていない。 |
| `Active` | 1 | 受注中。進行が加算される。 |
| `Completed` | 2 | 全目的達成。報酬未受取。 |
| `Claimed` | 3 | 報酬受取済み。再受注はしない（本仕様では繰り返し不可）。 |

- 同時受注数の上限は `maxActiveQuests`（既定 5）。超える受注要求は拒否する。
- `Active` でない目的には進行を加算しない（受注前の撃破は数えない）。
- 放棄すると進行は 0 に戻る。

---

## 4. 目的の種別

討伐・到達に加え、採集・クラフト・装備の目的を扱う。
どちらも **Gateway がすでに観測できる事象**である点が選定理由。

| 種別 | `kind` | 対象 (`targetId`) | 進行の契機 |
|------|--------|------------------|-----------|
| 討伐 | `kill` | `EnemyDefinition.EnemyId`（例 `enemy01`） | ゾーンからの `QuestKillEventPacket` |
| 採集 | `gather` | 素材ID | Gather成功 |
| クラフト | `craft` | レシピID | Craft成功 |
| 装備 | `equip` | アイテムID | Equip成功 |
| 到達 | `visitZone` | ゾーン名（例 `Zone_2`） | Gateway が転送をコミットした時点の `CurrentZoneName` |

- `visitZone` は必要数 1 固定として扱う（到達したかどうかの 2 値）。
- 討伐の帰属は**とどめを刺したエンティティ**。投射物の場合は発射者の entityId を使う
  （`ProjectileMovement` が発射者を保持しているため、既存実装のままで成立する）。
- ゾーンをまたいで撃破しても、報告先は常に同じ Gateway なので取りこぼさない。

---

## 5. カタログとバックエンド

### 5.1 カタログ

Progress が PROGRESS_QUEST_CATALOG_PATH（既定 quests.json）で読む。原本は backend/gateway/GatewayServer/quests.json。下は形式例。カタログエラーを無視して進行を正常保存しない。

```json
{
  "maxActiveQuests": 5,
  "quests": [
    {
      "id": "q_slime_hunt",
      "title": "スライム退治",
      "summary": "検証エリアのスライムを 5 体倒す。",
      "objectives": [
        { "kind": "kill", "targetId": "enemy01", "requiredCount": 5, "description": "スライムを倒す" }
      ],
      "rewardExperience": 100
    }
  ]
}
```

### 5.2 進行の保持

- キーは **UserId**（SessionId ではない）。同じアカウントで再接続しても進行が続く。
- C++ Progress の PostgreSQL に保存し、Gateway は取得した確定スナップショットを保持・配信する。
  **プロセス再起動後もセッション確立時に復元される**（詳細は docs/progress-persistence-spec.md）。
- セッション確立（`SessionAcceptedPacket` 送出）直後に、そのユーザーの全クエスト状態を配信する。

### 5.3 報酬

報酬は rewardExperience を実際の成長へ加算し、受取累計も更新する。ClaimQuestRewardはQuestとStatusを同一トランザクションで保存する。任意アイテム報酬はこの処理では付与しない。

---

## 6. フロント（46 番）

- **UI は Frost の UI Toolkit とコードで構築する**。旧Canvas未導入を前提にせず、
  シーンを手編集しない既存規約（`ThirdPersonCamera` や各種 Director の自己ブートストラップ）に合わせる。
- `ClientQuestSystem`: パケットを受信して**サーバーが送ってきた値をそのまま保持**する。判定はしない。
- `FrostQuestHudPresenter`: 画面左上に受注中クエストと目的の進行（`3/5` 形式）を並べる。
  受注可能・達成済みも状態つきで表示する。
- 操作（プロトタイプ用の最小キーバインド）:

| キー | 動作 |
|------|------|
| `J` | クエストログの表示 / 非表示 |
| 統合メニューのクエスト | F / Enterで主操作。NPC対話が必要な場合はNPCで操作 |
| `X`（クエストページ） | Active かつ CanAbandon の対象を放棄 |

- クライアントは要求を送るだけで、成否は必ずサーバーからの状態配信で確定させる（楽観更新はしない）。

---

## 7. 検証用クエスト（48 番）

以下は元の検証シナリオとして保持する。現在の配布全件を表すものではない。シーンと敵配置の全一致は（未確認: 実機を起動していない）。

検証エリア（docs/enemy-system-spec.md 10.3）とエネミー 3 種を前提に、
**この作品の中核であるシームレスなゾーン移動を必ず 1 度通る**構成にする。

| ID | タイトル | 目的 | 狙い |
|----|---------|------|------|
| `q_slime_hunt` | スライム退治 | `enemy01` を 5 体 | 基本の討伐と進行表示 |
| `q_archer_hunt` | 弓兵の掃討 | `enemy02` を 3 体 | 遠距離敵との戦闘 |
| `q_border_patrol` | 国境巡回 | `Zone_2` へ到達 ＋ `enemy03` を 1 体 | **ゾーン跨ぎ**と複数目的の同時進行 |

---

## 8. 検証項目（49 番）

自動テスト（EditMode / backend 単体）で固定するもの:

1. 未受注の討伐では増えない。採集・クラフト・装備のチュートリアルは受注時の既存資産反映も検査する。
2. 討伐の進行が必要数で頭打ちになり、超過しない。
3. 全目的達成で `Active` → `Completed` へ遷移する。
4. 放棄すると進行が 0 に戻り、再受注できる。
5. 同時受注数の上限を超える受注は拒否される。
6. `visitZone` がゾーン転送のコミットで達成される。
7. 受取済みクエストは再受注できない。
8. パケットが往復変換で欠落しない。

比較元C#・クライアント側に残る自動テスト（本更新では未実行。C++本番経路の実行証拠とは区別する）:

| 対象 | 置き場所 | 実行方法 |
|------|---------|---------|
| 進行ルール（上記 1〜7） | `backend/gateway/GatewayServer.Tests/QuestServiceTests.cs` | `dotnet test backend/gateway/GatewayServer.Tests` |
| 配布カタログの整合 | `backend/gateway/GatewayServer.Tests/QuestCatalogFileTests.cs` | 同上 |
| クライアント状態とパケット往復（8） | `unity/Assets/Tests/EditMode/ClientQuestSystemTests.cs` | Unity EditMode |

カタログ整合テストは、`quests.json` の `targetId` がエネミー定義の `enemyId`
（`enemy01`〜`enemy03`）とゾーン名（`Zone_Default` / `Zone_2`）から外れていないかを検査する。
ここがずれても実行時は「進行しないだけ」で例外も出ないため、静かな失敗を自動で捕まえる目的がある。

### 実機での確認手順（本セッションでは未実施）

1. PostgreSQL・Redis・Auth・Progress の前提を整え、ZoneManager → Gateway → ゾーン 2 台（`Zone_Default` / `Zone_2`）→ クライアントの順に起動する。
2. 統合メニューのクエストページを開き、配布済みクエスト一覧を確認する。Jは追跡HUDのみ。
3. クエストページまたは依頼人NPCで `q_slime_hunt` を受注し、スライムを 1 体倒すたびに `n/5` が増えることを確認する。
4. クエストページのXで放棄し、進行が `0/5` に戻ることを確認する。
5. `q_border_patrol` を受注し、境界を越える。**移動中に画面が止まらないこと**と、
   到達目的が達成に変わることを確認する。
6. Zone_2 でガーディアンを倒し、達成 → `報酬を受け取る` → 累計 EXP が増えることを確認する。
7. クライアントを再接続し、進行が保持されていることを確認する（同一 Gateway プロセス内）。

確認すべき退行:

- ゾーンを跨いだ直後に討伐が二重計上されないこと（境界付近で撃破して確認する）。
- 受注していないクエストの対象を倒しても進行しないこと。
- Gateway を再起動しても受注状態と目的の進行が復元されること。

---

## 9. パケット一覧

以下の表は主要フィールドの抜粋。完全な現行定義は server-cpp/netpacket/generated/packets.hpp と Unity の定義を照合する。

すべて **制御チャンネル**・グローバル名前空間（`NetPacketProcessor` のハッシュが型の FullName 基準のため）。
Unity 側と `backend/gateway/GatewayServer/GatewayControlPackets.cs` の定義は**必ず同時に変更する**。

| パケット | 方向 | 定義場所（Unity 側） | 用途 |
|---------|------|--------------------|------|
| `QuestKillEventPacket` | Zone→GW | `_Server/Scripts/Packets/` | 撃破の報告（SessionId, EnemyId） |
| `QuestAcceptRequestPacket` | C→GW | `_Client/Scripts/` | 受注要求 |
| `QuestAbandonRequestPacket` | C→GW | `_Client/Scripts/` | 放棄要求 |
| `QuestClaimRequestPacket` | C→GW | `_Client/Scripts/` | 報酬受取要求 |
| `QuestStatePacket` | GW→C | `_Client/Scripts/` | 1 クエストの状態（Id, Status, Title, Summary, ObjectiveCount, RewardExperience） |
| `QuestObjectiveStatePacket` | GW→C | `_Client/Scripts/` | 1 目的の進行（QuestId, Index, Description, Progress, Required） |
| `QuestRewardGrantedPacket` | GW→C | `_Client/Scripts/` | 報酬確定の通知（QuestId, Experience, TotalExperience） |

**配列型は使わない**。目的は 1 件ずつ別パケットで送り、`ObjectiveCount` で件数を予告する。
LiteNetLib の自動シリアライズは基本型と文字列に限定して使い、互換性の事故を避ける。

---

## 10. 未決事項

- **永続化**: 対応済み（C++ Progress の PostgreSQL）（詳細は docs/progress-persistence-spec.md）。
- **複数 Gateway**: 共有Progress/PostgreSQLとconsumer所有者検査に対応。複数Gatewayでの実運用受入は未確認。
- **報酬**: 経験値カーブと接続済み。報酬受取は実成長を更新する。
- **クエストギバー NPC と受注 UI**: RequiresRequesterInteraction を表示・操作条件に用いる。実機の全NPC経路は未確認。


## 現行実装の補足と照合根拠（2026-12-04）

## 状態と責務

C++ Progress が進行・報酬を保存し、Gateway がクライアント用パケットへ投影する。クライアントは撃破数や報酬を独自に確定しない。保存・所有者・再送契約は [永続化仕様](progress-persistence-spec.md) を参照。

| 状態 | 値 | 意味 |
| --- | --- | --- |
| Available | 0 | 未受注 |
| Active | 1 | 受注中 |
| Completed | 2 | 全目的達成、報酬未受取 |
| Claimed | 3 | 報酬受取済み |

AcceptQuest は未受注と前提クエストの Claimed を検査し、Active 件数が maxActiveQuests（既定5）以上なら TooManyActive。AbandonQuest は Active だけを解除する。ClaimQuestReward は Completed のみ受理して Claimed にする。

## 目的と報酬

討伐・ゾーン到達に加え、採集・クラフト・装備の目的が現行コードにある。通常の進行イベントと資産操作で必要数まで加算する。

チュートリアルの素材・armor_trail・recipe_trail_armor は、受注時に既存の所持・装備から進行を初期化する処理がある。「受注前の行動は一切数えない」という旧説明は全目的には適用しない。

報酬経験値は実際の成長に接続する。受取済み経験値累計とレベル内経験値は別の値で、受取時に同じトランザクションで Quest / Status を更新する。上限超過は LimitReached。繰り返し受取を許可しない。

## カタログと配信

原本は backend/gateway/GatewayServer/quests.json。C++ Progress の PROGRESS_QUEST_CATALOG_PATH（既定 quests.json）で読む。Gateway の投影では QuestStatePacket / QuestObjectiveStatePacket 等へ変換する。旧 QUEST_CATALOG_PATH のみを保存側設定として案内しない。

受注可否・前提・依頼人との対話要否もクライアントの表示条件に用いる。クエストギバーは未実装という旧説明は現行に適用しない。クライアントの ClientQuestSystem は状態配信を保持し、操作要求を送る。

## 画面と検証

FrostFrostQuestHudPresenter は J で追跡表示を切り替える。旧HUDの1〜5受注・Shift放棄は現行トラッカーの操作ではない。管理は統合メニューの FrostQuestPage。詳細は [クエストジャーナル](quest-journal-spec.md)。

根拠:
- server-cpp/progress/src/normal_domain.hpp、normal_event.cpp、normal_mutation.cpp
- server-cpp/gateway/src/progress_projection.cpp
- unity/Assets/_Client/Scripts/System/ClientQuestSystem.cs
- unity/Assets/_Client/Scripts/FrostUI/Hud/FrostFrostQuestHudPresenter.cs
- unity/Assets/_Client/Scripts/FrostUI/Menu/FrostQuestPage.cs

旧文書の検証用3クエストだけを配布全件とは扱わない。全カタログの目的先と現在のシーン配置の一致は（未確認: シーンを起動して全件プレイしていない）。比較用ケースは server-cpp/progress/tests/compare/cases/normal-quest.json にあるが、本作業ではテスト未実行。

パケット照合先: server-cpp/netpacket/generated/packets.hpp と packet_catalog.inc。本文のC#テスト・型名は比較元として残す。未確認の実機手順は実施済みの証拠ではない。
