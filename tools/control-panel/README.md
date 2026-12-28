# SeamlessMMO Web 制御パネル (`tools/control-panel`)

Pi 上の k3s クラスタ（`default` ネームスペース）と i3server の ZoneServer を遠隔管理するための専用 Web 制御パネルです。Node.js 22+ 標準モジュールのみで動作し、外部 npm パッケージに依存しません。

## 1. 扱う対象・扱わない対象

- **行うこと**
  - k3s ワークロード（Deployment / StatefulSet）の希望数・Ready 数・Pod 再起動回数・負荷（`top pods`）・イベントの表示
  - k3s Deployment の `scale` および `rollout restart`
  - ZoneManager (`/api/zones`) と i3 `zonectl status` の突き合わせ表示（登録あり・ユニット停止、ユニット稼働・登録なし、想定外の実行パス）
  - ZoneManager の `drain` / `undrain`、i3 ZoneServer の `start` / `stop` / `restart`
  - k3s Pod ログ (`kubectl logs -f`) と i3 ZoneServer ログ (`zonectl logs`) の追尾
  - データ管理（PostgreSQL `progress` データベース、Redis、Auth アカウント）
- **行わないこと（撤去済み）**
  - この PC でのバックエンド・ZoneServer・Client の起動、Unity ビルド・Editor 起動
  - `CP_BIND_HOST` による LAN 待受
  - 旧 AuditLog（取得量変更画面・プレイヤーログ検索。標準出力 1 行 JSON + Fluent Bit / `gamelog` PostgreSQL / Loki へ移行済み）
- **未実装（後続段階）**
  - Grafana 側の設定の適用（R7。パネルの「検索とグラフ」ページは実装済みで、`CP_GRAFANA_URL` が未設定の間は「未設定」と表示する。手順は `deploy/k8s-grafana-embed/README.md`）
  - Full の対象者の編集ページ（R8）

## 2. 全体構成

```
ブラウザー ─HTTPS─> Cloudflare (Access で本人確認)
                       │ Tunnel
   ┌───────────────────▼──────────────── Pi の k3s (seamless-panel) ─┐
   │ cloudflared ──> control-panel (Pod, :8081)                       │
   │                  ├─ kubectl ──> API サーバー (default 限定 RBAC) │
   │                  ├─ HTTP ─────> zonemanager (:7060)              │
   │                  └─ SSH ─────────────────────────────────────────┼─> i3server の zonectl
   └──────────────────────────────────────────────────────────────────┘
```

## 3. 環境変数一覧

| 変数名 | 必須/任意 | 既定値 | 欠落・不正時の動作 |
|---|---|---|---|
| `CP_CF_ACCESS_TEAM_DOMAIN` | 必須 | なし | 起動失敗（HTTPS ドメイン以外は拒否） |
| `CP_CF_ACCESS_AUD` | 必須 | なし | 起動失敗 |
| `CP_PUBLIC_HOST` | 必須 | なし | 起動失敗（例: `mmopanel.maiotanet.work`。スキーム・パス不可） |
| `CP_CF_ACCESS_ALLOWED_EMAILS` | 必須 | なし | 起動失敗（カンマ区切り。実値はリポジトリに書かない） |
| `CP_HEALTH_PATH` | 任意 | `/healthz` | 死活確認パス（`GET`/`HEAD` のみ JWT 検証を免除） |
| `CP_PORT` | 任意 | `8081` | 1〜65535 の整数以外は起動失敗 |
| `CP_K3S_NAMESPACE` | 任意 | `default` | 既定値 `default` を使用 |
| `CP_K3S_SSH` | 任意（開発専用） | 空 | Pod 内では未設定にし `kubectl` を直接呼ぶ。設定時のみ SSH 越しに `kubectl` を呼ぶ |
| `CP_K3S_KUBECONFIG` | 任意（開発専用） | `/etc/rancher/k3s/k3s.yaml` | `CP_K3S_SSH` 使用時のみ参照 |
| `CP_ZONEMANAGER_URL` | 任意 | `http://zonemanager.default.svc.cluster.local:7060` | 既定のクラスタ内 Service URL を使用 |
| `CP_I3_SSH_HOST` | i3 操作時は必須 | 空 | 欠落時は i3 状態が失敗になり、操作は `503` |
| `CP_I3_SSH_PORT` | 任意 | `22` | `panel.yaml` では `"10000"`。1〜65535 の整数以外は i3 状態が失敗になり、操作は `503` |
| `CP_I3_SSH_USER` | i3 操作時は必須 | 空 | 欠落時は i3 状態が失敗になり、操作は `503` |
| `CP_I3_SSH_KEY_PATH` | i3 操作時は必須 | 空 | 同上（マニフェストでは `/etc/panel-ssh/id_ed25519`） |
| `CP_I3_SSH_KNOWN_HOSTS_PATH` | i3 操作時は必須 | 空 | 同上（マニフェストでは `/etc/panel-ssh/known_hosts`） |
| `CP_GRAFANA_URL` | 任意 | 空 | 「検索とグラフ」に埋め込む Grafana のオリジン（例: `https://grafana.maiotanet.work`）。https のオリジンでない、またはパネルと同じホスト名なら起動失敗。未設定ならページに「未設定」と表示する。ページは Grafana のダッシュボード一覧（`/dashboards`）を開き、どのダッシュボードを見るかは Grafana のメニューと検索で選ぶ |
| `HOME` | マニフェスト設定 | `/tmp` | `readOnlyRootFilesystem: true` 下で `kubectl` / `ssh` の作業先として使用 |

## 4. 画面と確認が必要な操作

- **5 ページ構成**: 全体ステータス / サーバー運用 / ログコンソール / データ管理（PostgreSQL・Redis・Auth アカウント） / 検索とグラフ（Grafana の埋め込み。パネルは中継せず、ブラウザーが Grafana を直接開く）
- **対象名の入力確認が必要な操作（サーバー側でも検証）**:
  - Deployment の `scale` を `0` にする、または `rollout restart`（対象 Deployment 名）
  - 在籍者がいる（または在籍数不明の）ゾーンの `stop` / `restart`（在籍人数と drain 推奨を表示したうえで対象ゾーン名）
  - PostgreSQL の行削除（対象テーブル名）
  - PostgreSQL の `SELECT` 以外の直接実行（`progress`）
  - Redis の `DEL`（対象キー名）および任意コマンド実行（`redis`）
  - Auth アカウントの削除（対象ユーザー名）

## 5. 守っている制約とコード側の制限

- **全体制約**:
  - k3s 操作は `default` ネームスペース限定 Role の範囲に限る（Secret 読取・apply・delete 権限なし）。
  - `scale` 上限は `zonemanager` が `1`、`gateway` が `4`、その他は `2`。
  - i3 操作は `zonectl` の 5 命令（`status` / `start` / `stop` / `restart` / `logs`）のみ。
  - 状態取得は多重起動せず、未取得・失敗・古い値を `0` や「正常」と混ぜずに表示する。
  - 秘密値（Tunnel トークン、i3 鍵、DB パスワード）はブラウザーへ送らず、操作記録（標準出力 1 行 JSON）にも SQL 本文・書き込んだ値・秘密を入れない。
- **RBAC では絞れずパネルのコードで守っている制約**:
  - `deployments` の `patch` は `rollout restart` 用の固定戦略的マージパッチのみ送信する。
  - `pods/exec` は `progress-postgres-0`（`-d progress` 固定）、`deploy/redis`、`deploy/auth`（`--control-panel-users`）の 3 コマンドのみ実行する。
  - SQL 直接実行ではバックスラッシュ（`\` メタコマンド）、`COPY ... PROGRAM`、`gamelog.` スキーマ参照を拒否する。
  - **コードの文字列検査で防げない経路**: PostgreSQL 拡張や DB 関数経由のアクセス（`dblink` / `postgres_fdw`、`pg_read_file`、`pg_ls_dir`、匿名ブロック `DO $$ ... $$` 内からの呼び出し等）は `progress` ロール側の権限に依存する。

## 6. 障害時の動作

- **Pi または k3s 停止**: パネルも停止する。復旧は開発機から直接 SSH と `kubectl` で行う。
- **i3 へ SSH 疎通不可**: ゾーンの i3 状態を失敗/未取得として表示し、`start`/`stop`/`restart`/`logs` は `503` で拒否する（ZoneManager 由来の一覧と drain は継続可能）。
- **ZoneManager 無応答**: ZoneManager 状態を失敗/未取得とし、i3 状態のみ表示する。
- **`kubectl` 時間切れ**: 当該回の失敗として記録し、前回の成功値がある場合は「古い値」として保持して次周期まで再試行しない。
- **Cloudflare 障害**: 外部・自宅ともに到達不可となるため直接対応する。

## 7. 開発機での確認とテスト

- **開発機で画面を試す（開発専用）**:
  - `CP_K3S_SSH=maiota@192.168.0.71`（必要に応じて `CP_K3S_KUBECONFIG`）を指定すると `kubectl` を SSH 経由で実行する。Pod 配備時は未設定にする。
- **テスト実行（`control-panel-ci.yml` と同一条件）**:
  ```powershell
  node --check tools/control-panel/server.js
  $files = Get-ChildItem -Path tools/control-panel -Recurse -File -Filter '*.test.js' |
    Where-Object { $_.Name -notmatch '\.(integration|postgres)\.test\.js$' } |
    ForEach-Object { $_.FullName } | Sort-Object
  node --test @files
  ```

## 8. 導入手順

1. **Cloudflare（ユーザーの作業）**
   - 名前付き Tunnel を作成してトークンを取得し、公開ホスト名（例: `mmopanel.maiotanet.work`）の DNS レコードを `http://control-panel.seamless-panel.svc.cluster.local:8081` へ向けます。
   - Access アプリケーションを作成し、許可するメールアドレス 1 件のみのポリシーを設定して Application Audience (`aud`) タグを控えます。
2. **i3server（ユーザーの作業）**
   - ユニット・`zone-launch`・`zonectl`・sudoers の配置は [deploy/i3/README.md](../../deploy/i3/README.md) に従います。
   - 制御パネル Pod 専用の Ed25519 鍵ペアを作成し、公開鍵を i3 の `~/.ssh/authorized_keys` に `command="/home/maiota/seamless/zonectl",restrict` 付きで登録します。
   - Pi 等から `ssh-keyscan -p 10000 -t ed25519 192.168.0.50` で i3 のホスト公開鍵を取得し、i3 上で直接確認した指紋（`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` 等）と一致することを必ず照合します（ネットワーク越しに取得した鍵をそのまま信用しない）。
3. **k3s（ユーザーの作業）**
   - マニフェストの詳細は [deploy/k8s-panel/README.md](../../deploy/k8s-panel/README.md) を参照してください。
   - `deploy/k8s-panel/namespace.yaml` を適用し、`seamless-panel` ネームスペースに以下の Secret / ConfigMap を作成します：
     - `ghcr-pull`（`default` ネームスペースの GHCR pull 用 Secret を `seamless-panel` にも作成する）
     - `cloudflared-tunnel`（Tunnel トークン）
     - `panel-i3-ssh`（`id_ed25519` と `known_hosts`）
     - `panel-config`（`CP_CF_ACCESS_TEAM_DOMAIN`、`CP_CF_ACCESS_AUD`、`CP_PUBLIC_HOST`、`CP_CF_ACCESS_ALLOWED_EMAILS`）
   - `deploy/k8s-panel/panel.yaml` のイメージタグは既定の `:latest` ではなく、CI が push したコミット SHA タグへ固定して適用します（Pi の SD カード I/O 負荷を避けるため、初回のイメージ pull は他の配備と重ねないこと）。
4. **実機確認（R6）**
   - 外部回線から Access を通じて `https://mmopanel.maiotanet.work` を開けること、JWT なしの直接アクセスが拒否されること。
   - k3s 状態、ログ追尾、scale、rollout restart、drain、ゾーン停止・起動、データ管理の読み取りが動作すること。
