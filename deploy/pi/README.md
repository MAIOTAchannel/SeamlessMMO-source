# Raspberry Pi (k3s) デプロイ手順

backend の .NET 3 サーバー（AuthServer / GatewayServer / ZoneManagerServer）を
Raspberry Pi(ARM64) の k3s に取り込み、監視（Uptime Kuma + Prometheus/Grafana）で
動作状況を可視化するための手順一式。

> **日常の運用管理:** クラスタ状態の確認、Pod 負荷（CPU / メモリ）、ログ追尾、scale、再起動は [制御パネル](../../tools/control-panel/README.md)（`k3s` ターゲット）から Web UI で直接行えます。

> **ZoneServer（Unity）は対象外。** Unity の Linux Dedicated Server は x86_64 専用ビルド
> （`ZoneServer.x86_64`）で ARM64 の Pi では動かないため、ここには含めない。
> ZoneServer を動かす場合は別途 x86_64 マシンで起動し、Pi 上の ZoneManager(7060) へ登録する。remote Gateway へ接続する場合は
> [`run-local-zoneserver-remote.ps1`](run-local-zoneserver-remote.ps1) を使い、`-MaxCurrentGatewayPeers 4`（既定値）で現在 transport と再接続中 transport の重複を許容する。

## 構成

| コンポーネント | 種別 | 公開 | 監視 |
|---|---|---|---|
| ZoneManager | .NET / Deployment | ClusterIP 7060 | Uptime Kuma(`/api/zones`) + Grafana |
| Auth | .NET / Deployment + PVC | ClusterIP 7070 + Ingress(TLS) | Uptime Kuma(`/api/auth/stats`) + Grafana |
| Gateway | .NET / Deployment | LoadBalancer 9050/UDP | Grafana（Pod 死活・CPU/メモリ） |
| Uptime Kuma | 監視 UI | LoadBalancer 3001 | — |
| Prometheus+Grafana | 監視 | Grafana LoadBalancer | — |

auth と gateway は Secret `auth-secret`（`AUTH_TOKEN_SECRET`）を共有し、トークンをステートレス検証する。

## 手順

### 1. イメージを arm64 ビルドして tar 化（このPC = Windows/amd64）

```powershell
pwsh deploy/pi/build-images-arm64.ps1
# -> deploy/pi/images/seamless-{auth,gateway,zonemanager}-arm64.tar
```

### 2. Pi へ転送

`deploy/` ツリーと `deploy/pi/images/*.tar` を Pi にコピーする（例）:

```bash
rsync -av deploy/ pi@raspberrypi.local:~/seamless/deploy/
```

### 3. Pi 上でデプロイ

```bash
cd ~/seamless
chmod +x deploy/pi/import-and-deploy.sh
./deploy/pi/import-and-deploy.sh
```

スクリプトが行うこと:
1. `sudo k3s ctr images import` で 3 イメージを containerd(k8s.io) へ取り込む
2. `auth-secret` を（無ければランダム生成で）作成
3. zonemanager → auth → gateway を適用し rollout 完了を待つ
4. Uptime Kuma と kube-prometheus-stack を導入

> helm 未導入なら先に:
> `curl -fsSL https://raw.githubusercontent.com/helm/helm/main/scripts/get-helm-3 | bash`
> リソースの厳しい Pi なら監視なしで入れて後追い可: `./deploy/pi/import-and-deploy.sh --no-monitoring`

### 4. 確認

```bash
kubectl get pods -A
kubectl get svc -A            # LoadBalancer の EXTERNAL-IP(=Node IP) を確認
```

- **クライアント接続先**: Auth=`https://auth.mmo.lan`、Gateway=`192.168.0.71:9050/UDP`
  - Auth の Service は `ClusterIP`（`deploy/k8s/auth.yaml`）。平文 7070 を外へ出さない方針のため、
    外部からは `auth-ingress` が TLS 終端したうえで到達する。`networkpolicies.yaml` も外部からの
    7070 直接アクセスを遮断する。**`192.168.0.71:7070` へは繋がらない。**
  - LAN 内の DNS が無い場合、Unity を実行する PC の hosts に次を追加する:
    `192.168.0.71 auth.mmo.lan`
  - Ingress 用の LAN 証明書を用意し、証明書ファイルと秘密鍵をリポジトリへ追加せず、Pi 上で Secret を作成する:
    `kubectl create secret tls auth-tls --cert=/home/maiota/seamless/tls/fullchain.pem --key=/home/maiota/seamless/tls/privkey.pem -n default`
  - 自己署名証明書を使う開発機では、証明書の SHA-256 fingerprint を
    `SEAMLESS_AUTH_CERT_SHA256` に設定して明示的にピン留めする。通常の証明書検証も維持されるため、
    fingerprint は Secret の証明書から取得し、変更時はクライアント側も更新する。
  - Gateway へ接続するクライアントは `GATEWAY_CONNECTION_KEY` と同じ値を持つ必要がある。
    **これは秘密ではなくプロトコル定数**で、認証は auth token が行う。全クライアントに同梱される値なので、
    利用者に入力させるのではなく**クライアントのビルド設定へ埋める**こと。開発機では環境変数か
    `-connectionKey` 引数で上書きできる。位置づけの詳細は `deploy/k8s/secrets.example.yaml`。
- **Uptime Kuma**: `http://<NodeIP>:3001` → 管理者作成後、以下のモニターを追加
  - Auth: HTTP `http://auth.default.svc.cluster.local:7070/api/auth/stats`
  - ZoneManager: HTTP `http://zonemanager.default.svc.cluster.local:7060/api/zones`
- **Grafana**: `http://<NodeIP>:30030` / user `admin`
  （k3s 同梱の traefik が host port 80 を専有するため、Grafana は LoadBalancer ではなく NodePort 30030 で公開）
  - パスワード: `kubectl -n monitoring get secret kube-prom-grafana -o jsonpath='{.data.admin-password}' | base64 -d; echo`
  - 既定ダッシュボード「Kubernetes / Compute Resources / Pod」等で各 Pod の CPU・メモリ・再起動を確認

## CI/CD（GitHub Actions + GHCR + self-hosted runner）

ビルドと Pi へのデプロイは、Actions の手動起動（`workflow_dispatch`）か、リポジトリ変数 `AUTO_DEPLOY` が `true` のときの `develop` への push（`backend/**` などの変更時）で動く。`AUTO_DEPLOY` が未設定なら、push ではテストとマニフェストの検証だけが走り、デプロイはしない。起動条件と切り替え方は [deploy/README.md](../README.md) の「4. Pi k3s への自動デプロイの起動条件」にある。

```
手動起動、または AUTO_DEPLOY=true での push
     → [CI: self-hosted の windows-ci runner] テストの後、arm64 イメージを GHCR(private) へ push
     → [CD: Pi の self-hosted runner] GHCR から pull して kubectl set image
```

ワークフロー: [.github/workflows/backend-cicd.yml](../../.github/workflows/backend-cicd.yml)

### 一度だけの前提セットアップ

**A. Pi に self-hosted runner を登録**（ラベル `pi`）

```bash
# 登録トークンを取得（gh 認証済み端末で。短期有効）
gh api -X POST repos/MAIOTAchannel/SeamlessMMO/actions/runners/registration-token --jq .token
# Pi 上で
./deploy/pi/setup-github-runner.sh <上で取得したトークン>
# 常駐サービス化（sudo）
cd ~/actions-runner && sudo ./svc.sh install $(whoami) && sudo ./svc.sh start
```

**B. k3s に GHCR 読取用 imagePullSecret を作成**（private イメージ pull 用）

GitHub で `read:packages` スコープの PAT を発行し、Pi 上で:

```bash
kubectl create secret docker-registry ghcr-pull \
  --docker-server=ghcr.io \
  --docker-username=MAIOTAchannel \
  --docker-password=<GHCR_READ_PAT> \
  -n default
```

以降は、Actions 画面の `workflow_dispatch` で手動起動すれば、ビルド→GHCR→Pi 反映まで進む。リポジトリ変数 `AUTO_DEPLOY` を `true` にした場合だけ、`develop` への push でも同じ流れが自動で動く。

> 初回のみ、GHCR のパッケージがまだ無い状態で CD が走ると pull に失敗する。CI(build)が
> 一度成功して GHCR にイメージが載ってから CD が動くよう `needs: build` にしてあるので順序は担保済み。
> imagePullSecret(B) を作る前にデプロイを起動すると ImagePullBackOff になるため、A・B を先に済ませること。

**C. Windows PC に self-hosted runner を登録**（ラベル `windows-ci`、CI の test/build 用）

CI の test（.NET ビルド＆テスト）と build（Docker イメージビルド＆GHCR push）は
Windows セルフホストランナー（ラベル `windows-ci`）で実行する。

前提:
- .NET 10 SDK、Git、Docker Desktop（WSL2 バックエンド）をインストール済みであること
- PC がスリープしない電源設定にしておくこと

```powershell
# 登録トークンを取得（gh 認証済み端末で。短期有効なので直前に取得すること）
gh api -X POST repos/MAIOTAchannel/SeamlessMMO/actions/runners/registration-token --jq .token
# ノート PC 上で
.\deploy\windows-runner\setup-github-runner-windows.ps1 -Token <上で取得したトークン>
# 管理者 PowerShell でサービス化
cd $env:USERPROFILE\actions-runner
.\svc.cmd install
.\svc.cmd start
```

セットアップスクリプト: [`deploy/windows-runner/setup-github-runner-windows.ps1`](../windows-runner/setup-github-runner-windows.ps1)

初回実行（2026-09-16、NOTE-SERVER）で分かった追加要件:

- **Git が runner サービスの PATH に無いと** `actions/checkout` が REST の zip 取得へ落ち、深い Unity パスの展開で失敗する。
  Git for Windows を「システム PATH に追加」で入れ、`git config --system core.longpaths true` を設定してから
  サービスを再起動する（`.\svc.cmd stop` → `.\svc.cmd start`）。
- Windows の長いパスを有効にする: 管理者 PowerShell で
  `New-ItemProperty -Path HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem -Name LongPathsEnabled -Value 1 -PropertyType DWORD -Force`。
- Progress / E2E の Testcontainers と build ジョブの buildx は **Docker Desktop が起動している**ことが前提。
  サービス実行ユーザーが Docker を使えるよう、runner はサービスではなく `run.cmd` をログオン中のユーザーで動かす方が確実。
- `shell: bash` の step は Git for Windows の bash を使う。

## アプリ & インフラメトリクス（Prometheus 計装）

backend 3サーバー（prometheus-net）および ZoneServer（Unity）の `/metrics` を Prometheus に取り込み、
Grafana ダッシュボード「SeamlessMMO / Backend」（`deploy/k8s/monitoring/grafana-dashboard.yaml`）で
アプリメトリクスとインフラメトリクス（CPU、スロットリング、メモリ、PVC、ディスク遅延、UDPドロップ）を一括可視化する。

| サーバー | メトリクス経路 | 独自メトリクス / 収集対象 |
|---|---|---|
| Auth | Service `auth:7070` `/metrics` (ServiceMonitor) | `auth_users_total`, `auth_operations_total`, .NET GC |
| ZoneManager | Service `zonemanager:7060` `/metrics` (ServiceMonitor) | `zonemanager_zones_total` / `_zone_servers_total` / `_players_total`, .NET GC |
| Gateway | Service `gateway-metrics:9184` `/metrics` (ServiceMonitor) | `gateway_client_sessions`, `gateway_loop_*`, UDP/中継統計, .NET GC |
| ZoneServer | Pod TCP 11000 `/metrics` (PodMonitor) | `zoneserver_frame_interval_seconds`, `zoneserver_ticks_total`, interest/ghost 統計 |
| インフラ | cAdvisor / node-exporter / kubelet / ksm | CPU, CFS throttling, memory working set, PVC 容量, ディスク遅延, UDP socket drops |

- **スクレイプ設定**: `deploy/k8s/servicemonitors.yaml` に ServiceMonitor 3種および Agones 用 PodMonitor 1種を定義（`release: kube-prom`）。
- **アラートルール**: `deploy/k8s/monitoring/prometheus-rules.yaml`（`PrometheusRule`）で CPU スロットリング比率 > 1%（SLO §7）、Pod メモリ > 90%、PVC 残容量低下、ディスク書き込み遅延、UDP 受信バッファドロップ、Gateway ループ遅延等を監視。
- **k3s での注意点**:
  - `kubelet` の cAdvisor メトリクス収集は k3s の自己署名証明書に対応するため `insecureSkipVerify: true` を有効化。
  - Pi のリソース節約のため `alertmanager.enabled=false`（アラート状態は Prometheus UI `Status -> Rules` または Grafana で確認）。リモート通知が必要な場合は Alertmanager を有効化。
  - node-exporter は `--collector.netstat` が有効化されており、`node_netstat_Udp_RcvbufErrors` 等の UDP ドロップ系列を収集。
- Prometheus の取り込み確認: `kubectl -n monitoring get servicemonitor,podmonitor,prometheusrule` と Prometheus UI の Status→Targets / Status→Rules。

### Uptime Kuma のモニター登録

Gateway もメトリクスポートで HTTP を持つため、3サーバーとも Kuma で監視できる。
初回に管理者を作成後、Settings → Backup → **Import** で `deploy/k8s/monitoring/uptime-kuma-monitors.json`
を取り込む（Auth/ZoneManager/Gateway の3モニターが入る）。

## 補足 / 既知の制約

- `auth.db` は PVC（k3s local-path, Node ローカル）に保存される。Pi のディスク障害に備えるならバックアップを検討。
- 再デプロイでイメージを更新した場合、同じ `:latest` タグだと kubelet が古いイメージを再利用することがある。
  イメージを作り直したら `kubectl rollout restart deploy/<name>` するか、タグにバージョンを付けて運用する。
