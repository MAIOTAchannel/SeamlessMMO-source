# i3server ZoneServer systemd 化・`zonectl` 導入手順

`docs/control-panel-remote-only-redesign_20261116.md` §4.3 に基づき、i3server（`maiota`）の ZoneServer 4 系統と ZoneManager SSH トンネルを systemd 管理へ移行するためのひな形です。

## 含まれるファイル

| ファイル | 用途 |
|---|---|
| `seamless-zone@.service` | ZoneServer テンプレートユニット（`StarterTown` 等 4 ゾーン共通） |
| `zone-launch` | 固定パスの起動ラッパー（`zone-env.sh` / `zone-secrets.env` / `zones/<名前>.env` を読み込み `exec` で起動） |
| `seamless-zm-tunnel.service` | i3 → Pi の ZoneManager SSH 転送ユニット（`127.0.0.1:17061`） |
| `zone.env.example` | `~/seamless/zones/<ゾーン名>.env` のひな形 |
| `zm-tunnel.env.example` | `~/seamless/zm-tunnel.env` のひな形 |
| `log-target-file.conf.example` | 補助：標準出力・標準エラーも `ZoneServer-%i.stdout` に残したい場合の drop-in 例 |
| `zonectl` | パネル用強制コマンド（`status` / `start` / `stop` / `restart` / `logs` の 5 命令のみ） |
| `zonectl.test.js` / `zone-launch.test.js` | `zonectl` と `zone-launch` の単体テスト |
| `loki/` | Loki（`127.0.0.1:3100`）と Basic 認証のプロキシ（`192.168.0.50:3101`） |
| `fluent-bit/` | journald から ZoneServer のログを読み、gamelog の PostgreSQL（`127.0.0.1:15433`）と Loki へ送る Fluent Bit |
| `gamelog/` | gamelog 専用 PostgreSQL 16（`seamless-gamelog-postgres.service`、`192.168.0.50:15433` / `127.0.0.1:15433`、固定サイズ 8G のボリューム）、`pg_hba`、例ファイル、適用スクリプト `apply-i3.sh` |

## 導入手順（i3server 上で実行）

### 1. 設定ファイルの準備

既存の `~/seamless/zone-env.sh` と `~/seamless/zone-secrets.env`（パーミッション `600`）は置き場所・書式・権限を変えずにそのまま使います。

```bash
mkdir -p ~/seamless/zones ~/seamless/logs ~/seamless/zone-outbox
cp deploy/i3/zm-tunnel.env.example ~/seamless/zm-tunnel.env
chmod 600 ~/seamless/zm-tunnel.env
```

`~/seamless/zm-tunnel.env` の `ZM_CLUSTER_IP` には、Pi 上の `zonemanager` Service の ClusterIP を設定してください（Service を作り直すと ClusterIP が変わるため、導入時に必ず確認すること）。

4 ゾーン分の環境ファイル（`~/seamless/zones/<ゾーン名>.env`）を次の表のとおり作成します：

| ファイル名（ゾーン名） | `ZONE_FOLDER` | `ZONE_PORT` | `ZONE_INT_ID` |
|---|---|---|---|
| `StarterTown.env` | `StarterTownCore` | `10000` | `21` |
| `StarterTownWest.env` | `StarterTownWest` | `10001` | `22` |
| `StarterTownEast.env` | `StarterTownEast` | `10002` | `23` |
| `StarterTownSouth.env` | `StarterTownSouth` | `10003` | `24` |

### 2. `zone-launch` / `zonectl` の配置と権限・sudoers 設定

```bash
cp deploy/i3/zone-launch ~/seamless/zone-launch
cp deploy/i3/zonectl ~/seamless/zonectl
chmod 755 ~/seamless/zone-launch ~/seamless/zonectl
```

- `maiota` ユーザーが `journalctl` でユニットのログを読めるよう、`systemd-journal` か `adm` のどちらかのグループに入っているか `id -nG` で確認してください。どちらにも入っていない場合のみ `sudo usermod -aG systemd-journal maiota` を実行し、再ログインで反映させます。
- `maiota` ユーザーがパスワードなしで 4 ゾーンの `start` / `stop` / `restart` のみ実行できるよう、`/etc/sudoers.d/seamless-zonectl` を作成します（`visudo -f /etc/sudoers.d/seamless-zonectl`）。ゾーンを増やすときは、このファイルにも対象ユニットの行を追加してください：

```
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl start seamless-zone@StarterTown.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl stop seamless-zone@StarterTown.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl restart seamless-zone@StarterTown.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl start seamless-zone@StarterTownWest.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl stop seamless-zone@StarterTownWest.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl restart seamless-zone@StarterTownWest.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl start seamless-zone@StarterTownEast.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl stop seamless-zone@StarterTownEast.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl restart seamless-zone@StarterTownEast.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl start seamless-zone@StarterTownSouth.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl stop seamless-zone@StarterTownSouth.service
maiota ALL=(root) NOPASSWD: /usr/bin/systemctl restart seamless-zone@StarterTownSouth.service
```

### 3. 既存プロセスの停止と systemd ユニットの登録

`start-zones.sh` で起動したプロセス、手動の SSH トンネル、および **`start-zones.sh` 以外から起動されたプロセス**（例: `~/.seamless-west-stage-…` から起動された `StarterTownWest` など）をすべて確認して停止してから、systemd ユニットを有効化・起動します。

※ `zonectl status` は systemd のユニット状態だけを参照するため、systemd の外で起動されたプロセスは検出できません。切替前に必ず `ps` 等で残存プロセスがないことを確認してください。

```bash
sudo cp deploy/i3/seamless-zm-tunnel.service /etc/systemd/system/
sudo cp deploy/i3/seamless-zone@.service /etc/systemd/system/
sudo systemctl daemon-reload

sudo systemctl enable --now seamless-zm-tunnel.service
sudo systemctl enable --now \
  seamless-zone@StarterTown.service \
  seamless-zone@StarterTownWest.service \
  seamless-zone@StarterTownEast.service \
  seamless-zone@StarterTownSouth.service
```

### 4. ログ出力先の切替（journald / ファイル）

`~/seamless/zonectl.conf` の `ZONECTL_LOG_MODE` を変更するだけで、`zone-launch` が渡す `-logFile` と `zonectl logs` の追尾先が同時に切り替わります（既定は `journal`）：

- **journald（既定・監査ログ収集対象）**: `ZONECTL_LOG_MODE=journal`（または `zonectl.conf` 未作成）。`zone-launch` は `-logFile -` を渡し、Unity の `Console.WriteLine` と `Debug.Log` の両方がプロセス標準出力経由で journald（`seamless-zone@<ゾーン名>.service`）へ送られ、`zonectl logs` は `journalctl` を追尾します。i3 の Fluent Bit（`in_systemd`）はこの journald からイベント行を収集します（`/var/log/journal` の永続化と `SystemMaxUse` による容量上限設定が必要。§6 の `apply-i3.sh` が行う）。
- **ファイル出力（監査ログは Fluent Bit に届かない）**: `echo 'ZONECTL_LOG_MODE=file' > ~/seamless/zonectl.conf` を設定し、4 ゾーンを再起動します。`zone-launch` は `-logFile ~/seamless/logs/ZoneServer-<ゾーン名>.log` を渡し、`zonectl logs` は同ファイルを `tail -F` で追尾します。なお Linux ヘッドレス Unity（`-batchmode -nographics`）では `-logFile <パス>` を指定すると `Console.WriteLine` も同ファイルへ書き出され journald には出力されないため（同じ Unity 版の最小プローブで確認。詳細は `deploy/gamelog/README.md` §2）、**`ZONECTL_LOG_MODE=file` の間は `Combat.Damage` / `Combat.Death` / `Zone.TickPosition` が PostgreSQL・Loki へ届きません**。通常運用時は既定の `journal` を使用してください。

### 4b. journald の流量制限と容量（監査ログの取りこぼし防止）

ZoneServer のイベント行は journald を通って Fluent Bit に届くため、journald が捨てた行は PostgreSQL にも Loki にも残りません。

- **流量制限**: journald は既定でサービスごとに 30 秒あたり 10000 行（`RateLimitIntervalSec=30s` / `RateLimitBurst=10000`）を超えた分を捨てます。Full の `Zone.TickPosition` は対象者 1 人あたり毎秒 30 行で、上限 10 人なら 30 秒に 9000 行になり、戦闘のイベント行と通常ログを足すと超えます。`seamless-zone@.service` では `LogRateLimitIntervalSec=30s` と `LogRateLimitBurst=1000000` を指定し、このユニットだけ上限を大きくしています（journald.conf は変えません）。`LogRateLimitIntervalSec=0` だけを書くと「未設定」と同じ扱いになり、journald の既定が効いたままになります（systemd 255 で確認）。
  - 確認方法: `journalctl -u systemd-journald | grep Suppressed` に `seamless-zone@` の行が出ていなければ、捨てられた行はありません。
- **容量の見積もり（概算、実測ではない）**: 1 行は JSON 約 300〜400 バイトです。journald のメタデータ（`_PID`、`_SYSTEMD_UNIT` など）と索引を含めると、ディスク上は 1 件あたり 1KB 前後になる想定です。512 バイト未満のフィールドは圧縮されません。Full 10 人の上限時は毎秒 300 件、約 0.3MB/s で、1 時間あたり約 1GB です。Normal だけならこの数十分の一です。
- **journald は一時置き場**: 長く保存するのは Loki（14 日）と PostgreSQL です。journald は、Fluent Bit が止まったり gamelog の PostgreSQL や Loki が落ちたりしている間の受け皿です。`SystemMaxUse` を超えると古いファイルから消えます。そのため Fluent Bit がまだ読んでいない分は、停止時間が「`SystemMaxUse` ÷ 流量」を超えると失われます（Full 上限時に 2G なら約 2 時間）。
- **ディスクへの影響**: `/var/log/journal` はルートファイルシステムにあり、ZoneServer のビルド（`~/seamless/zone-builds`）や Zone outbox（`~/seamless/zone-outbox`）と同じディスクです。Loki のボリュームイメージ `/var/lib/seamless-loki.img`（4G）と gamelog の PostgreSQL のボリュームイメージ `/var/lib/seamless-gamelog-pg.img`（8G）も、`truncate` で作るので、中身の分だけ同じディスクを後から使います。journald の上限は、この 2 つと outbox の分を残せる値にします（i3 のルートの空きは 585GB あり、合計 12G と journald の 2G は十分に収まる）。
- **推奨値**（配備時に i3 で設定します。リポジトリには置きません）:
  ```bash
  sudo mkdir -p /etc/systemd/journald.conf.d
  sudo tee /etc/systemd/journald.conf.d/seamless.conf >/dev/null <<'CONF'
  [Journal]
  Storage=persistent
  SystemMaxUse=2G
  SystemKeepFree=6G
  SystemMaxFileSize=128M
  CONF
  sudo systemctl restart systemd-journald
  journalctl --disk-usage
  ```
  - `SystemMaxUse=2G` は、Full 上限時でも約 2 時間分、Normal だけならその数十倍の停止に耐える量です。
  - `SystemKeepFree=6G` は、Loki の 4G と outbox・ビルドの更新分を残すための値です（gamelog の PostgreSQL の 8G は、ルートの空きが十分にあるので別に数えていない）。journald はディスクの空きがこれを下回ると古いファイルを消します。
  - `SystemMaxFileSize=128M` は、1 ファイルずつ細かく消せるようにするための値です。
  - 先に `df -h /` でルートの空きを確かめてください。空きが `SystemMaxUse + SystemKeepFree`（8G）より小さい場合は、`SystemMaxUse` を下げ、Full の対象人数を減らしてください。

### 5. パネル用 SSH 鍵の登録

制御パネル Pod 専用の Ed25519 鍵ペアを新しく作成し、公開鍵を i3 の `~/.ssh/authorized_keys` に **強制コマンド付き** で登録します（シェル・ポート転送をすべて禁止）：

```
command="/home/maiota/seamless/zonectl",restrict ssh-ed25519 <公開鍵> control-panel
```

秘密鍵と i3 のホスト公開鍵（`ssh-keyscan -p 10000 -t ed25519 192.168.0.50` で取得し、i3 上で直接確認した指紋 `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` 等と照合すること。ネットワーク越しに取った鍵をそのまま信用しない）は k3s 側の `seamless-panel` ネームスペースの Secret（`panel-i3-ssh`）として登録します。全体手順は [tools/control-panel/README.md](../../tools/control-panel/README.md) を参照してください。

### 6. gamelog のログ基盤（Loki・PostgreSQL・Fluent Bit）の適用

`deploy/i3/gamelog/apply-i3.sh` が、Loki と gamelog 専用 PostgreSQL の固定サイズのボリューム、journald の設定、`/etc/seamless` への配置、systemd ユニットの配置と起動、`init-gamelog.sql` の実行、確認までをまとめて行います。何度実行してもよく、ZoneServer は再起動しません（`seamless-zone@.service` の変更は各ゾーンの次の再起動から効く）。

1. リポジトリの `deploy/` フォルダを i3 にコピーする（例: `~/gamelog-apply/deploy`）。
2. 秘密のファイルを `~/gamelog-apply/` に置く（一覧と形式は `deploy/gamelog/README.md` §1 とスクリプト冒頭のコメント）。
3. `sudo bash ~/gamelog-apply/deploy/i3/gamelog/apply-i3.sh` を実行する。

i3 の 5432 は別のサービスが使っているので、gamelog の PostgreSQL は 15433 で待ち受けます。Pi（`192.168.0.71`）から LAN で届くこと（i3 のファイアウォールで 15433/tcp と 3101/tcp を Pi に開けていること）を確かめてください。
