# Adventure slice remote (ProgressServer) integration plan

作成日: 2026-09-15

状態: Phase A（Legacy 経路統合）は `feature/adventure-integration` に統合済み。Phase B（remote 成果物でも冒険操作を動かす）は本書の設計どおり実装済み（2026-09-15、§4 に検証結果）。

関連: [adventure-slice-implementation-plan_20260909.md](adventure-slice-implementation-plan_20260909.md)、[stage6-gateway-artifact-plan_20260912.md](stage6-gateway-artifact-plan_20260912.md)、[stage5f-gather-permit-recovery-plan_20260912.md](stage5f-gather-permit-recovery-plan_20260912.md)

## 1. Phase A で確定した境界

- 冒険操作の Gateway 側ロジックは `GatewayAdventureOperations.cs`（両成果物共通）に置き、永続 ledger と permit epoch だけを artifact hook（`CommitAdventureOperation` / `GetNextAdventurePermitEpoch`）で選択する。LegacyProof は `PlayerProgressCoordinator.TryCommitAdventureOperation` を使う。
- `AdventureOperationStateMachine` / `AdventureOperationBusinessContext` / `AdventureOperationContracts` は ProgressDomain に移し、両成果物と ProgressServer が同じ語彙を共有する。
- adventure ブランチ固有の Gateway 基盤（固定版 handshake、control transaction journal / semantic rebase、session lease loop、committed combat stats）は採用せず、develop の Stage 5F/6 基盤を正とした。Zone binding ACK（`ZoneTransferredPacket` の Gateway 発行と `ZoneBindingAcknowledgedPacket`）は Client の binding 巻き戻し防止に必要なため残した。
- remote 成果物では Phase A 時点で permit epoch 0 / commit Rejected（fail-closed）。

## 2. Phase B の設計判断

### 2.1 冒険操作は canonical progress command として実行する

remote 成果物は自前の進行状態を持たない（Stage 6 の成果物境界）。冒険操作の業務効果（素材付与・合成・装備・クエスト受注/報告）は、すでに ProgressServer の `NormalProgressCommand`（`Gather` / `Craft` / `Equip` / `Unequip` / `AcceptQuest` / `ClaimQuestReward`）として冪等に実装されている。Phase B は **新しい永続エンドポイントを追加せず**、Gateway が「permit 照合 → Zone 検証 → canonical command 投入 → 結果を `AdventureOperationResultPacket` に写像」するアダプタになる。

却下した案: ProgressServer に adventure 専用 commit エンドポイントを足し、Gateway ローカルの service で業務を実行して終端結果だけ保存する案。remote 成果物の `Inventories` / `QuestProgress` は権威でないため、canonical 状態と乖離する。Gateway main loop での同期 HTTP 呼び出しも `RemoteProgressCommandBridge` の worker 境界に反する。

### 2.2 一回限り実行（idempotency）と permit

- 永続的な一回限り実行は canonical command の `(CommandEpoch, Sequence, hash)` が保証する。remote では `AdventureOperationStateMachine` の watermark を永続化しない。
- permit（session / zone instance / transfer generation / owner fencing）は Gateway ローカルの `AdventureOperationPermitAuthority` のまま。remote の permit epoch は Gateway プロセス内の単調カウンタで発行する（切断で revoke され、多 Gateway 間は `SessionOwners` の fencing で分離されるため、DB 永続は不要）。
- Client は冒険操作にも v2 command metadata（`ProtocolVersion` / `CommandEpoch` / `Sequence` / `ExpectedProgressRevision`）を載せる。`EquipmentEquipRequestPacket` 等は既に両方の欄を持つ。`AdventureInteractionRequestPacket` に同じ 4 欄を追加する。

### 2.3 remote 経路の流れ

1. Client: `AdventureOperationClientState` が permit / OperationSequence を割り当て、remote 接続中は `ClientProgressCommandState` から command metadata も取得して同じ packet に載せる。
2. Gateway (`OnAdventureInteractionRequest`): permit / binding 照合は共通。Zone へ `AdventureZoneInteractionRequestPacket` を送る（共通）。
3. Gateway (`OnAdventureZoneInteractionResult`): Zone 検証済みなら
   - Legacy: 既存どおり `CommitAdventureOperation`。
   - Remote: `AdventureRemoteCommandMapper` が (InteractionKind, NodeId, RemoteProgressSnapshot) から `NormalProgressCommand` を決め、`TryQueueRemoteCommand` 相当で `RemoteProgressCommandBridge` に投入。in-flight を `session.PendingRemoteAdventureOperation` に記録。
   - Zone が拒否した要求は remote では sequence を消費しない（Retryable=true の `AdventureOperationResultPacket` を即時返す）。
4. `ApplyRemoteCommandCompletion`: 完了した command が pending adventure operation と一致すれば、`NormalProgressResponse.Outcome` を `AdventureOperationResultPacket` に写像して送る（`Ok`→Succeeded/SequenceConsumed、記録済み拒否→Succeeded=false/SequenceConsumed、`Busy`/`Unavailable`→Retryable）。既存の terminal / state batch 送信はそのまま。

### 2.4 ProgressServer 側の追加（すべて既存 pipeline 内）

- `CanonicalProgressEngine.TryResolveGatherNode` に `trail_grassland_iron_ore_01` → `material_iron_ore`、`trail_grassland_fiber_01` → `material_fiber` を追加。
- Craft / Gather / Equip 成功時に `ApplyQuestEvent(Gather|Craft|Equip, targetId)` を適用する（現状は Kill / VisitZone だけ）。
- `AcceptQuest` で `PrerequisiteQuestId` が Claimed であることを要求し、`q_trail_preparation` 受注時に所持素材・胴当て・装備状態から目的を補正する（Legacy の `ApplyTrailRecovery` と同じ規則）。
- `reward-catalog.json` に `enemy_trail_guardian`（30 EXP、drop なし）を追加。Guardian 撃破は 5F の durable zone-event bridge（`ZoneProgressEventRequest2`）で `KillRewardService` に届く。Zone 側 `GuardianKillOutbox` が remote でも同じ event を送ることを確認する。
- `PlayerSnapshot` に Available クエスト（受注前）を含めるかは変更しない。Gateway 側 projection で catalog の未受注クエストを `Available` / `CanAccept` 付きで補完する。

### 2.5 Gateway remote projection の追加

- `QuestStatePacket` の `CanAccept` / `CanAbandon` / `UnavailableReason` / `RequesterNodeId` / `NextObjective` を snapshot + catalog から算出する。
- `ItemDisplayEntryPacket` を初期同期 batch に含める（非売品 `armor_trail` の表示に必要）。batch header の件数欄追加は Client/Backend 両 mirror を同時に更新する。
- `ClientJoin2Packet.FlatDefense` は remote snapshot の body 装備から導出済み（Phase A）。

## 3. 作業分解と検証

| # | 作業 | 検証 |
|---|------|------|
| B1 | ProgressServer: gather node / quest event / prerequisite / trail recovery / reward catalog | `ProgressServer.Tests`（Postgres 実 DB）、既存 canonical テスト |
| B2 | Packet: `AdventureInteractionRequestPacket` に command metadata 追加（backend / Unity mirror）、parity テスト | `PacketDefinitionParityTests` |
| B3 | Gateway remote adapter: permit epoch カウンタ、`AdventureRemoteCommandMapper`、pending 操作の完了写像 | Gateway unit tests（`RemoteProgressCommandBridge` fake）|
| B4 | Gateway remote projection: quest 補完欄、item display batch | Gateway unit tests |
| B5 | Unity client: remote 時の command metadata 付与、`AdventureOperationClientState` と `ClientProgressCommandState` の in-flight 整合 | EditMode tests |
| B6 | E2E: remote fixture（ProgressServer + Redis + remote Gateway）で AdventureTrail Zone の permit / gather / craft / equip / quest / guardian | `MultiGatewayTestCluster` 系 |

Gate: remote 成果物の publish closure 検査（legacy 型の非混入）は Phase B 完了時に再実行する。

## 4. 実装結果と検証（2026-09-15）

- B1: `AdventureTrailCanonicalPostgresTests`（実 PostgreSQL）2/2。ProgressServer 全体 405/405（`ProgressRuntimeHttpTests` は drop なし報酬の起動検査を修正して通過）。
- B2/B3/B4: `AdventureRemoteCommandMapperTests`、`PacketDefinitionParityTests`、`ProtocolV2WirePacketTests`、`RedisRealtimeIntegrationTests.ExecutableHostAdventureInteraction_RunsAsCanonicalCommandOnTheRemoteArtifact`（remote Gateway 実ホスト + Redis + fake Progress API: permit 発行 → Zone 検証 → canonical Gather → terminal / batch / 操作結果、Zone 拒否の再試行、宣言 operation 不一致の InvalidInput）。Gateway 全体 1475/1478（3 件は native opt-in skip）。
- remote admission と転送 activation で ownership lease に現在 Zone を反映してから permit を発行する（permit 照合は lease の ZoneId 一致を要求する）。
- B5: Unity Client は v2 セッション確立時のみ冒険操作を `TrySendProgressCommand` 経由で送り、`AdventureClientCommandMapper` が Gateway と同じ規則で operation を宣言する。remote の full snapshot は全 catalog クエスト（5 件 / 10 目的）と shop 全件（18 件、`CanPurchase` / `FlatDefense` 付き）を配るため、Client の固定件数を catalog 定数に置き換え、表示カタログは shop 全件から作る。
- 既知の制約: remote の adventure permit epoch は Gateway プロセス内カウンタであり、Zone 検証 → command 投入の間に Client が切断すると staged metadata は捨てられる（Client は同じ execution / sequence を再送する）。Legacy の `AdventureOperationStateMachine` watermark は remote では使わない。

