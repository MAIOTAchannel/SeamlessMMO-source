# deploy — コンテナ / Agones デプロイ構成

最終確認: 2026-12-04（develop 6876b29f）

## 現行実装・配備の確認事項（2026-12-04）

## 現行構成

現行サーバー実装は `server-cpp/` の C++20。Auth・ZoneManager・Progress・Gateway は Pi の k3s、Zone は i3 の systemd ユニットで運用する構成である。本番切替の手順と復帰条件は [CPP-CUTOVER-PROD.md](CPP-CUTOVER-PROD.md) に集約する。12月1日本番適用済みという運用情報は依頼元からの情報であり、本書更新では稼働環境へ接続していない（未確認: 現在の Pod digest、i3 実行バイナリ、稼働台数）。

| 対象 | 現行定義・入口 |
| --- | --- |
| 本番バックエンド | `deploy/k8s-cpp-prod/`。`k8s-cpp` → `k8s` を継承し4イメージを digest 固定 |
| C++基礎overlay | `deploy/k8s-cpp/`。未置換の example.invalid イメージのまま適用しない |
| i3 Zone | `deploy/i3-cpp/zone-launch`、`override.conf`、`switch-zone-release.sh` |
| 制御パネル | `deploy/k8s-panel/`、namespace `seamless-panel`。i3操作はSSH経由 |
| gamelog | `deploy/i3/gamelog/`、`deploy/i3/loki/`、`deploy/i3/fluent-bit/`。詳細は `deploy/i3/README.md` と `deploy/gamelog/README.md` |
| Agones候補 | `deploy/agones-cpp/`。i3 systemd 本番と同一視しない |

## ビルドと事前確認

バックエンドの Dockerfile は `deploy/docker/cpp.Dockerfile`。CMake target は `seamless-auth`、`seamless-zonemanager`、`seamless-progress`、`seamless-gateway`。arm64成果物は `deploy/pi/build-cpp-images-arm64.ps1` で確定コミットから生成する。Zone は amd64 バイナリ、skills.json、world-pack を組にする。world-pack の生成・検証は [WORLD_PACK.md](../server-cpp/zone/WORLD_PACK.md) を参照する。Unity Dedicated Server のビルドをC++ Zoneの配備手順として使わない。

以下は定義の表示のみで配備しない。出力には参照先の構成情報が含まれるため取り扱いに注意する。

```powershell
kubectl kustomize deploy/k8s-cpp-prod --load-restrictor LoadRestrictionsNone
```

本番の Progress は、このオーバーレイが生成する ConfigMap から報酬カタログを読み込みます。オーバーレイと C# からの切り替え手順は、どちらも `backend/gateway/ProgressServer/reward-catalog.json` を参照します。報酬を更新すると ConfigMap 名が変わり、Progress の Pod に新しい設定が反映されます。

稼働中の C++ 本番へ報酬カタログだけを再適用する場合は、本番の kubectl コンテキストと namespace `default` を確認し、次の手順で反映します。

```bash
kubectl kustomize deploy/k8s-cpp-prod --load-restrictor LoadRestrictionsNone > cpp.yaml
python deploy/k8s-cpp-prod/prepare.py reward-manifest --cpp cpp.yaml > progress-rewards.json
kubectl -n default apply --server-side --field-manager=progress-reward-release --validate=false --dry-run=server -f progress-rewards.json
kubectl -n default apply --server-side --field-manager=progress-reward-release --validate=false -f progress-rewards.json
kubectl -n default rollout status deployment/progress
```

手動でマウントしたスライム報酬の暫定 ConfigMap から移す初回は、旧マウント名の所有権が競合する場合があります。競合がそのマウント名に限られ、出力した JSON の Deployment が報酬カタログの環境変数・マウント・ボリュームだけを指定していることを確認してから、この2つの `apply` に `--force-conflicts` を追加します。

ビルド、pin、push、適用、ロールバックの順序と所有者確認は `CPP-CUTOVER-PROD.md` に従う。旧 `.github/workflows/backend-cicd.yml` との競合を避け、C++稼働中は旧C# workflowを無効に維持する。

## 接続・永続領域

Gatewayは `GATEWAY_PROGRESS_MODE=remote` 必須、既定クライアントUDPポート9050、metrics 9184。ProgressへのTLS、Redis共有状態、outbox lease、転送handoffの資格情報は既存Secretから供給する。値を文書やコマンド履歴へ転記しない。旧legacy永続化・fallbackは撤去済み（2026-11-17, `35c9aa55`）。

i3起動ラッパーは既存環境ファイルを読み、書き込み可能な `ZONE_OUTBOX_STORAGE_ROOT` を要求する。`ZONE_WORLD_PACK` と `SKILL_CATALOG_PATH` は選択releaseを参照し、ZoneManager到達を待ってから起動する。outbox・Guardian・Auth SQLite・Progress PostgreSQLはバイナリ更新と独立して保全する。

`deploy/docker/docker-compose.yml` と `deploy/k8s/` はC#定義として残っており、C++本番の直接起動入口ではない。Composeの外部Redis/PostgreSQL/TLS要件も維持されている。旧手順にあったDocker/Agones配備の実クラスタ成功は未確認: 本更新は静的照合のみ。

---


以下は配備資材全体の詳細。Composeと旧Unity Fleetは比較・検証用として残り、現行本番は冒頭のC++ overlayとi3 systemdを使う。

## 構成

| コンポーネント | 実体 | イメージ | 待ち受け |
|---|---|---|---|
| GatewayServer | C++20 (`server-cpp/gateway/`) | `seamless-gateway` | UDP 9050（クライアント接続先・公開）／ UDP 9051（ゾーン通信専用・非公開） |
| ProgressServer | C++20（`server-cpp/progress/` または `zonemanager/`） | `seamless-progress` | TCP 7080（Kestrel TLS、ClusterIP のみ） |
| ZoneManagerServer | C++20（`server-cpp/progress/` または `zonemanager/`） | `seamless-zonemanager` | TCP 7060（gRPC-Web + `/api/zones`） |
| ゾーンサーバー | C++20 (`server-cpp/zone/`)、旧Unity版も資材あり | `seamless-zoneserver` | UDP 10000（Gateway からのみ接続） |

接続経路: クライアント → Gateway(UDP 9050) → ゾーンサーバー(UDP)。ゾーンサーバーは起動時に ZoneManager へ gRPC-Web で自己登録し、5 秒間隔でハートビートを送る。

Gateway はクライアント用（9050）とゾーン用（9051）で **UDP ソケットを分けている**。
ゾーン用ポートは Gateway からの発信専用で着信を拒否し、クライアント用ポートへ届いたゾーン登録も
（サーバー間シークレットが正しくても）拒否する。公開するのは 9050 だけにすること。

進行データ（Status / Inventory / Quest / Skill / Guild）の DB authority は ProgressServer だけにある。
Gateway は remote mode で `https://progress:7080/` へ接続し、SQLite / PostgreSQL 接続文字列 / DB PVC を
持たない。C++ Progress はTLSを直接終端し（Kestrel名の環境変数は互換設定として受け取り）、外部公開・Ingress route は持たない。

外部公開前に `auth-secret` / `gateway-secret` / `auth-tls` を作ること（`deploy/k8s/secrets.example.yaml`）。
未作成のまま起動すると Auth と Gateway は終了コード 78 で停止する。

### コンテナ向け設定（環境変数 / 起動引数）

> 現行照合: 下表は既存の設定契約を保持する。C++ Gatewayの根拠は `server-cpp/gateway/src/config.cpp`。scene設定由来と書かれたZone既定値はUnity版の値で、C++本番では `deploy/i3-cpp/zone-launch` とreleaseのworld-pack/envを照合する（未確認: 各本番envの実値）。`PROGRESS_SERVICE_ADDRESS` はC++起動時に明示が必要。

| 対象 | 名前 | 既定値 |
|---|---|---|
| Gateway | `ZONEMANAGER_ADDRESS` | `http://localhost:7060` |
| Gateway | `GATEWAY_UDP_PORT` | `9050`（クライアント用。公開するのはこちらだけ） |
| Gateway | `GATEWAY_ZONE_UDP_PORT` | `9051`（ゾーン通信専用。Gateway からの発信だけに使い、着信は拒否する） |
| Gateway | `GATEWAY_DEFAULT_INITIAL_ZONE_NAME` | `Zone_Default`。初期ゾーン名を省略し従来の既定 ID `1` を送るクライアントの接続先。StarterTown 配備では `StarterTown`。1〜128文字、前後空白・制御文字は禁止。不正値は待受開始前に終了コード78で停止 |
| Gateway | `SEAMLESS_ADMIN_WORLD_STORE` | `admin-worlds`（作業ディレクトリ基準）。管理ワールドの永続保存先。リリースディレクトリが読取専用の場合は、既存データを保持する書込み可能な絶対パスを指定 |
| Gateway | `GATEWAY_GHOST_TRANSPORT` | `redis`。`direct` は Redis Stream を通さない単一 Gateway 専用の経路で、**replicas が 2 以上のときは使用禁止**。15 秒間ほかの Gateway がいないことを Redis で確かめてから有効になり、見つけた時点で `[ERROR]` を出して再起動まで `redis` へ戻る。C# 版 Gateway は検出できない。他の値は起動失敗 |
| Gateway | `GATEWAY_PROGRESS_HTTP_CONCURRENCY` / `GATEWAY_PROGRESS_POLL_HTTP_CONCURRENCY` | `16`（4〜128）/ `8`（1〜64）。Progress への前景要求と背景 poll の同時数 |
| Gateway | `GATEWAY_ENVIRONMENT` | `Production`（`Development` 以外では開発用の既定シークレットを拒否して起動しない） |
| Gateway | `AUTH_TOKEN_SECRET` / `GATEWAY_SERVER_SECRET` / `GATEWAY_CONNECTION_KEY` | 開発用の既定値。本番相当では Secret から必ず与える（`deploy/k8s/secrets.example.yaml`） |
| Gateway | `GATEWAY_PROGRESS_MODE` / `PROGRESS_SERVICE_ADDRESS` | `remote` / `https://progress:7080/`。Progress への HTTPS origin |
| Gateway | `PROGRESS_SERVICE_SECRET` / `GATEWAY_REDIS_CONNECTION_STRING` | Secret から必須。DB 接続文字列は渡さない |
| Gateway | `SSL_CERT_FILE` | `/run/seamless-progress-ca/ca.crt`。`SSL_CERT_DIR` は設定しない |
| Gateway / ゾーンサーバー | `ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS` | remote mode で必須。同じ値を使い、ゾーンが保持できる Active placement 上限に合わせる |
| ゾーンサーバー | `ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS` | remote mode で必須。現在認証済み Gateway transport の Zone 側上限であり、再接続切替の重複を含める。deployment の既定値は `8`（Gateway 2〜4 Pod と再接続の重複）。`docker-compose.yml` だけは `4`。Gateway へは渡さない |
| Gateway | `GATEWAY_MAX_REGISTERED_ZONES` | remote mode で必須。現在登録され得る Zone peer 数を宣言する |
| Progress | `PROGRESS_POSTGRES_CONNECTION_STRING` | Progress のみが Secret から受ける DB 接続文字列 |
| Progress / Gateway | `PROGRESS_SERVICE_SECRET` | 両 service が同じ Secret から受けるサービス間認証値 |
| Progress | `ASPNETCORE_Kestrel__Endpoints__Https__*` | `https://+:7080` と read-only `tls.crt` / `tls.key` |
| Auth | `AUTH_ENVIRONMENT` / `AUTH_TLS_TERMINATED_BY_PROXY` | `Production` / 未設定。平文 HTTP のままの外部公開を拒否する |
| ZoneManager | `ZONEMANAGER_GRPC_PORT` | `7060` |
| ゾーンサーバー | `GATEWAY_SERVER_SECRET` / `GATEWAY_CONNECTION_KEY`（環境変数）または `-serverSecret` / `-connectionKey`（起動引数） | シーン設定値（開発用）。Gateway と同じ値にする |
| ゾーンサーバー | `ZONEMANAGER_ADDRESS`（環境変数）または `-zoneManagerAddress`（起動引数。環境変数より優先） | シーン設定値（`http://localhost:7060`） |
| ゾーンサーバー | `-zoneName` / `-zonePort`（起動引数） | `Zone_Default` / `10000` |
| ゾーンサーバー | `-zoneIntId`（起動引数）または `ZONE_INT_ID`（環境変数。起動引数が優先） | シーン設定値（0〜255）。**同名ゾーンの各インスタンスで必ず別値**にする |
| ゾーンサーバー | `ZONE_ADVERTISE_HOST`（環境変数）または `-zoneAdvertiseHost`（起動引数。環境変数より優先） | 未設定（ZoneManager が gRPC 接続元 IP をそのまま使う）。NAT/SSH トンネル越しに登録する場合など、Gateway から到達可能なアドレスが接続元 IP と異なるときに指定する |

※ 上記はコード上の既定値。コンテナイメージ（Dockerfile の `ENV`）では `ZONEMANAGER_ADDRESS=http://zonemanager:7060` が既定になっている。

初期ゾーンの明示名（クライアントの `-initialZoneName`）は Gateway の既定名より優先します。
従来の ID `1` は既定要求を表す値のままです。StarterTown の runtime ID `21` へ変更する必要はありません。
Control Panel が選択して渡す初期ゾーン名もこの明示指定として扱います。設定変更後は Gateway を再起動してください。

管理ワールド保存先は起動時に作成・書込み確認を行い、失敗すると `SEAMLESS_ADMIN_WORLD_STORE` と解決済みパスを含む fatal メッセージで終了コード78になります。
別の保存先への自動退避・自動移行は行いません。既存配備では元の `admin-worlds` の絶対パスを指定するか、停止中にデータを移行してから設定を変更してください。

Windows Unity クライアントは HTTPS の証明書ピン留めを接続前に拒否し、対応する接続方法を表示します。
自己署名 Auth には、loopback の HTTP トンネル／リレー（リレー側で上流 TLS の証明書またはピンを検証）を使ってください。
またはクライアントが信頼する CA の証明書とホスト名を持つ HTTPS 接続先を使い、クライアントの証明書ピンを空にします。
自己署名 HTTPS のピンを空にするだけでは信頼されません。証明書検証の無効化や HTTP への自動降格は行いません。

## 1. イメージのビルド

> 現行照合: 本番C++イメージは冒頭記載の `deploy/docker/cpp.Dockerfile` と `deploy/pi/build-cpp-images-arm64.ps1` を使用する。下記C#・Unityのコマンドは残存する比較用資材のビルド方法であり、C++配備へ代用しない。

### バックエンド（C#比較用イメージ）

```bash
docker build -t seamless-auth        -f backend/gateway/AuthServer/Dockerfile .
docker build -t seamless-zonemanager -f backend/gateway/ZoneManagerServer/Dockerfile .
docker build -t seamless-gateway     -f backend/gateway/GatewayServer/Dockerfile .
docker build -t seamless-progress    -f backend/gateway/ProgressServer/Dockerfile .
```

### ゾーンサーバー（Unity）

先に Unity で Linux Dedicated Server をビルドする（Editor に **Linux Dedicated Server Build Support** モジュールが必要）。

```powershell
# Linux ビルドは CLI 専用（Editor のビルドウィンドウは Windows ビルドのみ）。
Unity.exe -batchmode -quit -projectPath unity -executeMethod BuildCli.BuildLinuxServer
# 出力: unity/Builds/LinuxServer/<シーン名>/ZoneServer.x86_64
```

その後リポジトリルートで:

```bash
docker build -t seamless-zoneserver \
  -f deploy/docker/zoneserver.Dockerfile \
  --build-arg SCENE=TestScene \
  unity/Builds/LinuxServer
```

シーン（ゾーン）ごとにイメージを分ける場合は、`--build-arg SCENE=Zone2` でコピー元を切り替え、あわせて `-t seamless-zoneserver-zone2` のようにタグも変えてビルドする。

## 2. ローカル実行（docker compose）

ローカル検証用 Auth は `AUTH_ENVIRONMENT=Development` で起動し、ホスト公開は `127.0.0.1:7070` に限定します。Compose 内の HTTP は暗号化されません。`AUTH_TOKEN_SECRET` は外部から必須で指定します。パネルは強い値を生成しますが、手動の Compose 補間は非空だけを確認するため、手動実行時は十分な強度の値を用意してください。Production や k3s の TLS 要件は別です。

```bash
cd deploy/docker
docker compose up --build -d                       # ZoneManager + Progress + Gateway（外部 Redis/PostgreSQL/TLS が必要）
docker compose --profile zoneserver up --build -d  # Linux ビルド済みならゾーンサーバーも起動
```

- ゾーンサーバーだけホスト側（Windows ビルド）で動かす場合は、そのまま `http://localhost:7060` に登録すればよい（7060 はホストへ公開済み）。
- 動作確認: `http://localhost:7060/api/zones` にゾーンが載り、クライアントを `localhost:9050` に向けて接続できること。

## 3. Kubernetes + Agones

> 現行照合: 本節のbase/Fleetコマンドは旧C#・Unity構成の検証用。C++本番に適用しない。C++候補Fleetは `deploy/agones-cpp/`、本番は `deploy/k8s-cpp-prod/` とi3 systemd。baseのSecret、容量、バックアップの契約はoverlayにも継承される。

### 前提

- クラスタに [Agones](https://agones.dev/site/docs/installation/) がインストール済み
- 上記 4 イメージがクラスタから pull できる（レジストリへ push するか、minikube/kind ならローカルイメージをロード）

※ マニフェストの `image:` はローカルクラスタ向けに `seamless-*:latest` + `imagePullPolicy: IfNotPresent` になっている。外部レジストリ運用では `registry/名前空間/イメージ:バージョンタグ` へ書き換え、`:latest` の使い回し（ノード上の古いイメージが再利用される）を避けること。

### 適用順

Progress 用の `progress-secret`、`progress-tls`、`progress-ca`、Redis 用の
`gateway-realtime-secret`、lease 用の `zone-outbox-lease-secret` を
`deploy/k8s/secrets.example.yaml` の手順で外部から作成してから、base を一括で適用する。
`event-network-capacity` ConfigMap は base の宣言値として Gateway と両 Zone Fleet に同じ A を渡し、
両 Zone Fleet だけに current Gateway transport 上限 P（既定 `8`、再接続の重複を含む）を渡し、Gateway だけに Z を渡す。
Fleet 数、Zone の placement 上限、または Zone が同時に保持する Gateway transport 上限を変えるときは、この ConfigMap も同時に更新する。

`deploy/k8s/backup-cronjob.yaml` は Auth の SQLite `auth.db` 専用である。Progress の外部 PostgreSQL は
この CronJob では保護しないため、外部 DB 運用のバックアップと復旧訓練を別途完了しておく。

```bash
kubectl apply -k deploy/k8s
kubectl apply -f deploy/agones/fleet-zoneserver.yaml
kubectl get gameservers   # Ready になることを確認
```

クライアントの接続先は `gateway` Service（UDP 9050）の外部 IP。

### Agones 連携の仕組み

> 現行照合: 以下のAgonesBridgeはUnity版のクラス名。C++対応は `server-cpp/zone/src/agones.cpp`。C++側のready/health/shutdownも、i3 systemd稼働でAgonesが存在すると仮定しない。

- ゾーンサーバーには [AgonesBridge](../unity/Assets/_Server/Scripts/AgonesBridge.cs) が入っており、Agones サイドカーが注入する `AGONES_SDK_HTTP_PORT` を検出したときだけ動作する（ローカルや compose では何もしない）。
  - ZoneManager への登録完了を待って SDK へ `/ready` を送信（成功するまで再試行）→ GameServer が `Ready` になる。登録自体もハートビート周期（5 秒）で成功するまで再試行される
  - 2 秒間隔で `/health` を送信（Fleet 側は `periodSeconds: 5, failureThreshold: 3`）
  - プロセス終了時に `/shutdown` を送信（ベストエフォート。送達前にプロセスが落ちても Agones の health 失効で回収される）
- ZoneManager が再起動して登録が消えた場合、ゾーンサーバーはハートビートの拒否を検知して自動で再登録する。
- ゾーンの割り当て（どのゾーンに何人入れるか）は従来どおり ZoneManager が行う。Agones は「ゾーンサーバー Pod の台数維持・死活監視・回収」を担当する分担になっている。

### 計画的終了（drain）とシームレス退避

> 現行照合: C++の停止判定は `server-cpp/zone/src/drain.cpp`。drain状態の取得は3秒間隔、退避待ちは60秒、その後outbox停止を開始して最大5秒待つ。Unityの `Application.wantsToQuit` はC++では使わず、終了シグナルを入力として同じ取消不能の停止へ進む。wave間隔のscene設定名・15秒上限はUnity版の契約（未確認: C++同等設定との対応）。

サーバーを計画的に停止する際、在席プレイヤーを**同名ゾーンの別インスタンスへ無切断で移送**してから終了できる。
既存のゾーン間シームレス移送機構（`docs/server_transition_flow.md`）を再利用する。

- **前提**: 同名ゾーンを 2 インスタンス以上動かし、各インスタンスの `-zoneIntId` を別値にする
  （`fleet-zoneserver.yaml` は Zone_Default を blue=`zoneIntId 1` / green=`zoneIntId 2` の 2 Fleet で並走させている）。
- **契機は 2 系統**（どちらも同じ退避処理に合流。`ZoneDrainController`）:
  - 運用者/自動化: `POST http://zonemanager:7060/api/zones/{zoneId}/drain`（`zoneId` は `/api/zones` に載る GUID）。
    制御パネルのゾーン表「drain」ボタンからも実行できる。**`.../undrain` で取り消せる**（誤操作の救済）。
    取り消しはゾーンサーバー側のポーリング（既定 3 秒間隔）で反映され、退避と終了判定が止まる。
    ただし在席 0 のインスタンスは drain 指定を検知した時点で即終了するため、実質的に取り消せない。
  - Pod 終了: `kubectl delete` やローリング更新で SIGTERM を受けると、`ZoneDrainController` が
    `Application.wantsToQuit` を保留し、自分を ZoneManager へ drain 申告してから退避を行う。
    **こちらは `undrain` では取り消せない**。保留しても `terminationGracePeriodSeconds` が切れれば
    SIGKILL されるため、途中で運用に戻しても中途半端な状態になるだけだから。
- ZoneManager は drain 中インスタンスを `GetZone` の割当候補から除外するため、新規ログインも退避転送も
  もう一方のインスタンスへ回る。在席 0 になると（または `drainDeadlineSec`=60 秒超過で残りを切断して）
  プロセスが終了し、AgonesBridge が `/shutdown` を送る。
- 退避先が 1 つも無い場合（同名ゾーンが自分だけ、退避先も drain 中など）、転送要求の再発行間隔は
  1 人も退避できないたびに倍化し `drainWaveMaxIntervalSec`（既定 15 秒）で頭打ちになる。
  誰か 1 人でも退出すれば既定間隔へ戻る。猶予を超えれば残りを切断して終了する点は変わらない。
- `terminationGracePeriodSeconds` は `drainDeadlineSec` より長くすること（マニフェストでは 90 秒）。
- ローリング更新の例: blue を drain → 退避完了で終了 → 新イメージで blue を再作成 → 同様に green を入れ替え。

### 設計上の注意

- **旧Agones Pod IP登録方式ではGatewayからPod IPへ到達できること。** ZoneManager にはゾーンサーバーの Pod IP が登録され、Gateway はその IP へクラスタ内 UDP で直接接続する。クラスタ外の Gateway から接続する構成にする場合は、Agones の割当ポート（`GameServer.status.address:port`）を ZoneManager に登録するよう拡張が必要。
- **ZoneManagerのbaseは `ZONE_REGISTRY_STORE=redis` で共有レジストリを使う。** `replicas: 1` はbaseの配備値であり、インメモリ実装による固定制約ではない。複数台への変更時は `deploy/k8s-multigateway/` の構成・到達性も確認する。
- **同名ゾーンの各インスタンスは `-zoneIntId` を必ず別値にする**（合成エンティティ ID の上位8bit / Gateway ルーティングの衝突回避、値域 1〜255）。ゾーンを増やすときは `fleet-zoneserver.yaml` のブロックを複製し、`metadata.name` / `-zoneName` / `-zoneIntId` を全体で一意になるよう変える。
- **プレイヤー移送は上記 drain で対応済み**だが、NPC の移送は対象外（退避先が自前で同等 NPC を生成する）。
- **SIGKILL 等の突発的なゾーン停止**でも、Gateway は接続を維持したまま同名の健全な代替ゾーンへ安全地点 `(0, 1.5, 0)` から自動復旧する。代替インスタンスが必要であり、クラッシュ直前の正確な位置・速度は復元できない。Gateway 自体の障害はこの復旧の対象外。

## 4. Pi k3s への自動デプロイの起動条件

> 現行照合: 以下は残存C# workflowの条件を説明する。C++本番へ切替後はworkflow無効化を維持するため、AUTO_DEPLOYだけを変えて再開しない。実workflow内のbranch制限も合わせて確認する。

`.github/workflows/backend-cicd.yml` の `build` と `deploy` ジョブは、次の条件を満たすときだけ動く。

```yaml
if: github.event_name == 'workflow_dispatch' || vars.AUTO_DEPLOY == 'true'
```

- `AUTO_DEPLOY` が未設定なら、`develop` への push では `test` と `deploy-config` だけが走る。イメージのビルドと Pi への適用は行わない。
- 手動起動（Actions の `workflow_dispatch`）では、従来どおり `build` と `deploy` まで進む。手動起動はブランチを選べ、選んだブランチの内容がデプロイされる。
- リポジトリ変数 `AUTO_DEPLOY` を `true` にすると、ワークフローの `paths` に当たる push のたびに自動デプロイする従来の動作に戻る。比較は大文字小文字を区別しないので、`TRUE` や `True` でも有効になる。止めるときは変数を削除するか `false` にする。
- この条件が入る前のコミットの実行を Actions の画面から再実行すると、当時のワークフロー（条件なし）で動き、`AUTO_DEPLOY` が未設定でもデプロイされる。古い実行を再実行しない。

切り替え方: GitHub の Settings → Secrets and variables → Actions → Variables で `AUTO_DEPLOY` を設定する（値は `true`）。未設定に戻せば自動デプロイを止められる。この変数は運用者が設定する。コードや文書に値を書かない。
