# E2ETests — Auth → Gateway → Zone のスモークテスト

`docs/system-gap-analysis.md` 5.2「PlayMode とシステム E2E テストがない」への対応。

単体テスト（`GatewayServer.Tests`）はネットワークに触れないロジックだけを見る。
こちらは Auth、ZoneManager、Progress、Gateway を別プロセスで起動し、設定の読み取り・待ち受け・プロセス境界をまたぐ経路を確かめる。

```powershell
dotnet test backend/gateway/E2ETests/E2ETests.csproj -c Release
```

Redis と PostgreSQL を使うシナリオでは、Testcontainers が Docker に一時コンテナを作る。
Gateway の公開成果物を検査するケースも実行する場合は、先に
`dotnet publish backend/gateway/GatewayServer/GatewayServer.csproj -c Release` を実行する。

## Linux 開発コンテナと C++ 実行ファイル

リポジトリのルートから PowerShell 7 で実行する。開発イメージが未作成の場合は、先に
`./server-cpp/tools/dev.ps1 --build-image` を実行する。

```powershell
./server-cpp/tools/run-e2e.ps1
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gateway/seamless-gateway -Filter 'Hosting!=ManagedArtifact'
```

スクリプトは Testcontainers 用の Docker ソケットを渡し、Gateway を publish してからテストを実行する。
ビルド、NuGet キャッシュ、TRX はすべてコンテナの `/build/e2e/` 以下に出力する。
並行実行では `-ArtifactsName e2e-zm` のように指定すると、出力先を `/build/e2e-zm/` に変更できる。
`-Filter` は VSTest のフィルタ式を受け取る。

| スクリプト引数 | 環境変数 | 起動待ち |
| --- | --- | --- |
| `-AuthExe` | `SEAMLESS_E2E_AUTH_EXE` | `127.0.0.1:$AUTH_PORT` への TCP 接続 |
| `-ZoneManagerExe` | `SEAMLESS_E2E_ZONEMANAGER_EXE` | `127.0.0.1:$ZONEMANAGER_GRPC_PORT` への TCP 接続 |
| `-ProgressExe` | `SEAMLESS_E2E_PROGRESS_EXE` | `ASPNETCORE_URLS` で指定するループバック TCP ポートへの接続 |
| `-GatewayExe` | `SEAMLESS_E2E_GATEWAY_EXE` | `127.0.0.1:$GATEWAY_METRICS_PORT` への TCP 接続と `Gateway listening on UDP` を含む出力行 |

指定するパスはコンテナ内の実行可能ファイル。省略または空文字のサービスは `dotnet exec <dll>` で起動する。
環境変数はテストホストに直接設定することもでき、相対パスはテストホストの作業ディレクトリから解決する。
指定先が存在しない場合は変数名と解決先を表示する。標準出力・標準エラーは UTF-8 で行ごとに捕捉する。
既定の作業ディレクトリは起動対象のディレクトリ。Progress のカタログ検証は別ディレクトリを明示する。
サービスへの追加コマンドライン引数は現時点でない。シェルラッパーでは `exec` でサービスに置き換え、同じ PID に停止シグナルが届くようにする。

Linux の停止は SIGTERM を送り、最長 5 秒待ってから必要に応じてプロセスツリーを強制終了する。
Windows は従来どおりプロセスツリーを強制終了する。E2E は Windows 専用の `PrivateRuntimeControl` 名前付きパイプを使用しない。
Linux の TCP 起動待ちは接続可否を検証する。Windows の TCP リスナー所有者を検証する 2 ケースは Linux でスキップする。

サーバー実装をテストプロセス内で直接呼ぶケースは 0 件。
`GatewayRemoteArtifactClosureE2ETests.ReleaseRemoteGateway_HasNoLegacyDatabaseAssemblyOrTypeReference` の 1 件は公開 DLL の PE メタデータを検査するため、`Hosting=ManagedArtifact` を付けている。
C++ 実行ファイルを対象とする場合は `Hosting!=ManagedArtifact` でこのケースを除外できる。

### サービスに渡す環境変数

各プロセスはテストホストの環境を継承し、下記のテスト用設定で上書きする。値は起動するテストに応じて変わる。

- **Auth** — `AUTH_ENVIRONMENT`, `AUTH_TLS_TERMINATED_BY_PROXY`, `AUTH_TOKEN_SECRET`, `AUTH_DB_PATH`, `AUTH_PORT`
- **ZoneManager** — `ZONEMANAGER_GRPC_PORT`, `ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID`, `ZONE_REGISTRY_STORE`, `ZONE_REGISTRY_REDIS_CONNECTION`, `ZONE_REGISTRY_PREFIX`, `ZONE_OUTBOX_LEASE_ACTIVE_SECRET`, `ZONE_OUTBOX_LEASE_RECOVERY_SECRET`, `ZONE_OUTBOX_LEASE_VALIDATOR_SECRET`
- **Progress** — `ASPNETCORE_URLS`, `PROGRESS_METRICS_PORT`, `PROGRESS_RUNTIME_MODE`, `PROGRESS_SERVICE_SECRET`, `PROGRESS_POSTGRES_CONNECTION_STRING`。カタログ関連ケースでは `PROGRESS_QUEST_CATALOG_PATH` または `PROGRESS_ISOLATED_REWARD_PROOF_MODE` も使用する。
- **Gateway** — `GATEWAY_ENVIRONMENT`, `GATEWAY_PROGRESS_MODE`, `GATEWAY_ID`, `GATEWAY_SESSION_LEASE_SECONDS`, `GATEWAY_REALTIME_STORE`, `GATEWAY_REDIS_CONNECTION_STRING`, `GATEWAY_REDIS_PREFIX`, `GATEWAY_MAX_REGISTERED_ZONES`, `GATEWAY_SERVER_SECRET`, `GATEWAY_CONNECTION_KEY`, `GATEWAY_UDP_PORT`, `GATEWAY_ZONE_UDP_PORT`, `GATEWAY_METRICS_PORT`, `AUTH_TOKEN_SECRET`, `PROGRESS_SERVICE_ADDRESS`, `PROGRESS_SERVICE_SECRET`, `ZONE_TRANSFER_HANDOFF_SECRET`, `ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS`, `ZONE_OUTBOX_LEASE_ACTIVE_SECRET`, `ZONE_OUTBOX_LEASE_RECOVERY_SECRET`, `ZONE_OUTBOX_LEASE_VALIDATOR_SECRET`, `ZONEMANAGER_ADDRESS`。シナリオによって `QUEST_CATALOG_PATH`, `SEAMLESS_ADMIN_USER_IDS`, `SEAMLESS_ADMIN_WORLD_STORE`, `SEAMLESS_ADMIN_BUILD_QUEUE` を追加する。起動検証では `GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS`, `GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS`, `GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS` や旧 DB 設定（`PROGRESS_STORE`, `PROGRESS_DB_PATH`, `PROGRESS_POSTGRES_CONNECTION_STRING`）も渡す。

### Linux 基準実行（2026-11-22、全サービス C#）

```powershell
./server-cpp/tools/run-e2e.ps1
# Results File: /build/e2e/results/_06dab1cfc7eb_2026-11-22_13_44_30_net10.0.trx
# Passed! - Failed: 0, Passed: 81, Skipped: 3, Total: 84, Duration: 13 m 22 s
```

ビルドを含む所要時間は 13 分 32 秒、終了コードは 0。初回に ZoneManager が Redis を
`127.0.0.1` で探して起動直後に終了したため、Linux 側では Testcontainers の Redis ホスト名を
使うよう修正し、全件を完走した。スキップしたケースは以下の 3 件。

- `PortOwnershipE2ETests.Cluster_StartsOnAnotherPortWhenTheZoneManagerPortIsTaken` と `PortOwnershipE2ETests.WaitForTcpPort_RefusesAPortThatAnotherProcessAnswers` は Windows の TCP 所有者テーブルが必要。
- `AdminUnityArtifactTests.BuiltUnityServerAppliesEditsReplicatesToLateJoinerAndRestoresSavedVersion` は `SEAMLESS_ADMIN_SERVER_ARTIFACT` が未指定。

### 差し替え経路の確認記録

Windows では環境変数を設定せず、従来の `bin/Release/net10.0` の DLL を使用した。

```powershell
dotnet test backend/gateway/E2ETests/E2ETests.csproj -c Release --filter '(FullyQualifiedName~LegacyDatabaseEnvironment&DisplayName~PROGRESS_STORE)|FullyQualifiedName~WaitForTcpPort_RefusesAPortThatAnotherProcessAnswers'
# 成功! -失敗: 0、合格: 2、スキップ: 0、合計: 2、期間: 2 s
```

Linux では各サービス向けに `exec dotnet /build/e2e/bin/<Service>/release/<Service>.dll "$@"` を実行する一時シェルラッパーを作り、4 サービスを同時に差し替えた。

```powershell
$dir = '/build/e2e/native-proof-08c321e54820'
./server-cpp/tools/run-e2e.ps1 -AuthExe "$dir/AuthServer" -ZoneManagerExe "$dir/ZoneManagerServer" -ProgressExe "$dir/ProgressServer" -GatewayExe "$dir/GatewayServer" -Filter 'Hosting!=ManagedArtifact&FullyQualifiedName~AuthMetricsE2ETests'
# Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1, Duration: 10 s
```

Gateway を即時終了するプローブに差し替え、同じ DLL に対して
`dotnet vstest /build/e2e/bin/E2ETests/release/Seamless.E2ETests.dll --TestCaseFilter:'FullyQualifiedName~LegacyDatabaseEnvironment&DisplayName~PROGRESS_STORE'`
を実行した。マーカー `native-probe-ran` が作られ、既存テストの終了コード照合は `Expected: 78`、`Actual: 37` で意図どおり失敗した。
また、Auth のテスト用ラッパーで SIGTERM を捕捉して子へ転送した実行は 1 件通過し、`native-sigterm-received` を確認した。
`-GatewayExe "$dir/absent"` で同じ起動拒否テストを実行すると、`FileNotFoundException` に `SEAMLESS_E2E_GATEWAY_EXE` と指定パスが表示され、ランナーは終了コード 1 を返した。

## 構成

| 要素 | 実体 | 役割 |
|---|---|---|
| `TestCluster` | AuthServer / ZoneManagerServer / ProgressServer / GatewayServer を起動 | ポートとシークレットをテスト実行ごとに生成する |
| `FakeZoneServer` | LiteNetLib のゾーン代役 | ZoneManager へ自己登録し、Gateway の Hello に応答して参加通知を受ける |
| `MismatchedZone` | 不正なシークレットを出すゾーン代役 | ゾーン登録の拒否を確かめる |
| `TestGameClient` | LiteNetLib のクライアント代役 | Gateway へ接続し `SessionHelloPacket` を送る |
| `GatewayPortBoundaryTests.RawPeer` | 役を持たない素の peer | ポート境界の検証だけに使う |

通常のケースでは Unity のゾーンサーバー／クライアントを立てない。代わりに **制御パケットの定義
（`GatewayServer/GatewayControlPackets.cs`）をそのままリンク**しているので、
サーバーとクライアントでパケットの形がずれた場合はこのテストが落ちる。
`AdminUnityArtifactTests.BuiltUnityServerAppliesEditsReplicatesToLateJoinerAndRestoresSavedVersion` は
`SEAMLESS_ADMIN_SERVER_ARTIFACT` でビルド済み Unity Server を指定した場合に実行する。

サーバーは本番相当の設定（`GATEWAY_ENVIRONMENT=Production` / `AUTH_ENVIRONMENT=Production`）で
起動している。開発用フォールバックが無効な構成でも通しで動くことを、毎回同時に確かめている。

## 検証している範囲

- `AuthenticatedGameplayReachesZoneAfterCurrentEntityBinding` は実認証・入場・binding ACK を経て、現在の entity の interest が channel 0 で Zone に届くことと、未認証・binding 前・対象外の型の送信が届かないことを確認する。

**認証**
- 新規登録 → ログイン → 発行トークンが Gateway と同じ鍵で検証できる
- パスワード誤りと存在しないアカウントで応答文言が変わらない（アカウントの存在を漏らさない）
- 連続失敗が絞り込まれる（レート制限）

**Gateway のセッション確立**
- 正しいトークン＋登録済みゾーンでセッションが確立し、ゾーンへ参加が通知される
- 改ざん・別鍵・期限切れ・`dev-token`・空トークンがすべて拒否される
- 他人のユーザー ID を名乗る接続が拒否される
- ゾーンが 1 つも無いと拒否理由付きで断られる

**ゾーン境界**
- 不正なサーバー間シークレットのゾーンは登録されない
- 誤ったシークレットで登録を要求したゾーンは否認・切断される
- クライアント用ポートとゾーン用ポートが別々に開いている
- クライアント用ポートからのゾーン登録は、正しいシークレットを持っていても拒否・切断される
- ゾーン用ポートへの着信は、正しい接続キーを持っていても拒否される

**セッションのライフサイクル**
- 2 クライアントが同じゾーンへ参加できる
- 切断がゾーンへ通知され、再接続で同じ進行に戻る
- ゾーン間移動で移動先へ「移動による参加」が通知され、移動元へ離脱が通知される

**永続化**
- Gateway を再起動しても、確定済みの進行（レベル・経験値・職）が復元される

## 未対応

- Unity のゾーンサーバー／クライアント本体を使った検証（移動同期・戦闘・描画）
- 複数 Gateway 構成
- ネットワーク断・パケットロス下での挙動
