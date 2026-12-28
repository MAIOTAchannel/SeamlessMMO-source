# protocol gate 2 昇格の判断材料（棚卸し）

作成日: 2026-09-16
目的: `RemoteProgressProtocolCapability.CurrentClientProgressProtocol` を 1 → 2 に上げてよいかを判断するための事実の棚卸し。
5E の基準は「すべての client command packet が canonical epoch / sequence を持つ」（`RemoteGatewayAdmissionBridge.cs` の要約）。
昇格そのものはこの文書では行わない。実機検証の手順は `docs/gate2-v2-verification-checklist_20260915.md`。

## 用語: Legacy と Remote

| | Legacy（`GatewayLegacyProofServer`） | Remote（`GatewayServer`） |
|---|---|---|
| 進行データの持ち方 | Gateway プロセス内の service（Inventory / Quest / Status / Skill / Compendium）+ `PlayerProgressCoordinator` が SQLite / PostgreSQL へ保存 | Gateway は進行を持たない。ProgressServer が canonical command を実行し、Gateway は accepted snapshot と state batch を中継 |
| client プロトコル | v1（`SessionHelloPacket`）でも動く | v2 必須（`SessionHello2Packet`、command metadata 4 欄）。gate 1 では起動時に exit 78 |
| 今日の稼働環境 | **Pi k3s の本番はこちら**（image 2026-09-08、`PROGRESS_DB_PATH=/data/progress.db`） | `deploy/k8s` の manifest はこちら向きだが、Pi には Redis / PostgreSQL / Progress / 必要 secret が無く未配備 |
| 検証状況 | 実機受入 checklist（vs10）は統合前のビルドで実施。統合後は未実施 | E2E（fake Zone / fake Client）は gate を一時的に 2 にして全工程パス。Unity 実機は未 |

## 1. client command packet の v2 metadata（5E 基準）

Gateway が `SubscribeControl` で受ける client 発 request 31 種を分類した。

### 進行を変える 15 操作 — すべて 4 欄（ProtocolVersion / CommandEpoch / Sequence / ExpectedProgressRevision）を持つ

| operation | packet | Gateway の remote 入口 | Unity client の送信経路 |
|---|---|---|---|
| Buy / Sell | `ShopBuyRequestPacket` / `ShopSellRequestPacket` | `TryQueueRemoteCommand` | `ClientInventorySystem.SendRequest` → `Client.TrySendProgressCommand` |
| UseItem / DiscardItem | `InventoryUseRequestPacket` / `InventoryDiscardRequestPacket` | 同上 | 同上 |
| Craft / Gather | `CraftRequestPacket` / `GatherRequestPacket` | 同上（Gather は remote gather permit ledger 経由） | 同上 |
| Equip / Unequip | `EquipmentEquipRequestPacket` / `EquipmentUnequipRequestPacket` | 同上。AdventureTrail では permit 経路（`a7059644`） | 同上（adventure では `SendAdventureCommand`） |
| AcceptQuest / AbandonQuest / ClaimQuestReward | `Quest*RequestPacket` | 同上 | `ClientQuestSystem.SendRequest` → `TrySendProgressCommand` |
| SetCharacterClass | `CharacterClassChangeRequestPacket` | 同上 | `ClientStatusSystem` → `TrySendProgressCommand` |
| UnlockSkill / AssignSkillLoadout | `SkillUnlockRequestPacket` / `SkillLoadoutAssignRequestPacket` | 同上 | `ClientSkillSystem` → `TrySendProgressCommand` |
| adventure Gather / Craft / AcceptQuest / ClaimQuestReward | `AdventureInteractionRequestPacket` | Zone 検証 → `BeginRemoteAdventureCommand` | `SendAdventureCommand` → `TrySendProgressCommand` |

`Client.TrySendProgressCommand` が metadata を付けて exact bytes を凍結し、pending 1 件を守る。`IsValidProgressRequest` が operation と packet 型の対応を検査する。
→ **5E の基準は満たしている。**

### 進行を変えない 16 種 — metadata 不要

Chat、Party（Candidate / Invite / Kick / Leave）、Guild（Candidate / Create / Invite / Kick / Leave; remote は guild v2 transport）、ZoneTransfer、AdventureOperationPermitRefresh、DungeonInteraction（Zone へ転送するだけ）、Development probe / scenario、SkillUse（効果は Zone、cooldown は Gateway メモリ）。

## 2. remote 成果物でしか出ない挙動差（2026-09-16 に発見・対処）

| 事象 | 対処 |
|---|---|
| `OnSkillUseRequest` / `OnExecuteSkillResult` がローカル `StatusService` から level / 攻撃力を読むため、remote では全員 Lv1 扱い | `TryGetSessionCombatStatus` が remote snapshot から同じ式で投影（`4dfb95ed`） |
| Dungeon chest の entitlement / claim がローカル service を書き換え、永続化されないまま client に報酬を見せる | remote では fail-closed（claim は失敗応答）。remote 用の canonical dungeon 報酬 command は未実装 |
| `OnQuestKillEvent` | 既に remote では early return（durable zone-event が担う） |

**未対応で残るもの**: remote のダンジョン報酬（canonical command を ProgressServer に足す設計が必要）。gate 2 昇格後にダンジョンを使うなら先に決める。

## 3. 昇格時に同時に変えるもの

- `RemoteProgressProtocolCapability.CurrentClientProgressProtocol = 2`
- `RemoteGatewayAdmissionBridgeTests` の `Assert.Equal(1, CurrentClientProgressProtocol)`
- `AdventureTrailRemoteE2ETests` の `Skip` 解除（G2-07）
- 新規: dungeon 報酬の remote 方針（上記 §2）

## 4. 昇格の前提になる環境

- Pi の本番は Legacy artifact。remote に切り替えるには Redis（`gateway-realtime-secret`）、PostgreSQL + ProgressServer（`progress-secret`、`progress-tls`）、`zone-outbox-lease-secret`、`zone-transfer-handoff-secret` を Pi に用意し、`kubectl apply -k deploy/k8s` を通す必要がある。CI の deploy job はこの kustomize を apply するので、secret が無いまま CI を緑にすると新 Pod が起動できず旧 Pod が残る形になる。
- Unity 実機での G2-01〜G2-06。UnityMCP は本セッションで接続不可。

## 5. CI の状態（2026-09-16）

- 2026-09-15 以降 backend CI は赤: `NormalProgressCorrectionsPostgresTests.BuyDoesNotDiscover…`（catalog の `canPurchase` 導入で素材が買えなくなった）と Progress 工程の 10 分 timeout。`5959deed` で修正。
- `GatewayRemoteArtifactClosureE2ETests` は publish 出力を前提にするが CI は publish していなかった → `7b4f8e1f` で publish 工程を追加。
- ローカル: GatewayServer.Tests / ProgressServer.Tests 405 / E2E 66 + 1 skip（gate 1）/ ZoneManager 71 すべて成功。
