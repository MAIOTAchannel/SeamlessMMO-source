# C++ サーバー切り替え・切り戻し手順

作業停止を設け、4 バックエンドと全 Zone を同じリリースへ切り替える。更新対象はバイナリとその設定。Redis、PostgreSQL、SQLite PVC、各 Zone の outbox を継続使用する。既存の C# / Unity 配備は承認済み作業枠まで稼働を継続する。

## 事前にそろえるもの

- バックエンド4本の amd64・arm64 と、対象アーキテクチャの Zone イメージを同じソースから作る。承認されたレジストリの不変 digest を指定する。`example.invalid` のイメージと `replace-*` の PVC 名は配備前に置き換える。
- `server-cpp/zone/WORLD_PACK.md` の手順で対象シーンをエクスポートし、`manifest.json` の SHA-256、論理ゾーン名・ID・origin、blob ハッシュを承認する。Zone イメージには3ファイルと `skills.json` を同梱する。管理 world を採用する場合は `admin-catalog.json` とそのハッシュも含め、対応する管理 world を読み取り専用で渡す。Gateway と Zone の ConfigMap を使う場合は、イメージ内・Progress 側のファイルと同じリリースのハッシュを照合する。
- PostgreSQL 16 の Canonical schema version・fingerprint・移行完了状態と各カタログを確認する。この手順にスキーマ移行や Redis prefix の変更は含めない。既存の credential 参照と TLS 設定を引き継ぎ、作業記録には照合の成否を残す。
- SQLite・PostgreSQL・Redis と停止後の outbox の復元点を取り、復元の可否を確認する。既存の Gateway Admin World ストアを使用している場合は停止後の内容を PVC へコピーし、切り戻し側にも同じデータを渡す。管理機能・ビルドキューも使う場合は永続ボリュームと承認済み書き込み経路を個別に割り当てる。
- 旧イメージ digest、元の manifest、i3 の起動設定、Unity 成果物、元の replicas と、変更前の監視値を保管する。旧 C# CD が切り替え中に設定を戻さないよう、運用責任者が変更凍結を設定する。

| 永続データ | 互換の根拠と確認範囲 |
| --- | --- |
| Auth SQLite | [Auth 検証](../server-cpp/auth/VERIFICATION.md) の SQLite・トークン相互運用。両方向で相手の DB を開きログインし、相手の v3 トークンを検証した。単一 writer と WAL を含む同一ボリュームを維持する。 |
| Progress PostgreSQL | [Progress 検証](../server-cpp/progress/README.md) と [normal 比較](../server-cpp/progress/docs/normal-report.md)。起動時に Canonical V6/V7 の版・fingerprint・状態を検証する。独立レビューの `/build/review-progress/report.md`「再確認」では同じ DB に接続して新世代へ交代し、旧世代は 503、新世代は元の StackId を再現。世代を巻き戻さず再起動先で払い出す。 |
| Redis | [ZoneManager 検証](../server-cpp/zonemanager/VERIFICATION.md) の Redis 双方向 handoff、キー・型・TTL 一致、15 本の Lua 照合。[Gateway ストア比較](../server-cpp/gateway/tests/stores_outage_report.md) は主要ストア挙動と復旧の比較。prefix、認証、lease の契約を維持し、TTL・owner の状態を観測する。 |
| Zone outbox | [永続化記録](../server-cpp/zone/PERSISTENCE.md) の `outbox_recovery_restart_compare.sh` 双方向試験と Switch の journal / sidecar 比較。試験は ACK を模擬した範囲を含む。実 workload の強制終了・所有権回復は切り替え前の受入対象。各インスタンスの root を維持し、一つの root を同時に開かない。 |

## イメージと差分

PowerShell 7、Linux Docker engine。次のビルドはローカルタグを作る。アーキテクチャを変える場合は `--platform linux/arm64` と別タグを指定する。各ビルドを順番に実行する。

```powershell
foreach ($service in 'auth','zonemanager','progress','gateway') {
    docker build --platform linux/amd64 -f deploy/docker/cpp.Dockerfile --target "seamless-$service" -t "seamless-${service}:cpp-deploy-local" .
    if ($LASTEXITCODE) { throw "Build failed: $service" }
}
docker build --platform linux/amd64 -f deploy/docker/cpp.Dockerfile --target seamless-zone --build-context "world-pack=$pack" -t seamless-zone:cpp-deploy-local .
./deploy/test-cpp-images.ps1 -Tag cpp-deploy-local
```

`$pack` は承認したエクスポートのディレクトリ。PhysX は開発用と同じコミットを Zone 用だけ静的リンクし、ライセンスを格納する。[固定コミットの Linux CMake](https://raw.githubusercontent.com/NVIDIA-Omniverse/PhysX/fc1018a3745664a1db2b95ce03fb5e91eb585f2e/physx/source/compiler/cmake/linux/CMakeLists.txt#L102-L113) に aarch64 分岐がある。イメージ実行と物理比較を対象 arm64 で通すまで、Agones の nodeSelector は amd64 とする。

| サービス | env・データ差分 | ポート・probe | リソースと停止 |
| --- | --- | --- | --- |
| Auth | `AUTH_*` と Secret、`/data/auth.db` を継承。既存 .NET の UID 1654 を明示して PVC の所有権を維持し、ファイルと親ディレクトリが書き込み可能か確認する。 | TCP 7070、`/healthz` / `/readyz` 継承。 | 100m/128Mi → 500m/256Mi。60 秒。共通 HTTP 30 秒＋ SQLite ハンドラーの完了待ち。 |
| ZoneManager | `ZONE_*`、`ZONEMANAGER_GRPC_PORT` と Secret を継承。`DOTNET_ThreadPool_ForceMinWorkerThreads` を削除。 | TCP 7060、両 probe は `/`。`/api/zones` は Redis を使う追加確認。 | 100m/128Mi → 500m/256Mi。60 秒。HTTP 30 秒＋同期 Redis / タイマー完了待ち。 |
| Progress | Canonical、既存 TLS 設定名、Secret を継承。4カタログは実行ファイルと同じディレクトリ。必要時は `PROGRESS_{ITEM,QUEST,SKILL,REWARD}_CATALOG_PATH`。readiness 用 CA に `progress-ca` の `ca.crt` を共有。 | TLS TCP 7080、metrics TCP 9185。TCP liveness と認証付き `/health` readiness。 | 250m/256Mi → 1 CPU/512Mi。60 秒を preStop 10 秒＋実測 SIGTERM 30.45 秒＋約19.5秒に配分。旧版強制停止試験は30秒で137。 |
| Gateway | Redis/Remote、endpoint、Secret と設定済みキュー期限を継承。items/quests/skills を同梱、既存 `SKILL_CATALOG_PATH` mount は優先。Admin World パスを既存 C# イメージと同じにし、PVC を追加。 | UDP 9050/9051、metrics TCP 9184。両 probe は `/metrics`。 | 250m/256Mi → 1 CPU/512Mi。60 秒。metrics HTTP の30秒枠に transport・worker 停止の余裕を追加。全枠の負荷時上限は現地計測。 |
| Zone | `-worldPack` / `ZONE_WORLD_PACK` を追加。Zone のサイズ・lease・outbox・handoff 設定を継承。worker 数は host 実装の `3 * placements + 1`、独立した起動指定は不要。 | UDP 10000、TCP 11000 が Agones の例。i3 は既存のポートと metrics 既定 `zonePort+1000`。 | Agones 500m/512Mi → 1 CPU/1Gi を継承。i3・Agones は90秒。既存 i3 の30秒から、退避60秒＋停止 pump 5秒＋SDK/停止余裕へ。 |

`deploy/k8s-cpp` は単一構成の base、Redis/PostgreSQL、Service、Secret 参照、NetworkPolicy を継承する。Prometheus Operator がある環境は `deploy/k8s-cpp-monitoring` から既存 ServiceMonitor / PodMonitor を含める。実際の切り替え対象の Deployment と必要な差分だけを取り出し、クラスタの DB やバックアップ定義を意図せず更新しない。既存 `k8s-multigateway` は2 replicas、別 prefix、RollingUpdate 1/1 を持つ。C++ 配備候補は単一構成を対象とする。複数構成で採用する場合は prefix を保存し、Gateway/ZoneManager の全 Pod 停止、管理ストアの共有可否と Zone の担当割当を別途受入する。

## Progress readiness と停止

Progress の `GET /health` は C# と C++ の双方で `X-Progress-Secret` が必要。DB の実行ゲートと自身の世代を照合し、現行世代のみ 200。旧世代、DB 障害・ゲート不一致は readiness 失敗。C++ の probe は loopback へ接続し、TLS の名前は既存 Service 名 `progress` で検証する。curl の argv、Probe 定義、stdout に秘密を渡さず、コンテナに既に渡されている環境変数を stdin ヘッダーに変換する。exec 権限を持つ管理者は既存の環境を読めるため、従来どおり権限を制限する。旧 C# Pod の TCP readiness は従来設定で稼働させ、切替ではその Pod の完全停止を必ず待つ。旧イメージにこのスクリプトは同梱されていないため、切り戻し時は旧 manifest の probe を復元する。

`Recreate` では `maxSurge` と `maxUnavailable` を指定しない。`RollingUpdate` の 0/1 だけで DB に対する旧プロセスの切断や既存接続の消滅を保証できない。新 Pod を開始する前に、旧 Pod の削除、Service の EndpointSlice に旧 IP が存在しないこと、旧クライアントの接続消滅を確認する。preStop 10 秒は EndpointSlice の配送変更を待つ猶予として使い、停止順序は別途守る。停止計測はロック中の SQL と実 CNI の配送反映を含める。

## 切り替え

1. 新規ログイン・ゲーム接続を入口で閉じ、既存 Gateway / Zone を稼働させたままプレイヤーを退避する。ゾーン登録、参加者・outbox 残数、保留中の移送・回復を確認する。終了時間を超える配置は回復可能な状態か確認し、判断が付くまで進めない。
2. Zone を順次 drain・停止し、旧プロセスの終了と outbox lock の解放を確認する。次に旧 Gateway を全台停止して UDP 配送と Zone peer を消す。旧 Progress は旧版の停止猶予を使うため、SQL の待機や実行中の要求がないことを確認する。旧 Auth、ZoneManager、最後に Progress を 0 replicas にし、全プロセス・旧 EndpointSlice が消えるまで待つ。必要な停止済みストレージの復元点を確定する。
3. 0 replicas を保った定義で C++ の digest と設定を配置する。Progress を1台先に起動し、認証付き `/health`、Canonical の世代更新、TLS 証明書の名前、DB 接続枠とエラー、metrics を確認する。Auth と ZoneManager を起動し、Auth readiness・既存アカウントログイン、Redis registry・lease の疎通を確認する。
4. Gateway を起動し、ポート・metrics・カタログ指紋・Progress TLS・Redis owner を照合する。次に全 Zone を起動し、zoneName/ID・generation・座標原点・登録結果と Gateway 接続を確認する。Agones を選ぶ場合は `deploy/agones-cpp` をレンダーし、一意な永続 claim を各 Fleet に指定する。Fleet は Recreate を使う。Allocated の GameServer は残り得るため、drain と SDK shutdown で旧 GameServer / Pod の完全停止を確認してから同名 Fleet を復元する。既存の論理ゾーン名と ID を維持し、承認した pack に含める。Gateway の既定入口と保存済みの配置も照合する。Guardian journal のため既存の Unity 状態を確認し、Agones では永続 claim 内の `XDG_CONFIG_HOME` 配下へ引き継ぐ。Pod IP を Gateway から到達可能な経路で使い、SDK の health / ready / shutdown を確認する。i3 を選ぶ場合は既存 unit 用の drop-in と `/opt/seamless-cpp` のネイティブ成果物を切り替える。 `zonectl` の status / stop / start は同じ unit 名を使う。既存 shell env と outbox root を保つ。旧 Unity が既定パスを解決していた場合は、実データが入った root を `ZONE_OUTBOX_STORAGE_ROOT` に明示し、Guardian journal の既存 HOME/XDG 設定、UID、依存ライブラリ、登録先疎通を確認する。
5. 検証用入口だけを開き、既存 E2E と実クライアントでログイン、移動、別 Zone への移送、保存・再ログイン、切断回復を確認する。Progress の 503、保存失敗・キュー拒否、Gateway の ownership 異常・UDP 損失、Zone の outbox backlog・回復・frame time、CPU・RSS・再起動を旧版の平常時と比較する。基準内で保留イベントの処理も確認して全体を再開する。

[Agones Fleet Updates](https://agones.dev/site/docs/guides/fleet-updates/#recreate-strategy)

## 切り戻し

起動失敗、旧世代への配送、署名やカタログの不一致、登録・移送・保存・回復の失敗、異常な backlog、合意した性能・エラー閾値超過では入口を閉じたまま切り戻す。新 Zone、Gateway、Auth/ZoneManager、Progress の順で停止し、旧 endpoints と lock 解放を確認する。新世代で確定した状態を保存した同じデータを保持し、旧 manifest、旧 digest、旧 i3 launcher または Fleet、旧 probe を戻す。Progress 旧版を1台起動して新しい世代を取得し、Auth/ZoneManager、Gateway、Zone を上記と同じ依存順で起動する。クライアント応答が失われた操作は同じ操作 ID・シーケンスで結果を照会する。ストレージのスナップショット復元は確定済み更新を失うため、互換拒否やデータ破損時だけ別途判断する。

## 運用責任者が決める事項

- 切り替え枠、停止許容時間、入口の遮断と再開の担当、CD の凍結と再開、切り戻し決裁者。
- 5イメージの digest・アーキテクチャ、world pack 版と論理ゾーン名、i3 / Agones、単一 / 複数 Gateway の選択。
- Gateway 管理ストア、各 Zone outbox の PVC または既存 root、永続バックアップ、容量上限、復元点。claim と ConfigMap `zone-outbox-limits` の値は現行運用で確認して指定する。
- PostgreSQL/Npgsql 設定互換、TLS CA・SAN・期限、CPU/PID/メモリ余裕、CNI の配送変更時間、実負荷の停止期限。
- 実クライアントの確認シナリオ、移行中の許容エラー・latency・outbox 閾値、監視・受入の判定者。

## ローカル検証

- 配備用 overlay を `kubectl kustomize deploy/<overlay> --load-restrictor LoadRestrictionsNone` でレンダーし、PyYAML で全オブジェクトを読み取った。バックエンド28件、監視込み33件、Fleet 2件。ベースから変わるのは4 Deployment のみで、Service、NetworkPolicy、ポート、リソース、liveness は同一。readiness の変更は Progress。Agones のポート、リソース、ゾーン名と ID は既存定義を使用する。
- 秘密の比較は Progress の `request_policy.cpp` を `common::fixed_time_equal` へ変更した。ヘッダー欠落、複数値、サイズ拒否の優先順を維持する。既存の Auth パスワード・署名、ZoneManager の lease / validator、Gateway のサーバー間登録は定数時間比較を使用していた。長さが同一のバイト列に対して OpenSSL の一定時間比較を使う。
- 分離コピーでの `cmake --build /build/deploy/unit -j2` は4サービスとテストのリンクに成功。続く `ctest --test-dir /build/deploy/unit --output-on-failure -j1` の末尾は `100% tests passed, 0 tests failed out of 635`。fixture 無しの環境では70件スキップ。別途、専用 Redis / PostgreSQL を割り当てて ZoneManager、Progress DB、Gateway ストア・トポロジーの88件を確認し、末尾は `100% tests passed, 0 tests failed out of 88`。この回は87件実行、Redis の LOADING fixture 1件をスキップ。残る LOADING は既存の `bash server-cpp/gateway/tests/compare/stores/errors.sh /build/deploy/unit/gateway/seamless_gateway_stores_tests` で `[  PASSED  ] 16 tests.`、Redis を必要とする RecoveryLifecycleHost は `ctest --test-dir /build/deploy/unit -R "^RecoveryLifecycleHost[.]" --output-on-failure -j1` で `100% tests passed, 0 tests failed out of 1`。4回の結果を合わせて635ケース全てを実行し、失敗ゼロ。ログは `/build/deploy/unit*.log`。
- `docker build --platform linux/amd64 -f deploy/docker/cpp.Dockerfile --target seamless-<service> -t seamless-<service>:cpp-deploy-local .` を5ターゲットで実行した。Zone に `--build-context world-pack=<pack>` を追加。最終行はすべて `DONE`、最後の Zone は `#24 DONE 0.7s`。検証用 pack の manifest SHA-256 は `5693714d6fd7477f537a96fd8e2daffbc545bfd9f68655276cdbd271c8580dc0`。
- `docker run --read-only --cap-drop ALL --security-opt no-new-privileges …` で5イメージを起動した。Auth `/readyz`、ZoneManager `/api/zones`、Gateway `/metrics`、Zone `/metrics` と登録が成功。Zone の SIGTERM は exit 0。Progress は専用 PostgreSQL の IsolatedProof で `docker exec <Progress> /app/progress-ready` が成功し、同 DB の世代値だけを更新した後は失敗した。末尾の確認は `PASS stale Progress generation fails readiness`。Canonical の検査は E2E と既存記録の対象。

| ローカルタグ | `docker image inspect` の Size（bytes） | `ldd` のサービス別依存 |
| --- | ---: | --- |
| `seamless-auth:cpp-deploy-local` | 34,350,481 | protobuf、SQLite、zlib |
| `seamless-zonemanager:cpp-deploy-local` | 33,651,796 | protobuf、hiredis、zlib |
| `seamless-progress:cpp-deploy-local` | 36,747,611 | libpq と Kerberos / LDAP / GnuTLS 系。probe は curl とその依存 |
| `seamless-gateway:cpp-deploy-local` | 36,106,959 | protobuf、hiredis / hiredis SSL、zlib |
| `seamless-zone:cpp-deploy-local` | 48,291,391 | protobuf、zlib。PhysX は静的リンク |

共通の動的依存は Boost.JSON/URL、OpenSSL、glibc と C++ ランタイム。各実行ファイルと curl の完全な `ldd` 出力、イメージの実行 UID は `/build/deploy/smoke-all.log`。amd64 のコンテナイメージでは UID/GID 1000、Auth/Gateway の k8s 定義では既存ストレージに合わせて 1654。

- `./deploy/test-cpp-images.ps1 -Tag cpp-deploy-local -RunName deploy-local` で4つの `/app` を取り出し、既存の `run-e2e.ps1` に4バイナリを渡した。`Hosting!=ManagedArtifact` は .NET 公開 DLL 専用の1件を除外する既存ルール。末尾は `Passed!  - Failed:     0, Passed:    80, Skipped:     3, Total:    83, Duration: 5 m 1 s`。3件は Windows ポート所有者2件・Unity 成果物1件。ログは `/build/deploy/e2e.log`、TRX は `/build/deploy/deploy-local/e2e/results/`。
- workflow は `workflow_dispatch` のみ、`contents: read`、ローカルのビルドとテスト。Windows runner の実行は運用時に検証する。実 k3s の CNI / EndpointSlice 反映、Agones sidecar、i3 の依存ライブラリ・ストレージ、実クライアントの動作と負荷は切り替え前の現地確認項目。
- arm64 PhysX は固定コミットを Clang 18 の `aarch64-linux-gnu` 向けに `docker build --platform linux/amd64 --target physx -t seamless-physx:cpp-deploy-arm64-check -f <check-Dockerfile> <context>` でクロスビルドした。末尾は `[470/470] Linking CXX static library .../libPhysXVehicle_static.a` と `architecture: aarch64`。 `aarch64-linux-gnu-objdump -f` で8アーカイブすべてを検査した。検証用 Dockerfile とログは `/build/deploy/physx-arm64-*`。本番 Dockerfile の `linux/arm64` 通しビルドはエミュレーションが遅いため途中で切り上げた。5サービスの完成 arm64 イメージと実機での物理照合は切り替え前の確認に残る。
