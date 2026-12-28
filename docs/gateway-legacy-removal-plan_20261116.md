# Gateway Legacy 経路の撤去計画

2026-11-16 作成（同日、独立した事実照合レビューの指摘を反映）。状態: 計画（未着手、§4 は確定）。対象: `backend/gateway` の Legacy（Gateway がローカル DB で進行データを持つ）経路と、それに依存するテスト・ツール・監視。

## 1. 目的

本番の Gateway は remote 成果物（`GatewayServer`、`GATEWAY_PROGRESS_MODE=remote`）だけで動いている。一方、ローカル DB で進行データを持つ旧経路（`GatewayLegacyProofServer` と、remote ビルドに残っている Legacy モードの分岐）が、回帰試験用としてソースとテストに残っている。これを撤去して、二重のビルド構成と、旧経路のためだけに残しているコードをなくす。

stage6 計画（`docs/stage6-gateway-artifact-plan_20260912.md`）で成果物を分けたときは、Legacy を「移行の回帰試験用に残す」と決めていた。本計画は、その後片付けにあたる。

## 2. 現状（2026-11-16 に確認）

### 2.1 Legacy に依存していないもの

| 対象 | 確認内容 |
| --- | --- |
| Pi の k3s | `deploy/gateway` は `GATEWAY_PROGRESS_MODE=remote`（kubectl で読み取りのみ確認）。リポジトリの変数 `GATEWAY_DEPLOY=true`（2026-09-16 更新、`gh variable list` で確認） |
| 本番イメージ | `GatewayServer/Dockerfile` は remote の csproj だけをビルドする。`GatewayServer.csproj` は SQLite・Npgsql を参照していない |
| 制御パネルの既定 | `CP_PROFILE` の既定値は `remote`（`server.js:788`）。`legacy` は明示したときだけ使われる proof 専用 |
| `LegacyProgressMigration` | 旧 SQLite から canonical への移行ツール。Gateway の Persistence コードは参照していない（参照しているのは、カタログ3ファイル・JSON と `backend/Shared` のスキーマ3ファイル）。**本計画の対象外** |

### 2.2 Legacy を使っているもの

| 利用元 | 規模 | 内容 |
| --- | --- | --- |
| `E2ETests/TestCluster.cs` | 14クラス・約60件（うち `AuthToGatewayE2ETests` が34件） | 単一 Gateway の E2E が、すべて `GatewayLegacyProofServer` と `PROGRESS_DB_PATH`（SQLite）で起動する。`ProgressDatabasePath` を使うのは `TestCluster` の中だけ |
| `MultiGatewayTestCluster.StartAsync` | 3クラス・10件 | `MultiGatewayE2ETests` / `Phase6FailureE2ETests` / `Phase6RealtimeE2ETests`。Legacy に `PROGRESS_STORE=postgres` を渡す。remote 版の `StartWithProgressServerAsync` はすでにある |
| `TradeProofE2ETests` | 3件 | proof モードの検証 |
| `GatewayProgressStartupE2ETests` | 4メソッド・13ケース | Legacy の SQLite 起動の検証に加えて、**進行タイムアウト設定の解析（70〜119行目）も含む**。こちらは Legacy 固有ではない |
| `E2ETests.csproj` | 45行目、72〜73行目 | Legacy への `ProjectReference` と、DLL パスのメタデータ |
| `GatewayServer.Tests` | 下記 | (1) `legacyproof` エイリアス（csproj 24行目、`RedisRealtimeIntegrationTests`）。(2) Legacy のソースのリンク（126〜128行目、Persistence の135〜142行目）。(3) 削除する Persistence の型を使うテスト。Legacy の永続化そのものを試すもの（`PlayerProgressPersistenceTests`、`ProgressStoreContractTests`、`ProgressStoreOptionsTests`、`LegacyProgressShutdownTests`）と、Legacy のコーディネータを試すもの（`AdventureOperationCoordinationTests`、`GuildProgressCoordinationTests`、`GuardianOperationJournalTests`、`CombatStatsPublicationTests`）。(4) **残すコードのテストで、`ProgressSerializer` を補助に使っているもの**（`AdventureOperationStateMachineTests`、`DungeonRewardServiceTests`）。これらは移植が必要 |
| remote ビルドの中に残る Legacy の分岐 | 下記 | `GatewayProgressMode.Legacy/TradeProof`（`GatewaySecurityOptions.cs:319-323`。**`GATEWAY_PROGRESS_MODE` が未設定のときの既定値が Legacy**）、`GatewayProgressStartupPath.Legacy`（`RemoteGatewayAdmissionBridge.cs:39-46`、`GatewayServer.cs:665-666`）。テストは `RemoteGatewayAdmissionBridgeTests`、`GatewayEventNetworkCapacityValidationTests` |
| 監視 | 下記 | アラート `GatewayProgressSaveFailures`（`deploy/k8s/monitoring/prometheus-rules.yaml:180`、critical）が参照する `gateway_progress_save_failures_total` は、Legacy の永続化の中でしか増えない。**つまり、remote で動いている本番では今も発火しない**。`LoadTest/LoadTestRunner.cs:1382-1383` も同じメトリクスを読んでいる |
| 制御パネル | 下記 | `server.js`（`CP_PROFILE=legacy` の分岐、`CP_GATEWAY_PROJECT` の既定値 151行目、Legacy のソースの更新日時の監視）、`index.html`、`launch-reliability.js:128`、`placement.js`、テスト（`launch-reliability.test.js`、`tests/placement.test.js`、`dependency-restart.test.js`、`k3s-auth-tunnel-contract.test.js`）、`README.md` |
| `tools/run-adventure-vs00-e2e.ps1` | 1本 | VS-00 の受入で Legacy をビルドして起動する。**`run-adventure-v2-e2e.ps1`、`run-startertown-stage3/4/4-negative-e2e.ps1` の4本が `-FunctionsOnly` でこのスクリプトを読み込み、関数ライブラリとして使っている** |
| `tools/player-audit` | 4本 | `freeze-backend-candidate.ps1:30`、`freeze-stage5-products.ps1:28`、`run-stage5-build.ps1:73,76`、`run-stage5-live.ps1:140,154` が Legacy の csproj をビルドまたは凍結の対象にしている |
| `third_party/Seamless.LiteNetLib.Bounded/build-bounded-package.ps1:173` | 1箇所 | パッケージの利用者として Legacy を列挙している |
| CI | `backend-cicd.yml` | ソリューションのビルドに Legacy が含まれる（`GatewayServer.slnx:10`）。`GATEWAY_DEPLOY` の分岐（342〜379行目）と、gate 1 用の overlay `deploy/k8s/overlays/pi-gate1` が残っている。E2E のステップは30分でタイムアウトする（179行目） |

### 2.3 撤去で消えるコード（目安）

- `GatewayLegacyProofServer/`（csproj と `GatewayArtifactStartupPolicy.cs`）
- `GatewayServer/Persistence/` の12ファイルのうち8ファイル、計3,844行。`AdventureOperation*`（3ファイル）と `PlayerProgressSnapshot.cs` は ProgressDomain がリンクしているので残す（`ProgressDomain.csproj:19-22`）
- `GatewayLegacyArtifactHooks.cs` / `GatewayLegacyProgressComposition.cs` / `GatewayLegacyGuildCommitPublisher.cs` / `GatewayLegacyProgressPersistence.cs` / `LegacyProgressShutdown.cs`（計560行）
- 上記からしか呼ばれていない `GatewayServer.cs` の private メンバー8件（525〜557行目、1413〜1471行目付近）。保存のメトリクス2件は §4 の判断に従う
- `#if !LEGACY_PROOF` の5箇所（`GatewayExecutableRun.cs` の121・207・359行目、`GatewayLifecycleRecoveryBootstrapCoordinator.cs` の44・55行目）
- remote ビルド内の `GatewayProgressMode.Legacy/TradeProof` と `GatewayProgressStartupPath.Legacy` の分岐
- Legacy 専用の E2E と単体テスト

## 3. 進め方

上から順に進める。各段の完了条件を満たしてから次へ進む。

### L0. 着手前の準備

- 作業ツリーにある未コミットの変更（`GatewayLegacyProofServer.csproj`、`GatewayServer.cs`、制御パネル、ProgressServer ほか。2026-11-16 の A 対応で行った削除も含む）を、ユーザーが先にコミットするか退避する。撤去の差分と混ざると、レビューも切り戻しもできなくなる。
- develop から作業ブランチを切る。
- 基準として、E2E と `GatewayServer.Tests` を一度通しで実行し、件数・結果・所要時間を TRX で保存する。

**L0 の結果（2026-11-16 完了）**：作業ブランチは `refactor/gateway-legacy-removal`（基点 `b97e9bd7`）。Release ビルドでの基準は次のとおり。TRX とログは `P:/Temp/gateway-legacy-removal/L0/` に保存した。

| 対象 | 結果 | 所要時間 |
| --- | --- | --- |
| `GatewayServer.Tests` | 合格 1818、スキップ 3、失敗 0 | 約5分 |
| E2E | 合格 99、スキップ 1、失敗 0 | 約7分 |

E2E は初回の実行で1件失敗した（`GatewayRemoteArtifactClosureE2ETests`）。原因は publish を事前に実行していなかったことに加えて、AuditLog の3プロジェクトが `GatewayServer.slnx` に入っていなかったことにある。そのため Release でビルドしても、それらは Debug 構成でビルドされ、`publish --no-build` が失敗していた。slnx に3プロジェクトを追加した（`cdcd00a8`）うえで publish し、この1件を再実行して合格を確認した。

### L1. E2E を remote 構成へ移す（最大の工程）

1. まず `TestCluster` を remote 構成（Redis・PostgreSQL のコンテナ、ProgressServer、remote Gateway）で起動するようにして、全件を一度回す。失敗した件数を数えて、L1 の規模を見積もり直す。remote の起動処理（スキーマの投入、cutover の Ready 行、ProgressServer の起動）は、`MultiGatewayTestCluster` から共通化して流用する。
2. `MultiGatewayTestCluster.StartAsync` を remote 起動にし、`UseRemoteGateway` の分岐をなくす。
3. 各テストを次の3つに分類し、一覧（ファイル・件数・分類・理由）を残す。
   - (a) remote のまま合格する
   - (b) remote 向けの書き換えが必要
   - (c) Legacy の機能そのものなので削除する。`TradeProofE2ETests` と、`GatewayProgressStartupE2ETests` の legacy SQLite のケースが該当する。同じクラスにあるタイムアウト解析のケースは、`GatewayProgressTimeoutE2ETests` が同じ性質を見ていなければ remote へ移す
4. 移行で注意する点
   - カスタムのクエストカタログ（`AuthToGatewayE2ETests.cs:1061`）：remote では ProgressServer 側にも同じカタログを渡さないと、フィンガープリントが一致しない可能性がある。
   - 管理ワールドのストア：`SEAMLESS_ADMIN_WORLD_STORE` は remote の Gateway でも読む（`AdminWorldStore.cs:27`）。動作は実行して確かめる。
   - 実行時間：E2E のステップは30分でタイムアウトする。L1 の段階で所要時間を測り、30分に収まらない場合は、テストの分割か並列化を L1 の中で決める。
5. `E2ETests.csproj` から、Legacy への `ProjectReference` とメタデータを外す。

完了条件：
- E2E の全件が remote 構成で合格する。既知の flake は再実行して判別し、TRX を保存する。
- 分類の一覧がある。
- (b) と (c) の各件について、移行前に見ていた性質と、移行後にそれを見ているテスト（なければ「なし」とその理由）が一覧に対応づけてある。この一覧を独立レビューで確認する。名前を付け替えただけの Legacy テストを、remote の証拠として扱わない。

**L1 の結果（2026-11-16、作業は `refactor/gateway-legacy-removal`）**

E2E の基盤:
- `RemoteProgressBackend`（Redis、PostgreSQL、スキーマ投入、ProgressServer）を `TestCluster` と `MultiGatewayTestCluster` で共有する。`TestCluster` は remote の Gateway と、Redis レジストリの ZoneManager で起動する。新規導入と同じく、進行とギルドの移行状態は `Ready` で投入する。
- テスト用クライアントは protocol v2 で接続し、進行コマンドは v2 の項目（CommandEpoch、Sequence、期待リビジョン）を付けて送る。
- 偽ゾーン（`FakeZoneServer`）は、本物のゾーン（Unity の `GatewayConnector` と各 Coordinator）と同じ順で、remote の手順に応答する。対象は、入場の確定の受領、通常の切断（Close と退去）、ゾーン転送（技能の引き継ぎ、ドレイン、到着の durable event、有効化、Switch の退去）、durable なゾーンイベント（outbox のリース付きの EnemyKilled と ZoneVisited）。転送のパケットは、共有の鍵で署名する。
- LoadTest は `TestCluster.cs` をリンクしているので、ビルドが通るように共通クラスを足した。**ただし LoadTest は現状では実行できない**（ボットが v1 で接続し、remote の Gateway に拒否される）。stage6 以降は Legacy の DLL を探す設定のまま、実行時にはすでに動いていなかった。ボットの v2 対応は別作業。
- 偽ゾーンは、本物のゾーンの前提条件も守る（独立レビューの指摘を反映）。Gateway からの転送パケットの署名と、技能の引き継ぎ（ハッシュの再計算、準備済みの転送先）を検証する。ドレインや切断が始まったら、その placement の新しいイベントを止め、未完了のイベントがなくなってから Ready を返す。退去と確認は、自分が返した Ready と受領に一致するときだけ応じる。到着イベントが失敗したら有効化しない。`autoConfirmTransfers: false` のときは、有効化を `ConfirmTransfer` まで保留する。

(c) 削除したテストと理由:

| テスト | 理由 | remote 側でこの性質を見ているもの |
| --- | --- | --- |
| `TradeProofE2ETests`（3件） | proof モード自体がなくなる | trade の正しさは ProgressServer.Tests |
| `GatewayProgressStartupE2ETests` の legacy SQLite 起動（2件）と `ValidProgressTimeouts_Start` | Legacy の永続化の起動検証。正しい期限の設定は remote でも検証済み | `GatewayProgressTimeoutE2ETests`。不正な期限での起動拒否は、同じクラスで remote の成果物に移した |
| `UnityAuthSessionE2ETests.LegacyGateway_RejectsV2SessionHello` | Legacy の Gateway が v2 を拒否する性質 | なし（Legacy の撤去で不要） |
| `TrailGuardianSpawnKill_UsesCurrentZoneOwnershipAndSpawnGeneration` | v1 の `GuardianKillPacket` と ACK の連番の経路 | ガーディアン撃破は `AdventureTrailRemoteE2ETests`、古いゾーンからのイベントの拒否は `ZoneEventTransportBridgeTests` と `GatewayZoneEventActualHostAcceptanceTests` |
| ダンジョンの宝箱（`DungeonInteraction_*`） | ユーザーの決定（ダンジョンの機能ごと削除する。§5.1） | なし |
| Gateway の再起動・引き継ぎのあとの再入場（`ProgressIsRestoredAfterAGatewayRestart`、`ReachZoneQuestProgressPersistsAcrossImmediateDisconnectAndGatewayRestart`、Phase6 の `KilledGatewayLeaseExpires…`、`RestartedGhostDelivery…`） | **remote の Gateway に未実装**。Gateway の回復（`GatewayGatherPermitRecoveryCoordinator`）は処理中だった採取の結果だけを扱い、プレイヤーを戻さない。再入場を阻む旧 placement の片付けは、`docs/orphan-placement-cleanup-design_20260917.md` で Gateway 再起動をまたぐ場合（C4）が phase 2 として範囲外とされている。なお、進行データそのものは PostgreSQL に残る | なし（未実装） |
| ゾーン喪失のあとの回復（`DroppedZoneRecovers…`、`ZoneFailoverBeforeBindingAcknowledgement…`） | **remote の Gateway に未実装**。remote のセッションは替わりのゾーンへ remote の入場をしない（同じ runtime id なら Legacy の参加手順に流れる） | なし（未実装） |

(b) remote の規則に合わせて書き換えたもの（主な点）:
- 拒否の理由の文言（改ざんトークン、同じ利用者の同時入場）、ゾーン登録の境界（`ZoneRegister4` で送る）、ZoneManager の予約（runtime id 付きで登録）。
- ゾーンからの撃破は durable なゾーンイベントで送り、経験値は ProgressServer の報酬カタログで決まる。ゾーンの検証で拒否された冒険の操作は、Sequence を消費しない。
- 再接続は、前のセッションの通常 close が終わるまで受理されないので、受理まで再試行する。セッション ID は認証セッションから決まる。
- 転送は転送先の有効化で確定し、TransferSequence は 0 のまま。次の転送の要求とペイロードの送信は、転送先の binding を待ってから行う。remote の prewarm は参加通知を送らない。
- Phase6 のギルドは v2 の要求で操作する。

`Phase6RealtimeE2ETests` が時々失敗していた（クロス Gateway のグローバルチャット2通が逆順に届く。単独で5回中1回）原因は、Gateway 本体の不具合だった。チャット・パーティ・ギルドの Redis の購読がコールバック方式で、StackExchange.Redis は受信順の処理を保証しない。順序を保証するキュー方式（`ChannelMessageQueue`）に直した（`0c8c7c0d`）。直した後は単独で20回連続合格した。

全件の結果（7回目、`P:/Temp/gateway-legacy-removal/L1/E2E-remote-run7.trx`）: 合格 83、スキップ 1、失敗 0、約8分（L0 の Legacy 構成では約7分）。スキップは、ビルド済みの Unity サーバーが必要な以前からの opt-in のテスト。`Phase6RealtimeE2ETests` は単独で20回連続合格。

`df2db789`（`OnTransferReady` の remote 無視と `FakeZoneServer` 厳格化）の検証結果:
- `GatewayServer.slnx` Release ビルド・`GatewayServer` publish: エラー 0。
- E2E 全件（`P:/Temp/gateway-legacy-removal/L1/E2E-df2db789.trx`）: 合格 83、スキップ 1、失敗 0（約7分38秒、`autoConfirmTransfers: false` の各テストも保留した `Activated2` での転送確定で合格）。
- `Phase6RealtimeE2ETests`: 単独で20回連続合格（再確認）。
- `GatewayServer.Tests`（`P:/Temp/gateway-legacy-removal/L1/GatewayServer.Tests-df2db789.trx`）: 合格 1818、スキップ 3、失敗 0（約5分45秒）。
- 否定 E2E（`AuthToGatewayE2ETests.LegacyTransferReady_IsIgnoredInRemoteProgressMode`）を追加し、remote モードで `TransferReadyPacket` を送っても `TransferReady ignored in remote progress mode` を出して転送が確定しないこと（`ConfirmTransfer` の `Activated2` でのみ確定すること）を確認（単独実行で合格）。

独立レビュー（2026-11-16）の指摘は反映した。偽ゾーンの前提条件（上記）、主張どおりでないテストの修正、再試行の補助関数の絞り込み（再接続は退役中と時間切れのときだけ再試行、ゾーン登録の再試行は登録の有効期限まで）。ダンジョンの prewarm のテストは、待っていた条件が常に真だったので削除した。レビューで残した限界は次のとおり。
- 同じ利用者の同時入場のテストは、拒否理由が `TryBeginHello` の汎用の文言（基盤の失敗と区別できない）で、同じ認証セッションでの二重入場だけを見ている。別のトークンでの二重ログインは見ていない。
- prewarm の座標の換算は、remote の prewarm が参加通知を送らないので、E2E では確かめていない。
- 偽ゾーンのイベント番号は placement をまたいで通し番号で、本物のゾーンの placement ごとの連番とは違う（ProgressServer は最大値しか見ないので通る）。

E2E で分かった本番の問題（いずれも Legacy 撤去の前からある）:
- remote の Gateway が、署名の無い Legacy の `TransferReadyPacket`（sequence 0）で転送を確定してしまい、ProgressServer の switch や署名付き `ZoneTransferActivated2` なしに経路が切り替わることがあった（L1 で修正済み、`df2db789`）。
- Gateway の再起動・喪失のあと、ゾーンにいたプレイヤーが戻れない（上表）。
- ゾーン喪失のあと、remote のセッションが回復しない（上表）。
- ギルドチャットは remote の Gateway が捨てている（v2 の宛先の取り決めがない）。
- クロス Gateway のリアルタイム通知（チャット・パーティ・ギルド）が逆順に届くことがあった（L1 で修正済み、`0c8c7c0d`）。
- ゾーンイベントの outbox リースの検証が3秒でタイムアウトすると、そのイベントは Terminal ACK を返されずに捨てられる（`ZoneEventTransportBridge`。偽ゾーンは同じ EventId で再送して吸収している）。
- ダンジョンの宝箱を同じ遭遇で何度でも受け取れる（ダンジョンの削除で解消）。

### L2. 単体テストを整理する

- Legacy の永続化とコーディネータだけを試すテストを削除する。
- `AdventureOperationStateMachineTests` と `DungeonRewardServiceTests` は、`ProgressSerializer` を使わない形に移植する（残すコードのテストなので削除しない）。
- `RedisRealtimeIntegrationTests` から `legacyproof` エイリアスを外す。必要なケースは remote の型で書き直す。
- remote ビルドの `GatewayProgressMode.Legacy/TradeProof` と `GatewayProgressStartupPath.Legacy` を撤去する。`GATEWAY_PROGRESS_MODE` が未設定のときは、起動を拒否するようにする（§4）。関係するテストを直す。
- `GatewayServer.Tests.csproj` から、Legacy のプロジェクト参照とリンクを外す。
- 影響範囲は、コンパイルエラーに加えて、`legacy` を含む文字列と型名の grep で洗い出す（リフレクションで参照しているテストは、コンパイルでは見つからないため）。

完了条件：`GatewayServer.Tests` が全件合格する。削除と移植の一覧（件数と理由）がある。

**L2 の結果（2026-11-17 完了）**：
- 削除した単体テスト（計 108 件）:
  - Legacy 永続化・コーディネータ専用 8 ファイル（105 件）: `PlayerProgressPersistenceTests`（31）、`ProgressStoreContractTests`（15）、`ProgressStoreOptionsTests`（7）、`LegacyProgressShutdownTests`（2）、`AdventureOperationCoordinationTests`（15）、`GuildProgressCoordinationTests`（12）、`GuardianOperationJournalTests`（16）、`CombatStatsPublicationTests`（7）。理由: 撤去対象の Legacy 永続化・ローカルコーディネータのみを検証（remote 側の同等の性質は `ProgressServer.Tests` および `GatewayServer.Tests` の remote 系テストが検証）。
  - `GuildRealtimeCoordinationTests.CommitPublisher_EmitsOnlyCommittedDatabaseRevisions`（1 件）: Legacy 専用の `GuildCommitPublisher` のみを検証。
  - `RedisRealtimeIntegrationTests.ExecutableHost_LegacyAcceptsLegacyZoneRegister`（2 ケース）と `LegacyOrderedZoneManager`、`legacyproof` エイリアス: Legacy の V1 `ZoneRegisterPacket` 受理のみを検証（remote が V1 を拒否する性質は同クラスの `ExecutableHost_RemoteRejectsLegacyZoneRegisterWithoutRegistryOrAdmissionMutation` が検証）。
- 移植・更新した単体テスト:
  - `AdventureOperationStateMachineTests`（2 ケース）と `DungeonRewardServiceTests`（1 ケース）: `ProgressSerializer` を外し `System.Text.Json.JsonSerializer` に移植。
  - remote ビルドで `GatewayProgressMode.Legacy/TradeProof` と `GatewayProgressStartupPath.Legacy/TradeProof` を `#if LEGACY_PROOF` 側へ分離し、`GATEWAY_PROGRESS_MODE` 未設定・非 `remote` は起動拒否（exit 78）に変更。`GatewaySecurityOptionsTests`、`GatewayEventNetworkCapacityValidationTests`、`RemoteGatewayAdmissionBridgeTests` を更新。
- 結果（`P:/Temp/gateway-legacy-removal/L2/GatewayServer.Tests-L2.trx`）: 合格 1698、スキップ 3、失敗 0（約 5 分 42 秒）。

### L3. ツールを remote 専用にする

- 制御パネル：`legacy` プロファイルと `CP_GATEWAY_PROJECT` を撤去する。Gateway は常に `GatewayServer` で起動する。§2.2 に挙げた js、テスト、README を直す。
- `run-adventure-vs00-e2e.ps1`：共有している関数を別ファイル（例 `tools/lib/adventure-e2e-functions.ps1`）へ切り出し、4本の読み込み先を差し替える。そのうえで、VS-00 本体の扱いを決める（§4）。
- `tools/player-audit` の4本と `build-bounded-package.ps1` から、Legacy を外す。

完了条件：
- 制御パネルの node のテストが合格する。
- 4本のスクリプトが、切り出した関数ファイルで構文エラーなく読み込める（`-FunctionsOnly` 相当で dot-source して確認する）。
- remote プロファイルで全サービスを起動し、各サービスの起動ログと Gateway のメトリクスのポートの応答を記録する。

**L3 の結果（2026-11-17 完了）**：
- 制御パネル（`tools/control-panel/`）: `server.js`・`public/index.html`・`launch-reliability.js`・`README.md`・関連テストから `legacy` プロファイルと `CP_GATEWAY_PROJECT` を撤去し、`GatewayServer` / `remote` 専用化。関連 node テスト 49 件（`launch-reliability.test.js` 5 件 + `http-security.integration.test.js`・`placement.test.js`・`dependency-restart.test.js`・`k3s-auth-tunnel-contract.test.js`・`p2-traffic-tunnel-proxy-restart.test.js` 44 件）すべて合格。
- `tools/lib/adventure-e2e-functions.ps1` を UTF-8 で切り出し、4 本のスクリプト（`run-adventure-v2-e2e.ps1`、`run-startertown-stage3-e2e.ps1`、`run-startertown-stage4-e2e.ps1`、`run-startertown-stage4-negative-e2e.ps1`）の dot-source 先を差し替え、`tools/run-adventure-vs00-e2e.ps1` を削除。全 5 本の PowerShell 構文チェックおよび dot-source 読み込みを確認。
- `tools/player-audit/` の 4 本（`freeze-backend-candidate.ps1`、`freeze-stage5-products.ps1`、`run-stage5-build.ps1`、`run-stage5-live.ps1`）と `third_party/Seamless.LiteNetLib.Bounded/build-bounded-package.ps1` から `GatewayLegacyProofServer` を削除。
- remote 全サービス起動確認（`P:/Temp/gateway-legacy-removal/L3/control-panel-remote-startup.log`）: `Redis` / `PostgreSQL` / `ProgressSchema` / `AuthServer` / `ProgressServer` / `ZoneManager` / `GatewayServer #1` がすべて `running`（`profile=remote`）、Gateway メトリクス（`http://127.0.0.1:9090/metrics`）が HTTP 200（56416 bytes）を応答。

### L4. Legacy 本体を削除する

- §2.3 のファイルとプロジェクトを削除する。
- `GatewayServer.slnx` と、`ProgressDomain/AssemblyInfo.cs` の `InternalsVisibleTo("GatewayLegacyProofServer")` を整理する。
- `#if !LEGACY_PROOF` を外して、remote 側のコードだけを残す。
- `GatewayServer.csproj` から外すのは、Legacy のファイルを個別に除外している行（37〜41行目）だけにする。`Compile Remove="Persistence\**\*.cs"` とカタログの除外は**残す**。ProgressDomain が持つファイルを、GatewayServer で二重にコンパイルしないためである。
- `GatewayRemoteArtifactHooks` の間接層は、この段では残す（§4）。

完了条件：
- ソリューションの Release ビルドが通る。
- `GatewayServer.Tests` と E2E が全件合格する。
- remote の publish の closure 検査（stage6 の E2E）が合格する。
- `git grep -n -i -E "LegacyProof|LEGACY_PROOF|GatewayProgressMode\.Legacy"` を実行し、`docs/`、`backend/AuditLog/AuditLog.Runtime/` の過去の証跡（json・README）、`artifacts/` を除いて残った行が、すべてコメントや履歴の記述であることを一覧で確認する。

**L4 の結果（2026-11-17 完了）**：
- `GatewayLegacyProofServer/`（csproj と `GatewayArtifactStartupPolicy.cs`）、`GatewayServer/Persistence/` の 8 ファイル（`AdventureOperation*` 3 ファイルと `PlayerProgressSnapshot.cs` は保持）、`GatewayLegacyArtifactHooks.cs`、`GatewayLegacyProgressComposition.cs`、`GatewayLegacyGuildCommitPublisher.cs`、`GatewayLegacyProgressPersistence.cs`、`LegacyProgressShutdown.cs`、`TradeProofGateway.cs` を削除。
- `GatewayServer.slnx`、`ProgressDomain/AssemblyInfo.cs`、`GatewayServer.csproj`（`Compile Remove="Persistence\**\*.cs"` とカタログ除外は維持）、`GatewayServer.cs`（保存メトリクス 2 件・Legacy 用 private メンバー 4 件）を整理し、`#if LEGACY_PROOF` / `#if !LEGACY_PROOF` を撤去。`GatewayRemoteArtifactHooks` の間接層は維持。
- `GatewayServer.slnx` Release ビルド・`GatewayServer` publish: エラー 0。
- `GatewayServer.Tests`（`P:/Temp/gateway-legacy-removal/L4/GatewayServer.Tests-L4.trx`）: 合格 1698、スキップ 3、失敗 0（約 5 分 42 秒）。
- `E2ETests`（`P:/Temp/gateway-legacy-removal/L4/E2E-L4.trx`、`GatewayRemoteArtifactClosureE2ETests` を含む）: 合格 84、スキップ 1、失敗 0（約 9 分 12 秒）。
- `git grep -n -i -E "LegacyProof|LEGACY_PROOF|GatewayProgressMode\.Legacy"`（`docs/`・`backend/AuditLog/AuditLog.Runtime/`・`artifacts/` 除外）の残存は、テスト名 1 件（`NormalProgressClientTests.cs:386`）とコメント 3 件（`GatewayAdventureOperations.cs:12`、`GatewayRemoteArtifactHooks.cs:10`、`tools/run-adventure-v2-e2e.ps1:4`）のみ。

### L5. 文書・CI・監視を更新する

- `README.md` のプロジェクト表、`deploy/README.md`、制御パネルの README を更新する。過去の `docs/` は履歴として書き換えない。
- CI の `GATEWAY_DEPLOY` 分岐と `pi-gate1` overlay を撤去する（§4）。
- アラート `GatewayProgressSaveFailures` と LoadTest の読み取りを、§4 の判断に従って直す。

**L5 の結果（2026-11-17 完了）**：
- `README.md` のプロジェクト表から `GatewayLegacyProofServer` を削除（`deploy/README.md` は該当記述なし、制御パネル README は L3 で更新済み）。
- `.github/workflows/backend-cicd.yml` の `GATEWAY_DEPLOY` 分岐を撤去し、常に `deploy/k8s` を適用するよう更新。`deploy/k8s/overlays/pi-gate1/kustomization.yaml` を削除。
- `deploy/k8s/monitoring/prometheus-rules.yaml` と `LoadTest/LoadTestRunner.cs` はすでに `ProgressServer`（`progress_save_failures_total`）側へ切り替え済みだったため、`prometheus-rules.yaml` の Legacy 向け注記のみ削除。

## 4. 判断事項

2026-11-16 にユーザーが、下表の推奨どおりで確定した。保存失敗の監視を ProgressServer 側へ付け替える作業は、同日に別セッションで着手済み。

| 論点 | 決定 | 理由 |
| --- | --- | --- |
| TradeProof と legacy SQLite 起動の E2E を削除してよいか | 削除（タイムアウト解析のケースは移す） | 試している機能自体がなくなる。trade の正しさは ProgressServer 側のテストに残る |
| `GATEWAY_PROGRESS_MODE` が未設定のとき | 起動を拒否する（exit 78） | 今の既定値は Legacy だが、remote ビルドには Legacy の実装がない。暗黙の既定値をなくし、設定漏れを起動時に検出する。k8s・compose・制御パネル・スクリプトは、すでに `remote` を明示している |
| VS-00 本体（`run-adventure-vs00-e2e.ps1` の受入部分） | 関数を切り出したうえで廃止 | 自身が「remote の受入ではない」と表示している。remote の受入は v2 のスクリプトが担っている |
| 保存失敗のアラートとメトリクス | 本計画では Gateway 側のメトリクスとアラートを撤去し、ProgressServer 側で保存失敗を観測する別タスクを起こす | 本番（remote）では今も発火しないアラートなので、残すと「監視している」という誤解を招く。ProgressServer への付け替えは監視の設計判断なので、削除とは分ける |
| `pi-gate1` overlay と `GATEWAY_DEPLOY` の分岐 | 本計画に含めて撤去 | gate 2 への昇格後は使われていない。`false` に戻すと、存在しない Legacy の Pod を前提にした構成が適用される |
| artifact hooks の間接層を畳むか | 今回は畳まない | 削除と構造の変更を混ぜると、レビューしにくくなる。別の改善案として扱う |

## 5. リスク

- **remote で動きが違うテストが出る**：L1 の最初の全件実行で規模を見積もり直す。書き換えが多い場合は、L1 をテストクラス単位でさらに分ける。
- **CI の時間**：E2E が30分のタイムアウトを超えるおそれがある。L1 の完了条件に入れた。
- **未コミットの変更と衝突する**：L0 を省くと事故になる。
- **カバレッジが減る**：L1・L2 の対応表で、削除による検証の抜けを可視化する。
- **監視の空白**：保存失敗のアラートは、すでに本番で機能していない（本計画の前からある問題）。付け替えの別タスクを起こすまでの間、保存失敗は ProgressServer のログでしか分からない。

## 5.1 関連して決まったこと（2026-11-16）

- **ダンジョンとハウジングの機能は全部削除する**（ユーザーの決定）。範囲は Unity（クライアント、ゾーンサーバー、共有コード、シーン・アセット）と backend（Gateway、ProgressServer、ZoneManager）、ツール、DB スキーマ（ハウジングのテーブルは新しいスキーマ版で落とす）。本計画の L1 を終えてから、別ブランチの別作業として行う。それまでの間、L1 の E2E に残るダンジョンのテストはそのまま remote で通す。
- remote 構成では、ダンジョンの個人宝箱を同じ遭遇で何度でも受け取れる（ゾーンが開封済みを記録せず、Gateway も ProgressServer も遭遇単位の重複を見ないため）。宝箱の E2E は削除した。上記の機能削除で解消される。

## 6. 体制

AGENTS の規約に従い、永続化・ネットワーク・認証に触れる変更なので、実装担当とレビュー担当を分ける。L1、L2〜L3、L4〜L5 の区切りごとに独立レビューを受ける。Codex（Terra による実装、Sol によるレビュー）が使えない場合に Claude 系へ切り替えるときは、事前にユーザーの許可を得る。
