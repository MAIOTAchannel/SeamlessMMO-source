# 制御パネル（tools/control-panel）を remote 構成へ追随させる計画

作成日: 2026-09-17
対象: `tools/control-panel/server.js`（1244 行）/ `public/index.html`（650 行）
目的: 2026-09-16 に Pi 本番が remote 構成（gate 2、remote Gateway ×2、Redis / PostgreSQL / ProgressServer）へ
切り替わったのに対し、制御パネルは 2026-09-12 の artifact 分離時点の Legacy 前提のままである。
差分を棚卸しし、段階的に追随させる実装計画を示す。実装はこの文書では行わない。
2026-09-17: ユーザー判断 4 件を §5 に反映し、計画を確定した。

## 1. 現状の差分（調査結果）

### 1.1 サーバー構成の正（2026-09-16 時点）

| 要素 | 本番（Pi k3s / `deploy/k8s`） | E2E（`MultiGatewayTestCluster`） |
|---|---|---|
| Auth | `AuthServer` :7070 | 同左 |
| ZoneManager | `ZONE_REGISTRY_STORE=redis` + lease secret 3 種 + `ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID=true` | 同左 ×2 |
| Redis | `redis:6379`（zone registry / realtime / ghost topology / lease store） | Testcontainers `redis:7.4-alpine` |
| PostgreSQL | `progress-postgres`（canonical schema V5、cutover Ready） | Testcontainers `postgres:16-alpine` + `ProgressCanonicalSchema` 適用 |
| ProgressServer | `PROGRESS_RUNTIME_MODE=canonical`、Kestrel TLS :7080 | loopback HTTP `http://127.0.0.1:<port>` |
| Gateway | **remote artifact** `GatewayServer`、replicas 2、`GATEWAY_PROGRESS_MODE=remote`、`GATEWAY_REALTIME_STORE=redis`、`ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS` / `GATEWAY_MAX_REGISTERED_ZONES` 必須 | 同左 ×2 |
| ZoneServer | lease credential 2 種 + `ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS` + `ZONE_TRANSFER_HANDOFF_SECRET` + `SKILL_CATALOG_PATH` | FakeZone |

正本: `deploy/README.md`、`deploy/docker/docker-compose.yml`、`docs/pi-remote-migration-runbook_20260916.md`、
`docs/gate2-readiness-inventory_20260916.md`。

### 1.2 制御パネルの現状

| 項目 | 現状 | 影響 |
|---|---|---|
| Gateway | `CP_GATEWAY_PROJECT` 既定 `GatewayLegacyProofServer`（SQLite）。env 無指定で起動（開発用既定 secret） | 本番と別 artifact を試験している。remote でしか出ない挙動差（`gate2-readiness-inventory` §2）を検出できない |
| ProgressServer | **カタログに無い**（ビルド対象からも外れている） | remote Gateway を起動できない |
| Redis / PostgreSQL | 起動・存在確認・接続先設定のいずれも無い | 同上。ZoneManager の Redis registry も使えない |
| ZoneManager | env 無し（InMemory registry、lease HTTP 無効） | remote Zone outbox / lease 経路が動かない |
| ZoneServer | `-zonePort` / `-zoneIntId` / `-logFile` のみ。lease credential・handoff secret・skill catalog 無し | remote V2 転送（`TryConfigureProductionTransfer`）・outbox admission が無効のまま |
| Gateway 複数台 | `singleton: true`。UDP port 9050 / zone 9051 / metrics 固定 | マルチ Gateway の実機検証（`docs/multi-gateway-status_20260916.md` の未実施項目）に使えない |
| secret / 環境名 | 一切扱わない。全プロセスを env 無しで起動する | **今日すでに壊れている。** `GatewaySecurityOptions` / `AuthServerOptions` は環境名未設定を `Production` と見なし、開発用既定 secret を拒否する（`a1396d87`、2026-09-01）。2026-09-17 に実測: `GatewayLegacyProofServer.exe` も `AuthServer.exe` も env 無しで `[FATAL] ... 'Production'` → **exit 78**。ユーザー / マシン環境変数にも `DOTNET_ENVIRONMENT` 等は無い。つまりパネルの「全起動」は Auth と Gateway が即落ちる（`9312b6d0` の Legacy 切替は artifact 問題だけを直し、この問題は残った） |
| ビルド鮮度 | `_gwSrcMtime` は `backend/gateway/GatewayServer` を見るが起動するのは `GatewayLegacyProofServer` の exe。`ProgressServer` / `ProgressDomain` は監視対象外 | Legacy exe の鮮度は偶然一致（ソースは共有）。Progress は判定不能 |
| コメント | `server.js:41` の「protocol gate 2 まで起動しない」は gate 2 昇格（`64d7ef97`）で陳腐化 | 誤解を招く |
| ゾーン表 | `/api/zones` の中継 + drain / undrain | 変更不要（ZoneManager の HTTP API は増えていない） |

### 1.3 既存の参照実装

remote スタックをローカルで組み立てる手順は既に 3 箇所にある。パネルはこれらを流用する。

| 参照 | 内容 | 流用できる点 |
|---|---|---|
| `backend/gateway/E2ETests/MultiGatewayTestCluster.cs` | Redis / PG（Testcontainers）→ schema 適用 → Auth → Progress → ZM ×2 → GW ×2 | 起動順、env 一覧、`ProgressCanonicalSchema` の適用 SQL、待機条件（metrics port + `Gateway listening on UDP`） |
| `tools/run-adventure-vs00-e2e.ps1` §M-08 | `docker run --rm redis:7.4-alpine` / `postgres:16-alpine` を空きポートで起動 | Docker CLI 直叩きの最小形（Testcontainers 不要） |
| `deploy/trade-proof/Start-TradeProof.ps1` | Progress + PG + GW ×2 + Unity client ×2 の一括起動 | Unity client への `-gateway` / `-authServer` 引数の渡し方 |

## 2. 方針

1. **Legacy 経路は残す。** 既存の実機受入（vs10 checklist）と `docs/gantt-on-device-verification-procedure_20260916.md` は Legacy で書かれている。パネルに「プロファイル」を導入し、`legacy`（現状）と `remote`（新設）を切り替える。既定は当面 `legacy`、remote が安定したら既定を反転する。
2. **外部ストアは Docker CLI で起動する。** Testcontainers を Node へ持ち込まず、`docker run --rm -p <port>:6379 redis:7.4-alpine` / `postgres:16-alpine` を ManagedProc として扱う（vs00 M-08 と同じ）。Docker 未起動時はカタログに「要 Docker Desktop」を出して remote プロファイルの起動を拒否する。
3. **secret はパネルが生成し、ディスクへ書かない。** プロセス起動時にだけ env として注入する。表示もしない（AGENTS.md「機密情報の取り扱い」）。パネル再起動で secret が変わるため、Auth の `auth.db` は remote プロファイルでは run ごとの一時ディレクトリに置く（E2E と同じ）。
4. **依存パッケージ無しを維持する。** Node 標準モジュールのみ。PG の schema 適用は `ProgressSchemaMigration`（既存 .NET ツール）で行い、ツールが持たない cutover 状態の投入だけを `docker exec <pg> psql` で流す（3.3）。
5. **Progress は loopback HTTP。** `ParseProgressAddress` が loopback HTTP を許可しているため、ローカルでは TLS 素材を作らない。

## 3. 実装スライス

各スライスは独立して commit / レビュー可能な単位。上から順に積む。

### 3.0 S0: バグ修正 — Auth / Gateway が exit 78 で落ちる（小、develop 直接）

- `launchAuthServer` と Gateway の `spawnComponent` に `AUTH_ENVIRONMENT=Development` / `GATEWAY_ENVIRONMENT=Development` を渡す（`spawnComponent` に `env` 引数を足す。S2 で同じ引数を使う）。
  - Development にすると Auth は `AUTH_REQUIRE_HTTPS` 既定 false、Gateway は開発用既定 secret を受け入れる。Client / ZoneServer はシーン既定 secret のままで整合する。
- `sys` ログに「Development 環境で起動」を 1 行出す。
- 検証: パネルから ZoneManager → Auth → Gateway → ZoneServer → Client を起動し、ログイン → ゾーン参加まで通ること。これは `docs/gantt-on-device-verification-procedure_20260916.md` §0 の前提でもある。
- 該当手順書の §0 に「Development 環境で起動される」旨を追記。

### 3.1 S1: 現状の整理と鮮度判定の是正（小、Legacy 無影響）

- `server.js:41` の陳腐化コメントを更新（gate 2 昇格済み。remote は Redis / PG / Progress が要る、へ）。
- `refreshSrcMtimes()`:
  - Gateway の鮮度は `GatewayProject` に応じて `GatewayServer` + `GatewayLegacyProofServer` + `ProgressDomain` + `Shared` を見る。
  - `_progressSrcMtime` を追加（`ProgressServer` + `ProgressDomain` + `Shared` + `Protos`）。
- `buildBackend()` の `touchExes` に `ProgressServer.exe` を追加（slnx ビルドに含まれているか確認。含まれていなければ `dotnet build backend/gateway/ProgressServer` を追加）。
- 検証: パネル起動 → カタログの freshness が Legacy で従来どおり fresh/stale になること。

### 3.2 S2: プロファイルと secret 生成の骨組み（中、Legacy 無影響）

- `CP_PROFILE` env（`legacy` | `remote`、既定 `legacy`）と、UI ヘッダーのプロファイル切替（切替は全停止中のみ許可）。
- `secrets` モジュール（server.js 内の関数群で可）:
  - 起動時に `crypto.randomBytes` で `AUTH_TOKEN_SECRET` / `GATEWAY_SERVER_SECRET` / `GATEWAY_CONNECTION_KEY` / `PROGRESS_SERVICE_SECRET` / `ZONE_OUTBOX_LEASE_{ACTIVE,RECOVERY,VALIDATOR}_SECRET` / `ZONE_TRANSFER_HANDOFF_SECRET`（32 byte Base64） / `DUNGEON_ADMISSION_GATEWAY_TOKEN` / PG パスワードを生成。
  - `GatewaySecurityOptions` の制約（validator が他 secret と不一致、handoff が 32 byte）と `ZoneOutboxLeaseHttpOptions`（16〜512 文字、3 種相異）を満たす長さにする。
  - 値は `toJSON` / SSE / ログに一切出さない。`spawnComponent` の `sys` ログには env 名だけを出す。
- `spawnComponent(label, kind, exe, args, cwd, catalogKey, env)` に `env` 引数を追加（`{...process.env, ...env}`）。既存呼び出しは無変更。
- `ManagedProc.toJSON` に `profile` を含め、UI で表示。
- 検証: `CP_PROFILE=legacy` で既存動作が変わらないこと（Legacy 全起動 → Client 接続まで）。

### 3.3 S3: 外部ストア（Redis / PostgreSQL）の管理（中）

- カタログに `kind: 'store'` を追加: `redis`（:6379 既定、`CP_REDIS_PORT`）と `postgres`（:5432 既定、`CP_POSTGRES_PORT`）。`present` は `docker version` の成否で判定（起動時 1 回 + 手動再検出ボタン）。
- 起動: `docker run --rm --name seamless-cp-redis -p <port>:6379 redis:7.4-alpine`、`postgres:16-alpine`（`POSTGRES_USER=seamless` / `POSTGRES_PASSWORD=<生成>` / `POSTGRES_DB=seamless`）。停止は `docker stop <name>`（`taskkill` では docker CLI しか止まらない）。`stopCluster` / 親プロセス監視の終了経路にも `docker stop` を入れる。
- パネル起動時に同名コンテナが残っていれば `docker rm -f` してから起動（前回の異常終了対策）。
- PG の schema 適用（ProgressServer が起動時に要求する canonical V5 + cutover Ready 状態）— **決定: `ProgressSchemaMigration` を呼ぶ**:
  - ツールの契約（`backend/gateway/ProgressSchemaMigration/Program.cs`）: `apply`（空 DB に V1 を作る）→ `apply --to-version 2` → `3` → `4` → `5`。V2 以降は `trade_proof.progress_cutover_state = Ready` と `progress_cutover_operation.phase = Completed`（batch manifest 一致）、V4 以降はさらに `guild_cutover_state = Ready` を要求する。この「Ready 行」を入れる手段はツールに無く、Pi でも手で流した（`docs/pi-remote-migration-runbook_20260916.md` §54-55）。
  - パネルの手順（`applyProgressSchema()`）:
    1. `dotnet exec backend/gateway/ProgressSchemaMigration/bin/Release/net10.0/ProgressSchemaMigration.dll status --expect-version 5` が `SchemaReady` なら終了（2 回目以降の起動）。
    2. `apply`（V1）。
    3. `docker exec seamless-cp-postgres psql -U seamless -d seamless -v ON_ERROR_STOP=1` へ stdin で cutover Ready 行を投入（`MultiGatewayTestCluster.cs:135-146` と同じ 4 文。manifest は固定文字列 `sha256("seamless-control-panel-fresh-install")`）。**SQL はこの 4 文だけ**で、DDL は一切パネルに置かない。
    4. `apply --to-version 2` → `3` → `4` → `5`。各段で終了コード 0 と `SchemaApplied` / `SchemaReady` を確認し、失敗時は Progress を起動せずログに残す。
  - 接続文字列は `PROGRESS_POSTGRES_CONNECTION_STRING` env でツールへ渡す（引数・ログに出さない）。
  - ツールは `buildBackend()` の slnx ビルドに含める（含まれていなければ `dotnet build` を追加）。`dotnet run` はビルドを伴うので使わず `dotnet exec <dll>` で起動する。
  - 後続案（このスコープ外）: ツールに `apply --fresh-install --to-version 5` を足せば手順 3 の psql が消え、Pi の runbook も短くなる。backend 変更なので別スライスとしてユーザー判断。
  - PG は `docker run` 時に named volume を付けず `--rm` で毎回空にする（開発機の進行データは使い捨て。残したければ `CP_POSTGRES_VOLUME=<name>` で named volume を指定でき、その場合は手順 1 の `status` で短絡する）。
- 検証: `remote` プロファイルで Redis / PG が起動し、`docker ps` に載り、パネル停止で消えること。PG に `trade_proof.progress_schema_state` が入ること。

### 3.4 S4: ProgressServer と remote Gateway（中〜大）

- カタログに `progress`（`kind: 'progress'`、:7080 既定 `CP_PROGRESS_PORT`）を追加。env: `ASPNETCORE_URLS=http://127.0.0.1:<port>`、`PROGRESS_RUNTIME_MODE=canonical`、`PROGRESS_SERVICE_SECRET`、`PROGRESS_POSTGRES_CONNECTION_STRING`。待機は TCP port + `GET /health`。
- Gateway を remote プロファイルでは `GatewayServer` exe で起動（`CP_GATEWAY_PROJECT` は上書き用に残す）。env は `MultiGatewayTestCluster.StartGateway` の remote 分岐をそのまま（`GATEWAY_ENVIRONMENT=Production`、`GATEWAY_PROGRESS_MODE=remote`、`GATEWAY_ID`、`GATEWAY_REALTIME_STORE=redis`、`GATEWAY_REDIS_*`、`PROGRESS_SERVICE_ADDRESS`、lease validator、handoff、`ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS`、`GATEWAY_MAX_REGISTERED_ZONES`、catalog path 4 種）。
  - `ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS` / `GATEWAY_MAX_REGISTERED_ZONES` は `deploy/k8s/event-network-capacity.yaml` の値を既定にし、`CP_*` env で上書き可能にする（Zone と同じ値を配る必要がある）。
- ZoneManager を remote プロファイルでは `ZONE_REGISTRY_STORE=redis` + lease secret 3 種 + `ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID=true` で起動。
- Auth を remote プロファイルでは `AUTH_ENVIRONMENT=Production` + `AUTH_TLS_TERMINATED_BY_PROXY=true` + 生成 `AUTH_TOKEN_SECRET` + 一時 `AUTH_DB_PATH` で起動。
- 起動順（`startCluster`）: Redis → PG → schema → Auth → Progress → ZoneManager → Gateway → Zone → Client。待機は E2E と同じ条件。
- 検証: remote 全起動で Gateway が exit 78 にならず `Gateway listening on UDP` を出す。ZoneManager `/api/zones` が Redis 経由で応答する。

### 3.5 S5: ZoneServer / Client の remote 対応（中）

- `launchZoneServer` / `launchZoneServerInEditor` に env を渡す: `GATEWAY_SERVER_SECRET` / `GATEWAY_CONNECTION_KEY`（生成値）、`ZONEMANAGER_ADDRESS`、`ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL` / `RECOVERY_CREDENTIAL`、`ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS`、`ZONE_TRANSFER_HANDOFF_SECRET`、`SKILL_CATALOG_PATH=backend/gateway/GatewayServer/skills.json`。
  - **要確認**: `ZONE_OUTBOX_STORAGE_ROOT` と `ZONE_OUTBOX_LEASE_ADDRESS` はシーン側 SerializeField（`GatewayConnector.cs:46-47`）が既定。`fleet-zoneserver.yaml` も設定していないため、シーンの値がローカルで妥当か（storage root が書込可能な場所か）を S5 着手時に確認する。
  - Editor 起動（`ControlPanelCli.StartZoneServer`）でも同じ env が Editor プロセスへ届く（Unity は環境変数を継承する）。
- Client: `SEAMLESS_AUTH_SERVER` / `SEAMLESS_GATEWAY` / `GATEWAY_CONNECTION_KEY` を env で渡す。secret が生成値になるため、これが無いと接続できない。
- 検証: remote プロファイルで Client がログイン → ゾーン参加 → ゾーン間移動。Legacy プロファイルで従来の引数のまま動くこと。

### 3.6 S6: マルチ Gateway（中）

- `gateway` を `singleton: false, multi: true` にし、`count` で N 台起動。台ごとに `GATEWAY_UDP_PORT`（9050, 9060, …）/ `GATEWAY_ZONE_UDP_PORT` / `GATEWAY_METRICS_PORT` / `GATEWAY_ID=cp-gateway-<n>` を割り当てる（`nextZonePort` と同じ採番方式）。
- Client 起動時に接続先 Gateway を選べるようにする（カタログ行のセレクト。既定は #1）。
- Legacy プロファイルでは 1 台固定のまま（Legacy は共有 Redis を持たないため 2 台にすると壊れる）。
- 検証: remote で GW ×2 → Client ×2 を別 GW に接続 → Chat / Party が届く（`docs/multi-gateway-status_20260916.md` の未実施項目「実クライアント 2 台」の環境になる）。

### 3.7 S7: 文書と後始末（小）

- `tools/control-panel/README.md`: プロファイル、`CP_*` env 一覧、Docker Desktop 前提、secret の扱いを追記。
- `tools/README.md`: 一行追記。
- `docs/gantt-on-device-verification-procedure_20260916.md` などパネル前提の手順に「Legacy プロファイルで実施」を明記。
- 既定プロファイルを `remote` に反転するかは、S5 の検証結果を見てユーザーが決める（§5）。

### 3.8 S8: ターゲット抽象と Docker ターゲット（中）

ユーザー要件（2026-09-17 追加）: パネルは **k3s（Pi）と Docker 上のサーバーも管理**できる必要がある。
ローカルプロセス・Docker コンテナ・k3s Pod を同じ UI（状態 / ログ / 負荷 / 起動停止 / ゾーン表 / drain）で扱う。

- `server.js` に「ターゲット」の層を入れる。現行のプロセス管理は `local` ターゲットとして残し、共通インターフェースを切る:
  - `list()` → `[{ key, label, kind, state, replicas, ready, image, cpu, mem, uptime }]`
  - `logs(key)` → 追尾プロセスを ManagedProc（`kind: 'remote-log'`）として起動し、既存の `pushLog` / SSE に流す（画面側は無変更で済む）
  - `start(key)` / `stop(key)` / `restart(key)` / `scale(key, n)`
  - `zoneManagerUrl()` → ターゲット内の ZoneManager `/api/zones` へ到達する URL（ゾーン表と drain を流用）
- `docker` ターゲット（Docker Desktop）:
  - 対象は `deploy/docker/docker-compose.yml` のスタック（`docker compose -f ... ps --format json` / `up -d <svc>` / `stop <svc>` / `restart <svc>` / `logs -f <svc>`）と、S3 で起動する単独コンテナ（Redis / PG）。**S3 の Redis / PG 管理はこのアダプタで実装し、単独の `docker run` 経路は作らない。**
  - 負荷は `docker stats --no-stream --format json` を `pollMetrics` に統合。
  - compose の `:?required` env はパネルが S2 の生成 secret から与える。compose 内の Gateway → Progress は `https://progress:7080/` で loopback ではないため HTTP に落とせず、TLS 素材（`PROGRESS_TLS_DIRECTORY` / `PROGRESS_CA_FILE`）が要る。**決定: run ごとに `docker run --rm -v <tmp>:/out alpine/openssl` で自己署名 CA + SAN `progress` のサーバー証明書を生成**し（Node 標準モジュールだけでは X.509 を作れない。Docker 前提なので openssl もコンテナで賄う）、一時ディレクトリを bind する。compose 用の schema 適用は S3 と同じ `applyProgressSchema()` を、`docker exec <compose の pg>` に向けて使う。
  - ZoneManager は `7060` をホストへ公開しているので、ゾーン表は `http://127.0.0.1:7060` のまま。
- UI: ヘッダーにターゲット切替（`local` / `docker` / `k3s`）。カタログ表・プロセス表・ゾーン表はターゲットごとに描画。
- 検証: Docker Desktop 上で compose の zonemanager / auth を起動・停止・ログ表示でき、`docker ps` と一致すること。

### 3.9 S9: k3s ターゲット — 状態 / ログ / 負荷 / scale / restart（中〜大）

- 実行手段（**決定: ssh 経由 kubectl**。Pi の kubeconfig を Windows へ複製する案は不採用 — 6443 を LAN へ開ける必要があり、クラスタ管理者資格を PC 側にも複製することになる。ssh 鍵は既に登録済みで追加の露出が無い）。2026-09-17 に実測: `ssh -o BatchMode=yes maiota@192.168.0.71 'KUBECONFIG=/home/maiota/.kube/config kubectl ...'` が鍵認証で非対話に通り、`get deploy,sts,svc,pods`、`top pods`（metrics-server あり）が返る。Windows 側の `~/.kube/config` は docker-desktop コンテキストのみで Pi は入っていない。
  - 設定: `CP_K3S_SSH=maiota@192.168.0.71`、`CP_K3S_KUBECONFIG=/home/maiota/.kube/config`、`CP_K3S_NAMESPACE=default`。未設定なら k3s ターゲットは非表示。
  - `kubectl` 呼び出しを 1 関数（`runKubectl(args)`）に集約し、`ssh` 実行と将来のローカル kubeconfig（`--context`）を差し替えられるようにする。ssh 引数は配列で渡し、シェル展開を避ける。
- 対象ワークロード（`deploy/k8s` と一致）: Deployment `auth` / `gateway`（replicas 2）/ `progress` / `redis` / `zonemanager`、StatefulSet `progress-postgres`。`kubectl get deploy,sts -o json` と `get pods -o json` をポーリング（既定 5 秒。SSH 往復があるのでローカルの 2 秒より長く）。
- 操作:
  - `scale`（`kubectl scale deploy/<name> --replicas=N`）、`restart`（`rollout restart`）、`stop` = `scale 0` / `start` = 元の replicas へ（元値は manifest の値をパネルが保持）。
  - **決定: パネルが許す操作は次の 4 群まで。**
    | 群 | 操作 | 理由 |
    |---|---|---|
    | 観測 | `get`（deploy / sts / pods / svc / ingress / events）、`top pods`、`logs -f`、`describe` | 読み取りのみ |
    | 台数 | `scale`（0〜manifest 値の 2 倍まで。ZoneManager は 1 固定で UI からも増やせない） | 可逆。ZoneManager は in-memory / 単一前提 |
    | 再起動 | `rollout restart`、`rollout status` | 同じ image で Pod を作り直すだけ。drain と組み合わせて計画停止に使う |
    | ゾーン | `/api/zones` の drain / undrain（S10、port-forward 経由） | 既存のローカル機能と同じ |
  - **やらないこと**: `apply` / `delete`（Pod 単位も含む）/ `set image` / `rollout undo` / secret・ConfigMap の読み書き / `exec` / PVC 操作 / `sudo` を要する作業（image import）。image の変更は CI（`backend-cicd.yml`）を唯一の経路に保ち、パネルからは触らない。誤って Pod を消したい場面は `rollout restart` で足りる。
  - 操作系（scale / restart / drain）はブラウザー側で確認ダイアログを出し、`sys` ログに「誰が何を」ではなく「いつ何を」を残す（パネルは単一ユーザー前提）。
- ログ: `kubectl logs -f --tail=200 --prefix deploy/<name>`（Deployment 単位、全 Pod）を ManagedProc として追尾。停止で ssh 子プロセスを kill。
- 負荷: `kubectl top pods` を `pollMetrics` に統合（CPU は millicore → % 換算せず m 表示のままにする）。
- 検証: パネルから Pi の 5 Deployment + 1 StatefulSet の状態が見え、`gateway` のログが流れ、`scale 2 → 1 → 2` が反映されること。

### 3.10 S10: k3s ターゲットのゾーン表と drain（小〜中）

- Pi の `zonemanager` は ClusterIP のみ（外部公開なし）。`ssh -L 17060:zonemanager:7060`（`-N`）または `kubectl port-forward svc/zonemanager 17060:7060` を ManagedProc として張り、`fetchZones` / `postToZoneManager` の URL をターゲットごとに切り替える。
- Pi には ZoneServer が無い（arm64 非対応）ため、ゾーン表は「ローカルで起動した ZoneServer を Pi の ZoneManager に登録する」構成で意味を持つ。ローカル ZoneServer の `-zoneManagerAddress` をターゲットの URL（port-forward 経由）にする起動オプションを S5 の env 経路に足す。
- 検証: port-forward 越しに `/api/zones` が読め、drain / undrain が Pi の ZoneManager に届くこと。

### 3.11 S11: 文書（小）

- `tools/control-panel/README.md` にターゲット 3 種、`CP_K3S_*` / `CP_DOCKER_*` env、SSH 鍵前提、パネルが行わない操作（apply / delete / secret）を明記。
- `deploy/pi/README.md` から「日常の状態確認はパネルで可能」への参照を 1 行追加。

## 4. 規模と順序

| スライス | 変更行数の目安 | 依存 | リスク |
|---|---|---|---|
| S0 | 15 | 無 | 低（最優先。今は全起動が成立しない） |
| S1 | 30 | S0 | 低 |
| S2 | 120 | S1 | 低（Legacy 無影響を検証） |
| S3 | 200 | S2 | 中（Docker / schema 適用手段の確認） |
| S4 | 150 | S3 | 中（remote Gateway の起動条件） |
| S5 | 100 + Unity 側確認 | S4 | 中（シーン既定値の妥当性） |
| S6 | 120（UI 含む） | S5 | 低 |
| S7 | 文書のみ | S6 | 低 |
| S8 | 250（UI 含む） | S2 | 中（ターゲット抽象の設計） |
| S9 | 250 | S8 | 中（SSH 往復・kubectl 出力の解析） |
| S10 | 80 | S9, S5 | 低 |
| S11 | 文書のみ | S10 | 低 |

S0 はバグ修正なので develop で直接直す。S1〜S2 は Legacy に影響しないので先に develop へ入れてよい。
その後は 2 系統に分かれる（どちらも S2 に依存し、互いには依存しない）:

- 系統 A `feature/control-panel-remote-profile`: S3 → S4 → S5 → S6 → S7（ローカルで remote スタックを組む）
- 系統 B `feature/control-panel-targets`: S8 → S9 → S10 → S11（Docker / k3s 上の既存サーバーを管理する）

**推奨順は S0 → S1 → S2 → 系統 B（S8, S9）→ 系統 A → S10。** 理由: Pi の本番は既に remote で稼働しており、
今日いちばん足りないのは「稼働中のものを見る手段」。系統 A はローカルに同じ構成を再現する作業で、
Docker アダプタ（S8）を先に作ると S3 がそれに乗れる。S10 は両系統の合流点。
系統 A の S5 検証（remote で Client がゾーン間移動できる）を通してからマージする方針は変わらない。

## 5. 決定事項（2026-09-17 ユーザー判断）

| # | 論点 | 決定 | 反映先 |
|---|---|---|---|
| 1 | PG schema の適用手段 | `ProgressSchemaMigration` を呼ぶ。ツールが持たない cutover Ready 行だけ `docker exec psql` で 4 文投入 | 3.3 |
| 2 | Redis / PG の起動 | Docker Desktop 前提。ネイティブ Redis / PG の接続先指定は作らない | 3.3 / 3.8 |
| 3 | k3s への到達 | ssh 経由 kubectl（鍵登録済み）。kubeconfig 複製・6443 公開はしない | 3.9 |
| 4 | k3s で許す操作 | 観測 / scale / rollout restart / drain の 4 群。apply・delete・set image・secret・exec は不可 | 3.9 |

残る小さな判断（実装中に決めてよい、最終報告で伝える）:

- Auth の `auth.db`: remote プロファイルは生成 secret + run ごとの一時 DB を既定にし、`CP_AUTH_DB_PATH` で固定可能にする（3.4）。
- 既定プロファイル: 当面 `legacy`。S5 の検証後に反転を提案する（3.7）。

## 6. 調査で見つかった付随事項（このスコープ外）

- `server.js` の `refreshSrcMtimes` が `GatewayServer` ディレクトリしか見ないため、`ProgressDomain` の変更で Legacy exe が stale にならない（S1 で修正）。
- `deploy/k8s/gateway.yaml` の `sessionAffinity` 未設定（`multi-gateway-status` 既知）はパネルと無関係。
- 2026-09-17 の `kubectl top pods`（Pi）: `gateway` 2 Pod がクライアント 0 でも各 **845m CPU**（auth 2m、他は小）。`GATEWAY_LOOP_SLEEP_MS` 未設定のビジーループと思われる。Pi の熱・電力に効くので別途確認する（`perf-baseline-and-loadtest` の「99.4% が待機」と整合）。
- Pi の `auth` Service は ClusterIP で、外部到達は traefik Ingress `auth-ingress`（host `auth.example.com`、80/443）経由。memory の「auth :7070(LB)」は古い。パネルの k3s ターゲットで Ingress も一覧に出すと状況が分かりやすい（S9 の `get` に `ingress` を足すだけ）。
