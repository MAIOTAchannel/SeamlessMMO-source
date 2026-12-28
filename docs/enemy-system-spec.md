# エネミーシステム仕様

最終確認: 2026-12-04（develop 6876b29f）

## 現行ランタイム

本番向け実装は C++ Zone。以下の対応コードを現行の根拠とする。

| 責務 | 現行コード（server-cpp/zone 以下） |
| --- | --- |
| 索敵・状態・Graph相当実行 | `include/seamless/zone/enemy_brain.hpp` |
| スポーン枠・補充 | `include/seamless/zone/enemy_spawner.hpp` |
| world packから配置を選択 | `include/seamless/zone/enemy_field.hpp` |
| HP・攻撃・被弾 | `include/seamless/zone/combat_system.hpp` |
| スキル | `include/seamless/zone/skill_combat.hpp` |
| Guardian固有挙動 | `include/seamless/zone/guardian_ai.hpp` |
| NPC生成とホスト接続 | `src/npc_director.cpp` |

Unity の EnemyDefinition / Graph / prefab は素材・移植元として残るが、C++プロセスが `BehaviorGraphAgent` を直接実行するわけではない。配置は world pack の layout asset の zoneIntId と origin から選択する。Graph実行子の優先順は死亡、落下復帰、帰還、攻撃、追跡、索敵、徘徊。

関連試験は `server-cpp/zone/tests/enemy_graph_test.cpp`、`enemy_combat_test.cpp`。本更新ではコード照合のみで、ビルド・実サーバー試験は未実施。

## Unity側のデータ定義・従来の検証仕様

以下はC#参照実装と検証エリアの仕様を維持する。現在の world pack・稼働シーンでの個体数、座標、数値と一致するかは未確認（理由: 配布済みpackと実行環境を本更新では取得していない）。C++の運用手順としてUnityサーバーの起動・自己ブートストラップを代用しない。

---

## 1. 目的とスコープ

- **ゴール**: 「1 体の徘徊する的」でしかない現在の敵を、**データ駆動で複数種類を定義できる
  サーバー権威エネミー**へ引き上げる。ゾーンを跨いでも破綻せず、プレイヤーと撃ち合える状態を作る。
- **現状（33 番着手時点）**: 以下は**着手前の記録**であり、現在のコードではない。
  ここに出てくる `EnemyAI.cs` は本仕様の実装で `EnemyBase` 系へ置き換わっており、いま探しても無い。
  - `EnemyAI`（当時 `unity/Assets/_Server/Scripts/Npc/EnemyAI.cs`）が徘徊 + 一定距離で矢を撃つ処理を直書きしている。
  - HP・被ダメージ・撃破・リスポーンは**未実装**。矢は当たっても何も起きず、寿命で消えるだけ。
  - 敵の生成は `NpcDirector` が `Entity/Enemy` を `enemyCount` 体まとめて撒くだけで、種類も配置も指定できない。
- **本書のスコープ**: エネミーの**データ定義・クラス構成・状態遷移・戦闘ルール・ネットワーク表現・
  スポーン方式**の確定。エネミーの見た目（モデル / アニメーション）とクライアント UI は対象外。

### 対象ガント番号

| 番号 | タスク | 本書の対応章 |
|------|--------|--------------|
| 33 | エネミーに関しての定義 | 本書全体 |
| 34 | エネミーの共通クラスを作成 | 4 / 5 / 6 / 7 章 |
| 35〜37 | エネミー 01〜03 を作成 | 8 章 |
| 38 | エネミースポナーの作成 | 9 章 |
| 39〜40 | 検証エリアの更新・スポナー配置 | 10 章 |

---

## 2. 用語

| 用語 | 意味 |
|------|------|
| **エネミー** | サーバーが権威を持つ敵対 NPC。プレイヤーを攻撃し、攻撃されて死ぬ。 |
| **定義（Definition）** | 1 種類のエネミーのパラメータ一式。`EnemyDefinition`（ScriptableObject）。 |
| **共通クラス** | 全エネミーが共有する状態遷移・移動・索敵・戦闘の土台。`EnemyBase`。 |
| **アンカー** | エネミーが徘徊・帰還の基準にする座標。スポーン地点。 |
| **リーシュ（leash）** | アンカーから離れすぎた追跡を打ち切って帰還させる仕組み。 |
| **陣営（Faction）** | 攻撃可否を決めるグループ。`Player` / `Enemy` の 2 値。 |
| **スポナー** | 指定した定義のエネミーを、指定した場所・数・間隔で沸かせる装置。 |

---

## 3. 設計方針（既存アーキテクチャとの接続）

エネミーは**既存の NPC 経路にそのまま乗る**。新しい同期経路は作らない。

```
[EnemySpawner] ──生成──> Addressables (Entity/EnemyNN)
      │
      ├─> NetworkEntityManager.SpawnEntityOnServer   … entityId 採番
      ├─> GatewayConnector.RegisterNpcEntity(id, key) … 興味管理へ登録（可視距離で自動 Spawn/Despawn）
      └─> NpcDirector.RegisterOwnedNpc(id, obj)       … MoveUpdatePacket の配信管理

[EnemyBase]（サーバーのみ稼働）
      └─> PlayerMovement.SetInput(...)  … 移動はプレイヤーと同じキネマティック制御を共有

[ZoneBoundaryTrigger] ──境界退出──> GatewayConnector.RequestNpcTransfer(...) ──Gateway──> 隣ゾーンで再生成
```

これに従うと以下が自動的に満たされる（新規実装が不要）。

- クライアントは `SpawnEntityPacket.EntityType`（= Addressables キー）でプレハブを引くため、
  **新しいエネミー種を足しても、クライアントのコード変更は不要**。
- 距離ティア間引き（`nearTierDivisor` など）と可視距離判定がそのまま効く。
- ゾーン跨ぎの転送・ゴースト表示が既存実装のまま動く。

**決定事項**

1. エネミーのシミュレーションは**サーバーのみ**。`EnemyBase` は `Server.Instance == null` のとき自身を無効化する
   （既存 `EnemyAI` / `ProjectileMovement` と同じ規約）。
2. 種類ごとの差は**まずデータ（`EnemyDefinition`）で表現**し、データで表せない挙動だけサブクラスにする。
3. HP・ダメージ判定はすべてサーバー権威。クライアントへは**結果のみ**をパケットで通知する。
4. エネミー種を増やす作業は「プレハブ + 定義アセット + Addressables エントリ」の 3 点追加で完結させる。

---

## 4. データ定義: `EnemyDefinition`

配置: `unity/Assets/_Shared/Scripts/Enemy/EnemyDefinition.cs`（ScriptableObject）
アセット: `unity/Assets/_Shared/Enemy/Definitions/EnemyNN.asset`

`_Shared` に置くのは、プレハブがサーバー / クライアント双方のビルドに含まれ、
参照切れを起こさないようにするため（実際に値を読むのはサーバーのみ）。

| フィールド | 型 | 既定 | 意味 |
|-----------|-----|------|------|
| `enemyId` | string | — | ログ・集計用の識別子（例: `enemy01`）。 |
| `displayName` | string | — | 表示名。 |
| `prefabKey` | string | — | Addressables キー（例: `Entity/Enemy01`）。転送・再生成の同一性の根拠。 |
| `maxHealth` | int | 30 | 最大 HP。 |
| `experienceReward` | int | 10 | 撃破したプレイヤーへ付与する経験値。 |
| `respawnDelaySec` | float | 15 | 撃破からスポナーが再配置するまでの秒数。 |
| `moveSpeed` | float | 2 | 徘徊速度（`PlayerMovement.moveSpeed` を上書き）。 |
| `chaseSpeedMultiplier` | float | 1.5 | 追跡時の速度倍率。 |
| `wanderRadius` | float | 6 | アンカーからの徘徊半径。 |
| `minRetargetIntervalSec` | float | 2 | 次の徘徊目標を選び直す最短秒数。 |
| `maxRetargetIntervalSec` | float | 5 | 同、最長秒数。 |
| `detectionRadius` | float | 12 | 索敵半径。この距離内のプレイヤーを標的にする。 |
| `deaggroRadius` | float | 18 | 標的がこの距離を超えたら追跡を打ち切る（`detectionRadius` より大きいこと）。 |
| `leashRadius` | float | 25 | アンカーからこの距離を超えたら強制帰還する。 |
| `attackKind` | enum | Melee | `Melee` / `Ranged`。 |
| `attackRange` | float | 2 | 攻撃可能距離。 |
| `attackCooldownSec` | float | 1.5 | 攻撃間隔。 |
| `attackWindupSec` | float | 0.4 | 攻撃判定が出るまでの溜め時間（回避余地）。 |
| `attackDamage` | int | 5 | 与ダメージ。`Ranged` では投射物へ引き継ぐ。 |
| `meleeHalfAngleDeg` | float | 60 | 近接攻撃の有効角度（正面からの片側角度）。 |
| `projectileKey` | string | `Entity/Arrow` | `Ranged` のときに撃つ投射物の Addressables キー。 |

**検証ルール**（`OnValidate` で自動補正し、逸脱はログ警告）

- `deaggroRadius >= detectionRadius`、`leashRadius >= deaggroRadius`
- `maxRetargetIntervalSec >= minRetargetIntervalSec`
- `attackKind == Ranged` のとき `projectileKey` が非空

---

## 5. クラス構成

```
_Shared/Scripts/Enemy/
    EnemyDefinition.cs        … ScriptableObject（4 章）
    EnemyAttackKind.cs        … enum { Melee, Ranged }
_Shared/Scripts/Combat/
    CombatFaction.cs          … enum { Neutral, Player, Enemy }
    CombatIdentity.cs         … このエンティティの陣営。攻撃可否判定の唯一の根拠。
    EntityHealth.cs           … HP 保持と被ダメージ。サーバー権威。クライアントは表示用に値だけ持つ。
_Shared/Enemy/Definitions/BehaviorGraphs/
    EnemyDefault_Behavior.asset … Unity Behavior authoring Graph と runtime Graph subasset
    Enemy01_Slime_Behavior.asset / Enemy02_Archer_Behavior.asset / Enemy03_Guardian_Behavior.asset
_Server/Scripts/Npc/
    EnemyBase.cs              … 共通クラス（34 番）。Unity Behavior の接続・移動・索敵・攻撃の骨格。
    Behavior/
        EnemyBlackboard.cs    … Agent ごとの公式 Blackboard accessor
        EnemyBehaviorNodes.cs … Reactive priority と各 Action / Condition
    MeleeEnemy.cs             … 近接攻撃の実装（35 / 37 番が使用）
    RangedEnemy.cs            … 投射物攻撃の実装（36 番が使用）
    EnemySpawner.cs           … スポナー（38 番）
    EnemyFieldDirector.cs     … レイアウトアセットからスポナーを組み立てる（40 番）
```

- `EnemyBase` は `abstract`。攻撃は `IEnemyAttackStrategy` と対応 subclass に委ね、索敵・状態遷移・移動・
  クールダウン・リーシュは Unity Behavior の独立 node と、Agent 個別の `EnemyBlackboard` が担う。
- 木の形と node の配線は `BehaviorAuthoringGraph`、実行用の参照は `EnemyDefinition.behaviorGraph` が持つ。
  Graph 未設定または必須 Blackboard 欠落時は明確なエラーを出してサーバー AI を停止する。共有 asset の
  Blackboard を実行中に書き換えず、`BehaviorGraphAgent` が生成する instance Blackboard を正本にする。
- 既存の `EnemyAI` は `EnemyBase` + `RangedEnemy` に置き換え、`Entity/Enemy` プレハブは
  後方互換のため残しつつ `RangedEnemy` へ差し替える。

---

## 6. 状態遷移

状態遷移の仕様は従来どおりであり、実行制御は Unity Behavior の `EnemyReactivePriorityComposite` による
Reactive Graph で行う。毎フレーム、`Dead` 安全停止 → 落下復帰 → `Return` → `Attack` →
`Chase` → `Wander` の索敵開始 → 徘徊、の順に評価する。状態を変更した Tick では、変更先状態の
処理を同じ Tick に続けない。`Return` の枝は索敵枝より優先されるため、帰還中の再索敵は起こらない。

### Unity Behavior 編集

各種別の Graph asset を Unity Behavior 標準 GUI で開き、`EnemyReactivePriorityComposite` 配下を
左から右へ優先順に配置する。`Self` は Graph owner の Blackboard 変数に link し、Play Mode 中は
標準 live debugger で Agent ごとの node と Blackboard 値を確認する。具体的な作成・複製・固有 node の
追加手順は [Enemy Behavior authoring](enemy-behavior-authoring.md) を参照する。

```
                 標的発見                    射程内
   ┌─────────┐ ─────────> ┌───────┐ ─────────> ┌────────┐
   │ Wander  │            │ Chase │            │ Attack │
   └─────────┘ <───────── └───────┘ <───────── └────────┘
        ^        見失う/リーシュ超過   射程外
        │
        │ 帰還完了          ┌────────┐   HP<=0    ┌──────┐
        └───────────────── │ Return │   ──────>  │ Dead │
                           └────────┘            └──────┘
                                 ^ リーシュ超過（どの状態からでも）
```

| 状態 | 動作 | 遷移条件 |
|------|------|----------|
| `Wander` | アンカー中心 `wanderRadius` 内の床がある地点へ低速移動。到達 or `min〜maxRetargetIntervalSec` 経過で再抽選。 | `detectionRadius` 内に敵対陣営 → `Chase` |
| `Chase` | 標的へ `moveSpeed * chaseSpeedMultiplier` で直進。 | 距離 <= `attackRange` → `Attack` / 距離 > `deaggroRadius` or 標的消滅 → `Return` / アンカー距離 > `leashRadius` → `Return` |
| `Attack` | 停止し `attackWindupSec` 溜めてから `ExecuteAttack`。以後 `attackCooldownSec` 待機。 | 距離 > `attackRange` → `Chase` / 標的消滅 → `Return` |
| `Return` | アンカーへ直進。帰還中は索敵しない（無限往復の防止）。 | アンカーまで `arrivalDistance` → `Wander` |
| `Dead` | 全入力停止・当たり判定無効。`EntityDiedPacket` 送信後、スポナーへ通知して自身を破棄。 | — |

- 索敵対象は `GatewayConnector.CopyAttackablePlayerEntityIdsTo` が返す集合（自ゾーンのアクティブプレイヤー +
  隣ゾーン権威のプレイヤーゴースト）に限定する。既存の実装をそのまま使う。
- 索敵の全走査は毎フレームではなく **0.25 秒間隔**（既存 `NoTargetRetryIntervalSec` の踏襲）。
- 落下復帰（`fallRecoveryY` 以下でアンカーへテレポート）は共通クラスへ引き継ぐ。

---

## 7. 戦闘ルール

### 7.1 陣営

`CombatIdentity.Faction` が異なる場合のみダメージが通る。`Neutral` は誰からも攻撃されない。
プレイヤープレハブ（`Entity/Player`）は `Player`、エネミープレハブは `Enemy` を持つ。

### 7.2 ダメージの適用

- **唯一の入口**は `EntityHealth.ApplyDamage(int amount, int attackerEntityId, CombatFaction attackerFaction)`。
- サーバーのみが呼ぶ。`amount <= 0`、同一陣営、既に `IsDead` の場合は無視する。
- HP が 0 以下になったら `IsDead = true` にし、`Died` イベントを発火する。二重発火はしない。

### 7.3 近接攻撃（`Melee`）

`attackWindupSec` 経過時点で、**攻撃者の現在位置から** 判定する。

1. 標的が `attackRange + 猶予 0.5m` 以内かつ、攻撃者の正面 `meleeHalfAngleDeg` 以内にいるか。
2. 満たせば `attackDamage` を適用。溜め中に離脱・回り込みされていれば空振り。

> **プレイヤーの通常攻撃との接続**:
> プレイヤーがエネミーに対して行う通常近接攻撃（`ServerCombatSystem.ApplyPlayerMeleeAttack`）も同様の扇状判定を行い、ダメージは固定値ではなくプレイヤーの権威ステータス `PlayerCombatState.BaseAttack`（および Berserk バフ倍率）を参照して計算・適用される。

### 7.4 遠距離攻撃（`Ranged`）

`ProjectileMovement` を拡張し、投射物に**発射者・陣営・ダメージ**を持たせる。

- 毎フレームの移動区間を `Physics.SphereCast`（半径 0.25m）で走査し、最初に当たった
  `EntityHealth` 持ちのエンティティへダメージを与えて即消滅する。
- 発射者自身・同一陣営・`Neutral` はすり抜ける。地形に当たった場合も消滅する。
- ゾーン跨ぎ転送時は、既存の残寿命に加えて**ダメージと陣営も引き継ぐ**（7.6）。

### 7.5 撃破とリスポーン

#### プレイヤーの撃破（暫定）

プレイヤーの死亡演出・ペナルティ・復帰地点の選択は 41 番以降で設計する。
それまでの間「HP 0 のまま固まる」状態を避けるため、最小限の暫定処理だけ入れてある。

- `GatewayConnector` が撃破を検知して `EntityDiedPacket` を配信する。
- `playerRespawnDelaySec`（既定 3 秒）後に `playerRespawnPosition`（既定 (0,1.5,0)）へ
  テレポートし、HP を全快させて `EntityHealthPacket` を配信する。

#### エネミーの撃破

1. `EntityHealth.Died` → `EnemyBase` が `Dead` へ遷移し `EntityDiedPacket` を配信。
2. `EnemyBase` は生成元スポナーへ `NotifyEnemyDied(entityId)` を通知。
3. スポナーが `respawnDelaySec` 後に同じ定義・同じスポナー範囲で 1 体を再配置する。
4. 死亡個体は興味管理・移動配信から登録解除し、`NetworkEntityManager.RemoveEntity` で破棄する。

### 7.6 ゾーン跨ぎ

`NpcTransferPacket` に以下を追加する（Unity 側 `_Server/Scripts/Packets/GatewayControlPackets.cs` と
backend 側 `backend/gateway/GatewayServer/GatewayControlPackets.cs` の**両方**を必ず同時に変更する）。

| 追加フィールド | 意味 |
|---------------|------|
| `CurrentHealth` | 転送時点の残 HP。`-1` は「未指定 = 最大値で開始」。 |
| `ProjectileDamage` | 投射物の与ダメージ。エネミーでは未使用。 |
| `ProjectileFaction` | 投射物の発射陣営。 |

- 転送先ではアンカーを**スポーン位置で採り直す**（既存挙動を踏襲）。境界跨ぎでの帰還先が
  転送元の座標になってしまうのを避けるため。
- 転送されたエネミーは**どのスポナーにも属さない**。撃破されてもリスポーンしない
  （転送元のスポナーは、境界退出時点で「撃破ではない離脱」として空き枠を戻す）。

---

## 8. ネットワークパケット

すべて `NetworkPackets.Combat` 名前空間、`_Shared/Scripts/Packets/CombatPackets.cs`。

| パケット | 方向 | 用途 | フィールド |
|---------|------|------|-----------|
| `AttackRequestPacket`（既存） | C→S | プレイヤーの攻撃要求 | `EntityId`, `DirX/Y/Z` |
| `EntityHealthPacket`（新規） | S→C | 可視化直後の現在値同期 | `EntityId`, `CurrentHealth`, `MaxHealth` |
| `EntityDamagedPacket`（新規） | S→C | 被弾演出とHPバー更新 | `EntityId`, `AttackerEntityId`, `Amount`, `RemainingHealth` |
| `EntityDiedPacket`（新規） | S→C | 撃破演出 | `EntityId`, `KillerEntityId` |

- 配信は既存の興味管理に合わせ、**その entityId が可視なセッションだけ**へターゲット送信する。
- `EntityHealthPacket` は「新規可視化時」と「HP が変化したとき」のみ。定期配信はしない。
- クライアント側は `ClientCombatSystem` が受信し、対象の `EntityHealth` へ反映する。
  HP バー等の表示は 41 番（全体の検証と調整）以降の扱いとする。

---

## 9. エネミー 01〜03 の定義（35〜37 番）

3 種は「距離の詰め方」と「硬さ」で役割を分ける。数値は検証開始時の初期値であり、41 番で調整する。

| | **エネミー01 / スライム** | **エネミー02 / アーチャー** | **エネミー03 / ガーディアン** |
|---|---|---|---|
| ガント番号 | 35 | 36 | 37 |
| Addressables キー | `Entity/Enemy01` | `Entity/Enemy02` | `Entity/Enemy03` |
| クラス | `MeleeEnemy` | `RangedEnemy` | `MeleeEnemy` |
| 役割 | 数で寄ってくる雑魚 | 距離を取って撃つ | 硬くて遅い壁 |
| `maxHealth` | 20 | 25 | 80 |
| `moveSpeed` | 2.5 | 2.0 | 1.4 |
| `chaseSpeedMultiplier` | 1.6 | 1.2 | 1.2 |
| `detectionRadius` | 10 | 16 | 12 |
| `deaggroRadius` | 16 | 22 | 18 |
| `leashRadius` | 22 | 28 | 24 |
| `attackKind` | Melee | Ranged | Melee |
| `attackRange` | 1.8 | 12 | 2.6 |
| `attackCooldownSec` | 1.2 | 2.0 | 2.5 |
| `attackWindupSec` | 0.25 | 0.6 | 0.9 |
| `attackDamage` | 4 | 6 | 14 |
| `respawnDelaySec` | 10 | 15 | 30 |
| 見た目（暫定） | 小さい緑カプセル | 細い青カプセル | 大きい赤カプセル |

上表のカプセルは従来検証用の見た目。現行には `unity/Assets/_Client/Art/EnemyCreatures/` のモデル・アニメーションと `unity/Assets/Editor/EnemyCreatures/StarterTownEnemyCreatureBuilder.cs` がある。全敵の配布済みprefabとの対応は未確認。

---

## 10. スポナーと配置（38〜40 番）

### 10.1 `EnemySpawner`（38 番）

サーバーシーンに置く、または `EnemyFieldDirector` が動的に生成するコンポーネント。

| フィールド | 意味 |
|-----------|------|
| `definition` | 沸かせる `EnemyDefinition`。 |
| `maxAlive` | 同時生存数。 |
| `spawnRadius` | スポナー位置を中心とした散布半径。 |
| `initialSpawnDelaySec` | 起動から最初の生成までの秒数。 |
| `spawnIntervalSec` | 空き枠が 2 体以上あるときの生成間隔。 |

- 生成地点は `spawnRadius` 内のランダム点を下向き Raycast で床検証して決める（`EnemyAI` の既存手法を流用）。
  床が見つからなければその回の生成を諦め、次の間隔で再試行する。
- 生存個体の `entityId` を保持し、撃破・ゾーン離脱・破棄で枠を返す。
- `maxAlive` に空きが出てから `respawnDelaySec` 経過後に補充する。

### 10.2 レイアウトによる配置（40 番）

シーンの手編集を避けるため、既存の「自己ブートストラップ」規約に合わせる。

- `EnemyFieldLayout`（ScriptableObject）に「ゾーン ID / ラベル / 座標 / 定義 / 同時生存数 / 半径」の一覧を持つ。
  実体は `Assets/_Shared/Resources/Enemy/EnemyFieldLayout.asset`。
- `EnemyFieldDirector` が `RuntimeInitializeOnLoadMethod` で起動し、
  自ゾーン（`GatewayConnector.ZoneIntId`）に該当する行だけ `EnemySpawner` を生成する。
- レイアウトが存在しない場合は、既存の `NpcDirector` の単純散布へフォールバックする（互換維持）。

配置済みのスポナー（両ゾーンにエネミー 3 種すべてを置き、境界付近にも 1 基ずつ置いて
ゾーン跨ぎの転送を検証できるようにしている）。

| ゾーン | ラベル | 座標 (x, z) | 定義 | 同時生存 | 半径 |
|--------|--------|-------------|------|---------|------|
| 1 | Z1_Slime_NW | (-15, 12) | Enemy01 | 4 | 7 |
| 1 | Z1_Slime_SE | (12, -14) | Enemy01 | 3 | 6 |
| 1 | Z1_Archer_SW | (-16, -14) | Enemy02 | 2 | 6 |
| 1 | Z1_Guardian_NE | (8, 14) | Enemy03 | 1 | 5 |
| 1 | Z1_Slime_Border | (13, 3) | Enemy01 | 2 | 6 |
| 2 | Z2_Slime_Border | (27, -4) | Enemy01 | 2 | 6 |
| 2 | Z2_Slime_N | (35, 12) | Enemy01 | 4 | 7 |
| 2 | Z2_Archer_S | (48, -12) | Enemy02 | 3 | 7 |
| 2 | Z2_Guardian_E | (56, 10) | Enemy03 | 2 | 6 |

### 10.3 検証エリアの拡大（39 番）

拡大前は 1 ゾーンあたり床 12.5m 四方で、エネミー 3 種 × 複数スポナーを置くには手狭だった。
正となる寸法は `VerificationAreaLayout`（`_Shared/Scripts/Enemy/`）に一元化し、
適用（エディタ拡張）と検証（EditMode テスト）が同じ値を参照する。

| 項目 | 拡大前 | 拡大後 |
|------|--------|--------|
| ゾーン 1 の床 | 中心 (0,0,0)・12.5m 四方 | 中心 (0,0,0)・**50m 四方**（Plane スケール 5） |
| ゾーン 2 の床 | 中心 (10,0,0)・12.5m 四方 | 中心 (40,0,0)・**50m 四方** |
| 床の重なり | x ∈ [3.75, 6.25] | **x ∈ [15, 25]** |
| ゾーン境界 | 中心 (5,1,0)・1×2×10 | 中心 **(20,2,0)**・**4×4×50** |
| プレイヤー初期位置 | (0, 1.5, 0) | 変更なし |

- サーバー側 2 シーン（`_Server/Scenes/TestScene.unity` / `Zone2.unity`）は適用済み。
- **クライアントシーンは自動適用しない**。地形（Terrain）への差し替え作業が進行中で、
  そちらの成果と衝突するため。必要になった時点で
  `SeamlessMMO/検証エリア/開いているシーンへレイアウトを適用` を手動実行するか、
  同じ寸法で地形を用意する。**クライアントの床がサーバーより狭いと、
  クライアント予測だけが床の無い場所を歩く**ので、拡大は必ず両側で揃える。
- 一致確認は `SeamlessMMO/検証エリア/サーバーシーンのレイアウトを検証` と
  `EnemyFieldLayoutTests` の両方で行える。

---

## 11. 受け入れ条件

34 番以降の完了判定に使う。

1. `EnemyDefinition` の値を変えるだけで、コード変更なしにエネミーの挙動が変わる。
2. エネミーがプレイヤーを索敵 → 追跡 → 攻撃 → 見失って帰還、の一巡を行う。
3. プレイヤーの矢がエネミーに当たると HP が減り、0 で撃破され、`respawnDelaySec` 後に補充される。
4. エネミーの攻撃でプレイヤーの HP が減る。
5. エネミーがゾーン境界を跨いでも HP を保ったまま転送先で活動を継続する。
6. エネミー 01〜03 が同一シーンに共存し、クライアントで別々のプレハブとして表示される。
7. EditMode テストが通る（状態遷移・ダメージ・陣営・スポナー枠管理・パケット往復）。

---

## 12. 未決事項

- HP表示の実機確認（未確認: 現行クライアントの表示を本更新では観察していない）。
- プレイヤーの死亡演出・ペナルティ・復帰地点（7.5 の暫定処理を置き換える）。
- エネミーのドロップ・経験値（クエストシステム 45 番以降と合わせて設計する）。
- エネミー同士の連携・群れ行動（本仕様では扱わない）。
- アニメーションは EnemyCreatures 資産が存在する。全攻撃・死亡との同期品質は実機で未確認。
