# 通常進行の統合検証記録

## 承認・統合済み

この記録は就職作品の設計と実証を対象とする。3万人同時接続は設計目標であり、以下の局所試験を3万人・Zone上限・本番RPO/RTOの実測として扱わない。

| 範囲 | 独立レビューと検証 | 統合コミット |
|---|---|---|
| Status / Quest / Skill / Compendiumの共有集約と厳密な状態復元 | 純粋集約7件成功、Sol承認 | `8b74f082` |
| 通常6操作追加、完全なPlayerSnapshot、欠損状態の暗黙修復禁止 | Progress全84件成功、Sol承認 | `12df5fba` |
| Gatewayの有限HTTP通常進行クライアント | 関連26件成功、Sol承認 | `b7fc720a` |
| 旧データinspect / dry-run、sourceとplanのハッシュ | Legacy31件成功、Sol承認 | `fffa288d` |
| 旧データの単一TX適用・読戻し・Ready、同一batchの厳密no-op | Legacy43件成功、Sol承認 | `d878b452` |
| 移行ツールをsolutionとCI検証対象へ追加 | solution buildとCI相当 `--no-build` Legacy31件成功、Sol承認 | `b32f1e1d` |
| Zone配置の単調履歴、同一入力再送、seal上限、Ready確認 | 配置15件を含む限定40件をSolが独立再実行し成功 | `5bae9aad` / `16669f68` |
| v2撃破・訪問イベントの全項目同時保存、v1実証の分離 | Progress全115件成功、Sol限定40件成功・承認 | `369b3007` |
| Item / Quest / Skillの3 component hashによる一致確認 | 同一fixtureの意味フィールド変更29件成功、Sol承認 | `cacfe739` |
| 通常進行の更新通知と有限read/ack通信 | PostgreSQL6件・Gateway通信41件成功、Sol独立再実行・承認 | `b5f8089f` |
| v2イベントと更新通知の同一TX保存 | ServerEvent23件成功、Sol独立再実行・承認 | `29667966` |
| 要求dispatcherの追跡・待機・実行上限とidle回収 | 専用8件成功、Sol独立再実行・承認。30,000ユーザーの順次入替試験を含む | `102efa1f` / `34e0a812` |

Stage 4Bの移行コアは、名前だけ同じ無効な書込み防止trigger、PostgreSQLのdisabled trigger、再確認時の接続先identity変更を拒否する。ソースの書込み停止、manifest、変換計画、適用後のcanonical値を確認し、途中失敗はReadyとデータを一緒にrollbackする。CLIからの実データ適用はまだ行っていない。

## 統合チェック

- `RedisRealtimeIntegrationTests.ExecutableHostRemoteCommandAcceptanceMatrix_UsesCanonicalHttpAndUdpPackets` は実 Redis、`StartGatewayCore`、loopback UDP client/zone、multi-endpoint Progress handler を使い、v2 Hello/Accepted の順序、完全 snapshot の投影、64 bit 値、v2 envelope の所有者 metadata、全14通常操作の HTTP 境界と recorded terminal、wrong-version の HTTP 送信なし、全 Guild 要求と Zone の QuestKill の remote side effect 0 を確認する。Admission は `ProgressStateBatchBeginPacket` → 全 state → 同一 count の End → Accepted、recorded 成功 command は Begin/End → terminal を確認する。durable invalidation は有限 poll が Read → Query → main-loop projection → End → Ack の順で実行し、revision 20 の完全 batch (24/3/1/1/3/4/10/6/18/0/0/0) と、後着の recorded revision 9 terminal が state/batchを送らず状態を巻き戻さないことも同じ実 UDP 境界で確認する。Admission の recipe ingredient count は現行5 recipe × 2 ingredient のため10である。
- `RemoteProgressCommandBridgeTests` は同一セッションの pending command を completion dispose まで保持し、Cancel 後の同セッション command を拒否する一方、別 generation の session を許可し、late completion がその新しい pending を除去しないことを確認する。`NormalProgressClientTests.UnrecordedResponseMustStillIdentifyTheRequestedCommand` と `RemoteProgressCoordinatorTests.SharedCommandValidatorAllowsSmallerSequenceOutOfOrderAndRejectsUnrecordedState` は shared command-response validator を通して、smaller `SequenceOutOfOrder` と malformed unrecorded state の扱いを確認する。`CoordinatorRejectsDeepSnapshotViolationsWithoutUpdatingOrUnfencingAnotherKey` と `RefreshQueriesButDoesNotApplyOrCacheAnInvalidDeepSnapshot` は catalog tuple と inventory/equipment/quest/loadout の deep shape を Coordinator 境界で拒否し、exact retry だけが Unknown fence を解除することを確認する。
- Release の E2E 44件は `C:\Temp\e2e-crash-diagnosis\e2e-crash-diagnosis.trx` で Completed / 44 pass を記録した（SHA-256 `8dd0731125d0143514f66090fbd82a1255b48f59b6a9e9033a5b885867421b5e`）。先行実行の host-process crash は再現しなかったが、原因を環境とは断定していない。
- `102efa1f` 統合後のProgress全135件が成功。`551a57cf` の `dotnet build backend/gateway/GatewayServer.slnx -c Release --nologo` も成功し、既存 `LaunchArgs.cs:50` のnullable警告1件、エラー0件。
- Legacyを含む11プロジェクトについて `dotnet list backend/gateway/GatewayServer.slnx package --vulnerable --include-transitive` を実行し、報告された脆弱な依存パッケージは0件。これは実行時点の依存監査結果であり、コード全体の安全性を保証するものではない。
- リモートCIは未実行。既存Gateway全試験の `GatewayGhostTopologyCoordinatorTests.InterruptedSnapshotRequestsRecovery(timeout: true)` 1件は、未変更基点でも再現する既知の失敗として分離している。
- v2イベントは、破棄可能なPostgreSQLと実Progressプロセスを使ってHTTP経由でも検証した。認証なしの401、Zone assertionの欠落・不一致拒否、ReadyかつActive配置の撃破確定、同じイベントの再送、通常モードでの新規v1拒否を確認し、プロセスとコンテナを回収した。

配置とイベントのruntime Ready確認はplain SELECTとする。Readyは不可逆であり、importerがcutover行をロックしてからユーザーロックを取得する場合にもruntime側が逆順で待たない。未確定Importing更新の間に、runtimeが確定済みLegacyを読んでUnavailableを返せることを実DB試験で確認した。

更新通知は1revisionにつき1件、ユーザーごとの未配達上限は1,024件。Readは最大64件、Ackは1回256件までとし、未配達は削除しない。配達済みは24時間後から1回256件まで回収する。新規状態変更が満杯で停止しても、v2のNoChange・業務拒否は通知なしで確定・再生できる。旧配置の遅延イベントを新しいsession epochから取得し、最新snapshotに対してACKできることを確認した。Gateway ownerだけが変わりgameplay session epochを維持する再接続経路は、別途owner fenceを含む後続設計・実装が必要である。

## 未完了の境界

Gatewayの更新通知consumer、Gateway/Zone/Unityの通常進行経路、移行CLI、通常進行全経路のruntime Ready guard、実クライアントの保存障害試験、最終develop統合は後続作業である。要求dispatcherの30,000ユーザー試験は、有限枠の回収と再入場の確認であり、30,000同時接続の性能試験ではない。

メイン作業ツリーの既存変更は保持し、検証は専用worktreeと破棄可能なPostgreSQLで実施した。公開push・デプロイ・実サービスデータの変更は行っていない。
