# ダンジョン・ハウジング機能 削除計画

2026-11-17 作成。ブランチ: `refactor/remove-dungeon-housing`（基点 `35c9aa55`、`refactor/gateway-legacy-removal` の L1〜L5 完了時点）。作業ワークツリー: `P:\UnityProjects\SeamlessMMO\.claude\worktrees\remove-dungeon-housing`。

> [!IMPORTANT]
> 本計画はユーザー承認前のドラフトである。コード・シーン・DB スキーマの削除は、本計画の承認および §4 の確認事項への回答を得てから着手する。

## 1. 目的

ダンジョン（`Dungeon_AncientCave` の入場、ボス、個人宝箱、報酬）とハウジング（自宅、フレンド訪問）の機能を、Unity・backend・ツール・DB スキーマから取り除き、残る機能のビルドとテストが通る状態にする。

## 2. 削除・変更対象の一覧（2026-11-17 `git grep` 調査）

### 2.1 削除するファイル

#### Unity
- シーン（`.meta` 含む）:
  - `unity/Assets/_Server/Scenes/Dungeon_AncientCave.unity`
  - `unity/Assets/_Server/Scenes/Housing.unity`
- クライアント（`.meta` 含む）:
  - `unity/Assets/_Client/Scripts/Dungeon/`（`DungeonInteractionClientResult.cs`, `DungeonInteractionPresenter.cs`）
  - `unity/Assets/_Client/Scripts/DungeonClientPackets.cs`
  - `unity/Assets/_Client/Scripts/Housing/`（`HousingClientSystem.cs`, `HousingRoomRenderer.cs`）
  - `unity/Assets/_Client/Scripts/UI/HousingMenuPage.cs`
- サーバー（`.meta` 含む）:
  - `unity/Assets/_Server/Scripts/Dungeon/DungeonZoneController.cs`
  - `unity/Assets/_Server/Scripts/Housing/HousingZoneController.cs`
- 共有（`.meta` 含む）:
  - `unity/Assets/_Shared/Scripts/Dungeon/`（`DungeonBossEncounter.cs`, `DungeonInteraction.cs`, `DungeonInteractionPoint.cs`）
  - `unity/Assets/_Shared/Scripts/Packets/HousingPackets.cs`
- Editor / テスト（`.meta` 含む）:
  - `unity/Assets/Editor/HousingValidationCli.cs`
  - `unity/Assets/Editor/Scenes/DungeonPhaseOneConfigurator.cs`
  - `unity/Assets/Editor/Scenes/HousingSceneConfigurator.cs`
  - `unity/Assets/Editor/Tests/DungeonPhaseOneSceneTests.cs`
  - `unity/Assets/Editor/Tests/HousingSceneConfigurationTests.cs`
  - `unity/Assets/Tests/EditMode/DungeonBossEncounterTests.cs`
  - `unity/Assets/Tests/EditMode/DungeonInteractionPacketTests.cs`
  - `unity/Assets/Tests/EditMode/HousingClientStateTests.cs`
  - `unity/Assets/Tests/EditMode/HousingZoneControllerTests.cs`

#### backend
- `backend/Shared/HousingContracts.cs`
- `backend/gateway/GatewayServer/DungeonRewardCatalog.cs`
- `backend/gateway/GatewayServer/DungeonRewardService.cs`
- `backend/gateway/GatewayServer/GatewayDungeonRemoteOperations.cs`
- `backend/gateway/GatewayServer/GatewayHousing.cs`
- `backend/gateway/GatewayServer/HousingWire.cs`
- `backend/gateway/GatewayServer/dungeon_rewards.json`
- `backend/gateway/ProgressServer/HousingService.cs`
- `backend/gateway/GatewayServer.Tests/ClaimDungeonChestCommandTests.cs`
- `backend/gateway/GatewayServer.Tests/DungeonRewardServiceTests.cs`
- `backend/gateway/GatewayServer.Tests/HousingGatewayActualHostTests.cs`
- `backend/gateway/GatewayServer.Tests/HousingGatewayTests.cs`
- `backend/gateway/ProgressServer.Tests/HousingServicePostgresTests.cs`
- `backend/gateway/ZoneManagerServer/Tests/HousingZoneSelectionTests.cs`
- `backend/gateway/E2ETests/DungeonAdmissionE2ETests.cs`

#### DB スクリプト（新規作成）
- `docs/sql/housing-002-drop-schema.sql`（`DROP SCHEMA IF EXISTS seamless_housing CASCADE;` の手動適用スクリプト。`docs/sql/housing-001-create-schema.sql` は履歴として残す）

### 2.2 変更してダンジョン・ハウジング参照を取り除くファイル

#### Unity
- `unity/Assets/_Client/Scripts/Client.cs`, `ClientProgressCommandState.cs`, `UI/CommandMenuPresenter.cs`（ダンジョン・ハウジングの UI / パケット処理を削除）
- `unity/Assets/_Server/Scripts/GatewayConnector.cs`, `Npc/EnemyBase.cs`, `Packets/GatewayControlPackets.cs`, `System/ServerCombatSystem.cs`（ダンジョン入場・ボス・ハウジング制御を削除）
- `unity/Assets/_Shared/Resources/Admin/WorldScenes.asset`, `unity/Assets/_Client/DebugData/ClientDebugBoundaries.asset`, `unity/Assets/_Client/Scenes/Grassland.unity`, `unity/Assets/_Server/Scenes/Grassland.unity`, `unity/Assets/Editor/AdminEnemyCatalogBuilder.cs`, `unity/Assets/_Shared/Scripts/Logging/RuntimeLoggingBridge.cs`（該当シーン・境界・参照を削除）
- `ProjectSettings/EditorBuildSettings.asset`（`Dungeon_AncientCave.unity` / `Housing.unity` が含まれていれば除外）

#### backend（パケット・gRPC・サービス）
- **gRPC プロトコル（`backend/Protos/ZoneManager/gateway.proto`）**:
  - 削除する RPC（5 件）: `AcquireDungeonAdmission`, `ClaimDungeonAdmission`, `CommitDungeonAdmission`, `ReleaseDungeonAdmission`, `ReleaseDungeonAdmissionMember`
  - 削除するメッセージ（5 件）: `AcquireDungeonAdmissionRequest`, `DungeonAdmissionTransitionRequest`, `ReleaseDungeonAdmissionRequest`, `ReleaseDungeonAdmissionReply`, `DungeonAdmissionReply`
- **共有契約（`backend/Shared/`）**:
  - `HousingContracts.cs` を削除し、呼び出し元（`GatewayServer.csproj`, `GatewayServer.Tests.csproj`, `ProgressServer.csproj`）のリンクを外す。
  - `NormalProgressCommandHash.cs`, `ProgressionContracts.cs` からダンジョン宝箱コマンド（`ClaimDungeonChest` 等）を削除（クライアント・サーバーで同時更新）。
- **GatewayServer / ProgressDomain / ProgressServer / ZoneManagerServer**:
  - `GatewayServer.cs`, `GatewayState.cs`, `GatewayControlPackets.cs`, `GatewayExecutableRun.cs`, `GatewayMetrics.cs`, `GatewayTransferOrchestrationHostBinding.cs`, `NormalProgressClient.cs`, `RemoteGatewayAdmissionBridge.cs`, `RemoteProgressCommandBridge.cs`, `ZoneAdjacency.cs`, `Persistence/PlayerProgressSnapshot.cs`（`DungeonRewards` 等）, `GatewayServer.csproj`, `ProgressDomain.csproj`, `Dockerfile`（`dungeon_rewards.json` のコピー等）
  - `ProgressServer`: `CanonicalProgressDomain.cs`, `NormalProgressService.cs`（`ClaimDungeonChest` 等）, `Program.cs`（`HousingService` と `HOUSING_POSTGRES_CONNECTION_STRING` 登録）, `ProgressSaveMetrics.cs`（`housing_command`）, `ProgressServer.csproj`
  - `ZoneManagerServer`: `IZoneRegistryStore.cs`, `RedisZoneRegistryStore.cs`, `ZoneManagerServer.cs`（ダンジョン入場 RPC 実装とハウジングゾーン選択）
- **テストの書き換え・維持**:
  - `E2ETests/AuthToGatewayE2ETests.cs`: `DungeonTransfer_RoundTripsWithPositionAndVelocity` は削除せず、通常ゾーン同士の転送テストへ書き換える（`Dungeon_AncientCave` 固有部分のみ外す）。
  - `E2ETests/FakeZoneServer.cs`, `MultiGatewayTestCluster.cs`, `PortOwnershipE2ETests.cs`, `TestCluster.cs`, `TestGameClient.cs`
  - `GatewayServer.Tests`: `GatewayGhostTopologyCoordinatorTests.cs`, `GatewayZoneEventActualHostAcceptanceTests.cs`, `ZoneAdjacencyTests.cs`, `ZoneQueryFenceTests.cs`, `GatewayServer.Tests.csproj`
  - `ProgressServer.Tests`: `NormalProgressCorrectionsPostgresTests.cs`, `FriendRuntimeHttpTests.cs`（フレンド機能自体は残し、ハウジング訪問参照のみ整理）
  - `ZoneManagerServer/Tests/ZoneRegistryStoreTests.cs`

#### ツール
- `tools/control-panel/`: `feature-availability.js`, `feature-availability.test.js`, `local-audit-launcher.js`, `public/index.html`, `server.js`, `startertown-zone-profile.test.js`, `tests/k3s-mixed-env.test.js`, `tests/local-remote-startup.test.js`, `README.md`
- `tools/player-audit/`: `freeze-unity-candidate.ps1`, `validate-sql-prefix-evidence.js`
- `tools/run-adventure-v2-e2e.ps1`, `tools/run-startertown-stage3-e2e.ps1`, `tools/run-startertown-stage4-e2e.ps1`, `tools/run-startertown-stage4-negative-e2e.ps1`
- `tools/startertown-stage5/runtime/`: `Runtime.ps1`, `Setup-NotebookRuntime.ps1`, `Test-RuntimePure.ps1`

## 3. 残すものの判断

- **フレンド機能**: ハウジングの「フレンド訪問」は削除するが、フレンド一覧などのフレンド機能（`FriendContracts.cs`, `FriendProgressClient.cs`, `RemoteFriendRuntime.cs`, `FriendRuntimeHttpTests.cs` のフレンド本体）は残す。
- **通常ゾーン転送のテスト**: `AuthToGatewayE2ETests.DungeonTransfer_RoundTripsWithPositionAndVelocity` は削除せず、通常ゾーン間の転送テストとして残す。
- **過去のドキュメント・監査証跡**: `docs/` 配下の過去設計書・レビュー記録および `backend/AuditLog/AuditLog.Runtime/` の過去 JSON 証跡は履歴として残す。

## 4. DB スキーマと監査ログの扱い（要ユーザー確認）

### 4.1 ハウジング DB（`seamless_housing`）
- `seamless_housing` は canonical schema とは独立したスキーマ（`home`, `operation_result`, `schema_state`）。作成スクリプトは `docs/sql/housing-001-create-schema.sql`。
- **削除手順**: `docs/sql/housing-002-drop-schema.sql` を用意し、ProgressServer の `HOUSING_POSTGRES_CONNECTION_STRING` と `HousingService` を撤去する。
- **本番適用**: 本番（Pi の k3s 上の PostgreSQL）に `seamless_housing` が存在するかは未確認。**本番 DB への適用は、バックアップ取得・復元手順確認・ユーザーの明示承認の後にのみ実施する（AI が勝手に本番 DB へ接続して実行しない）。**

### 4.2 Canonical スキーマ（`ProgressCanonicalSchema.cs`）
- 2026-11-17 調査時点で、`ProgressCanonicalSchema.cs` および `ProgressSchemaMigration/` には `dungeon` / `chest` / `housing` 専用の列・表は存在しない。ダンジョン報酬レシートは `player_progress` の JSON（`PlayerProgressSnapshot.DungeonRewards`）内に格納されている。
- **方針案**: スキーマ版の引き上げ・`ProgressSchemaMigration` の変更は不要。既存 JSON 内の古い `DungeonRewards` フィールドはデシリアライズ時に無視される（`System.Text.Json` 既定動作）ため互換性を壊さない。

### 4.3 監査ログ（`AuditLog`）の扱い（要確認）
調査の結果、`AuditLog` における `seamless_housing` / `housing` / `dungeon` の参照は次の 2 種類に分かれる。
1. **`AuditLog.Server` の DB 境界ガード（5 ファイル）**: `CanonicalImportExecution.cs`, `PostgresAuditPartitionMaintenance.cs`, `PostgresAuditReader.cs`, `PostgresQuarantineReader.cs`, `Program.cs` は `seamless_housing` を**読むのではなく**、`NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname IN ('trade_proof','seamless_housing'))` により「ゲーム／ハウジング DB に誤接続しないための隔離ガード」として検査している。
2. **`AuditLog.Core` の詳細スキーマ（`AuditClientActionState.cs`, `AuditDetailSchema.cs`, `AuditEnvelopeValidator.cs`, `AuditTargetedState.cs`, `PlayerActionDetails.cs` 等）**: 過去の監査レコードに含まれ得る housing/dungeon 系アクション種別や詳細スキーマの定義。

**ユーザーへの確認事項**:
- **Q1**: `AuditLog.Server` の `NOT EXISTS(... 'seamless_housing')` 隔離ガードは、過去の DB 誤接続防止として残すか、削除するか？
- **Q2**: `AuditLog.Core` の housing/dungeon アクション詳細スキーマは、過去の監査ログ照会互換のために残すか、あるいは削除してよいか？
- **Q3**: 本計画（削除ファイル一覧・残す判断・DB 方針）で削除作業を開始してよいか？
