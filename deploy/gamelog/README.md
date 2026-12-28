# `gamelog` / Fluent Bit / Loki / Grafana 導入メモ（配備は承認後に実施）

## 0. 構成（2026-11-18 から）

`gamelog` は **i3 の専用 PostgreSQL 16**（`deploy/i3/gamelog/`）に置く。Pi の k3s の業務 DB `progress-postgres` には置かない（計画書 D1。理由: Pi の SD カードの容量と書き込みの遅さ、業務 DB と WAL を共有すること）。

| 送信元 → 宛先 | 経路 | ロール |
| --- | --- | --- |
| i3 の Fluent Bit → i3 の PostgreSQL | `127.0.0.1:15433`（ホストのループバック。PostgreSQL からはネットワーク `seamless-gamelog-pg` のゲートウェイ `10.203.54.1` に見える） | `gamelog_writer` |
| Pi の Fluent Bit → i3 の PostgreSQL | LAN `192.168.0.50:15433` | `gamelog_writer` |
| Pi の保持削除 CronJob → i3 の PostgreSQL | LAN `192.168.0.50:15433` | `gamelog_cleaner` |
| Pi の Grafana → i3 の PostgreSQL | LAN `192.168.0.50:15433` | `gamelog_reader` |
| Pi の Fluent Bit・Grafana → i3 の Loki | LAN `192.168.0.50:3101`（Basic 認証のプロキシ） | — |

## 1. PostgreSQL (`gamelog`) の置き場所・初期化・専用ロール

i3 の `deploy/i3/gamelog/apply-i3.sh` が次をまとめて行う（何度実行してもよい。ZoneServer は再起動しない）。

- 固定サイズ 8G のループバックボリューム `/var/lib/seamless-gamelog-pg.img` を `/var/lib/seamless-gamelog-pg` にマウントする（ZoneServer の outbox と同じ HDD を食い尽くさない。`seamless-gamelog-postgres.service` は `RequiresMountsFor` で、未マウントなら起動しない）。
- docker ネットワーク `seamless-gamelog-pg`（`10.203.54.0/24`、ゲートウェイ `10.203.54.1`。Docker の既定のアドレス帯の外）を作る。
- `seamless-gamelog-postgres.service` を起動する。`postgres:16-alpine`、`--memory=512m`、`shared_buffers=128MB`、`max_connections=30`、`synchronous_commit=off`（ログなので、落ちた時に直近 1 秒弱のコミットを失うことは許容。計画書 §6）、`password_encryption=scram-sha-256`、`log_connections=on`。
- 接続の許可は `deploy/i3/gamelog/gamelog-pg-hba.conf`。`gamelog` の 3 ロールは、`gamelog` データベースへだけ、`192.168.0.71/32`（Pi）・`10.203.54.1/32`・`127.0.0.1/32` から scram-sha-256 で許可する。スーパーユーザー（`postgres`）はコンテナ内の Unix ソケット（peer）だけ。それ以外は拒否する。
- `deploy/gamelog/init-gamelog.sql` をコンテナ内の psql（ローカル接続）で流す。パスワードは psql の標準入力の `\set` で渡し、コマンドラインに載せない。`progress` データベースが無いインスタンスでも通る（`progress` への REVOKE/GRANT は、そのデータベースがある場合だけ実行する）。

`init-gamelog.sql` が作るもの（`progress` データベースへは手を加えない）:

- `gamelog_writer`（Fluent Bit 専用: `ingest.raw_events` への `INSERT` のみ）
- `gamelog_reader`（Grafana 専用: `public.events` への `SELECT` のみ、`default_transaction_read_only = on`、`statement_timeout = '5s'`）
- `gamelog_cleaner`（保持削除 CronJob 専用: `ingest.raw_events` への `SELECT, DELETE` のみ）

`apply-i3.sh` を実行する前に `~/gamelog-apply/` に置く秘密のファイル（値はリポジトリに置かない。形式はスクリプト冒頭のコメント）:

| ファイル | 中身 |
| --- | --- |
| `gamelog-postgres.env` | `POSTGRES_PASSWORD=<値>`（スーパーユーザー。初回の initdb だけで使う） |
| `gamelog_writer.password` | パスワードだけの 1 行（Pi の Secret `gamelog-secrets` の `GAMELOG_WRITER_PASSWORD` と同じ値） |
| `gamelog_reader.password` | パスワードだけの 1 行（`gamelog-grafana-secrets` の `GAMELOG_READER_PASSWORD` と同じ値） |
| `gamelog_cleaner.password` | パスワードだけの 1 行（`gamelog-secrets` の `GAMELOG_CLEANER_PASSWORD` と同じ値） |
| `loki.htpasswd` | Loki 認証プロキシの htpasswd（`<ユーザー名>:<ハッシュ>`。Pi の `LOKI_BASIC_USER` / `LOKI_BASIC_PASSWORD` に対応） |

パスワードは 16 文字以上で、英数字と `. _ ~ + / = -` だけにする（psql の `\set` に安全に渡すため。スクリプトが確かめる）。i3 の Fluent Bit 用の `/etc/seamless/gamelog-fluent-bit.env` は、スクリプトが `gamelog_writer.password` から作る。

## 2. ZoneServer のログを i3 の Fluent Bit が取り込む

1. i3 の Fluent Bit（`deploy/i3/fluent-bit/fluent-bit.conf`）は `127.0.0.1:15433` の PostgreSQL へ直接書く。以前の i3 → Pi の SSH トンネル（`seamless-gamelog-tunnel.service`、Pi の `seamless-gamelog-forward.service`）は使わない。`apply-i3.sh` は、トンネルのユニットが入っていれば止めて外す（鍵と env ファイルは残すので、不要なら手で消す）。
2. pgsql 出力は起動時に接続するだけなので、`seamless-fluent-bit.service` は PostgreSQL の受け付け開始を最大 2 分待ってから起動する（待ちきれなくても Loki への送信は始める）。`seamless-gamelog-postgres.service` が起動し直すと、Fluent Bit も起動し直す（`ExecStartPost` の `try-restart`）。
3. Pi の Fluent Bit（`deploy/gamelog/k8s/fluent-bit.yaml`）は、Secret `gamelog-secrets` の `POSTGRES_HOST`（`192.168.0.50`）と `POSTGRES_PORT`（`15433`）へ書く。init container の `pg_isready` も、同じホストとポートでつながるまで待つ。
   - pgsql 出力は起動時に接続するだけなので、i3 の PostgreSQL（または i3 自体）を起動し直したあとは、Pi の Fluent Bit も起動し直す（`kubectl -n default rollout restart ds/seamless-fluent-bit`）。i3 側の Fluent Bit は自動で起動し直す（上の 2.）。
4. **ZoneServer ログの取り込み経路（`in_systemd` / journald）**:
   - `deploy/i3/fluent-bit/fluent-bit.conf` は `[INPUT] systemd` で `/var/log/journal` を読み、直後の `grep` で `_SYSTEMD_UNIT` が `seamless-zone@<ゾーン名>.service` のものだけを残す（`Systemd_Filter` は完全一致しか書けないため。ゾーンを足しても設定の変更は要らない）。`MESSAGE` を `log` へ名前を変えてから JSON として解析する。
   - イベント行は解析した項目だけに置き換え（`Reserve_Data Off` / `Preserve_Key Off`）、元の行と journald のメタデータ（`_PID` など）は残さない。JSON でない普通の行は `log` と `SYSLOG_IDENTIFIER`（ゾーン名）だけを持って Loki に届く。
   - 状態 DB は `/var/lib/seamless-fluent-bit/flb_i3_journal.db`（`seamless-fluent-bit.service` が `/var/fluent-bit/state` にマウント）。初回は `Read_From_Tail On` のため、起動前に journald にあった行は取り込まない。
   - Fluent Bit のコンテナは root で動き、`/var/log/journal` を読み取り専用でマウントする（journald のファイルは `root:systemd-journal` の 0640）。
   - i3 上で journald が `/var/log/journal` に永続化され容量上限が効くよう、`sudo mkdir -p /var/log/journal && sudo systemd-tmpfiles --create --prefix /var/log/journal` および `/etc/systemd/journald.conf.d/seamless.conf`（推奨値は `deploy/i3/README.md` 4b）を設定し `systemctl restart systemd-journald` を実行する（`apply-i3.sh` が行う）。
   - **`ZONECTL_LOG_MODE` との対応**: `ZONECTL_LOG_MODE=journal`（既定、`-logFile -`）のときのみ `Console.WriteLine` が journald 経由で Fluent Bit へ届く。`ZONECTL_LOG_MODE=file` に切り替えると `-logFile <パス>` へ書き出され journald に出ないため、イベント行は Fluent Bit / PostgreSQL / Loki へ届かない（収集時は `journal` を維持すること）。
     - 確認範囲（2026-11-17）: ZoneServer と同じ Unity 6000.3.21f1・Mono・Linux サーバービルドの最小プローブを Docker（ubuntu:24.04）で `-batchmode -nographics` 起動し、`-logFile -` では `Console.WriteLine` の JSON 行が 1 行のまま標準出力に出ること、`-logFile <パス>` では標準出力に出ずファイルに出ることを確かめた。実際の ZoneServer ビルドを i3 の systemd 配下で動かしての確認はしていない。

## 3. i3 Loki の認証付き公開とディスク上限（固定サイズボリューム）

1. `deploy/i3/loki/seamless-loki.service` は Loki 本体を `127.0.0.1:3100` のみに待受制限する。
2. 外部（Pi Fluent Bit / Pi Grafana）からのアクセスは `deploy/i3/loki/seamless-loki-proxy.service`（`nginx` Basic Auth プロキシ、`${LOKI_PROXY_BIND_IP}:3101`。Pi は Tailscale に入っていないので LAN の `192.168.0.50`）を経由させる。`/etc/seamless/loki.htpasswd` に認証ユーザーを作成する。
3. **ディスク上限（Loki のファイルを外部から削除しない方式）**:
   - `/loki/chunks/index` のようにチャンクと TSDB 索引が同じ配下に置かれるため、スクリプト等で外部からファイルを削除すると検索不能になる。代わりに i3 上で固定サイズ（例: `4G`）のループバック ext4 ボリュームを作成し `/var/lib/seamless-loki` へマウントする（`RequiresMountsFor=/var/lib/seamless-loki` により未マウント時は Loki を起動しない）：
     ```bash
     sudo truncate -s 4G /var/lib/seamless-loki.img
     sudo mkfs.ext4 /var/lib/seamless-loki.img
     sudo mkdir -p /var/lib/seamless-loki
     # /etc/fstab に追記: /var/lib/seamless-loki.img /var/lib/seamless-loki ext4 loop,nofail 0 2
     sudo mount -a && sudo chown 10001:10001 /var/lib/seamless-loki
     ```
   - **容量見積もりと上限到達時の挙動**:
     - `retention_period: 336h`（14日）、`per_stream_rate_limit: 5MB`、`ingestion_rate_mb: 16`。Normal のみでは圧縮後 14日あたり約 0.2〜0.5 GB、Full 対象者が増えた場合でも上限 4 GiB で物理的に頭打ちになる（使用率 80% 超で監視警告を出す想定）。
     - **上限到達時**: `/var/lib/seamless-loki` のみが満杯となり、Loki は WAL / チャンクのディスク書き込みを停止（`Error writing to WAL, disk full`、メモリ上の未永続化分は失われ得る）するが、**同じホスト上の ZoneServer および OS ルートディスクは容量を食われず影響を一切受けない**。古いログを破棄するには `loki-config.yaml` の `retention_period`（`336h`）と compactor に委ねる。

## 4. Grafana（`kube-prometheus-stack`）への変数受け渡し

`deploy/gamelog/k8s/grafana-datasources.yaml` は `${GAMELOG_PG_HOST}`、`${GAMELOG_PG_PORT}`、`${GAMELOG_READER_PASSWORD}`、`${LOKI_HOST}`、`${LOKI_PORT}`、`${LOKI_BASIC_USER}`、`${LOKI_BASIC_PASSWORD}` を参照する。

1. `monitoring` ネームスペースに Secret を作成する：
   ```bash
   kubectl -n monitoring create secret generic gamelog-grafana-secrets \
     --from-literal=GAMELOG_PG_HOST='192.168.0.50' \
     --from-literal=GAMELOG_PG_PORT='15433' \
     --from-literal=GAMELOG_READER_PASSWORD='<reader-pw>' \
     --from-literal=LOKI_HOST='192.168.0.50' \
     --from-literal=LOKI_PORT='3101' \
     --from-literal=LOKI_BASIC_USER='<loki-user>' \
     --from-literal=LOKI_BASIC_PASSWORD='<loki-pw>'
   ```
2. `deploy/gamelog/k8s/grafana-values.example.yaml` を `helm upgrade` 時に渡して Grafana Pod へ環境変数を注入する。

## 5. `gamelog` の容量の歯止め（i3 の固定サイズ 8G のボリューム）

`gamelog` は i3 の `/var/lib/seamless-gamelog-pg`（8G のループバックボリューム）に載る。満杯になって困るのは `gamelog` への書き込みだけで、ZoneServer や OS のディスクは食われない。postgres-exporter は入れていないため、`pg_database_size_bytes` のような値は Prometheus に無い（新しい exporter は足していない）。代わりに次を見る（`deploy/k8s/monitoring/prometheus-rules.yaml` の 10.）。

- `GamelogRetentionNotSucceeding`: `gamelog-retention` CronJob（Pi の k3s）は i3 の PostgreSQL へつなぎ、削除のあと `pg_database_size('gamelog')` を確かめる。`max_database_bytes`（既定 6GiB）を超えると失敗する。kube-state-metrics の `kube_cronjob_status_last_successful_time` が 26 時間より古ければ警告する。削除の失敗・i3 につながらない・サイズ超過のどれでも鳴るので、Job のログ（`gamelog database size: ... bytes`）で見分ける。
- 以前の `ProgressPostgresPVCSpaceLow` は消した。k3s の local-path では `kubelet_volume_stats_*` が PVC ではなく SD カードのルート全体の値になり、配備直後から発火していたため（全 PVC 共通の `PVCLowDiskSpace` も同じ値を見ている点に注意）。

注意点:
- 削除した行の場所は autovacuum が再利用するが、ファイルは縮まない。サイズ超過が続く場合は保持日数（`retention_days`）を短くするか、`VACUUM FULL ingest.raw_events` を保守時間に行う。
- CronJob が一度も成功していない間は `kube_cronjob_status_last_successful_time` が出ない。そのため、CronJob の作成（`kube_cronjob_created`）から 26 時間たっても成功時刻が無い場合も `GamelogRetentionNotSucceeding` が鳴るようにしている（配備直後は鳴らない）。導入直後に手動で 1 回実行して成功を確かめる（`kubectl create job --from=cronjob/gamelog-retention gamelog-retention-manual -n default`）。
- i3 のボリュームの使用量は `df -h /var/lib/seamless-gamelog-pg` で見る（Prometheus には出ていない）。
- `gamelog-sql` ConfigMap は `deploy/gamelog/retention-delete.sql` から作る（更新したら作り直す）: `kubectl -n default create configmap gamelog-sql --from-file=retention-delete.sql=deploy/gamelog/retention-delete.sql --dry-run=client -o yaml | kubectl apply -f -`
